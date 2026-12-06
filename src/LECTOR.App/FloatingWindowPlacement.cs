using System.IO;
using System.Text.Json;

namespace Lector.App;

internal sealed record FloatingWindowPlacement(int Left, int Top, double Width, double ExpandedHeight, bool Pinned, bool Expanded)
{
    internal static FloatingWindowPlacement? Read(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<FloatingWindowPlacement>(File.ReadAllText(path)) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    internal void Write(string path)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(temporary, JsonSerializer.Serialize(this));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temporary); }
            catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException) { }
        }
    }
}
