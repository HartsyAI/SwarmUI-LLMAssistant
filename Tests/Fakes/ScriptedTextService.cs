using DispatchModelSpec = HartsyInference.Engine.Dispatch.ModelSpec;
using System.Runtime.CompilerServices;
using HartsyInference.Engine.Dispatch;
using HartsyInference.Engine.Requests;
using HartsyInference.Engine.Services;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

/// <summary>A scripted fake <see cref="ITextService"/>: replays one <see cref="TextChunk"/> sequence per call to
/// <see cref="StreamAsync"/>, in order, and records every request it was handed: the contract the engine's text service gives
/// <see cref="HartsyInference.Tools.ToolLoop.RunAsync"/>, without a real engine or GGUF weights. A call past the scripted rounds is a
/// test bug, not a silent empty stream.</summary>
internal sealed class ScriptedTextService : ITextService
{
    private readonly List<IReadOnlyList<TextChunk>> _rounds;
    private int _callIndex;

    /// <summary>Every request <see cref="StreamAsync"/> was called with, in call order.</summary>
    public List<TextRequest> SeenRequests { get; } = [];

    public ScriptedTextService(params IReadOnlyList<TextChunk>[] rounds) => _rounds = [.. rounds];

    public async IAsyncEnumerable<TextChunk> StreamAsync(DispatchModelSpec spec, TextRequest request,
        [EnumeratorCancellation] CancellationToken cancel = default)
    {
        SeenRequests.Add(request);
        Assert.True(_callIndex < _rounds.Count, "ScriptedTextService.StreamAsync called more times than scripted.");
        foreach (TextChunk chunk in _rounds[_callIndex++])
        {
            await Task.Yield();
            cancel.ThrowIfCancellationRequested();
            yield return chunk;
        }
    }

    public Task<TextResult> GenerateAsync(DispatchModelSpec spec, TextRequest request, CancellationToken cancel = default)
        => throw new NotSupportedException("ToolLoop only calls StreamAsync.");

    public int CountTokens(DispatchModelSpec spec, string text) => (text?.Length ?? 0) / 4;

    public List<(long MinimumBytes, string PreservedPath, CancellationToken Cancel)> IdleReleases { get; } = [];

    public int IdleReleaseCount { get; init; }

    public int ReleaseIdleModels(long minimumAvailableBytes, string preserveModelPath = null, CancellationToken cancel = default)
    {
        IdleReleases.Add((minimumAvailableBytes, preserveModelPath, cancel));
        return IdleReleaseCount;
    }

    public int UnloadCalls { get; private set; }

    public bool Unload(string device = null)
    {
        UnloadCalls++;
        return false;
    }
}
