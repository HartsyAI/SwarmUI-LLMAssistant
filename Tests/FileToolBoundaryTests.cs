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
            // Windows keeps symbolic links for the privileged; a junction needs no right and does the same for a folder.
            if (!OperatingSystem.IsWindows())
            {
                return false;
            }
            using System.Diagnostics.Process made = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false });
            made.WaitForExit();
            return made.ExitCode == 0;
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

    [Fact]
    public async Task ALinkWhoseTargetGoesThroughAnotherLinkIsStillRefused()
    {
        // As a cloned project could hold: one link into the data folder, and another that goes through it.
        string through = Path.Combine(_base, "Output", "b");
        string file = Path.Combine(_base, "Output", "a");
        if (!TryLink(through, _data) || !TryFileLink(file, Path.Combine("b", "Backends.fds")))
        {
            return;
        }
        Assert.False(PathSandbox.TryResolve(Path.Combine(_base, "Output"), "a", _blocked, out string full, out _), full);
        JObject read = await Read(Path.Combine(_base, "Output"), "a");
        Assert.DoesNotContain("SECRET", read.ToString());
        // And one that does not exist yet, which a write would make.
        Assert.True(TryFileLink(Path.Combine(_base, "Output", "c"), Path.Combine("b", "not-there.txt")));
        Assert.False(PathSandbox.TryResolve(Path.Combine(_base, "Output"), "c", _blocked, out full, out _), full);
    }

    [Fact]
    public void LinksThatGoRoundAreRefused()
    {
        if (!TryFileLink(Path.Combine(_own, "one"), "two") || !TryFileLink(Path.Combine(_own, "two"), "one"))
        {
            return;
        }
        Assert.False(PathSandbox.TryResolve(_own, "one", _blocked, out _, out string error));
        Assert.NotNull(error);
    }

    [Fact]
    public void AWindowsJunctionIsFollowed()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        string junction = Path.Combine(_own, "junction");
        using System.Diagnostics.Process made = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junction}\" \"{_data}\"") { CreateNoWindow = true, UseShellExecute = false });
        made.WaitForExit();
        Assert.Equal(0, made.ExitCode);
        Assert.Equal(PathSandbox.RealPath(Path.Combine(_data, "Backends.fds")), PathSandbox.RealPath(Path.Combine(junction, "Backends.fds")), ignoreCase: true);
        Assert.False(PathSandbox.TryResolve(_own, "junction/Backends.fds", _blocked, out _, out _));
    }

    [Fact]
    public void AJunctionToAVolumeNamedByItsIdIsNotFollowed()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        // The data folder spelled from its volume's id rather than a drive letter, which Windows gives back without the prefix that marks it.
        string drive = Path.GetPathRoot(Path.GetFullPath(_data));
        using System.Diagnostics.Process asked = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("mountvol.exe", $"{drive} /L") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true });
        string volume = asked.StandardOutput.ReadToEnd().Trim();
        asked.WaitForExit();
        if (!volume.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        string junction = Path.Combine(_base, "Output", "byvolume");
        using System.Diagnostics.Process made = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junction}\" \"{volume}{Path.GetFullPath(_data)[drive.Length..]}\"") { CreateNoWindow = true, UseShellExecute = false });
        made.WaitForExit();
        if (made.ExitCode != 0)
        {
            return;
        }
        Assert.Equal("SECRET-KEY", File.ReadAllText(Path.Combine(junction, "Backends.fds")));
        Assert.Throws<IOException>(() => PathSandbox.RealPath(Path.Combine(junction, "Backends.fds")));
        Assert.False(PathSandbox.TryResolve(Path.Combine(_base, "Output"), "byvolume/Backends.fds", _blocked, out string full, out _), full);
    }

    [Fact]
    public async Task AnAddressIsCheckedAgainWhenTheConnectionIsMade()
    {
        // A name that passed the first look can give another address by the time it is connected to; "localhost" stands for one here.
        using System.Net.Http.HttpClient client = new(NetworkSafety.MakeHandler());
        System.Net.Http.HttpRequestException refused = await Assert.ThrowsAsync<System.Net.Http.HttpRequestException>(() => client.GetAsync("http://localhost:9/"));
        Assert.Contains("private", refused.ToString());
        Assert.False(NetworkSafety.MayConnect([System.Net.IPAddress.Parse("93.184.216.34"), System.Net.IPAddress.Loopback]));
        Assert.True(NetworkSafety.MayConnect([System.Net.IPAddress.Parse("93.184.216.34")]));
        Assert.False(NetworkSafety.MayConnect([]));
    }

    [Fact]
    public void AFolderOfTheExtensionsOwnIsNotUsedThroughALink()
    {
        string output = Path.Combine(_base, "Output", "someone");
        // The cleanup's avatar folder and a chat's undo records, each replaced by a link to somewhere else.
        string avatars = Path.Combine(output, "llm_assistant_avatars");
        string records = Path.Combine(_own, "changes");
        Assert.True(PathSandbox.HasNoLinkBelow(output, _own));
        Assert.True(PathSandbox.HasNoLinkBelow(output, Path.Combine(records, "Wildcards")));
        Assert.False(PathSandbox.HasNoLinkBelow(output, _data));
        if (!TryLink(avatars, _data) || !TryLink(records, _data))
        {
            return;
        }
        Assert.False(PathSandbox.HasNoLinkBelow(output, avatars));
        Assert.False(PathSandbox.HasNoLinkBelow(output, Path.Combine(records, "Wildcards")));
        // A link to the user's own files is no better: they are not the cleanup's to delete.
        Directory.Delete(avatars);
        Assert.True(TryLink(avatars, _own));
        Assert.False(PathSandbox.HasNoLinkBelow(output, avatars));
    }

    [Fact]
    public void ADriveRootAsTheDataFolderBlocksWhatIsUnderIt()
    {
        string drive = Path.GetPathRoot(_base);
        Assert.True(PathSandbox.IsBlocked(_base, [drive]));
    }

    [Fact]
    public void AnOutputFolderKeptInTheDataFolderStaysTheUsersAndNothingBesideIt()
    {
        string data = PathSandbox.RealPath(_data);
        string output = Path.Combine(data, "Output");
        string own = Path.Combine(output, "someone", "llm_assistant");
        Directory.CreateDirectory(own);
        File.WriteAllText(Path.Combine(own, "mine.txt"), "mine");
        List<string> blocked = PathSandbox.Allowing([data], own, output);
        Assert.True(PathSandbox.TryResolve(own, "mine.txt", blocked, out _, out string error), error);
        Assert.False(PathSandbox.TryResolve(own, "../../../Backends.fds", blocked, out _, out _));
        // A root outside the output folder keeps every block.
        Assert.Equal([data], PathSandbox.Allowing([data], PathSandbox.RealPath(_base), output));
    }

    [Theory]
    [InlineData("notes.md", "notes.md")]
    [InlineData("a/b.txt", "a/b.txt")]
    [InlineData("a\\b.txt", "a/b.txt")]
    [InlineData("Q&A: x.md", "QA x.md")]
    [InlineData("C#%20notes.md", "C notes.md")]
    [InlineData("report.html/", null)]
    [InlineData("report.html\\", null)]
    [InlineData("report.html/.", null)]
    [InlineData("???", null)]
    public void AWrittenPathLosesWhatALinkCannotHoldAndMustNameAFile(string asked, string cleaned)
        => Assert.Equal(cleaned, FileWriteTool.CleanPath(asked));

    [Theory]
    [InlineData("notes.md", true)]
    [InlineData("workspaces/default/readme.md", true)]
    [InlineData("report.html", false)]
    [InlineData("changes/abc/journal.json", false)]
    [InlineData("CHANGES/abc/journal.json", false)]
    [InlineData("workspaces/default/.git/hooks/pre-commit", false)]
    [InlineData("workspaces/default/.GIT/config", false)]
    [InlineData("", false)]
    public void SomeFilesAreNeverWritten(string relative, bool allowed)
        => Assert.Equal(allowed, FileWriteTool.RefusedWrite(relative, [".md", ".json"]) is null);

    [Theory]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("::ffff:10.0.0.1")]
    [InlineData("::")]
    [InlineData("::1")]
    public void PrivateAddressesWrittenAsIPv6AreStillPrivate(string address)
    {
        Assert.True(NetworkSafety.IsPrivateIp(System.Net.IPAddress.Parse(address)));
        Assert.True(NetworkSafety.IsPrivateOrLoopback(new Uri($"http://[{address}]/")));
    }

    private static bool TryFileLink(string link, string target)
    {
        try
        {
            File.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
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
        // A real name of that shape is itself; one that names nothing stands for nothing.
        File.WriteAllText(Path.Combine(_base, "notes~1.md"), "x");
        Assert.True(PathSandbox.TryResolve(_base, "notes~1.md", _blocked, out _, out string error), error);
        Assert.True(PathSandbox.TryResolve(_base, "draft~2.md", _blocked, out _, out error), error);
        // Another spelling of the data folder's file is refused, whether or not this drive makes short names.
        Assert.False(PathSandbox.TryResolve(_base, "Data/BACKEN~1.FDS", _blocked, out _, out _));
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
