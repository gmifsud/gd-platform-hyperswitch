using Grpc.Net.Client;
using Hyperswitch.Api;
using Hyperswitch.Application;
using Hyperswitch.Application.Ports;
using Hyperswitch.Infrastructure;
using Hyperswitch.Infrastructure.Connectors;
using Hyperswitch.Infrastructure.Postgres;
using Hyperswitch.Infrastructure.Security;
using Npgsql;
using StackExchange.Redis;

// Rust: server.request_body_limit.
const long MaxRequestBody = 32 * 1024;

var builder = WebApplication.CreateSlimBuilder(args);
builder.WebHost.ConfigureKestrel(server => server.Limits.MaxRequestBodySize = MaxRequestBody);

var options = builder.Configuration.GetRequiredSection(RouterOptions.Section).Get<RouterOptions>()!;
var redis = await ConnectionMultiplexer.ConnectAsync(options.Redis);
var channel = GrpcChannel.ForAddress(options.ConnectorService, new GrpcChannelOptions
{
    // The connector service is internal, so the machine's web proxy does not apply to it.
    HttpHandler = new SocketsHttpHandler { EnableMultipleHttp2Connections = true, UseProxy = false },
});

builder.Services
    .AddSingleton(options)
    .AddSingleton(TimeProvider.System)
    .AddSingleton(new NpgsqlSlimDataSourceBuilder(options.Database).EnableJsonTypes().Build())
    .AddSingleton<IConnectionMultiplexer>(redis)
    .AddSingleton(new ApiKeyHasher(Convert.FromHexString(options.ApiKeyHashKey)))
    .AddSingleton<IMerchantDirectory, MerchantDirectory>()
    .AddSingleton<IPaymentStore, PaymentStore>()
    .AddSingleton<IPaymentLock, RedisPaymentLock>()
    .AddSingleton<IConnectorGateway>(new ConnectorServiceGateway(channel.CreateCallInvoker(), options))
    .AddSingleton<PaymentService>()
    .AddSingleton<RefundService>();

var app = builder.Build();
app.MapGet("/health", () => "health is good");
app.MapPayments();
app.MapRefunds();
app.Run();

public partial class Program;
