using System.Security.Cryptography;

namespace Hyperswitch.Infrastructure.Security;

/// <summary>
/// AES-256-GCM as the Rust router stores it: 12-byte nonce, then ciphertext, then 16-byte tag, with no associated data.
/// Source: <c>GcmAes256</c>, crates/common_utils/src/crypto.rs.
/// </summary>
public static class FieldCipher
{
    private static readonly int NonceSize = AesGcm.NonceByteSizes.MaxSize;
    private static readonly int TagSize = AesGcm.TagByteSizes.MaxSize;

    public static byte[] Encrypt(byte[] key, ReadOnlySpan<byte> plaintext)
    {
        var output = new byte[NonceSize + plaintext.Length + TagSize];
        var nonce = output.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, plaintext, output.AsSpan(NonceSize, plaintext.Length), output.AsSpan(NonceSize + plaintext.Length));
        return output;
    }

    public static byte[] Decrypt(byte[] key, ReadOnlySpan<byte> message)
    {
        if (message.Length < NonceSize + TagSize) throw new CryptographicException("Encrypted field is too short");
        var plaintext = new byte[message.Length - NonceSize - TagSize];
        using var aes = new AesGcm(key, TagSize);
        aes.Decrypt(message[..NonceSize], message[NonceSize..^TagSize], message[^TagSize..], plaintext);
        return plaintext;
    }
}
