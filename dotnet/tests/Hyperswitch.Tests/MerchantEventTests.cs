using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Hyperswitch.Application;
using Hyperswitch.Domain;
using Hyperswitch.Infrastructure.Security;

namespace Hyperswitch.Tests;

/// <summary>What is recorded for the merchant when a payment or refund changes. Sending it is the job of Rust's scheduler.</summary>
public sealed partial class PaymentFlowTests
{
    private const string Address = """{"webhook_url":"https://merchant.example/hook"}""";
    private const string SigningKey = "signing key";
    private static readonly byte[] MasterKey = RandomNumberGenerator.GetBytes(32);
    private static readonly byte[] MerchantKey = RandomNumberGenerator.GetBytes(32);

    [Fact]
    public async Task Each_result_is_recorded_once_with_a_task_to_send_it()
    {
        await ConfigureAsync(Address);
        var payment = await _payments.CreateAsync(_merchant, Request(CaptureMethod.Manual), default);
        await _payments.CaptureAsync(_merchant, payment.PaymentId, null, default);
        await _refunds.CreateAsync(_merchant, new CreateRefund(null, payment.PaymentId, 300, null, null), default);
        await _payments.RetrieveAsync(_merchant, payment.PaymentId, forceSync: true, default);

        Assert.Equal(["payment_authorized", "payment_succeeded", "refund_succeeded"], (await EventsAsync()).Select(told => told.Type));
        Assert.All(await EventsAsync(), told => Assert.Equal(1, told.Tasks));
    }

    [Fact]
    public async Task The_message_is_signed_and_carries_the_merchants_headers()
    {
        await ConfigureAsync(Address, extraHeaders: """{"x-shop":"42"}""");
        var payment = await _payments.CreateAsync(_merchant, Request(), default);

        var told = Assert.Single(await EventsAsync());
        var request = JsonNode.Parse(FieldCipher.Decrypt(MerchantKey, told.Request!))!;
        var body = request["body"]!.GetValue<string>();
        var headers = request["headers"]!.AsArray().ToDictionary(header => header![0]!.GetValue<string>(), header => header![1]!.GetValue<string>());
        Assert.Equal("42", headers["x-shop"]);
        Assert.Equal(Convert.ToHexStringLower(HMACSHA512.HashData(Encoding.UTF8.GetBytes(SigningKey), Encoding.UTF8.GetBytes(body))), headers["X-Webhook-Signature-512"]);

        var message = JsonNode.Parse(body)!;
        Assert.Equal(told.Id, message["event_id"]!.GetValue<string>());
        Assert.Equal((payment.PaymentId, "succeeded"), (message["content"]!["object"]!["payment_id"]!.GetValue<string>(), message["content"]!["object"]!["status"]!.GetValue<string>()));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("""{"webhook_url":""}""")]
    [InlineData("""{"webhook_url":"https://merchant.example/hook","payment_statuses_enabled":["failed"]}""")]
    public async Task Nothing_is_recorded_without_an_address_or_for_a_status_that_was_not_chosen(string? details)
    {
        await ConfigureAsync(details);
        await _payments.CreateAsync(_merchant, Request(), default);
        Assert.Empty(await EventsAsync());
    }

    [Fact]
    public async Task A_chosen_status_is_recorded()
    {
        await ConfigureAsync("""{"webhook_url":"https://merchant.example/hook","payment_statuses_enabled":["succeeded"]}""");
        await _payments.CreateAsync(_merchant, Request(), default);
        Assert.Equal("payment_succeeded", Assert.Single(await EventsAsync()).Type);
    }

    [Fact]
    public async Task An_unknown_outcome_is_recorded_only_when_it_is_settled()
    {
        await ConfigureAsync(Address);
        var payment = await LoseAnswerAsync(() => _payments.CreateAsync(_merchant, Request(), default));
        Assert.Empty(await EventsAsync());

        await DeliverAsync(payment);
        await DeliverAsync(payment);
        Assert.Equal("payment_succeeded", Assert.Single(await EventsAsync()).Type);
    }

