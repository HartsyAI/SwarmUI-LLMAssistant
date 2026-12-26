using Hartsy.Extensions.LLMAssistant.Backends;
using Hartsy.Extensions.LLMAssistant.LLMs;
using Hartsy.Extensions.LLMAssistant.Services;
using SwarmUI.Core;
using Xunit;
using Entry = Hartsy.Extensions.LLMAssistant.Backends.LocalModelDiscovery.Entry;

namespace Hartsy.Extensions.LLMAssistant.Tests;

public sealed class LocalModelCatalogTests
{
    [Fact]
    public async Task ASlowScanPublishesItsPrefixAndSurvivesACancelledReader()
    {
        using ManualResetEventSlim resume = new();
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IEnumerable<Entry> Slow(IEnumerable<string> roots, CancellationToken ct, Action<string> skip)
        {
            yield return new("first.gguf", "first.gguf");
            started.SetResult();
            resume.Wait(ct);
            skip("inaccessible directory");
            yield return new("last.gguf", "last.gguf");
        }
        LocalModelCatalog catalog = new(_ => { }, Slow);
        (LocalModelCatalog.Index index, Task worker) = catalog.Open(["root"]);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("first.gguf", Assert.Single(index.Page("", 0, 100).Rows).Id);
            Assert.Equal("first.gguf", index.Lookup(null).Id);
            Assert.Null(index.Lookup("remote-model"));
            Assert.False(worker.IsCompleted);
            Assert.Same(worker, catalog.Open(["root"], true).Completion);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker.WaitAsync(new CancellationToken(true)));
        }
        finally
        {
            resume.Set();
        }
        await worker;
        Assert.Equal(2, index.Count);
        Assert.Equal(1, index.Skipped);
    }

    [Fact]
    public async Task GenerationFindsALateEntryBeforeTheScanFinishes()
    {
        using ManualResetEventSlim publish = new(), resume = new();
        IEnumerable<Entry> Scan(IEnumerable<string> roots, CancellationToken ct, Action<string> skip)
        {
            publish.Wait(ct);
            yield return new("ready.gguf", "ready.gguf");
            resume.Wait(ct);
        }
        LocalModelCatalog catalog = new(_ => { }, Scan);
        Task worker = catalog.Open(["root"]).Completion;
        try
        {
            Task<Entry> generation = catalog.FindEntryAsync(["root"], "ready.gguf", CancellationToken.None);
            Assert.False(generation.IsCompleted);
            publish.Set();
            Assert.Equal("ready.gguf", (await generation.WaitAsync(TimeSpan.FromSeconds(5))).Id);
            Assert.False(worker.IsCompleted);
            using CancellationTokenSource stop = new();
            Task<Entry> missing = catalog.FindEntryAsync(["root"], "missing.gguf", stop.Token);
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => missing);
            Assert.False(worker.IsCompleted);
        }
        finally
        {
            publish.Set();
            resume.Set();
            await worker;
        }
        Assert.Null(await catalog.FindEntryAsync(["root"], "missing.gguf", CancellationToken.None));
    }

    [Fact]
    public async Task PageDeadlineStopsWaitingForBlockedHeaderRead()
    {
        using CancellationTokenSource deadline = new();
        using ManualResetEventSlim resume = new();
        TaskCompletionSource reading = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<List<LLMModelInfo>> page = HartsyLocalLLMProvider.ReadPageDetailsAsync(() =>
        {
            reading.SetResult();
            resume.Wait();
            finished.SetResult();
            return [];
        }, deadline.Token);
        try
        {
            await reading.Task.WaitAsync(TimeSpan.FromSeconds(5));
            deadline.Cancel();
            Assert.Null(await page.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(finished.Task.IsCompleted);
        }
        finally
        {
            resume.Set();
            await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task RefreshKeepsThePreviousListOnFailureAndReplacesItOnSuccess()
    {
        int calls = 0;
        IEnumerable<Entry> Scan(IEnumerable<string> roots, CancellationToken ct, Action<string> skip)
        {
            if (++calls == 2)
            {
                throw new IOException("offline share");
            }
            yield return new($"model-{calls}.gguf", "model.gguf");
        }
        LocalModelCatalog catalog = new(_ => { }, Scan);
        List<string> published = [];
        catalog.Published += (roots, index) => published.Add($"{roots[0]}/{index.Page("", 0, 1).Rows[0].Id}");
        await catalog.Open(["root"]).Completion;
        await catalog.Open(["root"], true).Completion;
        Assert.NotNull(catalog.Open(["root"]).Models.Find("model-1.gguf"));
        catalog.Invalidate();
        await catalog.Open(["root"]).Completion;
        Assert.Null(catalog.Open(["root"]).Models.Find("model-1.gguf"));
        Assert.NotNull(catalog.Open(["root"]).Models.Find("model-3.gguf"));
        await catalog.Open(["other"]).Completion;
        Assert.NotNull(catalog.Open(["other"]).Models.Find("model-4.gguf"));
        Assert.Equal(new[] { "root/model-1.gguf", "root/model-3.gguf", "other/model-4.gguf" }, published);
    }

    [Fact]
    public void LargeCatalogSearchResumesWithoutDroppingOrRepeatingRows()
    {
        LocalModelCatalog.Index index = new();
        for (int i = 0; i < 1_000_000; i++)
        {
            string id = $"model-{i:D6}.gguf";
            index.Add(new(id, Path.Combine("folder", id)));
        }
        Assert.Equal("model-999999.gguf", index.Find("MODEL-999999.GGUF").Id);
        Assert.Null(index.Find(Path.GetFullPath("outside.gguf")));
        (List<Entry> first, int offset) = index.Page("99.GGUF", 0, 100);
        Assert.Equal(100, first.Count);
        Assert.Equal("model-009999.gguf", first[^1].Id);
        Assert.Equal("model-010099.gguf", index.Page("99.GGUF", offset, 100).Rows[0].Id);
        Assert.Equal(-1, index.Page("", 999_900, 100).Next);
    }
}

// ModelRoot is shared by the test process. Keep the temporary setting private to this test.
[CollectionDefinition(nameof(ConfiguredModelRootTests), DisableParallelization = true)]
[Collection(nameof(ConfiguredModelRootTests))]
public sealed class ConfiguredModelRootTests
{
    [Fact]
    public void DiscoveryScansEachConfiguredRootOnceAndContinuesPastMissingRoots()
    {
        string original = Program.ServerSettings.Paths.ModelRoot;
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string primary = Path.Combine(temp, "primary");
            string offline = Path.Combine(temp, "offline");
            string shared = Path.Combine(temp, "shared models");
            string first = Directory.CreateDirectory(Path.Combine(primary, "llm")).FullName;
            string second = Directory.CreateDirectory(Path.Combine(shared, "llm")).FullName;
            File.WriteAllText(Path.Combine(first, "first.gguf"), "");
            File.WriteAllText(Path.Combine(first, "mmproj-vision.gguf"), "");
            File.WriteAllText(Path.Combine(second, "second.GGUF"), "");

            Program.ServerSettings.Paths.ModelRoot = $"{primary}; {offline}; {shared}; {primary}";
            List<string> errors = [];
            Entry[] models = LocalModelDiscovery.Scan(CoreBridge.ModelFolders("llm"), default, errors.Add).ToArray();
            Assert.StartsWith(Path.Combine(offline, "llm"), Assert.Single(errors));
            Assert.Equal(new Entry[]
            {
                new("first.gguf", Path.Combine(first, "first.gguf")),
                new("second.GGUF", Path.Combine(second, "second.GGUF"))
            }, models);
        }
        finally
        {
            Program.ServerSettings.Paths.ModelRoot = original;
            Directory.Delete(temp, true);
        }
    }
}
