using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Hyperswitch.Parity;

/// <summary>
/// Measures one router with a fixed number of callers, each sending its next request when the last one is answered.
/// Everything shares one machine, so results compare routers with each other and say nothing about absolute capacity.
/// CPU time per request is the steadiest figure, because the load generator's own work does not count towards it.
/// </summary>
/// <param name="processes">The processes that make up the router: itself and, for .NET, the connector service.</param>
public sealed class Benchmark(string target, Merchant merchant, int[] processes, int callers, TimeSpan duration)
{
    /// <summary>Linux reports CPU time in hundredths of a second.</summary>
    private const double TicksPerMillisecond = 0.1;

    private readonly HttpClient _http = new(new SocketsHttpHandler { MaxConnectionsPerServer = callers, UseProxy = false })
    {
        BaseAddress = new Uri(target),
        DefaultRequestHeaders = { { "api-key", merchant.ApiKey } },
    };

    public async Task RunAsync()
    {
        var existing = (await SendAsync(Scenarios.Charge))["payment_id"]!.ToString();
        Console.WriteLine("| Request | Requests/s | p50 ms | p99 ms | CPU ms/request | Memory MiB | Errors |");
        Console.WriteLine("|---|---|---|---|---|---|---|");
        await MeasureAsync("Create, no processor", Scenarios.CreateOnly);
        await MeasureAsync("Retrieve", new Step("get", HttpMethod.Get, $"/payments/{existing}"));
        await MeasureAsync("Create and charge", Scenarios.Charge);
    }

    private async Task MeasureAsync(string name, Step step)
    {
        await LoadAsync(step, duration / 2);
        var cpuBefore = CpuTicks();
        var (latencies, errors, elapsed) = await LoadAsync(step, duration);
        var cpu = (CpuTicks() - cpuBefore) / TicksPerMillisecond;

        Array.Sort(latencies);
        double Percentile(double fraction) => latencies.Length == 0 ? double.NaN : latencies[(int)(fraction * (latencies.Length - 1))];
        Console.WriteLine($"| {name} | {latencies.Length / elapsed.TotalSeconds:F0} | {Percentile(0.5):F1} | {Percentile(0.99):F1} | {cpu / latencies.Length:F2} | {ResidentMebibytes():F0} | {errors} |");
    }

    private async Task<(double[] Latencies, int Errors, TimeSpan Elapsed)> LoadAsync(Step step, TimeSpan time)
    {
        var latencies = new ConcurrentBag<double>();
        var errors = 0;
        var watch = Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0, callers).Select(async _ =>
        {
            while (watch.Elapsed < time)
            {
                var started = Stopwatch.GetTimestamp();
                try
                {
                    await SendAsync(step);
                    latencies.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                }
                catch (HttpRequestException)
                {
                    Interlocked.Increment(ref errors);
                }
            }
        }));
        return (latencies.ToArray(), errors, watch.Elapsed);
    }

    private async Task<JsonNode> SendAsync(Step step)
    {
        using var request = new HttpRequestMessage(step.Method, step.Path);
        if (step.Body is not null) request.Content = JsonContent.Create(step.Body);
        using var response = await _http.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
    }

    /// <summary>User and system time: fields 14 and 15 of /proc/PID/stat, counted after the process name, which can hold spaces.</summary>
    private long CpuTicks() => processes.Sum(process =>
    {
        var fields = File.ReadAllText($"/proc/{process}/stat").Split(") ")[1].Split(' ');
        return long.Parse(fields[11]) + long.Parse(fields[12]);
    });

    private double ResidentMebibytes() => processes.Sum(process =>
        long.Parse(File.ReadLines($"/proc/{process}/status").First(line => line.StartsWith("VmRSS:")).Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]) / 1024.0);
}
