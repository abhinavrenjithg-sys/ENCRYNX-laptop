using System.Security.Cryptography;
using System.Text.Json;

namespace Encrynx.Core.Storage;

internal static class ProtectedFile
{
    public static byte[] Read(string path) =>
        Unprotect(File.ReadAllBytes(path));

    public static void Write(string path, byte[] plaintext, bool overwrite = true)
    {
        byte[] encrypted = Protect(plaintext);
        WriteAtomically(path, stream => stream.Write(encrypted), overwrite);
    }

    internal static void WriteAtomically(string path, Action<FileStream> write, bool overwrite = true)
    {
        string temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                write(file);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public static T ReadJson<T>(string path) => DecryptJson<T>(File.ReadAllBytes(path));

    internal static T DecryptJson<T>(byte[] ciphertext)
    {
        byte[] plaintext = Unprotect(ciphertext);
        try
        {
            return JsonSerializer.Deserialize<T>(plaintext)
                ?? throw new InvalidDataException("A protected ENCRYNX file contains no data.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public static void WriteJson<T>(string path, T value)
    {
        byte[] encrypted = EncryptJson(value);
        WriteAtomically(path, stream => stream.Write(encrypted));
    }

    internal static byte[] EncryptJson<T>(T value)
    {
        byte[] plaintext = JsonSerializer.SerializeToUtf8Bytes(value);
        try
        {
            return Protect(plaintext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static byte[] Protect(byte[] data) =>
        ProtectedData.Protect(data, optionalEntropy: null, DataProtectionScope.CurrentUser);

    private static byte[] Unprotect(byte[] data) =>
        ProtectedData.Unprotect(data, optionalEntropy: null, DataProtectionScope.CurrentUser);
}
