using System.Text.Json.Nodes;

namespace Hyperswitch.Parity;

public static class Differ
{
    public static int Run(string expectedPath, string actualPath)
    {
        var expected = JsonNode.Parse(File.ReadAllText(expectedPath))!.AsObject();
        var actual = JsonNode.Parse(File.ReadAllText(actualPath))!.AsObject();
        var accepted = 0;
        var differences = new List<string>();

        foreach (var (path, left, right) in Compare("", expected, actual))
        {
            if (KnownDifferences.Accepts(path, right)) accepted++;
            else differences.Add($"{path}\n    rust:   {left}\n    dotnet: {right}");
        }

        foreach (var difference in differences) Console.WriteLine(difference);
        Console.WriteLine($"{expected.Count} scenarios, {differences.Count} differences, {accepted} accepted by KnownDifferences");
        return differences.Count == 0 ? 0 : 1;
    }

    private static IEnumerable<(string Path, string Left, string Right)> Compare(string path, JsonNode? left, JsonNode? right)
    {
        switch (left, right)
        {
            // A success on one side and an error on the other share no fields, so they are one difference.
            case (JsonObject a, JsonObject b) when StepStatus(a) is { } was && StepStatus(b) is { } now && was != now:
                yield return (path, $"{was} {Show(a["body"])}", $"{now} {Show(b["body"])}");
                break;
            case (JsonObject a, JsonObject b):
                foreach (var key in a.Select(pair => pair.Key).Union(b.Select(pair => pair.Key)))
                    foreach (var difference in Compare($"{path}/{key}", Read(a, key), Read(b, key)))
                        yield return difference;
                break;
            case (JsonArray a, JsonArray b):
                for (var i = 0; i < Math.Max(a.Count, b.Count); i++)
                    foreach (var difference in Compare($"{path}/{i}", i < a.Count ? a[i] : Absent, i < b.Count ? b[i] : Absent))
                        yield return difference;
                break;
            default:
                if (!JsonNode.DeepEquals(left, right)) yield return (path, Show(left), Show(right));
                break;
        }
    }

    private static int? StepStatus(JsonObject node) =>
        node.ContainsKey("body") && node["status"] is JsonValue value && value.TryGetValue<int>(out var status) ? status : null;

    private static readonly JsonNode Absent = JsonValue.Create("<absent>")!;
    private static JsonNode? Read(JsonObject node, string key) => node.TryGetPropertyValue(key, out var value) ? value : Absent;
    private static string Show(JsonNode? node) => node?.ToJsonString() ?? "null";
}
