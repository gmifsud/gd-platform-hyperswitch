using System.Security.Cryptography;
using Hyperswitch.Infrastructure.Security;

namespace Hyperswitch.Tests;

/// <summary>That these read what Rust wrote is shown by the parity run, whose API key and credentials Rust created.</summary>
public class FieldCipherTests
{
    private static readonly byte[] Key = RandomNumberGenerator.GetBytes(32);

    [Fact]
    public void Decrypts_what_it_encrypts() => Assert.Equal("secret"u8.ToArray(), FieldCipher.Decrypt(Key, FieldCipher.Encrypt(Key, "secret"u8)));

    [Fact]
    public void Rejects_a_changed_message()
    {
        var message = FieldCipher.Encrypt(Key, "secret"u8);
        message[^1] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => FieldCipher.Decrypt(Key, message));
    }
}
