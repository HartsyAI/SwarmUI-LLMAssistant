using Hartsy.Extensions.LLMAssistant.Backends;
using Hartsy.Extensions.LLMAssistant.LLMs;
using Hartsy.Extensions.LLMAssistant.WebAPI;
using HartsyInference.Core.Tensors;
using HartsyInference.ModelAssets.Gguf;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

public sealed class SplitGgufDiscoveryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    // As in Qwen4, the first file has the architecture but no tensors.
    private string Part(int number, int? declaredIndex = null, bool split = true)
    {
        string path = Path.Combine(_root, $"tiny-{number:D5}-of-00003.gguf");
        using Tensor tensor = new(new TensorShape(1), DType.F32);
        using GgufWriter writer = new(path);
        if (number == 1 || !split)
        {
            writer.SetMetadata("general.architecture", "qwen4exp");
        }
        if (split)
        {
            writer.SetMetadata("split.count", (ushort)3);
            writer.SetMetadata("split.no", (ushort)(declaredIndex ?? number - 1));
            writer.SetMetadata("split.tensors.count", 2);
        }
        if (number != 1)
        {
            writer.AddTensor($"weight.{number}", tensor);
        }
        writer.Flush();
        return path;
    }

    [Fact]
    public async Task OneRowWithAggregateSizeAndLegacyAliases()
    {
        string last = Part(3), first = Part(1), second = Part(2);
        File.WriteAllBytes(Path.Combine(_root, "mmproj-tiny.gguf"), new byte[100]);
        string[] roots = [_root];
        LocalModelCatalog catalog = new(_ => { });
        (LocalModelCatalog.Index index, Task scan) = catalog.Open(roots);
        await scan;
        LocalModelDiscovery.Entry row = Assert.Single(index.Page("", 0, 10).Rows);
        Assert.Equal(first, row.FullPath);
        Assert.Equal(Path.GetFileName(first), row.Id);
        Assert.Equal(new[] { first, second, last }.Sum(path => new FileInfo(path).Length), row.GgufSizeBytes());
        Assert.Same(row, index.Find(Path.GetFileName(last).ToUpperInvariant()));
        Assert.Same(row, index.Find(second));
        Assert.Null(index.Find(Path.Combine(_root, "other", Path.GetFileName(last))));
        Assert.Same(row, Assert.Single(index.Page("00002-of-00003", 0, 10).Rows));
        var page = await HartsyLocalLLMProvider.PickerPageAsync([catalog], null, roots,
            "off-page", 0, 10, Path.GetFileName(second), Path.GetFileName(last), false);
        Assert.Same(row, Assert.Single(page.Rows));
        Assert.Equal(first, (await catalog.FindEntryAsync(roots, Path.GetFileName(last), default)).FullPath);
        Assert.Equal(first, Assert.Single(LocalModelDiscovery.ScanWithStreaming(roots)).FullPath);
        Assert.Equal("qwen4exp", HartsyLocalLLMProvider.ReadGgufModelFacts(first).Family);
    }

    [Fact]
    public void OnlyVerifiedShardNamesAreAcceptedByTheSelectedLocalVisionBackend()
    {
        string first = Part(1), second = Part(2), last = Part(3);
        var row = Assert.Single(LocalModelDiscovery.Scan([_root]));
        LLMModelInfo model = new() { Provider = "hartsy-local", Id = row.Id, BackendId = 3, GgufPartIds = row.PartIds };
        Assert.Equal(new[] { first, second, last }.Select(p => Path.GetFileName(p)), model.ToJson()["gguf_parts"].ToObject<string[]>());
        string alias = Path.GetFileName(second);
        Assert.False(SnapshotEndpoints.Matches(model, alias, 3));
        model.Metadata["vision"] = "true";
        Assert.True(SnapshotEndpoints.Matches(model, alias, 3));
        Assert.False(SnapshotEndpoints.Matches(model, second, 3));
        Assert.False(SnapshotEndpoints.Matches(model, "dir/" + alias, 3));
        Assert.False(SnapshotEndpoints.Matches(model, "tiny-00004-of-00003.gguf", 3));
        Assert.False(SnapshotEndpoints.Matches(model, alias, 4));
        model.Provider = "remote";
        Assert.False(SnapshotEndpoints.Matches(model, alias, 3));
    }

    [Fact]
    public async Task EarlierIncompleteSetCannotCaptureALaterSetsShard()
    {
        string first = Part(1), second = Part(2), last = Part(3);
        string earlier = Directory.CreateDirectory(Path.Combine(_root, "earlier")).FullName;
        string incomplete = Path.Combine(earlier, Path.GetFileName(first));
        File.Copy(first, incomplete);
        LocalModelCatalog catalog = new(_ => { });
        string[] roots = [earlier, _root];
        var (index, scan) = catalog.Open(roots);
        await scan;
        Assert.Equal(incomplete, index.Find(Path.GetFileName(first)).FullPath);
        Assert.Equal(first, index.Find(first).FullPath);
        var row = Assert.Single(index.Page(Path.GetFileName(second), 0, 10).Rows);
        Assert.Equal(second, row.FullPath);
        Assert.Null(row.PartIds);
        Assert.Equal(new[] { first, second, last }.Sum(p => new FileInfo(p).Length), row.GgufSizeBytes());
        Assert.Same(row, await catalog.FindEntryAsync(roots, Path.GetFileName(second), default));
        Assert.Equal(last, index.Find(Path.GetFileName(last)).FullPath);
    }

    [Theory]
    [InlineData("ordinary")]
    [InlineData("wrong-position")]
    [InlineData("missing")]
    [InlineData("broken")]
    public void UnverifiedNamesRemainIndividuallyAddressable(string kind)
    {
        bool split = kind != "ordinary";
        string first = Part(1, split: split);
        string second = Part(2, kind == "wrong-position" ? 0 : null, split);
        if (kind != "missing")
        {
            string last = Part(3, split: split);
            if (kind == "broken")
            {
                File.WriteAllText(last, "not a GGUF");
            }
        }
        var rows = LocalModelDiscovery.Scan([_root]).ToList();
        Assert.Equal(kind == "missing" ? 2 : 3, rows.Count);
        Assert.All(rows, row => Assert.Null(row.Parts));
        Assert.Equal(first, LocalModelDiscovery.ResolveModelPath(Path.GetFileName(first), [_root]));
        Assert.Equal(second, LocalModelDiscovery.ResolveModelPath(Path.GetFileName(second), [_root]));
    }
}
