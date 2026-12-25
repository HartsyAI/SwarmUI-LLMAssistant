using Hartsy.Extensions.LLMAssistant.LLMs;
using Hartsy.Extensions.LLMAssistant.WebAPI;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

public class SnapshotTests
{
    private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=";
    private const string Prefix = "data:image/png;base64,";

    [Fact]
    public void AcceptsOneInlinePngAndBoundsEachSideBeforeDecoding()
    {
        Assert.True(SnapshotEndpoints.TryFrame(Prefix + Png, out string data));
        Assert.Equal(Png, data);
        foreach (int index in new[] { 16, 20 })
        {
            byte[] invalid = Convert.FromBase64String(Png);
            invalid[index] = 1;
            Assert.False(SnapshotEndpoints.TryFrame(Prefix + Convert.ToBase64String(invalid), out _));
            invalid[index] = invalid[index + 3] = 0;
            Assert.False(SnapshotEndpoints.TryFrame(Prefix + Convert.ToBase64String(invalid), out _));
        }
        Assert.False(SnapshotEndpoints.TryFrame(Prefix + new string('A', 9_000_000), out _));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://example.org/test.png")]
    [InlineData("data:image/webp;base64," + Png)]
    [InlineData(Prefix + "invalid-")]
    [InlineData(Prefix + "AAAA")]
    public void RefusesOtherInputs(string input) => Assert.False(SnapshotEndpoints.TryFrame(input, out _));

    [Fact]
    public void RequiresExactBackendModelAndExplicitVision()
    {
        LLMModelInfo model = new() { Id = "model", Provider = "hartsy-local", BackendId = 2 };
        Assert.False(SnapshotEndpoints.Matches(model, "model", 2));
        model.Metadata["vision"] = "true";
        Assert.True(SnapshotEndpoints.Matches(model, "model", 2));
        Assert.False(SnapshotEndpoints.Matches(model, "other", 2));
        Assert.False(SnapshotEndpoints.Matches(model, "model", 1));
        model.Provider = "remote";
        Assert.False(SnapshotEndpoints.Matches(model, "model", 2));
        Assert.False(SnapshotEndpoints.Matches(null, "model", 2));
    }
}