    [Fact]
    public async Task Only_the_winner_of_a_race_is_recorded()
    {
        await ConfigureAsync(Address);
        var payment = await _payments.CreateAsync(_merchant, Request(CaptureMethod.Manual), default);
        await Race(
            () => _payments.CaptureAsync(_merchant, payment.PaymentId, null, default),
            () => _payments.CancelAsync(_merchant, payment.PaymentId, null, default));

        var expected = (await ReadAsync(payment)).Status == IntentStatus.Succeeded ? "payment_succeeded" : "payment_cancelled";
        Assert.Equal(["payment_authorized", expected], (await EventsAsync()).Select(told => told.Type));
    }

    [Fact]
    public async Task An_update_that_loses_records_nothing()
    {
        await ConfigureAsync(Address);
        var payment = await _payments.CreateAsync(_merchant, Request(confirm: false), default);
        var outdated = payment with { Status = IntentStatus.Processing };
        var next = payment with { Status = IntentStatus.Succeeded, AttemptStatus = AttemptStatus.Charged };
        Assert.False(await _store.TryUpdateAsync(outdated, next, announce: true, default));
        Assert.Empty(await EventsAsync());
    }

    [Fact]
    public async Task A_cancellation_before_authorisation_is_recorded()
    {
        await ConfigureAsync(Address);
        var payment = await _payments.CreateAsync(_merchant, Request(confirm: false), default);
        await _payments.CancelAsync(_merchant, payment.PaymentId, null, default);
        Assert.Equal("payment_cancelled", Assert.Single(await EventsAsync()).Type);
    }

    [Theory]
    [InlineData("not json", null)]
    [InlineData(null, """{"compatible_connector":"stripe"}""")]
    public async Task The_message_is_left_to_the_scheduler_when_it_cannot_be_built_here(string? extraHeaders, string? metadata)
    {
        await ConfigureAsync(Address, extraHeaders, metadata);
        var payment = await _payments.CreateAsync(_merchant, Request(), default);
        Assert.Equal(IntentStatus.Succeeded, payment.Status);
        var told = Assert.Single(await EventsAsync());
        Assert.Null(told.Request);
        Assert.Equal(1, told.Tasks);
    }

    private async Task ConfigureAsync(string? details, string? extraHeaders = null, string? metadata = null)
    {
        await RunAsync("insert into merchant_account (merchant_id, primary_business_details, created_at, modified_at, organization_id, metadata) values ($1, '[]', now(), now(), 'org_test', $2::jsonb)", metadata);
        await RunAsync("insert into merchant_key_store (merchant_id, key, created_at) values ($1, $2, now())", FieldCipher.Encrypt(MasterKey, MerchantKey));
        await RunAsync("""
            insert into business_profile (profile_id, merchant_id, profile_name, created_at, modified_at, webhook_details, payment_response_hash_key, outgoing_webhook_custom_http_headers)
            values ($2, $1, 'test', now(), now(), $3::json, $4, $5::bytea)
            """, _merchant.DefaultProfileId, details, SigningKey, extraHeaders is null ? null : FieldCipher.Encrypt(MerchantKey, Encoding.UTF8.GetBytes(extraHeaders)));
    }

    private async Task<IReadOnlyList<(string Id, string Type, byte[]? Request, long Tasks)>> EventsAsync()
    {
        await using var command = _database.CreateCommand("""
            select event_id, event_type::text, request, (select count(*) from process_tracker where tracking_data ->> 'initial_attempt_id' = event_id and status = 'new')
            from events where merchant_id = $1 order by created_at
            """);
        command.Parameters.Add(new() { Value = _merchant.MerchantId });
        await using var reader = await command.ExecuteReaderAsync();
        var events = new List<(string, string, byte[]?, long)>();
        while (await reader.ReadAsync())
            events.Add((reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetFieldValue<byte[]>(2), reader.GetInt64(3)));
        return events;
    }

    /// <summary>Runs a statement whose first parameter is the test's merchant.</summary>
    private async Task RunAsync(string sql, params object?[] values)
    {
        await using var command = _database.CreateCommand(sql);
        command.Parameters.Add(new() { Value = _merchant.MerchantId });
        foreach (var value in values) command.Parameters.Add(new() { Value = value ?? DBNull.Value });
        await command.ExecuteNonQueryAsync();
    }
}
