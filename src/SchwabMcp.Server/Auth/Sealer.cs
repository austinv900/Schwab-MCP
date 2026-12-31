using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SchwabMcp.Server.Options;

namespace SchwabMcp.Server.Auth;

/// <summary>Encrypts tokens and stored secrets with AES-256-GCM.</summary>
public sealed class Sealer(ServerOptions options)
{
    private const int NonceSize = 12, TagSize = 16;
    private readonly byte[] _key = options.TokenEncryptionKey;

    /// <param name="purpose">Authenticated along with the data, so a value sealed for one purpose can't be opened for another.</param>
    public string Seal<T>(T payload, string purpose)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(payload);
        var output = new byte[NonceSize + plain.Length + TagSize];
        var nonce = output.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(_key, TagSize);
        aes.Encrypt(nonce, plain, output.AsSpan(NonceSize, plain.Length), output.AsSpan(NonceSize + plain.Length), Encoding.UTF8.GetBytes(purpose));
        CryptographicOperations.ZeroMemory(plain);
        return Base64Url.EncodeToString(output);
    }

    public T? Open<T>(string? text, string purpose) where T : class
    {
        if (string.IsNullOrEmpty(text) || text.Length > 32_768) return null;
        try
        {
            var data = Base64Url.DecodeFromChars(text);
            if (data.Length <= NonceSize + TagSize) return null;
            var plain = new byte[data.Length - NonceSize - TagSize];
            using var aes = new AesGcm(_key, TagSize);
            aes.Decrypt(data.AsSpan(0, NonceSize), data.AsSpan(NonceSize, plain.Length), data.AsSpan(NonceSize + plain.Length), plain, Encoding.UTF8.GetBytes(purpose));
            var value = JsonSerializer.Deserialize<T>(plain);
            CryptographicOperations.ZeroMemory(plain);
            return value;
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or JsonException) { return null; }
    }

    /// <summary>A stable identifier that doesn't reveal the value it came from.</summary>
    public string Fingerprint(string value, string purpose) =>
        Base64Url.EncodeToString(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(purpose + "\0" + value)).AsSpan(0, 16));

    public static string NewSecret() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
}
