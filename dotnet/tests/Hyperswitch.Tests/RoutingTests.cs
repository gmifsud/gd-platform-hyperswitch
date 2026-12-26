using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Hyperswitch.Api;
using Hyperswitch.Application;
using Hyperswitch.Application.Ports;
using Hyperswitch.Domain;
using Hyperswitch.Infrastructure.Postgres;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Hyperswitch.Tests;

/// <summary>Which of the two routers gets a request. The Rust router is replaced by one that notes what it receives.</summary>
public sealed partial class PaymentFlowTests
{
    private const string ApiKey = "dev_test";
    private const string CardPayment = """
        "amount": 1000, "currency": "USD", "confirm": true, "payment_method": "card", "payment_method_type": "credit",
        "payment_method_data": { "card": { "card_number": "4242424242424242", "card_exp_month": "12", "card_exp_year": "2035", "card_cvc": "123" } }
        """;

    [Fact]
    public async Task A_supported_payment_is_created_by_dotnet_only()
    {
        using var routers = new Routers(this);
        Assert.Equal(HttpStatusCode.OK, (await routers.SendAsync("POST", "/payments", $"{{ {CardPayment} }}")).StatusCode);
        Assert.Equal(1, _processor.Calls["authorize"]);
        Assert.Empty(routers.ReceivedByRust);
    }

    [Theory]
    [InlineData("""{ "amount": 1000, "currency": "USD" }""")]
    [InlineData($$"""{ {{CardPayment}}, "customer_id": "cus_1" }""")]
    [InlineData($$"""{ {{CardPayment}}, "payment_id": "list" }""")]
    [InlineData("""{ "amount": "wrong" """)]
    public async Task Any_other_payment_is_created_by_Rust_only(string body)
    {
        using var routers = new Routers(this);
        Assert.Equal(HttpStatusCode.Accepted, (await routers.SendAsync("POST", "/payments", body)).StatusCode);
        Assert.Equal($"POST /payments {body}", Assert.Single(routers.ReceivedByRust));
        Assert.Empty(_processor.Calls);
        Assert.False(await new Ownership(_database).OwnsPaymentsOfAsync(_merchant.MerchantId, default));
    }

    [Fact]
    public async Task A_merchant_that_is_not_rolled_out_stays_with_Rust()
    {
        using var routers = new Routers(this) { RolledOut = false };
        await routers.SendAsync("POST", "/payments", $"{{ {CardPayment} }}");
        Assert.Single(routers.ReceivedByRust);
        Assert.Empty(_processor.Calls);
    }

    [Fact]
    public async Task A_payment_that_fails_after_it_was_recorded_is_not_created_again_by_Rust()
    {
        using var routers = new Routers(this) { RejectsAfterRecording = true };
        Assert.Equal(HttpStatusCode.NotImplemented, (await routers.SendAsync("POST", "/payments", $"{{ {CardPayment} }}")).StatusCode);
        Assert.Empty(routers.ReceivedByRust);
    }

