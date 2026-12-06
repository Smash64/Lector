using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Lector.Core;

namespace Lector.App;

public partial class ChatSurface
{
    private const int MaxImageFileBytes = 10_000_000;
    private const long MaxImagePixels = 48_000_000;
    private static readonly string[] EncodedImageFormats = ["PNG", "image/png", "JFIF", "JPEG", "image/jpeg"];

    private void InitializeImageImport()
    {
        AllowDrop = true;
        PreviewDragEnter += ImageImport_DragOver;
        PreviewDragOver += ImageImport_DragOver;
        PreviewDrop += ImageImport_Drop;
        // Image-only clipboard data does not enable a plain TextBox's Paste command.
        CommandManager.AddPreviewCanExecuteHandler(Composer, ImageImport_CanPaste);
        CommandManager.AddPreviewExecutedHandler(Composer, ImageImport_Paste);
    }

    private void ImageImport_DragOver(object sender, DragEventArgs args)
    {
        if (IsLocalAttachmentDrag(args.Data))
        {
            args.Effects = DragDropEffects.None;
            args.Handled = true;
            return;
        }
        if (!CanImportImageData(args.Data))
            return;

        args.Effects = watched?.CanEditDraft == true && (args.AllowedEffects & DragDropEffects.Copy) != 0
            ? DragDropEffects.Copy : DragDropEffects.None;
        args.Handled = true;
    }

    private async void ImageImport_Drop(object sender, DragEventArgs args)
    {
        if (IsLocalAttachmentDrag(args.Data))
        {
            args.Effects = DragDropEffects.None;
            args.Handled = true;
            return;
        }
        if (watched is not { CanEditDraft: true } manager || (args.AllowedEffects & DragDropEffects.Copy) == 0 ||
            !CanImportImageData(args.Data))
            return;

        args.Effects = DragDropEffects.Copy;
        args.Handled = true;
        await ImportImageDataAsync(args.Data, manager, "image-drop");
    }

    private void ImageImport_CanPaste(object sender, CanExecuteRoutedEventArgs args)
    {
        if (args.Command == ApplicationCommands.Paste && watched?.CanEditDraft == true &&
            CanImportImageData(GetImageClipboardData()))
        {
            args.CanExecute = true;
            args.Handled = true;
        }
    }

    private async void ImageImport_Paste(object sender, ExecutedRoutedEventArgs args)
    {
        if (args.Command != ApplicationCommands.Paste || watched is not { CanEditDraft: true } manager ||
            GetImageClipboardData() is not { } data || !CanImportImageData(data))
            return;

        args.Handled = true;
        await ImportImageDataAsync(data, manager, "image-clipboard");
    }

    private async Task<bool> TryPasteClipboardImageAsync()
    {
        if (watched is not { CanEditDraft: true } manager || GetImageClipboardData() is not { } data || !CanImportImageData(data))
            return false;

        await ImportImageDataAsync(data, manager, "image-clipboard");
        return true;
    }

    private async Task ImportImageDataAsync(IDataObject data, ConversationManager manager, string method)
    {
        var draft = manager.DraftAttachments;
        var conversationId = manager.ActiveId;
        var context = new ChatContext(method, null, null, DateTimeOffset.UtcNow);
        try
        {
            var attachments = new List<ChatAttachment>();
            var files = ReadImageFiles(data);
            foreach (var file in files)
            {
                if (!IsCurrentDraft())
                    return;
                var bytes = await ReadImageFileAsync(file);
                attachments.Add(await Task.Run(() => CreateImageAttachment(bytes, Path.GetFileName(file), context)));
            }

            if (files.Length == 0)
            {
                var name = Localizer.Text("Chat.PastedImage");
                if (ReadEncodedImage(data) is { } bytes)
                    attachments.Add(await Task.Run(() => CreateImageAttachment(bytes, name, context)));
                else if (ReadTransferData<BitmapSource>(data, DataFormats.Bitmap, autoConvert: true) is { } bitmap)
                {
                    CheckImageDimensions(bitmap);
                    var frozen = (BitmapSource)bitmap.GetAsFrozen();
                    var png = await Task.Run(() => EncodeTransferBitmap(frozen));
                    attachments.Add(new ChatAttachment(Guid.NewGuid(), $"{name}.png", "image/png", png, null, context));
                }
            }

            if (!IsCurrentDraft())
                return;
            if (attachments.Count == 0)
                manager.SetStatus("Chat.AttachmentFailed");
            else if (manager.AddAttachments(attachments))
                manager.SetStatus("Chat.AttachmentAttached");
        }
        catch (Exception error) when (IsImageTransferError(error))
        {
            if (IsCurrentDraft())
                manager.SetStatus(error is ImageTransferTooLargeException ? "Chat.AttachmentTooLarge" : "Chat.AttachmentFailed");
        }

        bool IsCurrentDraft() => ReferenceEquals(watched, manager) && ReferenceEquals(manager.DraftAttachments, draft) &&
            manager.ActiveId == conversationId && manager.CanEditDraft;
    }

