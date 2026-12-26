using System.Buffers;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hyperswitch.Application;
using Hyperswitch.Domain;
using Hyperswitch.Infrastructure.Security;
using Npgsql;
using NpgsqlTypes;

namespace Hyperswitch.Infrastructure.Postgres;

/// <summary>
/// Prepares what a merchant is told about a new status: a signed message, and the task that makes Rust's scheduler send it.
/// The message is stored, as Rust stores its own, so every retry carries the same event id and merchants can recognise a repeat.
/// Sources: crates/router/src/core/webhooks/outgoing.rs, crates/router/src/workflows/outgoing_webhook_retry.rs.
/// </summary>
public sealed class MerchantEventWriter(byte[] masterKey)
{
    private const string UserAgent = "Hyperswitch-Backend-Server";
    private const string SignatureHeader = "X-Webhook-Signature-512";

    /// <summary>Finds nothing if the merchant has no address or did not choose the status. No choice at all means every status.</summary>
    private const string SelectSettings = """
        select p.payment_response_hash_key, p.outgoing_webhook_custom_http_headers, k.key, m.publishable_key,
            m.metadata ->> 'compatible_connector' is not null
        from business_profile p
        join merchant_account m on m.merchant_id = p.merchant_id
        join merchant_key_store k on k.merchant_id = p.merchant_id
        where p.merchant_id = $1 and p.profile_id = $2 and p.webhook_details ->> 'webhook_url' <> ''
            and (coalesce(p.webhook_details::jsonb -> $3, 'null') in ('null', '[]') or p.webhook_details::jsonb -> $3 ? $4)
        """;

    /// <summary>Does nothing if the merchant has been told already.</summary>
    private const string Insert = """
        with event as (
            insert into events (event_id, event_type, event_class, is_webhook_notified, primary_object_id, primary_object_type, created_at,
                merchant_id, business_profile_id, primary_object_created_at, idempotent_event_id, initial_attempt_id, request, delivery_attempt, metadata,
                is_overall_delivery_successful, processor_merchant_id, initiator_merchant_id, recipient)
            values ($1, $2::"EventType", $3::"EventClass", false, $4, $5::"EventObjectType", $6, $7, $8, $9, $10, $1, $11, 'initial_attempt', $12,
                false, $7, $7, 'merchant')
            on conflict (idempotent_event_id) do nothing
            returning *)
        insert into process_tracker (id, name, tag, runner, retry_count, schedule_time, rule, tracking_data, business_status, status, event,
            created_at, updated_at, version, application_source)
        select 'OUTGOING_WEBHOOK_RETRY_WORKFLOW_OUTGOING_WEBHOOK_RETRY_' || event_id || '_' || merchant_id, 'OUTGOING_WEBHOOK_RETRY', '{OUTGOING_WEBHOOKS}',
            'OUTGOING_WEBHOOK_RETRY_WORKFLOW', 0, created_at, '', json_build_object(
                'merchant_id', merchant_id, 'business_profile_id', business_profile_id, 'processor_merchant_id', merchant_id,
                'initiator_merchant_id', merchant_id, 'event_type', event_type, 'event_class', event_class, 'primary_object_id', primary_object_id,
                'primary_object_type', primary_object_type, 'initial_attempt_id', event_id,
                'recipient_data', json_build_object('Merchant', json_build_object('merchant_id', merchant_id))),
            'Pending', 'new', '{}', created_at, created_at, 'v1', 'main'
        from event
        """;

    private sealed record Settings(string? SigningKey, byte[]? ExtraHeaders, byte[] MerchantKey, string? PublishableKey, bool WantsAnotherFormat);

    private sealed record Happening(
        string Type, string Class, string ObjectId, string ObjectType, DateTime At, DateTime ObjectCreatedAt, string MerchantId, string ProfileId, JsonObject Metadata);

    /// <returns>The command to run with the update, or null if there is nothing to tell.</returns>
    public async Task<NpgsqlBatchCommand?> PrepareAsync(NpgsqlConnection connection, Payment payment, CancellationToken cancellation)
    {
        if (MerchantEvents.Of(payment.Status) is not { } type) return null;
        if (await FindSettingsAsync(connection, payment.MerchantId, payment.ProfileId, "payment_statuses_enabled", payment.Status.ToSnakeCase(), cancellation) is not { } settings) return null;
        var happening = new Happening(type, "payments", payment.PaymentId, "payment_details", payment.ModifiedAt, payment.CreatedAt, payment.MerchantId, payment.ProfileId,
            new JsonObject { ["Payment"] = new JsonObject { ["payment_id"] = payment.PaymentId } });
        return Command(happening, settings, json => ResponseJson.Write(json, payment, settings.PublishableKey));
    }

