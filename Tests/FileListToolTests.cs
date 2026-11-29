using System.IO;
using Hartsy.Extensions.LLMAssistant.Tools;
using Hartsy.Extensions.LLMAssistant.Tools.BuiltIn;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

/// <summary>The file_list tool: what it lists of the folders file_read can reach, and what it refuses.</summary>
public sealed class FileListToolTests : IDisposable
{
    /// <summary>A throwaway folder holding the two locations and one file outside both.</summary>
    private readonly string _base = Path.Combine(Path.GetTempPath(), $"llma-file-list-{Guid.NewGuid():N}");

    /// <summary>The two locations, as the tool takes them.</summary>
    private readonly List<(string Name, string Root)> _locations;

    public FileListToolTests()
    {
        string data = Path.Combine(_base, "Data");
        string written = Path.Combine(_base, "written");
        Directory.CreateDirectory(Path.Combine(data, "Wildcards"));
        Directory.CreateDirectory(written);
        File.WriteAllText(Path.Combine(data, "b.txt"), "12345");
        File.WriteAllText(Path.Combine(data, "A.txt"), "1");
        File.WriteAllText(Path.Combine(data, "Wildcards", "colors.txt"), "red");
        File.WriteAllText(Path.Combine(written, "note.md"), "hi");
        File.WriteAllText(Path.Combine(_base, "outside.txt"), "no");
        _locations = [("data", data), ("file_write", written)];
    }

    public void Dispose() => Directory.Delete(_base, true);

    private static IEnumerable<string> Names(JToken location) => location["files"].Select(f => f["name"].ToString());

    [Fact]
    public void It_only_reads()
    {
        Assert.Equal(ToolRisk.Read, new FileListTool().Risk);
        Assert.Contains(ToolConstants.FileList, ToolConstants.BuiltInIds);
        Assert.NotNull(Services.ToolRegistryService.BuildDefaultTools()[ToolConstants.FileList]);
    }

    [Theory]
    [InlineData((string)null)]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("/")]
    public void No_path_lists_the_top_of_both_places(string path)
    {
        JObject result = FileListTool.List(path, _locations);
        Assert.True(result["success"].Value<bool>(), result.ToString());
        Assert.Equal(["data", "file_write"], result["locations"].Select(l => l["location"].ToString()));
        Assert.Equal(["Wildcards"], result["locations"][0]["folders"].Select(f => f.ToString()));
        Assert.Equal(["A.txt", "b.txt"], Names(result["locations"][0]));
        Assert.Equal(5, result["locations"][0]["files"][1]["size"].Value<long>());
        Assert.Equal(["note.md"], Names(result["locations"][1]));
    }

    [Theory]
    [InlineData("Wildcards")]
    [InlineData("Wildcards/")]
    [InlineData("/Wildcards")]
    [InlineData("Wildcards\\")]
    public void A_folder_is_listed_from_the_places_that_have_it(string path)
    {
        JObject result = FileListTool.List(path, _locations);
        Assert.True(result["success"].Value<bool>(), result.ToString());
        Assert.Equal("Wildcards", result["path"].ToString());
        Assert.Equal("data", Assert.Single(result["locations"])["location"].ToString());
        Assert.Equal(["colors.txt"], Names(result["locations"][0]));
    }

    [Theory]
    [InlineData("..")]
    [InlineData("../..")]
    [InlineData("Wildcards/../..")]
    [InlineData("..\\..\\")]
    public void A_path_cannot_leave_the_places(string path)
    {
        JObject result = FileListTool.List(path, _locations);
        Assert.DoesNotContain("outside.txt", result.ToString());
    }

    [Fact]
    public void An_absolute_path_is_not_followed()
    {
        JObject result = FileListTool.List(_base, _locations);
        Assert.DoesNotContain("outside.txt", result.ToString());
    }

    [Fact]
    public void A_file_is_pointed_to_file_read_and_a_missing_folder_is_said()
    {
        JObject file = FileListTool.List("b.txt", _locations);
        Assert.False(file["success"].Value<bool>());
        Assert.Contains("file_read", file["error"].ToString());
        JObject missing = FileListTool.List("nowhere", _locations);
        Assert.False(missing["success"].Value<bool>());
        Assert.Contains("Folder not found", missing["error"].ToString());
    }

    [Fact]
    public void The_top_of_places_that_do_not_exist_yet_is_empty_not_an_error()
    {
        JObject result = FileListTool.List("", [("file_write", Path.Combine(_base, "not-yet"))]);
        Assert.True(result["success"].Value<bool>());
        Assert.Empty(result["locations"]);
    }

    [Fact]
    public void A_big_folder_is_cut_and_says_so()
    {
        string many = Path.Combine(_base, "many");
        Directory.CreateDirectory(Path.Combine(many, "one-folder"));
        for (int i = 0; i < FileListTool.MaxEntries; i++)
        {
            File.WriteAllText(Path.Combine(many, $"{i:D4}.txt"), "");
        }
        JToken location = FileListTool.List("", [("data", many)])["locations"][0];
        Assert.True(location["truncated"].Value<bool>());
        Assert.Equal(FileListTool.MaxEntries, location["folders"].Count() + location["files"].Count());
    }
}
