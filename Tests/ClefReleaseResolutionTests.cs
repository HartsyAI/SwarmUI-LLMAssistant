using DispatchModelSpec = HartsyInference.Engine.Dispatch.ModelSpec;
using Hartsy.Extensions.LLMAssistant.Backends;
using Hartsy.Extensions.LLMAssistant.WebAPI;
using HartsyInference.Engine;
using HartsyInference.Engine.Dispatch;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

/// <summary>A Clef release is found by directory name under the LLM model folders, directly or in a clef subfolder.</summary>
public sealed class ClefReleaseResolutionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "clef-resolve-" + Guid.NewGuid().ToString("N"));

    public ClefReleaseResolutionTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Release(params string[] parts)
    {
        string dir = Path.Combine([_root, .. parts]);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "joint_head.safetensors"), "x");
        return dir;
    }

    [Fact]
    public void FindsTheReleaseDirectlyUnderTheFolder() =>
        Assert.Equal(Release("clef-flash"), HartsyLocalLLMProvider.ResolveDecisionRelease("clef-flash", [_root]));

    [Fact]
    public void FindsTheReleaseInAClefSubfolder() =>
        Assert.Equal(Release("clef", "clef-flash"), HartsyLocalLLMProvider.ResolveDecisionRelease("clef-flash", [_root]));

    [Fact]
    public async Task DecisionRamLimitReturnsTheEngineRefusalBeforeOpeningWeights()
    {
        // The marker is deliberately unreadable. The CPU engine must decline the limit before loading it.
        DispatchModelSpec spec = new() { Requested = "clef-flash", Modality = Modality.Decision, LocalPath = Release("clef-flash") };
        using InferenceEngine engine = new("cpu", new EngineOptions { Memory = LocalMemory.Policy(new() { RamLimit = "4GiB" }) });
        var response = await ModelEndpoints.DecisionResponse(() => engine.Decisions.DecideAsync(spec, "{}"));
        Assert.False(response["success"].ToObject<bool>());
        Assert.Contains("Decision", response["error"].ToString());
        Assert.Contains("RAM", response["error"].ToString());
    }

    [Fact]
    public async Task DecisionCancellationStillPropagates()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ModelEndpoints.DecisionResponse(() => Task.FromCanceled<string>(new CancellationToken(true))));
    }

    [Fact]
    public void ReturnsNullWhenMissingOrBlank()
    {
        Assert.Null(HartsyLocalLLMProvider.ResolveDecisionRelease("clef-flash", [_root]));
        Assert.Null(HartsyLocalLLMProvider.ResolveDecisionRelease("", [_root]));
    }
}