    /// <inheritdoc cref="PrepareAsync(NpgsqlConnection, Payment, CancellationToken)"/>
    public async Task<NpgsqlBatchCommand?> PrepareAsync(NpgsqlConnection connection, Refund refund, CancellationToken cancellation)
    {
        if (MerchantEvents.Of(refund.Status) is not { } type) return null;
        if (await FindSettingsAsync(connection, refund.MerchantId, refund.ProfileId, "refund_statuses_enabled", refund.Status.ToSnakeCase(), cancellation) is not { } settings) return null;
        var happening = new Happening(type, "refunds", refund.RefundId, "refund_details", refund.ModifiedAt, refund.CreatedAt, refund.MerchantId, refund.ProfileId,
            new JsonObject { ["Refund"] = new JsonObject { ["payment_id"] = refund.PaymentId, ["refund_id"] = refund.RefundId } });
        return Command(happening, settings, json => ResponseJson.Write(json, refund));
    }

    private static async Task<Settings?> FindSettingsAsync(
        NpgsqlConnection connection, string merchantId, string profileId, string chosenStatuses, string status, CancellationToken cancellation)
    {
        await using var batch = new NpgsqlBatch(connection) { BatchCommands = { PaymentStore.Command(SelectSettings, merchantId, profileId, chosenStatuses, status) } };
        await using var reader = await batch.ExecuteReaderAsync(cancellation);
        if (!await reader.ReadAsync(cancellation)) return null;
        return new Settings(
            reader.IsDBNull(0) ? null : reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetFieldValue<byte[]>(1), reader.GetFieldValue<byte[]>(2),
            reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetBoolean(4));
    }

    private NpgsqlBatchCommand Command(Happening happening, Settings settings, Action<Utf8JsonWriter> writeObject)
    {
        var eventId = Identifiers.New("evt");
        var onlyOnce = Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes($"{happening.ObjectId}_{happening.Type}")));
        var request = new NpgsqlParameter { Value = (object?)Request(eventId, happening, settings, writeObject) ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Bytea };
        return PaymentStore.Command(Insert, eventId, happening.Type, happening.Class, happening.ObjectId, happening.ObjectType, happening.At,
            happening.MerchantId, happening.ProfileId, happening.ObjectCreatedAt, onlyOnce, request, PaymentStore.Json(happening.Metadata.ToJsonString()));
    }

    /// <returns>
    /// The encrypted body and headers. Null leaves the message to Rust's scheduler, which builds one when none is stored: for merchants who
    /// asked for another processor's format, and when a setting cannot be read, because that must not stop the payment from being saved.
    /// </returns>
    private byte[]? Request(string eventId, Happening happening, Settings settings, Action<Utf8JsonWriter> writeObject)
    {
        if (settings.WantsAnotherFormat) return null;
        try
        {
            var merchantKey = FieldCipher.Decrypt(masterKey, settings.MerchantKey);
            var body = Body(eventId, happening, writeObject);
            var headers = new JsonArray(Header("content-type", "application/json"), Header("user-agent", UserAgent));
            if (settings.ExtraHeaders is { } extra)
            {
                using var chosen = JsonDocument.Parse(FieldCipher.Decrypt(merchantKey, extra));
                foreach (var header in chosen.RootElement.EnumerateObject()) headers.Add((JsonNode)Header(header.Name, header.Value.GetString()));
            }
            if (settings.SigningKey is { } key)
                headers.Add((JsonNode)Header(SignatureHeader, Convert.ToHexStringLower(HMACSHA512.HashData(Encoding.UTF8.GetBytes(key), body))));

            var request = new JsonObject { ["body"] = Encoding.UTF8.GetString(body), ["headers"] = headers };
            return FieldCipher.Encrypt(merchantKey, Encoding.UTF8.GetBytes(request.ToJsonString()));
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static byte[] Body(string eventId, Happening happening, Action<Utf8JsonWriter> writeObject)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("merchant_id", happening.MerchantId);
            json.WriteString("event_id", eventId);
            json.WriteString("event_type", happening.Type);
            json.WriteStartObject("content");
            json.WriteString("type", happening.ObjectType);
            json.WritePropertyName("object");
            writeObject(json);
            json.WriteEndObject();
            ResponseJson.WriteTime(json, "timestamp", happening.At);
            json.WriteString("processor_merchant_id", happening.MerchantId);
            json.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    private static JsonArray Header(string name, string? value) => new(name, value);
}
