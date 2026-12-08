using System.IO;
using System.Text.Json;

namespace Lector.App;

internal sealed class DataDirectoryStore(string defaultDirectory, string configurationPath)
{
    internal sealed record Location(string ActiveDirectory, string? PendingDirectory = null, Guid? TransferId = null);

    private static readonly string[] DataFiles =
    [
        "lector.db", "lector.db-wal", "conversations.db", "conversations.db-wal",
        "settings.json", "floating-window.json", "chatgpt-profile.dpapi",
        Lector.Infrastructure.ModelServices.GeminiCliAiProvider.CredentialFileName,
        Lector.Infrastructure.ModelServices.DeepSeekAiProvider.CredentialFileName,
        SentenceStudio.SentenceStudioExportDefaults.FileName
    ];

    public string DefaultDirectory { get; } = Normalize(defaultDirectory);
    public string ConfigurationPath { get; } = configurationPath;

    public Location Read()
    {
        try
        {
            var location = JsonSerializer.Deserialize<Location>(File.ReadAllText(ConfigurationPath))
                ?? throw new IOException("The data directory configuration is empty.");
            if ((location.PendingDirectory is null) != (location.TransferId is null))
                throw new IOException("The data directory migration is incomplete in the configuration.");
            return new Location(Normalize(location.ActiveDirectory), location.PendingDirectory is null
                ? null : Normalize(location.PendingDirectory), location.TransferId);
        }
        catch (FileNotFoundException) { return new Location(DefaultDirectory); }
        catch (DirectoryNotFoundException) { return new Location(DefaultDirectory); }
    }

    public Location Schedule(Location location, string selectedDirectory)
    {
        var target = Normalize(selectedDirectory);
        if (SameDirectory(location.ActiveDirectory, target))
            return Cancel(location);
        if (location.PendingDirectory is not null && SameDirectory(location.PendingDirectory, target))
            return location;

        ValidateTarget(location.ActiveDirectory, target);
        if (Directory.EnumerateFileSystemEntries(target).Any())
            throw new DataDirectoryException("Settings.DataFolderNotEmpty");

        var pending = location with { PendingDirectory = target, TransferId = Guid.NewGuid() };
        Write(pending);
        return pending;
    }

    public Location Cancel(Location location)
    {
        if (location.PendingDirectory is null)
            return location;
        var active = new Location(location.ActiveDirectory);
        Write(active);
        return active;
    }

    // App holds the source and destination instance locks until this snapshot is activated.
    public void PreparePending(Location location)
    {
        var target = location.PendingDirectory!;
        var source = location.ActiveDirectory;
        var markerName = $".lector-transfer-{location.TransferId:N}";
        ValidateTarget(source, target);
        EnsureOrdinaryDirectory(source);

        if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
        {
            var marker = Path.Combine(target, markerName);
            if (File.Exists(marker) && File.ReadAllText(marker) == source)
                return;
            throw new DataDirectoryException("Settings.DataFolderNotEmpty");
        }

        var staging = Path.Combine(Path.GetDirectoryName(target)!, $".lector-transfer-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        try
        {
            // SQLite can recreate its shared-memory index from the database and WAL.
            foreach (var file in DataFiles)
                CopyFileIfPresent(Path.Combine(source, file), Path.Combine(staging, file));
            foreach (var folder in new[] { "Assets", "Logs", SentenceStudio.SentenceStudioHistory.FolderName })
            {
                var current = Path.Combine(source, folder);
                if (GetAttributesIfPresent(current) is not null)
                    CopyDirectory(current, Path.Combine(staging, folder));
            }

            File.WriteAllText(Path.Combine(staging, markerName), source);
            if (Directory.Exists(target))
                Directory.Delete(target);
            Directory.Move(staging, target);
        }
        finally
        {
            try { Directory.Delete(staging, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public void ActivatePending(Location location)
    {
        var target = location.PendingDirectory!;
        Write(new Location(target));
        try { File.Delete(Path.Combine(target, $".lector-transfer-{location.TransferId:N}")); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public static bool SameDirectory(string first, string second) =>
        string.Equals(first, second, StringComparison.OrdinalIgnoreCase);

    private static string Normalize(string directory) => Path.IsPathFullyQualified(directory)
        ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory))
        : throw new DataDirectoryException("Settings.DataFolderInvalid");

    private static void ValidateTarget(string source, string target)
    {
        var root = Path.GetPathRoot(target)!;
        if (root.StartsWith(@"\\", StringComparison.Ordinal) || new DriveInfo(root).DriveType == DriveType.Network
            || SameDirectory(root, target) || SameDirectory(source, target)
            || IsWithin(target, source) || IsWithin(source, target))
            throw new DataDirectoryException("Settings.DataFolderInvalid");

        // Links can give the same directory two names and bypass the instance lock.
        for (var directory = new DirectoryInfo(target); directory is not null; directory = directory.Parent)
        {
            if (directory.Exists && directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new DataDirectoryException("Settings.DataFolderInvalid");
        }
    }

    private static bool IsWithin(string path, string parent) =>
        path.StartsWith(Path.TrimEndingDirectorySeparator(parent) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    private static void EnsureOrdinaryDirectory(string path)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new DataDirectoryException("Settings.DataFolderInvalid");
    }

    private static void CopyFileIfPresent(string source, string destination)
    {
        if (GetAttributesIfPresent(source) is not { } attributes)
            return;
        if (attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new DataDirectoryException("Settings.DataFolderInvalid");
        File.Copy(source, destination);
    }

    private static FileAttributes? GetAttributesIfPresent(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static void CopyDirectory(string source, string destination)
    {
        EnsureOrdinaryDirectory(source);
        Directory.CreateDirectory(destination);
        foreach (var entry in new DirectoryInfo(source).EnumerateFileSystemInfos())
        {
            var target = Path.Combine(destination, entry.Name);
            if (entry is DirectoryInfo)
                CopyDirectory(entry.FullName, target);
            else
                CopyFileIfPresent(entry.FullName, target);
        }
    }

    private void Write(Location location)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigurationPath)!);
        var temporary = $"{ConfigurationPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(location));
            File.Move(temporary, ConfigurationPath, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}

internal sealed class DataDirectoryException(string messageKey) : IOException(messageKey)
{
    public string MessageKey { get; } = messageKey;
}
