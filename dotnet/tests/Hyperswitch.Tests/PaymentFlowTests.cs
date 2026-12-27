using System.Collections.Concurrent;
using Hyperswitch.Application;
using Hyperswitch.Application.Ports;
using Hyperswitch.Domain;
using Hyperswitch.Infrastructure.Postgres;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Hyperswitch.Tests;

/// <summary>
/// Runs the services against a real PostgreSQL with the router's schema. The Redis lock is replaced by one that never blocks,
/// which is what an expired lock amounts to, so only the database checks are left to keep money safe.
/// </summary>
public sealed partial class PaymentFlowTests : IAsyncLifetime
{
    private const string DefaultDatabase = "Host=localhost;Username=db_user;Password=db_pass;Database=hyperswitch_db";
    private const int Rivals = 20;

    private readonly NpgsqlDataSource _database =
        Database.Connect(Environment.GetEnvironmentVariable("HYPERSWITCH_TEST_DATABASE") ?? DefaultDatabase);
    private readonly Merchant _merchant = new(Identifiers.New("test"), "org_test", "postgres_only", Identifiers.New("pro"), "pk_test");
    private readonly FakeProcessor _processor = new();
    private readonly OneConnector _directory = new();
    private readonly PaymentStore _store;
    private readonly PaymentService _payments;
    private readonly RefundService _refunds;
    private readonly WebhookService _webhooks;
    private readonly ReconciliationService _reconciliation;

    public PaymentFlowTests()
    {
        _store = new PaymentStore(_database, new MerchantEventWriter(MasterKey));
        _payments = new(_store, _directory, _processor, new NoLock(), TimeProvider.System, NullLogger<PaymentService>.Instance);
        _refunds = new(_store, _directory, _processor, new NoLock(), TimeProvider.System, NullLogger<RefundService>.Instance);
        _webhooks = new(_store, new Ownership(_database), _directory, _processor, _payments, _refunds, NullLogger<WebhookService>.Instance);
        _reconciliation = new(ChecksOfOneMerchant.Of(_store, _merchant.MerchantId), _payments, _refunds, NullLogger<ReconciliationService>.Instance);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await RunAsync("delete from process_tracker where tracking_data ->> 'merchant_id' = $1");
        foreach (var table in new[] { "refund", "payment_attempt", "payment_intent", "dotnet.payment_ownership", "events", "business_profile", "merchant_key_store", "merchant_account" })
        {
            await using var command = _database.CreateCommand($"delete from {table} where merchant_id = $1");
            command.Parameters.Add(new() { Value = _merchant.MerchantId });
            await command.ExecuteNonQueryAsync();
        }
        await _database.DisposeAsync();
    }

    [Fact]
    public async Task Concurrent_confirms_charge_once()
    {
        var payment = await _payments.CreateAsync(_merchant, Request(confirm: false), default);
        var results = await Race(() => _payments.ConfirmAsync(_merchant, payment.PaymentId, Confirmation, default));
        Assert.Equal(1, _processor.Calls["authorize"]);
        Assert.Single(results, succeeded => succeeded);
    }

    [Fact]
    public async Task Concurrent_captures_capture_once()
    {
        var payment = await _payments.CreateAsync(_merchant, Request(CaptureMethod.Manual), default);
        var results = await Race(() => _payments.CaptureAsync(_merchant, payment.PaymentId, null, default));
        Assert.Equal(1, _processor.Calls["capture"]);
        Assert.Single(results, succeeded => succeeded);
    }

    [Fact]
    public async Task Capture_and_cancel_cannot_both_happen()
    {
        var payment = await _payments.CreateAsync(_merchant, Request(CaptureMethod.Manual), default);
        var results = await Race(
            () => _payments.CaptureAsync(_merchant, payment.PaymentId, null, default),
            () => _payments.CancelAsync(_merchant, payment.PaymentId, null, default));
        Assert.Equal(1, _processor.Calls.GetValueOrDefault("capture") + _processor.Calls.GetValueOrDefault("void"));
        Assert.Single(results, succeeded => succeeded);
    }

    [Fact]
    public async Task Concurrent_refunds_never_exceed_what_was_captured()
    {
        var payment = await _payments.CreateAsync(_merchant, Request(), default);
        var results = await Race(() => _refunds.CreateAsync(_merchant, new CreateRefund(null, payment.PaymentId, 300, null, null), default));
        Assert.Equal(3, results.Count(succeeded => succeeded));
        Assert.Equal(3, _processor.Calls["refund"]);
    }

    [Fact]
    public async Task An_unknown_outcome_leaves_the_payment_processing_and_blocks_another_charge()
    {
        _processor.Unreachable = true;
        var payment = await _payments.CreateAsync(_merchant, Request(), default);
        Assert.Equal(IntentStatus.Processing, payment.Status);

        _processor.Unreachable = false;
        await Assert.ThrowsAsync<ApiException>(() => _payments.ConfirmAsync(_merchant, payment.PaymentId, Confirmation, default));
        await Assert.ThrowsAsync<ApiException>(() => _payments.CancelAsync(_merchant, payment.PaymentId, null, default));
        Assert.Equal(1, _processor.Calls["authorize"]);
    }

