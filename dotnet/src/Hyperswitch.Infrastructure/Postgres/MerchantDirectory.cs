using System.Text;
using Hyperswitch.Application;
using Hyperswitch.Application.Ports;
using Hyperswitch.Infrastructure.Security;
using Npgsql;

namespace Hyperswitch.Infrastructure.Postgres;

public sealed class MerchantDirectory(NpgsqlDataSource database, ApiKeyHasher hasher, RouterOptions options) : IMerchantDirectory
{
    private const string FindMerchant = """
        select m.merchant_id, m.organization_id, m.storage_scheme::text, m.default_profile, m.publishable_key
        from api_keys a join merchant_account m using (merchant_id)
        where a.hashed_api_key = $1 and (a.expires_at is null or a.expires_at > (now() at time zone 'utc'))
        """;

    private const string FindConnectors = """
        select c.merchant_connector_id, c.connector_name, c.merchant_id, coalesce(c.test_mode, false), c.connector_account_details, k.key,
            c.connector_webhook_details ->> 'merchant_secret'
        from merchant_connector_account c join merchant_key_store k using (merchant_id)
        where c.merchant_id = $1 and c.connector_type = 'payment_processor'
        """;

    private const string MerchantExists = "select exists (select 1 from merchant_account where merchant_id = $1)";

    private const string EnabledForCards = """
         and c.profile_id = $2 and not coalesce(c.disabled, false)
         and exists (select 1 from unnest(c.payment_methods_enabled) enabled where enabled ->> 'payment_method' = 'card')
         order by c.created_at
        """;

    private readonly byte[] _masterKey = Convert.FromHexString(options.MasterEncryptionKey);

    public async Task<Merchant?> FindByApiKeyAsync(string apiKey, CancellationToken cancellation)
    {
        await using var command = database.CreateCommand(FindMerchant);
        command.Parameters.Add(new() { Value = hasher.Hash(apiKey) });
        await using var reader = await command.ExecuteReaderAsync(cancellation);
        return await reader.ReadAsync(cancellation)
            ? new Merchant(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4))
            : null;
    }

    public Task<IReadOnlyList<ConnectorAccount>> ListCardConnectorsAsync(string merchantId, string profileId, CancellationToken cancellation) =>
        QueryAsync(FindConnectors + EnabledForCards, merchantId, profileId, cancellation);

    /// <summary>Includes disabled accounts: a payment already taken must stay capturable and refundable.</summary>
    public async Task<ConnectorAccount?> FindConnectorAsync(string merchantId, string connectorAccountId, CancellationToken cancellation) =>
        (await QueryAsync(FindConnectors + " and c.merchant_connector_id = $2", merchantId, connectorAccountId, cancellation)).SingleOrDefault();

    public async Task<ConnectorAccount> FindWebhookConnectorAsync(string merchantId, string connector, CancellationToken cancellation)
    {
        var accounts = await QueryAsync(FindConnectors + " and $2 in (c.merchant_connector_id, c.connector_name)", merchantId, connector, cancellation);
        if (accounts.Count == 1) return accounts[0];
        if (accounts.Count > 1) throw ApiException.NotSupported("A webhook address that names the processor, when the merchant has several accounts with it,");

        await using var command = database.CreateCommand(MerchantExists);
        command.Parameters.Add(new() { Value = merchantId });
        throw await command.ExecuteScalarAsync(cancellation) is true ? ApiException.ConnectorAccountNotFound() : ApiException.Unauthorized();
    }

    private async Task<IReadOnlyList<ConnectorAccount>> QueryAsync(string sql, string merchantId, string second, CancellationToken cancellation)
    {
        await using var command = database.CreateCommand(sql);
        command.Parameters.Add(new() { Value = merchantId });
        command.Parameters.Add(new() { Value = second });
        await using var reader = await command.ExecuteReaderAsync(cancellation);

        var accounts = new List<ConnectorAccount>();
        while (await reader.ReadAsync(cancellation))
        {
            var credentials = Decrypt(reader.GetFieldValue<byte[]>(4), reader.GetFieldValue<byte[]>(5));
            accounts.Add(new ConnectorAccount(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetBoolean(3), credentials, reader.IsDBNull(6) ? null : reader.GetString(6)));
        }
        return accounts;
    }

    /// <summary>Envelope encryption: the master key opens the merchant's key, which opens the credentials.</summary>
    private string Decrypt(byte[] credentials, byte[] merchantKey) =>
        Encoding.UTF8.GetString(FieldCipher.Decrypt(FieldCipher.Decrypt(_masterKey, merchantKey), credentials));
}
