using Hartsy.Extensions.LLMAssistant.WebAPI;
using Hartsy.Extensions.LLMAssistant.Services;
using Newtonsoft.Json.Linq;
using System.IO;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

public class PullRequestStackTests
{
    [Theory]
    [InlineData("https://github.com/owner/repo.git", "https://github.com/owner/repo")]
    [InlineData("git@github.com:owner/repo", "https://github.com/owner/repo")]
    [InlineData("ssh://git@github.com/owner/repo.git", "https://github.com/owner/repo")]
    [InlineData("https://token@github.com/owner/repo.git", null)]
    [InlineData("https://github.com.evil.example/owner/repo", null)]
    [InlineData("https://github.com/owner/repo?token=secret", null)]
    [InlineData("https://github.com/../repo", null)]
    [InlineData("https://github.com/owner/..", null)]
    [InlineData("file:///tmp/repo", null)]
    public void OnlySafeGitHubRemotesBecomeLinks(string remote, string expected)
        => Assert.Equal(expected, PullRequestStackEndpoints.GitHubRepository(remote));

    [Fact]
    public async Task PreviewVerifiesRealLocalAncestryAndBuildsOrderedLinks()
    {
        string root = Path.Combine(Path.GetTempPath(), "llma-stack-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        async Task Git(params string[] args)
        {
            ProcessResult result = await ProcessRunner.RunAsync("git", args, root, null, TimeSpan.FromSeconds(15), 4000, CancellationToken.None);
            Assert.True(result.ExitCode == 0, result.Stderr);
        }
        try
        {
            await Git("-c", "init.templateDir=", "init", "-b", "base");
            await Git("config", "user.email", "test@example.invalid");
            await Git("config", "user.name", "Stack Test");
            await Git("remote", "add", "origin", "git@github.com:example/project.git");
            await Git("commit", "--allow-empty", "-m", "base");
            await Git("switch", "-c", "layer-one");
            await Git("commit", "--allow-empty", "-m", "first");
            await Git("switch", "-c", "layer-two");
            await Git("commit", "--allow-empty", "-m", "second");
            Workspace workspace = new("test", "test", root, true);
            JObject preview = await PullRequestStackEndpoints.Preview(workspace, "base", ["layer-one", "layer-two"]);
            Assert.True(preview.Value<bool>("success"), preview.Value<string>("error"));
            JArray layers = (JArray)preview["layers"];
            Assert.Equal(2, layers.Count);
            Assert.Equal("https://github.com/example/project/compare/base...layer-one?expand=1", layers[0].Value<string>("compareUrl"));
            Assert.Equal("layer-one", layers[1].Value<string>("base"));
            Assert.False((await PullRequestStackEndpoints.Preview(workspace, "base", ["layer-two", "layer-one"])).Value<bool>("success"));
            Assert.False((await PullRequestStackEndpoints.Preview(workspace, "base", ["layer-one", "layer-one"])).Value<bool>("success"));
            Assert.False((await PullRequestStackEndpoints.Preview(workspace, "base", ["missing"])).Value<bool>("success"));
            string subfolder = Path.Combine(root, "subfolder");
            Directory.CreateDirectory(subfolder);
            JObject restricted = await PullRequestStackEndpoints.Preview(new Workspace("test", "test", subfolder, true), "base", ["layer-one"]);
            Assert.False(restricted.Value<bool>("success"));
        }
        finally
        {
            // Git object files may be read-only on Windows. This directory is uniquely created by this test.
            foreach (string file in Directory.EnumerateFiles(root, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
            Directory.Delete(root, true);
        }
    }
}