    /// <summary>{0} is a payment and {1} a refund that .NET owns.</summary>
    [Theory]
    [InlineData("GET", "/payments/{0}", null)]
    [InlineData("POST", "/payments/{0}", """{ "amount": 1 }""")]
    [InlineData("POST", "/payments/{0}/cancel", """{ "unknown": 1 }""")]
    [InlineData("POST", "/payments/{0}/incremental_authorization", """{ "amount": 1 }""")]
    [InlineData("GET", "/payments/redirect/{0}/merchant/attempt", null)]
    [InlineData("GET", "/payments/{0}/merchant/redirect/response/stripe", null)]
    [InlineData("POST", "/payments/session_tokens", """{ "payment_id": "{0}" }""")]
    [InlineData("POST", "/payments/session_tokens", """{ "payment\u005fid": "{0}" }""")]
    [InlineData("POST", "/payments/sync", """{ "resource_id": { "PaymentIntentId": "{0}" }, "force_sync": true }""")]
    [InlineData("POST", "/payments/sync", """{ "resource_id": { "PaymentAttemptId": "{0}_1" }, "force_sync": true }""")]
    [InlineData("POST", "/refunds", """{ "payment_id": "{0}", "unknown": 1 }""")]
    [InlineData("POST", "/refunds/sync", """{ "refund_id": "{1}" }""")]
    [InlineData("POST", "/refunds/{1}", """{ "reason": "new" }""")]
    [InlineData("PUT", "/payments/{0}/manual-update", """{ "attempt_status": "charged" }""")]
    public async Task Rust_never_sees_a_payment_of_dotnet(string method, string path, string? body)
    {
        using var routers = new Routers(this);
        var payment = await _payments.CreateAsync(_merchant, Request(), default);
        var refund = await _refunds.CreateAsync(_merchant, new CreateRefund(null, payment.PaymentId, 100, null, null), default);
        string Fill(string text) => text.Replace("{0}", payment.PaymentId).Replace("{1}", refund.RefundId);

        foreach (var apiKey in new[] { ApiKey, "pk_browser", null })
        {
            var answer = await routers.SendAsync(method, Fill(path), body is null ? null : Fill(body), apiKey);
            Assert.True((int)answer.StatusCode is < 500 or 501, $"{answer.StatusCode} {await answer.Content.ReadAsStringAsync()}");
        }
        Assert.Empty(routers.ReceivedByRust);
    }

    [Theory]
    [InlineData("GET", "/payments/pay_rust?force_sync=true", null)]
    [InlineData("POST", "/payments/pay_rust/capture", """{ "amount_to_capture": 5 }""")]
    [InlineData("POST", "/payments/pay_rust/confirm", """{ "payment_method": "wallet" }""")]
    [InlineData("GET", "/payments/list?limit=5&x=a%20b", null)]
    [InlineData("POST", "/refunds", """{ "payment_id": "pay_rust" }""")]
    [InlineData("GET", "/refunds/ref_rust", null)]
    [InlineData("POST", "/refunds/list", "{}")]
    public async Task Rust_gets_everything_else_unchanged(string method, string path, string? body)
    {
        using var routers = new Routers(this);
        foreach (var apiKey in new[] { ApiKey, "pk_browser", null })
        {
            var answer = await routers.SendAsync(method, path, body, apiKey);
            Assert.Equal(HttpStatusCode.Accepted, answer.StatusCode);
            Assert.Equal("from Rust", await answer.Content.ReadAsStringAsync());
            Assert.Equal("kept", Assert.Single(answer.Headers.GetValues("x-rust")));
        }
        Assert.Equal(Enumerable.Repeat($"{method} {path} {body}", 3), routers.ReceivedByRust);
    }

    [Fact]
    public async Task A_payment_of_another_merchant_with_the_same_id_goes_to_Rust()
    {
        using var routers = new Routers(this);
        var payment = await _payments.CreateAsync(_merchant, Request(), default);
        _directory.Merchant = _merchant with { MerchantId = "other" };
        await routers.SendAsync("GET", $"/payments/{payment.PaymentId}", null);
        Assert.Single(routers.ReceivedByRust);
    }

    [Fact]
    public async Task An_unanswered_request_is_not_sent_twice()
    {
        using var routers = new Routers(this) { RustFailure = new HttpRequestException("reset") };
        var answer = await routers.SendAsync("POST", "/payments/pay_rust/capture", "{}");
        Assert.Equal(HttpStatusCode.BadGateway, answer.StatusCode);
        Assert.Single(routers.ReceivedByRust);
    }

