using System.Text;

namespace Hyperswitch.Infrastructure.Security;

/// <summary>Keyed BLAKE3, hex encoded. Source: <c>PlaintextApiKey::keyed_hash</c>, crates/router/src/core/api_keys.rs.</summary>
public sealed class ApiKeyHasher(byte[] hashKey)
{
    public string Hash(string apiKey)
    {
        using var hasher = Blake3.Hasher.NewKeyed(hashKey);
        hasher.Update(Encoding.UTF8.GetBytes(apiKey));
        return hasher.Finalize().ToString();
    }
}
