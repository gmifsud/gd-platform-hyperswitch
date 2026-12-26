using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Hyperswitch.Domain;

namespace Hyperswitch.Tests;

/// <summary>Reads the mapping out of the Rust source, so a change upstream fails here rather than in production.</summary>
public partial class StatusMappingTests
{
    [Fact]
    public void Every_attempt_status_maps_as_it_does_in_Rust()
    {
        var expected = RustMapping();
        Assert.Equal(Enum.GetValues<AttemptStatus>().Order(), expected.Keys.Order());
        Assert.All(expected, pair => Assert.Equal(pair.Value, pair.Key.ToIntentStatus()));
    }

    [Theory]
    [InlineData(IntentStatus.PartiallyCapturedAndCapturable, "partially_captured_and_capturable")]
    [InlineData(IntentStatus.Succeeded, "succeeded")]
    public void Names_are_snake_case_both_ways(IntentStatus status, string name)
    {
        Assert.Equal(name, status.ToSnakeCase());
        Assert.Equal(status, SnakeCase.Parse<IntentStatus>(name));
    }

    private static Dictionary<AttemptStatus, IntentStatus> RustMapping([CallerFilePath] string here = "")
    {
        var source = File.ReadAllText(Path.Combine(Path.GetDirectoryName(here)!, "../../../crates/common_enums/src/transformers.rs"));
        var body = source[source.IndexOf("impl From<AttemptStatus> for IntentStatus", StringComparison.Ordinal)..];
        body = body[..body.IndexOf("\n}\n", StringComparison.Ordinal)];
        return Arm().Matches(body)
            .SelectMany(arm => Name().Matches(arm.Groups["from"].Value).Select(name => (From: name.Groups[1].Value, To: arm.Groups["to"].Value)))
            .ToDictionary(pair => Enum.Parse<AttemptStatus>(pair.From), pair => Enum.Parse<IntentStatus>(pair.To));
    }

    [GeneratedRegex(@"(?<from>(?:\s*\|?\s*AttemptStatus::\w+)+)\s*=>\s*(?:\{\s*)?(?:Self|IntentStatus)::(?<to>\w+)")]
    private static partial Regex Arm();

    [GeneratedRegex(@"AttemptStatus::(\w+)")]
    private static partial Regex Name();
}
