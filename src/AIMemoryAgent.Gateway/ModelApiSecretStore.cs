using System.Security.Cryptography;
using System.Text;

namespace AIMemoryAgent.Gateway;

internal sealed class ModelApiSecretStore(string settingsPath)
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(settingsPath)!, "api-secret-v1.bin");

    public void Save(string key)
    {
        var bytes = Encoding.UTF8.GetBytes(key);
        try
        {
            var encrypted = ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            var temporary = Path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    file.Write(encrypted);
                    file.Flush(true);
                }
                File.Move(temporary, Path, overwrite: true);
            }
            finally { File.Delete(temporary); }
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public string? Read()
    {
        if (!File.Exists(Path)) return null;
        using var file = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var encrypted = new byte[checked((int)file.Length)];
        file.ReadExactly(encrypted);
        var bytes = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
        try { return Encoding.UTF8.GetString(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public void Clear() => File.Delete(Path);
}
