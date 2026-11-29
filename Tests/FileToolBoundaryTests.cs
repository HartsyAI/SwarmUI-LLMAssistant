using System.IO;
using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.Tools;
using Hartsy.Extensions.LLMAssistant.Tools.BuiltIn;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

/// <summary>What a tool path may reach: the file tools stay in the user's assistant folder, and no path reaches SwarmUI's data folder, whatever folder it starts in.</summary>
public sealed class FileToolBoundaryTests : IDisposable
{
    /// <summary>A throwaway "SwarmUI" holding a data folder, with an assistant folder beside it.</summary>
    private readonly string _base = Path.Combine(Path.GetTempPath(), "llma-bounds-" + Guid.NewGuid().ToString("N")[..8]);

    /// <summary>The stand-in for SwarmUI's data folder, and the assistant folder.</summary>
    private readonly string _data, _own;

    /// <summary>The refused paths, as <see cref="PathSandbox.BlockedPaths"/> gives them.</summary>
    private readonly List<string> _blocked;

    public FileToolBoundaryTests()
    {
        _data = Path.Combine(_base, "Data");
        _own = Path.Combine(_base, "Output", "someone", "llm_assistant");
        Directory.CreateDirectory(Path.Combine(_data, "Wildcards"));
        Directory.CreateDirectory(Path.Combine(_own, "recipes"));
        File.WriteAllText(Path.Combine(_data, "Backends.fds"), "SECRET-KEY");
        File.WriteAllText(Path.Combine(_data, "Wildcards", "colors.txt"), "SECRET-WILDCARD");
        File.WriteAllText(Path.Combine(_own, "b.txt"), "12345");
        File.WriteAllText(Path.Combine(_own, "A.txt"), "1");
        File.WriteAllText(Path.Combine(_own, "recipes", "soup.md"), "water");
        _blocked = [PathSandbox.RealPath(_data)];
    }

    public void Dispose()
    {
        try
        {
            // A link is removed as a link first, so deleting the tree never reaches what it points at.
            foreach (string directory in Directory.EnumerateDirectories(_base, "*", SearchOption.AllDirectories).Where(d => new DirectoryInfo(d).LinkTarget is not null).ToList())
            {
                Directory.Delete(directory);
            }
            Directory.Delete(_base, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left for the temp folder cleanup.
        }
    }

    private static bool TryLink(string link, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private Task<JObject> Read(string root, string path) => FileReadTool.ReadAsync(root, path, 65536, _blocked, CancellationToken.None);

    private static IEnumerable<string> Names(JObject listing) => listing["files"].Select(f => f["name"].ToString());

    [Fact]
    public void ListingOnlyReadsAndIsABuiltInTool()
    {
        Assert.Equal(ToolRisk.Read, new FileListTool().Risk);
        Assert.Contains(ToolConstants.FileList, ToolConstants.BuiltInIds);
        Assert.NotNull(ToolRegistryService.BuildDefaultTools()[ToolConstants.FileList]);
    }

    [Theory]
    [InlineData((string)null)]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("/")]
    public void NoPathListsTheTopOfTheAssistantFolder(string path)
    {
        JObject result = FileListTool.List(_own, path, _blocked);
        Assert.True(result["success"].Value<bool>(), result.ToString());
        Assert.Equal(["recipes"], result["folders"].Select(f => f.ToString()));
        Assert.Equal(["A.txt", "b.txt"], Names(result));
        Assert.Equal(5, result["files"][1]["size"].Value<long>());
    }

    [Theory]
    [InlineData("recipes")]
    [InlineData("recipes/")]
    [InlineData("/recipes")]
    [InlineData("recipes\\")]
    public async Task AFolderInItIsListedAndItsFilesRead(string path)
    {
        Assert.Equal(["soup.md"], Names(FileListTool.List(_own, path, _blocked)));
        Assert.Equal("water", (await Read(_own, "recipes/soup.md"))["content"].ToString());
    }

    [Theory]
    [InlineData("..")]
    [InlineData("../../..")]
    [InlineData("../../../Data")]
    [InlineData("../../../Data/Backends.fds")]
    [InlineData("recipes/../../../../Data/Backends.fds")]
    [InlineData("..\\..\\..\\Data\\Backends.fds")]
    [InlineData("Data/Backends.fds")]
    public async Task APathCannotLeaveTheAssistantFolder(string path)
    {
        foreach (JObject result in new[] { await Read(_own, path), FileListTool.List(_own, path, _blocked) })
        {
            Assert.False(result["success"].Value<bool>(), result.ToString());
            Assert.DoesNotContain("SECRET", result.ToString());
            Assert.DoesNotContain("Backends.fds\"", result["files"]?.ToString() ?? "");
        }
    }

    [Fact]
    public async Task AnAbsolutePathToTheDataFolderIsRefused()
    {
        string secret = Path.Combine(_data, "Backends.fds");
        foreach (JObject result in new[] { await Read(_own, secret), FileListTool.List(_own, _data, _blocked) })
        {
            Assert.False(result["success"].Value<bool>(), result.ToString());
            Assert.DoesNotContain("SECRET", result.ToString());
        }
    }

    [Fact]
    public async Task ALinkInTheAssistantFolderDoesNotLeadToTheDataFolder()
    {
        string link = Path.Combine(_own, "shortcut");
        if (!TryLink(link, _data))
        {
            return;
        }
        Assert.False((await Read(_own, "shortcut/Backends.fds"))["success"].Value<bool>());
        Assert.False(FileListTool.List(_own, "shortcut", _blocked)["success"].Value<bool>());
    }

    [Theory]
    [InlineData("Data")]
    [InlineData("data")]
    [InlineData("Data/Backends.fds")]
    [InlineData("DATA/backends.fds")]
    [InlineData("Data/Wildcards/colors.txt")]
    [InlineData("Data/not-there-yet.txt")]
    public void AFolderThatHoldsSwarmUiStillCannotReachItsData(string path)
    {
        // As a code-mode workspace that is the SwarmUI folder would.
        Assert.False(PathSandbox.TryResolve(_base, path, _blocked, out string full, out string error), full);
        Assert.Null(full);
        Assert.Contains("data folder", error);
    }

    [Fact]
    public void AnAbsolutePathIntoTheDataFolderIsRefusedInsideAContainingFolder()
        => Assert.False(PathSandbox.TryResolve(_base, Path.Combine(_data, "Backends.fds"), _blocked, out _, out _));

    [Fact]
    public void OtherFoldersBesideTheDataFolderStayOpen()
    {
        Directory.CreateDirectory(Path.Combine(_base, "DataSets"));
        Assert.True(PathSandbox.TryResolve(_base, "DataSets", _blocked, out _, out string error), error);
        Assert.True(PathSandbox.TryResolve(_base, "Output", _blocked, out _, out error), error);
    }

    [Fact]
    public void AShortWindowsNameIsRefused()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        Assert.False(PathSandbox.TryResolve(_base, "Data/BACKEN~1.FDS", _blocked, out _, out _));
        Assert.False(PathSandbox.TryResolve(_base, "LONGFO~1/x.txt", _blocked, out _, out _));
        Assert.True(PathSandbox.TryResolve(_base, "a-long-name-with~1-in-it.txt", _blocked, out _, out string error), error);
    }

