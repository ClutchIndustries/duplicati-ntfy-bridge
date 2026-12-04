using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

// Duplicati uses compact JWE with RSA-OAEP-256 and A256CBC-HS512 (RFC 7518).
internal static class ConsoleEncryption
{
    private static readonly string ProtectedHeader = WebEncoders.Base64UrlEncode(
        """{"alg":"RSA-OAEP-256","enc":"A256CBC-HS512","encrypted":"true","version":"1"}"""u8.ToArray());

    public static string Encrypt(byte[] plaintext, RSA recipient)
    {
        var contentKey = RandomNumberGenerator.GetBytes(64);
        try
        {
            var iv = RandomNumberGenerator.GetBytes(16);
            using var aes = CreateAes(contentKey);
            var ciphertext = aes.EncryptCbc(plaintext, iv);
            var tag = Authenticate(contentKey, ProtectedHeader, iv, ciphertext);
            var encryptedKey = recipient.Encrypt(contentKey, RSAEncryptionPadding.OaepSHA256);

            return string.Join('.', ProtectedHeader, WebEncoders.Base64UrlEncode(encryptedKey),
                WebEncoders.Base64UrlEncode(iv), WebEncoders.Base64UrlEncode(ciphertext), WebEncoders.Base64UrlEncode(tag));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(contentKey);
        }
    }

    public static byte[] Decrypt(ReadOnlySpan<byte> message, RSA recipient)
    {
        var parts = Encoding.UTF8.GetString(message).Split('.', 6);
        if (parts.Length != 5)
            throw new CryptographicException("Invalid compact JWE.");

        using var header = JsonDocument.Parse(WebEncoders.Base64UrlDecode(parts[0]));
        if (header.RootElement.ValueKind != JsonValueKind.Object ||
            !HasString(header.RootElement, "alg", "RSA-OAEP-256") ||
            !HasString(header.RootElement, "enc", "A256CBC-HS512") ||
            header.RootElement.TryGetProperty("zip", out _) || header.RootElement.TryGetProperty("crit", out _))
            throw new CryptographicException("Unsupported compact JWE header.");

        var iv = WebEncoders.Base64UrlDecode(parts[2]);
        var ciphertext = WebEncoders.Base64UrlDecode(parts[3]);
        var tag = WebEncoders.Base64UrlDecode(parts[4]);
        var contentKey = recipient.Decrypt(WebEncoders.Base64UrlDecode(parts[1]), RSAEncryptionPadding.OaepSHA256);
        try
        {
            if (contentKey.Length != 64 || iv.Length != 16 || tag.Length != 32 ||
                !CryptographicOperations.FixedTimeEquals(tag, Authenticate(contentKey, parts[0], iv, ciphertext)))
                throw new CryptographicException("Invalid compact JWE authentication tag.");

            using var aes = CreateAes(contentKey);
            return aes.DecryptCbc(ciphertext, iv);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(contentKey);
        }
    }

    private static bool HasString(JsonElement header, string key, string expected) =>
        header.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() == expected;

    private static Aes CreateAes(byte[] contentKey)
    {
        var aes = Aes.Create();
        aes.SetKey(contentKey.AsSpan(32));
        return aes;
    }

    private static byte[] Authenticate(byte[] contentKey, string header, byte[] iv, byte[] ciphertext)
    {
        var aad = Encoding.ASCII.GetBytes(header);
        Span<byte> aadLength = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(aadLength, (ulong)aad.Length * 8);

        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA512, contentKey.AsSpan(0, 32));
        hmac.AppendData(aad);
        hmac.AppendData(iv);
        hmac.AppendData(ciphertext);
        hmac.AppendData(aadLength);
        return hmac.GetHashAndReset()[..32];
    }
}