    private static IDataObject? GetImageClipboardData()
    {
        try { return Clipboard.GetDataObject(); }
        catch (ExternalException) { return null; }
    }

    private static bool IsLocalAttachmentDrag(IDataObject data)
    {
        try { return data.GetDataPresent(AttachmentImageExport.DragMarker, autoConvert: false); }
        catch (Exception error) when (IsImageTransferError(error)) { return false; }
    }

    private static bool CanImportImageData(IDataObject? data)
    {
        if (data is null)
            return false;
        try
        {
            return data.GetDataPresent(DataFormats.Bitmap, autoConvert: true) ||
                EncodedImageFormats.Any(format => data.GetDataPresent(format, autoConvert: false)) ||
                ReadImageFiles(data).Length > 0;
        }
        catch (Exception error) when (IsImageTransferError(error)) { return false; }
    }

    private static string[] ReadImageFiles(IDataObject data) =>
        (ReadTransferData<string[]>(data, DataFormats.FileDrop) ?? []).Where(path =>
            !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) &&
            Path.GetPathRoot(path) is { Length: 3 } root && root[1] == ':' &&
            Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".tif" or ".tiff" or ".webp")
        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private static T? ReadTransferData<T>(IDataObject data, string format, bool autoConvert = false) where T : class =>
        data is ITypedDataObject typed && typed.TryGetData<T>(format, autoConvert, out var result) ? result : null;

    private static byte[]? ReadEncodedImage(IDataObject data)
    {
        foreach (var format in EncodedImageFormats)
        {
            if (!data.GetDataPresent(format, autoConvert: false))
                continue;
            if (ReadTransferData<byte[]>(data, format) is { } bytes)
            {
                CheckImageSize(bytes.Length);
                return bytes;
            }
            if (ReadTransferData<MemoryStream>(data, format) is { } buffer)
            {
                CheckImageSize(buffer.Length);
                return buffer.ToArray();
            }
        }
        return null;
    }

    private static async Task<byte[]> ReadImageFileAsync(string path)
    {
        if (new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Network)
            throw new NotSupportedException();
        await using var file = File.OpenRead(path);
        var length = file.Length;
        CheckImageSize(length);
        var bytes = new byte[(int)length];
        await file.ReadExactlyAsync(bytes);
        return bytes;
    }

    private static ChatAttachment CreateImageAttachment(byte[] bytes, string name, ChatContext context)
    {
        using var input = new MemoryStream(bytes);
        var frame = BitmapFrame.Create(input, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        CheckImageDimensions(frame);
        var png = bytes.AsSpan().StartsWith(new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a });
        var jpeg = bytes.AsSpan().StartsWith(new byte[] { 0xff, 0xd8, 0xff });
        if (png || jpeg)
        {
            // Verify that the transfer can be decoded before putting it in the draft.
            _ = ImageFormats.Decode(bytes, 216);
        }
        else
            bytes = EncodeTransferBitmap(frame);

        var extension = jpeg ? ".jpg" : ".png";
        if (!png && !jpeg || Path.GetExtension(name).Length == 0)
            name = Path.ChangeExtension(name, extension);
        return new ChatAttachment(Guid.NewGuid(), name, jpeg ? "image/jpeg" : "image/png", bytes, null, context);
    }

    private static byte[] EncodeTransferBitmap(BitmapSource bitmap)
    {
        CheckImageDimensions(bitmap);
        var png = ImageFormats.EncodePng(bitmap);
        CheckImageSize(png.Length);
        return png;
    }

    private static void CheckImageDimensions(BitmapSource image)
    {
        if ((long)image.PixelWidth * image.PixelHeight > MaxImagePixels)
            throw new ImageTransferTooLargeException();
    }

    private static void CheckImageSize(long bytes)
    {
        if (bytes > MaxImageFileBytes)
            throw new ImageTransferTooLargeException();
    }

    private sealed class ImageTransferTooLargeException : IOException { }
}
