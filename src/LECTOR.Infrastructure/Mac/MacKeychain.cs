using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Lector.Infrastructure.Mac;

internal static class MacKeychain
{
    private const string Security = "/System/Library/Frameworks/Security.framework/Security";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string Service = "com.smash64.lector";
    private const int ItemNotFound = -25300;
    private const int DuplicateItem = -25299;

    internal static bool Contains(string path)
    {
        var status = Find(path, 0, 0, out var item);
        Release(item);
        return status == 0;
    }

    internal static unsafe byte[]? Read(string path)
    {
        uint size = 0;
        nint data = 0;
        var status = Find(path, (nint)(&size), (nint)(&data), out var item);
        try
        {
            if (status == ItemNotFound) return null;
            Check(status);
            var result = new byte[checked((int)size)];
            if (size != 0) Marshal.Copy(data, result, 0, result.Length);
            return result;
        }
        finally
        {
            if (data != 0) SecKeychainItemFreeContent(0, data);
            Release(item);
        }
    }

    internal static void Write(string path, byte[]? value)
    {
        var status = Find(path, 0, 0, out var item);
        try
        {
            if (status != ItemNotFound)
            {
                Check(status);
                Check(value is null ? SecKeychainItemDelete(item) :
                    SecKeychainItemModifyAttributesAndData(item, 0, (uint)value.Length, value));
                return;
            }

            if (value is null) return;
            var account = Path.GetFullPath(path);
            var added = SecKeychainAddGenericPassword(0, (uint)Service.Length, Service,
                (uint)Encoding.UTF8.GetByteCount(account), account, (uint)value.Length, value, 0);
            if (added == DuplicateItem)
            {
                var retry = Find(path, 0, 0, out var existing);
                try
                {
                    Check(retry);
                    Check(SecKeychainItemModifyAttributesAndData(existing, 0, (uint)value.Length, value));
                }
                finally { Release(existing); }
                return;
            }
            Check(added);
        }
        finally { Release(item); }
    }

    private static int Find(string path, nint size, nint data, out nint item)
    {
        var account = Path.GetFullPath(path);
        return SecKeychainFindGenericPassword(0, (uint)Service.Length, Service,
            (uint)Encoding.UTF8.GetByteCount(account), account, size, data, out item);
    }

    private static void Check(int status)
    {
        if (status != 0) throw new CryptographicException($"macOS Keychain returned status {status}.");
    }

    private static void Release(nint value)
    {
        if (value != 0) CFRelease(value);
    }

    [DllImport(Security)] private static extern int SecKeychainFindGenericPassword(nint keychains, uint serviceLength,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string service, uint accountLength,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string account, nint size, nint data, out nint item);
    [DllImport(Security)] private static extern int SecKeychainAddGenericPassword(nint keychain, uint serviceLength,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string service, uint accountLength,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string account, uint size, byte[] data, nint item);
    [DllImport(Security)] private static extern int SecKeychainItemModifyAttributesAndData(nint item, nint attributes, uint size, byte[] data);
    [DllImport(Security)] private static extern int SecKeychainItemDelete(nint item);
    [DllImport(Security)] private static extern int SecKeychainItemFreeContent(nint attributes, nint data);
    [DllImport(CoreFoundation)] private static extern void CFRelease(nint value);
}
