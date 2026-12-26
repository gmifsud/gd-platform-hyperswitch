// parity setup  --admin URL --stub URL                     creates a merchant, API key and connector through the Rust router
// parity record --target URL --stub URL --out FILE         runs every scenario and records what happened
// parity record-webhooks  --target URL --out FILE         records what the merchant is told after each step
// parity diff   --expected FILE --actual FILE              compares two recordings; exits 1 on any difference
// parity bench  --target URL --pids N[,N]                  measures latency, throughput, CPU time and memory
using Hyperswitch.Parity;

var options = args.Skip(1).Chunk(2).ToDictionary(pair => pair[0].TrimStart('-'), pair => pair[1]);
string Option(string name, string fallback) => options.GetValueOrDefault(name, fallback);

const string DefaultDatabase = "Host=localhost;Username=db_user;Password=db_pass;Database=hyperswitch_db";
var merchantFile = Option("merchant", "/tmp/parity-merchant.json");

switch (args.FirstOrDefault())
{
    case "setup":
        await Merchant.CreateAsync(Option("admin", "http://localhost:8080"), Option("admin-key", "test_admin"), merchantFile);
        return 0;
    case "record":
        await new Recorder(
            Option("target", "http://localhost:8080"), Option("stub", "http://localhost:12111"),
            Option("db", DefaultDatabase), await Merchant.LoadAsync(merchantFile)).RunAsync(Option("out", "recording.json"));
        return 0;
    case "record-webhooks":
        await new Recorder(
            Option("target", "http://localhost:8080"), Option("stub", "http://localhost:12111"),
            Option("db", DefaultDatabase), await Merchant.LoadAsync(merchantFile)).RunWebhooksAsync(
                Option("out", "webhooks.json"), TimeSpan.FromSeconds(double.Parse(Option("wait", "8"))), Option("admin", "http://localhost:8080"));
        return 0;
    case "diff":
        return Differ.Run(Option("expected", "baseline.json"), Option("actual", "recording.json"));
    case "bench":
        await new Benchmark(
            Option("target", "http://localhost:8080"), await Merchant.LoadAsync(merchantFile),
            Option("pids", "").Split(',').Select(int.Parse).ToArray(), int.Parse(Option("callers", "16")),
            TimeSpan.FromSeconds(double.Parse(Option("seconds", "8")))).RunAsync();
        return 0;
    default:
        Console.Error.WriteLine("usage: parity setup|record|record-webhooks|diff|bench [--option value]...");
        return 2;
}
