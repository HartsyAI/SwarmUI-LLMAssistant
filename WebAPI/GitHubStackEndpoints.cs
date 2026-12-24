using System.Net;
using System.Net.Http;
using System.IO;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http;
using Hartsy.Extensions.LLMAssistant.Services;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Core;
using SwarmUI.WebAPI;

namespace Hartsy.Extensions.LLMAssistant.WebAPI;

/// <summary>Links existing pull requests using only the token supplied for this one request.</summary>
[API.APIClass("GitHub pull request stacks.")]
public static class GitHubStackEndpoints
{
    private static readonly HttpClient Client = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false }) { Timeout = TimeSpan.FromSeconds(30) };
    private const string Failure = "GitHub could not link the stack. Verify the repository, PRs and token; check GitHub before retrying.";
    private static JObject Fail() => new() { ["success"] = false, ["error"] = Failure };

    /// <summary>Link already-pushed and created GitHub PRs. The token is not stored or returned.</summary>
    [API.APIDescription("Link existing GitHub pull requests as a stack using a per-request token.", "\"success\": true, \"stackNumber\": 1")]
    public static async Task<JObject> LLMAssistantLinkPullRequestStack(HttpContext context, Session session, JObject raw)
    {
        try
        {
            if (context is null || session?.User is null || !session.User.HasPermission(LLMAssistantAPI.PermCodeMode)) return Fail();
            using CancellationTokenSource operation = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            operation.CancelAfter(TimeSpan.FromSeconds(60));
            string host = context.Request.Host.Host;
            bool localHost = host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                || (IPAddress.TryParse(host, out IPAddress hostAddress) && IPAddress.IsLoopback(hostAddress));
            if (!context.Request.IsHttps && !(localHost && context.Connection.RemoteIpAddress is IPAddress remote && IPAddress.IsLoopback(remote))) return Fail();
            string token = raw?["token"]?.Type == JTokenType.String ? raw.Value<string>("token") : null;
            if (token is null || token.Length < 10 || token.Length > 255 || token.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_')) return Fail();
            string threadId = raw.Value<string>("threadId"), expectedWorkspace = raw.Value<string>("expectedWorkspace"), expectedScope = raw.Value<string>("expectedScope");
            if (raw["branches"] is not JArray names || raw["pullRequests"] is not JArray numbers || names.Count < 1 || names.Count > 20 || numbers.Count != names.Count
                || names.Any(x => x.Type != JTokenType.String) || numbers.Any(x => x.Type != JTokenType.String)) return Fail();
            string[] branches = names.Values<string>().ToArray();
            string[] prs = numbers.Values<string>().ToArray();
            string baseBranch = raw["baseBranch"]?.Type == JTokenType.String ? raw.Value<string>("baseBranch") : null;
            if (prs.Any(x => !long.TryParse(x, out long n) || n <= 0) || prs.Distinct(StringComparer.Ordinal).Count() != prs.Length) return Fail();
            using IDisposable lease = WorkspaceOperationCoordinator.TryBegin(session.User, threadId, expectedWorkspace, out _, requireCodeExpectation: true, expectedScope: expectedScope);
            if (lease is null) return Fail();
            JObject thread = ThreadStorageService.GetThread(session.User, threadId);
            if (thread?.Value<string>("mode") != "code" || string.IsNullOrEmpty(thread.Value<string>("projectId"))) return Fail();
            Workspace workspace = WorkspaceService.ResolveForThread(session.User, thread);
            if (workspace is null) return Fail();
            JObject preview = await PullRequestStackEndpoints.Preview(workspace, baseBranch, branches, operation.Token);
            if (preview.Value<bool>("success") != true || preview.Value<string>("repositoryUrl") is not string repository || preview["layers"] is not JArray layers) return Fail();
            if (raw.Value<string>("expectedRepositoryUrl") != repository || raw["expectedCommits"] is not JArray expected || expected.Count != layers.Count) return Fail();
            for (int i = 0; i < layers.Count; i++)
            {
                if (expected[i] is not JObject reviewed || reviewed.Value<string>("baseCommit") != layers[i].Value<string>("baseCommit")
                    || reviewed.Value<string>("headCommit") != layers[i].Value<string>("headCommit")) return Fail();
            }
            async Task<bool> Recheck(CancellationToken ct)
            {
                bool Live() => !ct.IsCancellationRequested && session.User.MayCreateSessions
                    && session.User.HasPermission(LLMAssistantAPI.PermCodeMode) && Program.Sessions is not null
                    && Program.Sessions.TryGetSession(session.ID, out Session currentSession) && ReferenceEquals(currentSession.User, session.User);
                if (!Live()) return false;
                JObject current = ThreadStorageService.GetThread(session.User, threadId);
                if (current?.Value<string>("mode") != "code" || current.Value<string>("projectId") != thread.Value<string>("projectId")
                    || (current.Value<string>("workspace") ?? "user:default") != expectedWorkspace
                    || current.Value<string>("scopeToken") != expectedScope || WorkspaceScope.Compute(session.User, current) != expectedScope) return false;
                Workspace currentWorkspace = WorkspaceService.ResolveForThread(session.User, current);
                if (currentWorkspace is null) return false;
                JObject fresh = await PullRequestStackEndpoints.Preview(currentWorkspace, baseBranch, branches, ct);
                return Live() && fresh.Value<bool>("success") && fresh.Value<string>("repositoryUrl") == repository
                    && JToken.DeepEquals(fresh["layers"], layers);
            }
            return await Link(Client, repository, token, layers, prs, Recheck, operation.Token);
        }
        catch (Exception)
        {
            // Neither exception messages nor GitHub responses are safe to return or log alongside credentials.
            return Fail();
        }
    }

    /// <summary>Verify each remote PR against the reviewed local refs, then link the ordered PR numbers.</summary>
    internal static async Task<JObject> Link(HttpClient client, string repository, string token, JArray layers, string[] prs, Func<CancellationToken, Task<bool>> recheck, CancellationToken ct, TimeSpan? timeout = null)
    {
        using CancellationTokenSource bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bounded.CancelAfter(timeout ?? TimeSpan.FromSeconds(60));
        try { return await LinkCore(client, repository, token, layers, prs, recheck, bounded.Token); }
        catch (Exception) { return Fail(); }
    }

    private static async Task<JObject> LinkCore(HttpClient client, string repository, string token, JArray layers, string[] prs, Func<CancellationToken, Task<bool>> recheck, CancellationToken ct)
    {
        string safe = PullRequestStackEndpoints.GitHubRepository(repository);
        if (safe is null || layers is null || prs is null || layers.Count < 1 || layers.Count != prs.Length || layers.Count > 20) return Fail();
        string[] segments = new Uri(safe).AbsolutePath.Trim('/').Split('/');
        if (segments.Length != 2) return Fail();
        string api = $"https://api.github.com/repos/{Uri.EscapeDataString(segments[0])}/{Uri.EscapeDataString(segments[1])}";
        string fullName = segments[0] + "/" + segments[1];
        // Re-read all PRs just before the write. GitHub has no atomic SHA precondition for stack creation.
        for (int pass = 0; pass < 2; pass++)
        {
            foreach ((JObject layer, string pr) in layers.OfType<JObject>().Zip(prs))
            {
                if (!long.TryParse(pr, out long number) || number <= 0) return Fail();
                using HttpRequestMessage request = Request(HttpMethod.Get, $"{api}/pulls/{number}", token);
                using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!response.IsSuccessStatusCode) return Fail();
                JObject data = await ReadJson(response.Content, ct);
                if (data is null) return Fail();
                if (data.Value<string>("state") != "open" || data["base"]?.Value<string>("ref") != layer.Value<string>("base")
                    || data["head"]?.Value<string>("ref") != layer.Value<string>("head")
                    || data["base"]?.Value<string>("sha") != layer.Value<string>("baseCommit")
                    || data["head"]?.Value<string>("sha") != layer.Value<string>("headCommit")
                    || !string.Equals(data["base"]?["repo"]?.Value<string>("full_name"), fullName, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(data["head"]?["repo"]?.Value<string>("full_name"), fullName, StringComparison.OrdinalIgnoreCase)) return Fail();
            }
        }
        if (layers.OfType<JObject>().Count() != layers.Count || recheck is null || !await recheck(ct) || ct.IsCancellationRequested) return Fail();
        using HttpRequestMessage post = Request(HttpMethod.Post, $"{api}/stacks", token);
        post.Content = new StringContent(new JObject { ["pull_requests"] = new JArray(prs.Select(long.Parse)) }.ToString(Newtonsoft.Json.Formatting.None), System.Text.Encoding.UTF8, "application/json");
        using HttpResponseMessage created = await client.SendAsync(post, HttpCompletionOption.ResponseHeadersRead, ct);
        if (created.StatusCode != HttpStatusCode.Created) return Fail();
        JObject result = await ReadJson(created.Content, ct);
        if (result is null) return Fail();
        long numberOut = result.Value<long?>("number") ?? 0;
        return numberOut > 0 ? new JObject { ["success"] = true, ["stackNumber"] = numberOut } : Fail();
    }

    private static async Task<JObject> ReadJson(HttpContent content, CancellationToken ct)
    {
        const int maxBytes = 300_000;
        if (content.Headers.ContentLength > maxBytes) return null;
        await using Stream stream = await content.ReadAsStreamAsync(ct);
        using MemoryStream buffer = new();
        byte[] chunk = new byte[8192];
        int count;
        while ((count = await stream.ReadAsync(chunk.AsMemory(), ct)) > 0)
        {
            if (buffer.Length + count > maxBytes) return null;
            buffer.Write(chunk, 0, count);
        }
        return JObject.Parse(System.Text.Encoding.UTF8.GetString(buffer.ToArray()));
    }

    private static HttpRequestMessage Request(HttpMethod method, string uri, string token)
    {
        HttpRequestMessage request = new(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.UserAgent.ParseAdd("SwarmUI-LLMAssistant");
        request.Headers.Add("X-GitHub-Api-Version", "2026-03-10");
        return request;
    }
}
