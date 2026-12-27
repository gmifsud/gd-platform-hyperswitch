using Grpc.Net.Client;
using Hyperswitch.Api;
using Hyperswitch.Application;
using Hyperswitch.Application.Ports;
using Hyperswitch.Infrastructure;
using Hyperswitch.Infrastructure.Connectors;
using Hyperswitch.Infrastructure.Postgres;
using Hyperswitch.Infrastructure.Security;
using StackExchange.Redis;

// Rust: server.request_body_limit.
const long MaxRequestBody = 32 * 1024;

var builder = WebApplication.CreateSlimBuilder(args);
builder.WebHost.ConfigureKestrel(server => server.Limits.MaxRequestBodySize = MaxRequestBody);

var options = ReadOptions(builder.Configuration.GetRequiredSection("Router"));
var redis = await ConnectionMultiplexer.ConnectAsync(options.Redis);
var channel = GrpcChannel.ForAddress(options.ConnectorService, new GrpcChannelOptions
{
    // The connector service is internal, so the machine's web proxy does not apply to it.
    HttpHandler = new SocketsHttpHandler { EnableMultipleHttp2Connections = true, UseProxy = false },
});

builder.Services
    .AddSingleton(options)
    .AddSingleton(TimeProvider.System)
    .AddSingleton(Database.Connect(options.Database))
    .AddSingleton<IConnectionMultiplexer>(redis)
    .AddSingleton(new ApiKeyHasher(Convert.FromHexString(options.ApiKeyHashKey)))
    .AddSingleton<IMerchantDirectory, MerchantDirectory>()
    .AddSingleton(new MerchantEventWriter(Convert.FromHexString(options.MasterEncryptionKey)))
    .AddSingleton<IPaymentStore, PaymentStore>()
    .AddSingleton<IOwnership, Ownership>()
    .AddSingleton<IPaymentLock, RedisPaymentLock>()
    .AddSingleton<IConnectorGateway>(new ConnectorServiceGateway(channel.CreateCallInvoker(), options))
    .AddSingleton<PaymentService>()
    .AddSingleton<RefundService>()
    .AddSingleton<WebhookService>()
    .AddSingleton<ReconciliationService>()
    .AddHostedService<ReconciliationWorker>();

if (options.RustRouter is { } rustRouter)
{
    var http = new HttpMessageInvoker(new SocketsHttpHandler { UseProxy = false, UseCookies = false, AllowAutoRedirect = false });
    builder.Services.AddSingleton(services => new RustRouter(http, rustRouter, services.GetRequiredService<IOwnership>()));
}

var app = builder.Build();
app.MapGet("/health", () => "health is good");
app.MapPayments();
app.MapRefunds();
app.MapWebhooks();
if (options.RustRouter is not null) app.MapEverythingElse();
app.Run();

// Read by hand, because the configuration binder needs either reflection, which Native AOT lacks, or optional properties.
static RouterOptions ReadOptions(IConfiguration section)
{
    string Required(string name) => section[name] ?? throw new InvalidOperationException($"The setting Router:{name} is missing");
    return new RouterOptions
    {
        Database = Required(nameof(RouterOptions.Database)),
        Redis = Required(nameof(RouterOptions.Redis)),
        ConnectorService = new Uri(Required(nameof(RouterOptions.ConnectorService))),
        PublicUrl = new Uri(Required(nameof(RouterOptions.PublicUrl))),
        MasterEncryptionKey = Required(nameof(RouterOptions.MasterEncryptionKey)),
        ApiKeyHashKey = Required(nameof(RouterOptions.ApiKeyHashKey)),
        RustRouter = section[nameof(RouterOptions.RustRouter)] is { Length: > 0 } rust ? new Uri(rust) : null,
        TenantId = section[nameof(RouterOptions.TenantId)] ?? RouterOptions.DefaultTenant,
        RedisKeyPrefix = section[nameof(RouterOptions.RedisKeyPrefix)] ?? "",
    };
}

public partial class Program;
