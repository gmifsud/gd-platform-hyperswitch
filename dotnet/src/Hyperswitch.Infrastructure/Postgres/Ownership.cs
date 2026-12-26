using Hyperswitch.Application.Ports;
using Npgsql;

namespace Hyperswitch.Infrastructure.Postgres;

public sealed class Ownership(NpgsqlDataSource database) : IOwnership
{
    private const string TakesNewPayments = """
        select exists (select 1 from dotnet.merchant_rollout where merchant_id = $1)
            and (select count(*) = 1 and bool_and(c.connector_name = 'stripe') from merchant_connector_account c
                 where c.merchant_id = $1 and c.connector_type = 'payment_processor' and not coalesce(c.disabled, false)
                 and c.profile_id = coalesce($2, (select default_profile from merchant_account where merchant_id = $1))
                 and exists (select 1 from unnest(c.payment_methods_enabled) enabled where enabled ->> 'payment_method' = 'card'))
        """;

    private const string OwnsAny = """
        select exists (select 1 from dotnet.payment_ownership where merchant_id = $1 and payment_id = any($2))
            or exists (select 1 from refund r join dotnet.payment_ownership o using (merchant_id, payment_id) where r.merchant_id = $1 and r.refund_id = any($2))
            or exists (select 1 from payment_attempt a join dotnet.payment_ownership o using (merchant_id, payment_id) where a.merchant_id = $1 and a.connector_transaction_id = any($2))
        """;

    private const string AnybodyOwnsAny = """
        select exists (select 1 from dotnet.payment_ownership where payment_id = any($1))
            or exists (select 1 from refund r join dotnet.payment_ownership o using (merchant_id, payment_id) where r.refund_id = any($1))
        """;
    private const string OwnsPaymentsOf = "select exists (select 1 from dotnet.payment_ownership where merchant_id = $1)";

    public Task<bool> TakesNewPaymentsAsync(string merchantId, string? profileId, CancellationToken cancellation) =>
        AskAsync(TakesNewPayments, cancellation, merchantId, new NpgsqlParameter<string?> { TypedValue = profileId, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Varchar });

    public Task<bool> OwnsAnyAsync(string? merchantId, IReadOnlyCollection<string> ids, CancellationToken cancellation) =>
        ids.Count == 0 ? Task.FromResult(false)
        : merchantId is null ? AskAsync(AnybodyOwnsAny, cancellation, [ids.ToArray()])
        : AskAsync(OwnsAny, cancellation, merchantId, ids.ToArray());

    public Task<bool> OwnsPaymentsOfAsync(string merchantId, CancellationToken cancellation) => AskAsync(OwnsPaymentsOf, cancellation, merchantId);

    private async Task<bool> AskAsync(string question, CancellationToken cancellation, params object[] values)
    {
        await using var command = database.CreateCommand(question);
        foreach (var value in values) command.Parameters.Add(value as NpgsqlParameter ?? new NpgsqlParameter { Value = value });
        return await command.ExecuteScalarAsync(cancellation) is true;
    }
}