    [Fact]
    public async Task An_unknown_capture_is_settled_by_a_sync()
    {
        var payment = await _payments.CreateAsync(_merchant, Request(CaptureMethod.Manual), default);
        _processor.Unreachable = true;
        Assert.Equal(IntentStatus.Processing, (await _payments.CaptureAsync(_merchant, payment.PaymentId, 400, default)).Status);

        _processor.Unreachable = false;
        var synced = await _payments.RetrieveAsync(_merchant, payment.PaymentId, forceSync: true, default);
        Assert.Equal((IntentStatus.PartiallyCaptured, 400L), (synced.Status, synced.AmountCaptured));
    }

    [Fact]
    public async Task A_refund_with_an_unknown_outcome_keeps_its_amount_reserved()
    {
        var payment = await _payments.CreateAsync(_merchant, Request(), default);
        _processor.Unreachable = true;
        var refund = await _refunds.CreateAsync(_merchant, new CreateRefund(null, payment.PaymentId, 900, null, null), default);
        Assert.Equal(RefundStatus.Pending, refund.Status);

        _processor.Unreachable = false;
        var error = await Assert.ThrowsAsync<ApiException>(() => _refunds.CreateAsync(_merchant, new CreateRefund(null, payment.PaymentId, 200, null, null), default));
        Assert.Equal("IR_13", error.Code);
    }

    [Fact]
    public async Task A_disconnected_client_does_not_lose_the_charge()
    {
        using var client = new CancellationTokenSource();
        _processor.DuringCall = client.Cancel;
        var payment = await _payments.CreateAsync(_merchant, Request(), client.Token);
        Assert.Equal(IntentStatus.Succeeded, (await _payments.RetrieveAsync(_merchant, payment.PaymentId, false, default)).Status);
    }

    [Fact]
    public async Task A_payment_that_Rust_owns_is_refused()
    {
        var payment = await _payments.CreateAsync(_merchant, Request(CaptureMethod.Manual), default);
        await using var command = _database.CreateCommand("delete from dotnet.payment_ownership where payment_id = $1");
        command.Parameters.Add(new() { Value = payment.PaymentId });
        await command.ExecuteNonQueryAsync();

        var error = await Assert.ThrowsAsync<ApiException>(() => _payments.CaptureAsync(_merchant, payment.PaymentId, null, default));
        Assert.Equal(501, error.Status);
        Assert.False(_processor.Calls.ContainsKey("capture"));
    }

    [Fact]
    public async Task What_the_processor_says_about_the_charge_is_kept_when_a_later_answer_leaves_it_out()
    {
        _processor.Details = new ChargeDetails("network-1", """{"cvc_check": "pass"}""", false, true);
        var payment = await _payments.CreateAsync(_merchant, Request(CaptureMethod.Manual), default);
        _processor.Details = new ChargeDetails(null, null, null, null);
        await _payments.CaptureAsync(_merchant, payment.PaymentId, null, default);

        var read = await _payments.RetrieveAsync(_merchant, payment.PaymentId, false, default);
        Assert.Equal(("network-1", false, true), (read.NetworkTransactionId, read.ExtendedAuthorizationApplied, read.OvercaptureEnabled));
        Assert.Contains("pass", read.Card!.Checks);
    }

    [Fact]
    public async Task A_payment_id_can_be_used_once()
    {
        var request = Request(confirm: false) with { PaymentId = Identifiers.New("pay") };
        await _payments.CreateAsync(_merchant, request, default);
        Assert.Equal("HE_01", (await Assert.ThrowsAsync<ApiException>(() => _payments.CreateAsync(_merchant, request, default))).Code);
    }

    private static ConfirmPayment Confirmation => new(new Card("4242424242424242", "12", "2035", "123", null), "credit");

    private static CreatePayment Request(CaptureMethod capture = CaptureMethod.Automatic, bool confirm = true) =>
        new(null, 1000, "USD", capture, null, null, null, null, confirm ? Confirmation : null);

    /// <summary>
    /// Runs the calls together, and holds each one after it has read the payment until all of them have read it.
    /// Every caller then acts on the same, soon outdated, state. Each result says whether that call succeeded.
    /// </summary>
    private async Task<bool[]> Race(params Func<Task>[] calls)
    {
        _directory.WaitFor(Rivals);
        return await Task.WhenAll(Enumerable.Range(0, Rivals).Select(async index =>
        {
            try
            {
                await calls[index % calls.Length]();
                return true;
            }
            catch (ApiException)
            {
                return false;
            }
        }));
    }

