using System.Security.Cryptography;
using Lector.Infrastructure.ModelServices;

namespace Lector.Infrastructure.Mac;

public static class MacCredentialMigration
{
    public static void Copy(string source, string destination)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
        foreach (var filename in new[] { "chatgpt-profile.dpapi", GeminiCliAiProvider.CredentialFileName, DeepSeekAiProvider.CredentialFileName })
        {
            var plaintext = MacKeychain.Read(Path.Combine(source, filename));
            if (plaintext is null) continue;
            try { MacKeychain.Write(Path.Combine(destination, filename), plaintext); }
            finally { CryptographicOperations.ZeroMemory(plaintext); }
        }
    }
}
