using System.Security.Cryptography;
namespace RuleGo.Utils;

/// <summary>AES-256-CBC with a hex-encoded random IV prefix. Keys are zero-character padded to 32 bytes.</summary>
public static class AesUtil
{
    private static byte[] Key(ReadOnlySpan<byte> key)
    {
        var k = new byte[32];
        k.AsSpan().Fill((byte)'0');
        key[..Math.Min(32, key.Length)].CopyTo(k);
        return k;
    }

    public static string Encrypt(string plaintext, string key)
    {
        using var aes = Aes.Create();
        aes.Key = Key(Encoding.UTF8.GetBytes(key));
        var iv = RandomNumberGenerator.GetBytes(16);
        return Convert.ToHexStringLower([.. iv, .. aes.EncryptCbc(Encoding.UTF8.GetBytes(plaintext), iv)]);
    }

    public static string Decrypt(string encrypted, string key)
    {
        byte[] data;
        try { data = Convert.FromHexString(encrypted); }
        catch (FormatException e) { throw new RuleGoException("encoding/hex: invalid input", e); }
        if (data.Length < 32 || data.Length % 16 != 0) throw new RuleGoException("ciphertext length invalid");
        using var aes = Aes.Create();
        aes.Key = Key(Encoding.UTF8.GetBytes(key));
        try { return Encoding.UTF8.GetString(aes.DecryptCbc(data.AsSpan(16), data.AsSpan(0, 16))); }
        catch (CryptographicException e) { throw new RuleGoException("invalid padding", e); }
    }
}
