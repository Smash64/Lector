using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Lector.Core;
using Microsoft.Win32;

namespace Lector.App;

public partial class ChatSurface
{
    private (Button Source, Guid ImageId, Point Position)? imageDragStart;

    private void AttachmentImage_MouseDown(object sender, MouseButtonEventArgs e)
    {
        imageDragStart = sender is Button button && e.ClickCount == 1 && ImageFromContext(button.DataContext) is { } image
            ? (button, image.Id, e.GetPosition(this))
            : null;
    }

    private async void AttachmentImage_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            imageDragStart = null;
            return;
        }
        if (sender is not Button button || imageDragStart is not { } start || start.Source != button ||
            !button.IsMouseCaptured || watched is not { } manager ||
            ImageFromContext(button.DataContext) is not { } image || image.Id != start.ImageId)
            return;

        var position = e.GetPosition(this);
        if (Math.Abs(position.X - start.Position.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(position.Y - start.Position.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        e.Handled = true;
        imageDragStart = null;
        button.ReleaseMouseCapture();

        string? stagedFile = null;
        var accepted = false;
        try
        {
            var attachment = await LoadExportImageAsync(manager, image);
            if (attachment is null || Mouse.LeftButton != MouseButtonState.Pressed || !button.IsVisible ||
                !ReferenceEquals(watched, manager) || AttachmentFromContext(button.DataContext)?.Id != attachment.Id)
                return;

            stagedFile = AttachmentImageExport.StageFile(attachment);
            DataObject payload;
            try { payload = AttachmentImageExport.CreatePayload(attachment); }
            catch (Exception error) when (error is NotSupportedException or ArgumentException or FormatException or COMException)
            {
                // Explorer can still copy the original file when the local image codec cannot decode it.
                payload = new DataObject();
            }
            payload.SetData(DataFormats.FileDrop, new[] { stagedFile });
            payload.SetData(AttachmentImageExport.DragMarker, "1", autoConvert: false);
            accepted = DragDrop.DoDragDrop(button, payload, DragDropEffects.Copy) != DragDropEffects.None;
        }
        catch (Exception error) when (IsImageTransferError(error))
        {
            manager.SetStatus("Chat.ImageTransferFailed");
        }
        finally
        {
            if (!accepted && stagedFile is not null)
                AttachmentImageExport.TryDelete(stagedFile);
        }
    }

    private void AttachmentImage_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not Button button || ImageFromContext(button.DataContext) is null)
            e.Handled = true;
    }

    private async void CopyImage_Click(object sender, RoutedEventArgs e) =>
        await ExportImageAsync(sender, saveFile: false);

    private async void SaveImageAs_Click(object sender, RoutedEventArgs e) =>
        await ExportImageAsync(sender, saveFile: true);

    private async Task ExportImageAsync(object sender, bool saveFile)
    {
        if (sender is not MenuItem menu || ImageFromContext(menu.DataContext) is not { } image || watched is not { } manager)
            return;

        try
        {
            if (await LoadExportImageAsync(manager, image) is not { Data: { } bytes } attachment)
                return;

            if (saveFile)
            {
                var fileName = AttachmentImageExport.GetFileName(attachment);
                var dialog = new SaveFileDialog
                {
                    Title = Localizer.Text("Chat.SaveImageAs"),
                    FileName = fileName,
                    DefaultExt = Path.GetExtension(fileName),
                    Filter = Localizer.Text("Chat.ImageFilesFilter") + "|*" + Path.GetExtension(fileName)
                };
                if (Window.GetWindow(this) is not { IsVisible: true } owner || dialog.ShowDialog(owner) != true)
                    return;
                await File.WriteAllBytesAsync(dialog.FileName, bytes);
                manager.SetStatus("Chat.ImageSaved");
            }
            else
            {
                Clipboard.SetDataObject(AttachmentImageExport.CreatePayload(attachment), copy: true);
                manager.SetStatus("Chat.ImageCopied");
            }
        }
        catch (Exception error) when (IsImageTransferError(error))
        {
            manager.SetStatus("Chat.ImageTransferFailed");
        }
    }

    private static ChatAttachment? ImageFromContext(object? context) =>
        AttachmentFromContext(context) is { } attachment && AiImage.SupportsMediaType(attachment.MediaType)
            ? attachment
            : null;

    private static async Task<ChatAttachment?> LoadExportImageAsync(ConversationManager manager, ChatAttachment image)
    {
        if (image.Data is { Length: > 0 })
            return image;
        var attachment = await manager.ReadAttachmentAsync(image.Id, reportFailure: false);
        if (attachment?.Data is { Length: > 0 })
            return attachment;
        manager.SetStatus("Chat.ImageTransferFailed");
        return null;
    }

    private static bool IsImageTransferError(Exception error) =>
        error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or
            NotSupportedException or ExternalException or FormatException;
}

internal static class AttachmentImageExport
{
    internal const string DragMarker = "Lector.AttachmentDrag";

    internal static DataObject CreatePayload(ChatAttachment attachment)
    {
        var bytes = attachment.Data ?? throw new InvalidOperationException("No image data.");
        var bitmap = ImageFormats.Decode(bytes);
        var data = new DataObject();
        data.SetImage(bitmap);
        var png = GetExtension(attachment.MediaType) == ".png" ? bytes : ImageFormats.EncodePng(bitmap);
        data.SetData("PNG", new MemoryStream(png, writable: false), autoConvert: false);
        return data;
    }

    internal static string GetFileName(ChatAttachment attachment)
    {
        var stem = Path.GetFileNameWithoutExtension(attachment.Name);
        var invalid = Path.GetInvalidFileNameChars();
        stem = new string(stem.Take(64).Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim(' ', '.');
        return (stem.Length > 0 ? stem : "image") + GetExtension(attachment.MediaType);
    }

    internal static string StageFile(ChatAttachment attachment)
    {
        var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "LECTOR-ImageTransfers"));
        if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("The temporary image directory is redirected.");
        RemoveExpiredFiles(directory);

        var path = Path.Combine(directory.FullName, $"{Guid.NewGuid():N}-{GetFileName(attachment)}");
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        try { file.Write(attachment.Data ?? throw new InvalidOperationException("No image data.")); }
        catch
        {
            file.Dispose();
            TryDelete(path);
            throw;
        }
        return path;
    }

    private static void RemoveExpiredFiles(DirectoryInfo directory)
    {
        // A recipient may open the staged file asynchronously after the drag has ended.
        var expiresBefore = DateTime.UtcNow.AddDays(-1);
        foreach (var file in directory.EnumerateFiles())
        {
            if (file.Name.Length > 33 && file.Name[32] == '-' && Guid.TryParseExact(file.Name[..32], "N", out _) &&
                !file.Attributes.HasFlag(FileAttributes.ReparsePoint) && file.LastWriteTimeUtc < expiresBefore)
                TryDelete(file.FullName);
        }
    }

    internal static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static string GetExtension(string mediaType) => mediaType.ToLowerInvariant() switch
    {
        "image/png" => ".png",
        "image/jpeg" => ".jpg",
        "image/gif" => ".gif",
        "image/webp" => ".webp",
        _ => throw new NotSupportedException("Unsupported image type.")
    };
}
