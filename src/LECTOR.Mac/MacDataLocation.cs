using System.Security.Cryptography;
using System.Text.Json;
using Lector.Infrastructure.Mac;

namespace Lector.App;

internal sealed class MacDataLocation(string configurationPath)
{
    internal sealed record Location(string ActiveDirectory, string? PendingDirectory = null, Guid? TransferId = null);
    private readonly string path = configurationPath;
    internal string ConfigurationPath => path;

    internal Location Read()
    {
        try
        {
            var value = JsonSerializer.Deserialize<Location>(File.ReadAllText(path)) ?? throw new IOException("The data folder setting is empty.");
            if ((value.PendingDirectory is null) != (value.TransferId is null))
                throw new IOException("The data folder setting is incomplete.");
            return value with { ActiveDirectory = Normalize(value.ActiveDirectory),
                PendingDirectory = value.PendingDirectory is null ? null : Normalize(value.PendingDirectory) };
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return new(Workspace.DefaultDataDirectory);
        }
    }

    internal void Schedule(string active, string? selected)
    {
        if (selected is null || Same(active, selected))
        {
            Write(new(active));
            return;
        }
        var target = Normalize(selected);
        Validate(active, target);
        Directory.CreateDirectory(target);
        if (Directory.EnumerateFileSystemEntries(target).Any()) throw Error("Settings.DataFolderNotEmpty");
        Write(new(active, target, Guid.NewGuid()));
    }

    internal string ResolvePending(Location location)
    {
        if (location.PendingDirectory is not { } target) return location.ActiveDirectory;
        var source = location.ActiveDirectory;
        Validate(source, target);
        if (!Directory.Exists(source)) throw Error("Settings.DataFolderUnavailable");
        using var legacySourceLock = new FileStream(Path.Combine(source, ".lector-instance"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        using var sourceLock = Acquire(source);
        using var targetLock = Acquire(target);
        var markerName = $".lector-transfer-{location.TransferId:N}";
        if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
        {
            var marker = Path.Combine(target, markerName);
            if (!File.Exists(marker) || File.ReadAllText(marker) != source) throw Error("Settings.DataFolderNotEmpty");
        }
        else
        {
            var staging = Path.Combine(Path.GetDirectoryName(target)!, $".lector-transfer-{Guid.NewGuid():N}");
            Directory.CreateDirectory(staging);
            try
            {
                CopyDirectory(source, staging);
                File.WriteAllText(Path.Combine(staging, markerName), source);
                if (Directory.Exists(target)) Directory.Delete(target);
                Directory.Move(staging, target);
            }
            finally { if (Directory.Exists(staging)) Directory.Delete(staging, true); }
        }
        if (OperatingSystem.IsMacOS()) MacCredentialMigration.Copy(source, target);
        Write(new(target));
        try { File.Delete(Path.Combine(target, markerName)); }
        catch (IOException) { }
        return target;
    }

    internal static FileStream Acquire(string directory)
    {
        var locks = Path.Combine(Path.GetTempPath(), "LECTOR-" + Environment.UserName);
        Directory.CreateDirectory(locks);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(locks, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var key = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(OperatingSystem.IsMacOS() ? Normalize(directory).ToUpperInvariant() : Normalize(directory))));
        try { return new FileStream(Path.Combine(locks, key + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { throw new WorkspaceAlreadyOpenException(directory); }
    }

    private static void CopyDirectory(string source, string target)
    {
        if (!Directory.Exists(source)) return;
        foreach (var entry in new DirectoryInfo(source).EnumerateFileSystemInfos())
        {
            if (entry.Name is ".lector-instance" || entry.Name.StartsWith(".lector-transfer-", StringComparison.Ordinal)) continue;
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw Error("Settings.DataFolderInvalid");
            var destination = Path.Combine(target, entry.Name);
            if (entry is DirectoryInfo)
            {
                Directory.CreateDirectory(destination);
                CopyDirectory(entry.FullName, destination);
            }
            else File.Copy(entry.FullName, destination);
        }
    }

    private void Write(Location location)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(location));
            File.Move(temporary, path, true);
        }
        finally { File.Delete(temporary); }
    }

    private static void Validate(string source, string target)
    {
        if (new DriveInfo(Path.GetPathRoot(target)!).DriveType == DriveType.Network ||
            Same(source, target) || Same(Path.GetPathRoot(target)!, target) || Within(source, target) || Within(target, source))
            throw Error("Settings.DataFolderInvalid");
        foreach (var selected in new[] { source, target })
            for (var directory = new DirectoryInfo(selected); directory is not null; directory = directory.Parent)
                if (directory.Exists && directory.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw Error("Settings.DataFolderInvalid");
    }

    private static string Normalize(string value) => Path.IsPathFullyQualified(value) ?
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(value)) : throw Error("Settings.DataFolderInvalid");
    private static bool Same(string first, string second) => string.Equals(Normalize(first), Normalize(second), (OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
    private static bool Within(string child, string parent) => child.StartsWith(Path.TrimEndingDirectorySeparator(parent) + Path.DirectorySeparatorChar,
        OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    private static IOException Error(string key) => new(Localizer.Text(key));
}
