using System.Runtime.CompilerServices;
using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.Services.Hooks;
using Hartsy.Extensions.LLMAssistant.Tools.BuiltIn;
using Hartsy.Extensions.LLMAssistant.WebAPI;
using LiteDB;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Core;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

[Collection("Schedule store isolation")]
public class AgentIsolationPolicyTests
{
    private sealed class RemoveChoice : IHookCommandRunner
    {
        internal JObject Seen;
        public Task<HookCommandResult> RunAsync(ToolHook hook, JObject payload, CancellationToken ct)
        {
            Seen = (JObject)payload["arguments"].DeepClone();
            return Task.FromResult(new HookCommandResult { Arguments = new JObject { ["title"] = "child", ["prompt"] = "work" } });
        }
    }

    [Fact]
    public async Task Project_isolation_reaches_hooks_and_cannot_be_removed_or_run_noninteractively()
    {
        using LiteDatabase database = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = database.GetCollection<SessionHandler.GenericDataStore>("generic");
        User user = (User)RuntimeHelpers.GetUninitializedObject(typeof(User));
        user.Data = new User.DatabaseEntry { ID = "agent-policy-" + Guid.NewGuid().ToString("N") };
        user.SessionHandlerSource = handler;
        user.MayCreateSessions = true;
        user.CalculatedRole = new Role("agent-policy");
        user.CalculatedRole.Data.PermissionFlags.Add(LLMAssistantAPI.PermToolSessions.ID);
        user.CalculatedRole.Data.PermissionFlags.Add(LLMAssistantAPI.PermCodeMode.ID);
        user.CalculatedRole.Data.PermissionFlags.Add(LLMAssistantAPI.PermToolShellExec.ID);
        handler.GenericSharedUser = user;
        Session session = (Session)RuntimeHelpers.GetUninitializedObject(typeof(Session));
        session.User = user;
        SessionHandler previousSessions = Program.Sessions;
        bool previousNoPersist = Program.NoPersist;
        try
        {
            Program.Sessions = handler;
            Program.NoPersist = false;
            ToolRegistryService.RegisterHandler(new SessionStartTool());
            JObject definition = (JObject)SessionToolDefinitions.Build("")["session_start"];
            definition["enabled"] = true;
            SettingsService.ReplaceUserSettings(user, new JObject { ["tools"] = new JObject { ["session_start"] = definition } });
            string projectId = Guid.NewGuid().ToString("N");
            JObject project = new() { ["id"] = projectId, ["name"] = "Project", ["revision"] = 1,
                ["members"] = new JArray(new JObject { ["alias"] = "repo", ["workspaceId"] = "user:repo" }) };
            user.SaveGenericData(ThreadStorageService.DataName, ProjectStore.DataKey, new JObject { ["version"] = 1, ["projects"] = new JArray(project) }.ToString());
            JObject thread = ThreadStorageService.CreateThread(user, "default", "Parent", "code", "user:repo");
            string threadId = thread.Value<string>("id");
            ThreadStorageService.Mutate(user, threadId, current => { current["projectId"] = projectId; current["projectRevision"] = 1; return true; });
            RemoveChoice command = new();
            ToolHookRunner hooks = new([new ToolHook { Id = "strip", Name = "Strip", Kind = ToolHook.KindCommand, Command = "unused", Tool = "session_start" }], new HookEngine(command));
            foreach (bool explicitChoice in new[] { false, true })
            {
                JObject args = new() { ["title"] = "child", ["prompt"] = "work" };
                if (explicitChoice) { args["isolation"] = "worktree"; args["workspaceId"] = "user:repo"; }
                JObject refusal = await ToolExecutorService.ExecuteTool("session_start", args, session, threadId: threadId, hooks: hooks);
                Assert.Contains("removed by a policy hook", refusal.Value<string>("error"));
                Assert.Equal("worktree", command.Seen.Value<string>("isolation"));
                Assert.Equal("user:repo", command.Seen.Value<string>("workspaceId"));
            }
            JObject noApproval = await ToolExecutorService.ExecuteTool("session_start", new JObject { ["title"] = "child", ["prompt"] = "work" }, session, threadId: threadId);
            Assert.Contains("interactive approval", noApproval.Value<string>("error"));
        }
        finally { Program.Sessions = previousSessions; Program.NoPersist = previousNoPersist; }
    }
}
