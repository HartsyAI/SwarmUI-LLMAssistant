using System.Net;
using System.Net.Http;
using System.IO;
using System.Text;
using Hartsy.Extensions.LLMAssistant.WebAPI;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

public class GitHubStackTests
{
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(reply(request));
    }

    private sealed class HangingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, JObject body) => new(status)
        { Content = new StringContent(body.ToString(), Encoding.UTF8, "application/json") };

    private static JObject Pull(string baseRef, string baseSha, string headRef, string headSha, string repo = "owner/repo") => new()
    {
        ["state"] = "open", ["base"] = new JObject { ["ref"] = baseRef, ["sha"] = baseSha, ["repo"] = new JObject { ["full_name"] = repo } },
        ["head"] = new JObject { ["ref"] = headRef, ["sha"] = headSha, ["repo"] = new JObject { ["full_name"] = repo } }
    };

    private static JArray Layers() => [new JObject { ["base"] = "main", ["head"] = "first", ["baseCommit"] = "a", ["headCommit"] = "b" },
        new JObject { ["base"] = "first", ["head"] = "second", ["baseCommit"] = "b", ["headCommit"] = "c" }];

    [Fact]
    public async Task VerifiesPullRequestsBeforeLinkingInOrder()
    {
        List<string> calls = [];
        using HttpClient client = new(new Handler(request =>
        {
            calls.Add(request.Method + " " + request.RequestUri);
            Assert.Equal("Bearer", request.Headers.Authorization.Scheme);
            Assert.Equal("test_token_123", request.Headers.Authorization.Parameter);
            Assert.Equal("api.github.com", request.RequestUri.Host);
            if (request.RequestUri.AbsolutePath.EndsWith("/pulls/10")) return Json(HttpStatusCode.OK, Pull("main", "a", "first", "b"));
            if (request.RequestUri.AbsolutePath.EndsWith("/pulls/11")) return Json(HttpStatusCode.OK, Pull("first", "b", "second", "c"));
            Assert.Equal(HttpMethod.Post, request.Method);
            JObject body = JObject.Parse(request.Content.ReadAsStringAsync().GetAwaiter().GetResult());
            Assert.Equal(new long[] { 10, 11 }, ((JArray)body["pull_requests"]).Values<long>());
            return Json(HttpStatusCode.Created, new JObject { ["number"] = 42 });
        }));
        JObject result = await GitHubStackEndpoints.Link(client, "https://github.com/owner/repo", "test_token_123", Layers(), ["10", "11"], _ => Task.FromResult(true), CancellationToken.None);
        Assert.True(result.Value<bool>("success"));
        Assert.Equal(42, result.Value<int>("stackNumber"));
        Assert.Equal(5, calls.Count);
    }

    [Theory]
    [InlineData("wrong", "owner/repo", 200)]
    [InlineData("b", "other/repo", 200)]
    [InlineData("b", "owner/repo", 302)]
    public async Task RefMismatchForkAndRedirectNeverTriggerPost(string sha, string repo, int status)
    {
        int posts = 0;
        using HttpClient client = new(new Handler(request =>
        {
            if (request.Method == HttpMethod.Post) posts++;
            return Json((HttpStatusCode)status, Pull("main", "a", "first", sha, repo));
        }));
        JObject result = await GitHubStackEndpoints.Link(client, "https://github.com/owner/repo", "test_token_123", Layers(), ["10", "11"], _ => Task.FromResult(true), CancellationToken.None);
        Assert.False(result.Value<bool>("success"));
        Assert.Equal(0, posts);
        Assert.DoesNotContain("test_token_123", result.ToString());
    }

    [Fact]
    public async Task ExceptionDetailsAreNeverReturned()
    {
        using HttpClient client = new(new Handler(_ => throw new HttpRequestException("test_token_123")));
        JObject result = await GitHubStackEndpoints.Link(client, "https://github.com/owner/repo", "test_token_123", Layers(), ["10", "11"], _ => Task.FromResult(true), CancellationToken.None);
        Assert.False(result.Value<bool>("success"));
        Assert.DoesNotContain("test_token_123", result.ToString());
    }

    [Fact]
    public async Task HangingResponseBodyTimesOutWithoutPosting()
    {
        int posts = 0;
        using HttpClient client = new(new Handler(request =>
        {
            if (request.Method == HttpMethod.Post) posts++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new HangingStream()) };
        }));
        JObject result = await GitHubStackEndpoints.Link(client, "https://github.com/owner/repo", "test_token_123", Layers(), ["10", "11"],
            _ => Task.FromResult(true), CancellationToken.None, TimeSpan.FromMilliseconds(100));
        Assert.False(result.Value<bool>("success"));
        Assert.DoesNotContain("test_token_123", result.ToString());
        Assert.Equal(0, posts);
    }

    [Fact]
    public async Task RevokedAuthorizationBeforePostNeverLinks()
    {
        int posts = 0, gets = 0;
        bool permission = true;
        using HttpClient client = new(new Handler(request =>
        {
            if (request.Method == HttpMethod.Post) posts++;
            gets++;
            if (gets == 4) permission = false;
            return request.RequestUri.AbsolutePath.EndsWith("/pulls/10")
                ? Json(HttpStatusCode.OK, Pull("main", "a", "first", "b"))
                : Json(HttpStatusCode.OK, Pull("first", "b", "second", "c"));
        }));
        JObject result = await GitHubStackEndpoints.Link(client, "https://github.com/owner/repo", "test_token_123", Layers(), ["10", "11"], _ => Task.FromResult(permission), CancellationToken.None);
        Assert.False(result.Value<bool>("success"));
        Assert.Equal(4, gets);
        Assert.Equal(0, posts);
    }

    [Fact]
    public async Task ChangedRemoteCommitOnSecondPassNeverLinks()
    {
        int gets = 0, posts = 0;
        using HttpClient client = new(new Handler(request =>
        {
            if (request.Method == HttpMethod.Post) posts++;
            gets++;
            return request.RequestUri.AbsolutePath.EndsWith("/pulls/10")
                ? Json(HttpStatusCode.OK, Pull("main", "a", "first", gets > 2 ? "changed" : "b"))
                : Json(HttpStatusCode.OK, Pull("first", "b", "second", "c"));
        }));
        JObject result = await GitHubStackEndpoints.Link(client, "https://github.com/owner/repo", "test_token_123", Layers(), ["10", "11"], _ => Task.FromResult(true), CancellationToken.None);
        Assert.False(result.Value<bool>("success"));
        Assert.Equal(0, posts);
    }
}
