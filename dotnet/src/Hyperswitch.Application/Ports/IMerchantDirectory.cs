namespace Hyperswitch.Application.Ports;

public sealed record Merchant(string MerchantId, string OrganizationId, string StorageScheme, string? DefaultProfileId, string? PublishableKey);

/// <param name="Credentials">Decrypted processor credentials. Never log this record.</param>
/// <param name="WebhookSecret">Signs the processor's events. Null if the merchant has not set one.</param>
public sealed record ConnectorAccount(string Id, string ConnectorName, string MerchantId, bool TestMode, string Credentials, string? WebhookSecret = null)
{
    public override string ToString() => $"ConnectorAccount {{ Id = {Id}, ConnectorName = {ConnectorName} }}";
}

public interface IMerchantDirectory
{
    Task<Merchant?> FindByApiKeyAsync(string apiKey, CancellationToken cancellation);

    /// <summary>Processor accounts that are enabled for cards on the profile.</summary>
    Task<IReadOnlyList<ConnectorAccount>> ListCardConnectorsAsync(string merchantId, string profileId, CancellationToken cancellation);

    Task<ConnectorAccount?> FindConnectorAsync(string merchantId, string connectorAccountId, CancellationToken cancellation);

    /// <summary>Finds the account that a webhook address names, by id or by processor name. Throws <see cref="ApiException"/> if there is none.</summary>
    Task<ConnectorAccount> FindWebhookConnectorAsync(string merchantId, string connector, CancellationToken cancellation);
}