    [Fact]
    public void ASearchFromAFolderThatHoldsSwarmUiNeverGoesIntoItsData()
    {
        string[] found = [.. CodeToolBase.WalkFiles(PathSandbox.RealPath(_base), 100, CancellationToken.None, _blocked).Select(Path.GetFileName)];
        Assert.Contains("soup.md", found);
        Assert.DoesNotContain("Backends.fds", found);
        Assert.DoesNotContain("colors.txt", found);
    }

    [Fact]
    public async Task AFileIsPointedToFileReadAndAMissingFolderIsSaid()
    {
        JObject file = FileListTool.List(_own, "b.txt", _blocked);
        Assert.Contains("file_read", file["error"].ToString());
        Assert.Contains("Folder not found", FileListTool.List(_own, "nowhere", _blocked)["error"].ToString());
        Assert.Contains("file_list", (await Read(_own, "recipes"))["error"].ToString());
    }

    [Fact]
    public void AnAssistantFolderNotMadeYetIsEmptyNotAnError()
    {
        JObject result = FileListTool.List(Path.Combine(_base, "not-yet"), "", _blocked);
        Assert.True(result["success"].Value<bool>(), result.ToString());
        Assert.Empty(result["files"]);
    }

    [Fact]
    public void ABigFolderIsCutAndSaysSo()
    {
        string many = Path.Combine(_own, "many");
        Directory.CreateDirectory(Path.Combine(many, "one-folder"));
        for (int i = 0; i < FileListTool.MaxEntries; i++)
        {
            File.WriteAllText(Path.Combine(many, $"{i:D4}.txt"), "");
        }
        JObject result = FileListTool.List(_own, "many", _blocked);
        Assert.True(result["truncated"].Value<bool>());
        Assert.Equal(FileListTool.MaxEntries, result["folders"].Count() + result["files"].Count());
    }

    [Fact]
    public void SavedBuiltInsLoseTheirOldDataFolderWordingAndKeepAnyoneElses()
    {
        JObject defaults = ToolRegistryService.BuildDefaultTools();
        JObject saved = (JObject)defaults.DeepClone();
        saved["file_read"]["description"] = "Read a text file from the user's SwarmUI data directory, or from the file_write sandbox (so a file you wrote with file_write can be read back). Sandboxed - cannot access files outside those two locations.";
        saved["file_read"]["parameters"]["properties"]["path"]["description"] = "My own words.";
        saved["shell_exec"]["parameters"]["properties"]["workingDirectory"]["description"] = "Optional working directory (relative to the SwarmUI Data folder; must stay inside it).";
        Assert.True(MigrationService.RefreshOldWording(saved, defaults));
        Assert.Equal(defaults["file_read"]["description"].ToString(), saved["file_read"]["description"].ToString());
        Assert.Equal("My own words.", saved["file_read"]["parameters"]["properties"]["path"]["description"].ToString());
        Assert.Equal(defaults["shell_exec"]["parameters"]["properties"]["workingDirectory"]["description"].ToString(),
            saved["shell_exec"]["parameters"]["properties"]["workingDirectory"]["description"].ToString());
        Assert.False(MigrationService.RefreshOldWording(saved, defaults));
    }
}
