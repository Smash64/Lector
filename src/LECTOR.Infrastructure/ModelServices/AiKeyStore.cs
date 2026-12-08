using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Lector.Infrastructure.ModelServices;

public sealed class AiKeyStore(string dataDirectory, string fileName, string environmentVariable)
{
    private readonly string filePath = Path.Combine(dataDirectory, fileName);
    private static readonly UTF8Encoding Utf8 = new(false);

    public bool HasSavedKey => File.Exists(filePath);
    public bool HasEnvironmentKey => IsValid(Environment.GetEnvironmentVariable(environmentVariable));
    public bool IsConfigured => HasSavedKey || HasEnvironmentKey;

    public static bool IsValid(string? key) => key is { Length: > 0 and <= 512 } &&
        key.All(ch => ch is >= '!' and <= '~');

    internal async Task<string?> ReadAsync(CancellationToken ct, bool useSavedKey = true)
    {
        ct.ThrowIfCancellationRequested();
        if (!useSavedKey) return EnvironmentKey();
        byte[] encrypted;
        try { encrypted = await File.ReadAllBytesAsync(filePath, ct).ConfigureAwait(false); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return EnvironmentKey();
        }
        var plaintext = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
        try
        {
            var key = Utf8.GetString(plaintext);
            return IsValid(key) ? key : null;
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    private string? EnvironmentKey()
    {
        var key = Environment.GetEnvironmentVariable(environmentVariable);
        return IsValid(key) ? key : null;
    }

    public void Write(string? key)
    {
        if (key is null)
        {
            if (File.Exists(filePath)) File.Delete(filePath);
            return;
        }
        if (!IsValid(key)) throw new ArgumentException("Invalid API key format.", nameof(key));
        var folder = Path.GetDirectoryName(filePath)!;
        Directory.CreateDirectory(folder);
        var temporary = Path.Combine(folder, $".{Guid.NewGuid():N}.dpapi.tmp");
        var plaintext = Utf8.GetBytes(key);
        try
        {
            File.WriteAllBytes(temporary, ProtectedData.Protect(plaintext, null, DataProtectionScope.CurrentUser));
            File.Move(temporary, filePath, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            File.Delete(temporary);
        }
    }
}
