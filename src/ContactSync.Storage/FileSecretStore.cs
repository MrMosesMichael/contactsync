using System.Security.Cryptography;
using System.Text;
using ContactSync.Core.Abstractions;

namespace ContactSync.Storage;

/// <summary>
/// One file per secret. On Windows the contents are encrypted with DPAPI (CurrentUser scope),
/// so only his Windows account on that PC can decrypt them; a copied file is useless elsewhere.
/// On macOS (development only) files are stored unencrypted with owner-only permissions.
/// </summary>
public sealed class FileSecretStore : ISecretStore
{
    private static readonly byte[] Entropy = "ContactSync.v1"u8.ToArray();
    private readonly string _dir;

    public FileSecretStore(string dir)
    {
        _dir = dir;
        Directory.CreateDirectory(dir);
    }

    public static bool IsEncryptedAtRest => OperatingSystem.IsWindows();

    public string? Get(string name)
    {
        var path = PathFor(name);
        if (!File.Exists(path)) return null;
        var bytes = File.ReadAllBytes(path);
        try
        {
            return Encoding.UTF8.GetString(Unprotect(bytes));
        }
        catch (CryptographicException)
        {
            // Unreadable (e.g. copied from another PC or user). Treat as absent; caller will ask to reconnect.
            return null;
        }
    }

    public void Set(string name, string value)
    {
        var path = PathFor(name);
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, Protect(Encoding.UTF8.GetBytes(value)));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(tmp, path, overwrite: true);
    }

    public void Delete(string name)
    {
        var path = PathFor(name);
        if (File.Exists(path)) File.Delete(path);
    }

    public IEnumerable<string> List(string prefix) =>
        Directory.GetFiles(_dir, "*.secret")
            .Select(f => Uri.UnescapeDataString(Path.GetFileNameWithoutExtension(f)))
            .Where(n => n.StartsWith(prefix, StringComparison.Ordinal))
            .ToList();

    private string PathFor(string name) => Path.Combine(_dir, Uri.EscapeDataString(name) + ".secret");

    private static byte[] Protect(byte[] data) =>
        OperatingSystem.IsWindows() ? ProtectedData.Protect(data, Entropy, DataProtectionScope.CurrentUser) : data;

    private static byte[] Unprotect(byte[] data) =>
        OperatingSystem.IsWindows() ? ProtectedData.Unprotect(data, Entropy, DataProtectionScope.CurrentUser) : data;
}
