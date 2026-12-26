using Hyperswitch.Application;
using Hyperswitch.Application.Ports;
using StackExchange.Redis;

namespace Hyperswitch.Infrastructure;

/// <summary>
/// The lock the Rust router takes for a payment, with the same key, so the two exclude each other.
/// Source: crates/router/src/core/api_locking.rs.
/// It expires, so it only reduces contention. Correctness rests on the compare-and-set writes in the store.
/// </summary>
public sealed class RedisPaymentLock(IConnectionMultiplexer redis, RouterOptions options) : IPaymentLock
{
    private const string ReleaseIfOwner = "if redis.call('get', KEYS[1]) == ARGV[1] then return redis.call('del', KEYS[1]) end return 0";

    public async Task<IAsyncDisposable> AcquireAsync(string merchantId, string paymentId, CancellationToken cancellation)
    {
        RedisKey key = $"{options.RedisKeyPrefix}API_LOCK_{merchantId}_payments_{paymentId}";
        RedisValue owner = Guid.NewGuid().ToString();
        var attempts = (int)(options.LockExpiry / options.LockRetryDelay);

        for (var attempt = 0; attempt < attempts; attempt++)
        {
            if (await redis.GetDatabase().StringSetAsync(key, owner, options.LockExpiry, When.NotExists)) return new Held(redis, key, owner);
            await Task.Delay(options.LockRetryDelay, cancellation);
        }
        throw ApiException.ResourceBusy();
    }

    private sealed class Held(IConnectionMultiplexer redis, RedisKey key, RedisValue owner) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await redis.GetDatabase().ScriptEvaluateAsync(ReleaseIfOwner, [key], [owner]);
    }
}
