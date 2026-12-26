namespace Hyperswitch.Infrastructure;

/// <summary>Settings that must match the Rust router's configuration, so that both can read the same data.</summary>
public sealed class RouterOptions
{
    public const string DefaultTenant = "public";

    public required string Database { get; init; }
    public required string Redis { get; init; }
    public required Uri ConnectorService { get; init; }

    /// <summary>Where customers reach the router. Rust: server.base_url.</summary>
    public required Uri PublicUrl { get; init; }

    /// <summary>Hex. Rust: secrets.master_enc_key.</summary>
    public required string MasterEncryptionKey { get; init; }

    /// <summary>Hex. Rust: api_keys.hash_key.</summary>
    public required string ApiKeyHashKey { get; init; }

    /// <summary>Where to send what .NET does not take. Null if .NET runs on its own.</summary>
    public Uri? RustRouter { get; init; }

    public string TenantId { get; init; } = DefaultTenant;
    public string RedisKeyPrefix { get; init; } = "";
    public TimeSpan ConnectorTimeout { get; init; } = TimeSpan.FromSeconds(35);

    /// <summary>Rust: lock_settings.</summary>
    public TimeSpan LockExpiry { get; init; } = TimeSpan.FromSeconds(180);
    public TimeSpan LockRetryDelay { get; init; } = TimeSpan.FromMilliseconds(500);
}