    [Theory]
    [InlineData("POST", true, true, 200, 0)]
    [InlineData("PUT", true, true, 200, 0)]
    [InlineData("POST", true, false, 401, 0)]
    [InlineData("POST", false, true, 202, 1)]
    [InlineData("POST", false, false, 202, 1)]
    public async Task A_webhook_goes_to_the_owner_of_its_payment(string method, bool owned, bool verified, int status, int receivedByRust)
    {
        using var routers = new Routers(this);
        var payment = await _payments.CreateAsync(_merchant, Request(), default);
        var account = (await Column(payment, "merchant_connector_id"))!;
        _processor.Event = new(EventSubject.Payment, "payment", owned ? payment.AttemptId : "pay_rust_1", null, null, verified);

        var answer = await routers.SendAsync(method, $"/webhooks/{_merchant.MerchantId}/{account}", $$"""{ "payment_id": "{{payment.PaymentId}}" }""", null);
        Assert.Equal(status, (int)answer.StatusCode);
        Assert.Equal(receivedByRust, routers.ReceivedByRust.Count);
    }

    [Theory]
    [InlineData(EventSubject.Unsupported)]
    [InlineData(EventSubject.None)]
    public async Task Rust_gets_disputes_and_events_that_need_no_action(EventSubject subject)
    {
        using var routers = new Routers(this);
        await _payments.CreateAsync(_merchant, Request(), default);
        _processor.Event = new(subject, "event", null, null, null, Verified: true);
        await routers.SendAsync("POST", $"/webhooks/{_merchant.MerchantId}/mca_test", "{}", null);
        Assert.Single(routers.ReceivedByRust);
    }

    private async Task<string?> Column(Payment payment, string column)
    {
        await using var command = _database.CreateCommand($"select {column} from payment_attempt where merchant_id = $1 and payment_id = $2");
        command.Parameters.Add(new() { Value = payment.MerchantId });
        command.Parameters.Add(new() { Value = payment.PaymentId });
        return await command.ExecuteScalarAsync() as string;
    }

    private sealed class Routers : HttpMessageHandler, IOwnership
    {
        private readonly WebApplicationFactory<Program> _factory;
        private readonly Ownership _ownership;
        private readonly HttpClient _client;

        public Routers(PaymentFlowTests test)
        {
            _ownership = new Ownership(test._database);
            test._directory.Merchant = test._merchant;
            _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host
                .UseEnvironment("Development")
                .UseSetting("Router:RustRouter", "http://rust")
                .ConfigureTestServices(services => services
                    .RemoveAll<Microsoft.Extensions.Hosting.IHostedService>()
                    .AddSingleton<IMerchantDirectory>(test._directory)
                    .AddSingleton<IConnectorGateway>(test._processor)
                    .AddSingleton<IOwnership>(this)
                    .AddSingleton(new RustRouter(new HttpMessageInvoker(this), new Uri("http://rust"), this))));
            _client = _factory.CreateClient();
            test._processor.Rejection = () => RejectsAfterRecording ? ApiException.NotSupported("This") : null;
        }

        public bool RolledOut { get; init; } = true;
        public bool RejectsAfterRecording { get; init; }
        public Exception? RustFailure { get; init; }
        public ConcurrentQueue<string> ReceivedByRust { get; } = new();

        public Task<HttpResponseMessage> SendAsync(string method, string path, string? body, string? apiKey = ApiKey)
        {
            var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            if (apiKey is not null) request.Headers.Add("api-key", apiKey);
            return _client.SendAsync(request);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellation);
            ReceivedByRust.Enqueue($"{request.Method} {request.RequestUri!.PathAndQuery} {body}");
            if (RustFailure is not null) throw RustFailure;
            return new HttpResponseMessage(HttpStatusCode.Accepted) { Content = new StringContent("from Rust"), Headers = { { "x-rust", "kept" } } };
        }

        public Task<bool> TakesNewPaymentsAsync(string merchantId, string? profileId, CancellationToken cancellation) => Task.FromResult(RolledOut);
        public Task<bool> OwnsAnyAsync(string? merchantId, IReadOnlyCollection<string> ids, CancellationToken cancellation) => _ownership.OwnsAnyAsync(merchantId, ids, cancellation);
        public Task<bool> OwnsPaymentsOfAsync(string merchantId, CancellationToken cancellation) => _ownership.OwnsPaymentsOfAsync(merchantId, cancellation);

        protected override void Dispose(bool disposing)
        {
            if (disposing) _factory.Dispose();
            base.Dispose(disposing);
        }
    }
}
