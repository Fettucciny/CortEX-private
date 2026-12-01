using System.Security.Cryptography;
using System.Text;

namespace CortEX.Services;

/// Keychain equivalent: values encrypted with Windows DPAPI for the current user, one file per key
/// under %LOCALAPPDATA%\CortEX\Data\secrets. Never log the values.
public static class SecretStore
{
    private static readonly string Dir = AppPaths.Ensure(Path.Combine(AppPaths.Data, "secrets"));
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("CortEX.SecretStore.v1");

    private static string PathFor(string key)
    {
        var safe = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32];
        return Path.Combine(Dir, safe + ".bin");
    }

    public static string? Get(string key)
    {
        try
        {
            var p = PathFor(key);
            if (!File.Exists(p)) return null;
            var plain = ProtectedData.Unprotect(File.ReadAllBytes(p), Entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plain);
        }
        catch { return null; }
    }

    public static void Set(string key, string? value)
    {
        var p = PathFor(key);
        if (string.IsNullOrEmpty(value)) { try { File.Delete(p); } catch { } return; }
        var enc = ProtectedData.Protect(Encoding.UTF8.GetBytes(value), Entropy, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(p, enc);
    }

    public static void Delete(string key) => Set(key, null);
}