    private sealed class NoLock : IPaymentLock, IAsyncDisposable
    {
        public Task<IAsyncDisposable> AcquireAsync(string merchantId, string paymentId, CancellationToken cancellation) => Task.FromResult<IAsyncDisposable>(this);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class OneConnector : IMerchantDirectory
    {
        private static readonly ConnectorAccount Account = new("mca_test", "stripe", "merchant", true, "{}");
        private int _missing;
        private TaskCompletionSource _allHere = new();

        public Task<Merchant?> FindByApiKeyAsync(string apiKey, CancellationToken cancellation) => Task.FromResult(apiKey == ApiKey ? Merchant : null);
        public Merchant? Merchant { get; set; }
        public async Task<IReadOnlyList<ConnectorAccount>> ListCardConnectorsAsync(string merchantId, string profileId, CancellationToken cancellation)
        {
            await ArriveAsync();
            return [Account];
        }

        public async Task<ConnectorAccount?> FindConnectorAsync(string merchantId, string connectorAccountId, CancellationToken cancellation)
        {
            await ArriveAsync();
            return Account;
        }

        public Task<ConnectorAccount> FindWebhookConnectorAsync(string merchantId, string connector, CancellationToken cancellation) =>
            Task.FromResult(Account with { Id = connector });

        /// <summary>The services look up the connector between reading the payment and writing to it, so callers are held here.</summary>
        public void WaitFor(int callers)
        {
            _missing = callers;
            _allHere = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private Task ArriveAsync()
        {
            if (Interlocked.Decrement(ref _missing) <= 0) _allHere.TrySetResult();
            return _allHere.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    /// <summary>Approves everything, and counts what it was asked to do.</summary>
    private sealed class FakeProcessor : IConnectorGateway
    {
        private long _captured;

        public ConcurrentDictionary<string, int> Calls { get; } = new();
        public bool Unreachable { get; set; }
        public Func<ApiException?>? Rejection { get; set; }
        public Action? DuringCall { get; set; }
        public Func<Task>? DuringAuthorize { get; set; }
        public AttemptStatus SyncStatus { get; set; } = AttemptStatus.Charged;
        public RefundStatus RefundSyncStatus { get; set; } = RefundStatus.Success;
        public ProcessorEvent? Event { get; set; }
        public ChargeDetails? Details { get; set; }

        public Task<string?> CreateCustomerAsync(ConnectorAccount account, string referenceId, CancellationToken cancellation) => Task.FromResult<string?>("cus_test");

        public async Task<PaymentOutcome> AuthorizeAsync(ConnectorAccount account, AuthorizeCommand command, CancellationToken cancellation)
        {
            if (command.CaptureMethod == CaptureMethod.Automatic) _captured = command.Amount;
            if (DuringAuthorize is not null) await DuringAuthorize();
            if (Rejection?.Invoke() is { } rejection) throw rejection;
            return await Answer("authorize", new PaymentOutcome(command.CaptureMethod == CaptureMethod.Manual ? AttemptStatus.Authorized : AttemptStatus.Charged, "pi_test", null, null, 200, Details));
        }

        public Task<ProcessorEvent> ReadEventAsync(ConnectorAccount account, WebhookDelivery delivery, CancellationToken cancellation) => Task.FromResult(Event!);

        public Task<PaymentOutcome> CaptureAsync(ConnectorAccount account, CaptureCommand command, CancellationToken cancellation)
        {
            _captured = command.AmountToCapture;
            return Answer("capture", new PaymentOutcome(AttemptStatus.Charged, "pi_test", command.AmountToCapture, null, 200, Details));
        }

        public Task<PaymentOutcome> VoidAsync(ConnectorAccount account, VoidCommand command, CancellationToken cancellation) =>
            Answer("void", new PaymentOutcome(AttemptStatus.Voided, "pi_test", null, null, 200));

        public Task<PaymentOutcome> SyncAsync(ConnectorAccount account, SyncCommand command, CancellationToken cancellation) =>
            Answer("sync", new PaymentOutcome(SyncStatus, "pi_test", _captured, null, 200));

        public Task<RefundOutcome> RefundAsync(ConnectorAccount account, RefundCommand command, CancellationToken cancellation) =>
            Answer("refund", new RefundOutcome(RefundStatus.Success, "re_test", null, 200));

        public Task<RefundOutcome> SyncRefundAsync(ConnectorAccount account, RefundSyncCommand command, CancellationToken cancellation) =>
            Answer("sync refund", new RefundOutcome(RefundSyncStatus, "re_test", null, 200));

        private async Task<T> Answer<T>(string operation, T answer)
        {
            Calls.AddOrUpdate(operation, 1, (_, count) => count + 1);
            DuringCall?.Invoke();
            await Task.Delay(20, CancellationToken.None);
            return Unreachable ? throw new ConnectorOutcomeUnknownException(operation, new TimeoutException()) : answer;
        }
    }
}
