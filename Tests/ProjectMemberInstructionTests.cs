using System.IO;
using System.Runtime.CompilerServices;
using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.Tools;
using Hartsy.Extensions.LLMAssistant.Tools.BuiltIn;
using Hartsy.Extensions.LLMAssistant.Services.Schedules;
using LiteDB;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Core;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

[Collection("Schedule store isolation")]
public class ProjectMemberInstructionTests
{
    private sealed class CustomWorkspaceTool : CodeToolBase
    {
        public override string HandlerId => "instruction_extension_handler";
        public override Task<JObject> Execute(ToolExecutionContext context) => Task.FromResult(new JObject { ["success"] = true });
    }

    [Fact]
    public void EachAuthorizedMemberHasLabeledGuidanceAndTheWholeBlockIsBounded()
    {
        using LiteDatabase db = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = db.GetCollection<SessionHandler.GenericDataStore>("generic");
        User user = (User)RuntimeHelpers.GetUninitializedObject(typeof(User));
        user.Data = new User.DatabaseEntry { ID = "instructions-" + Guid.NewGuid().ToString("N") };
        user.SessionHandlerSource = handler;
        user.MayCreateSessions = true;
        user.CalculatedRole = new Role("instructions");
        user.CalculatedRole.Data.PermissionFlags.Add("*");
        handler.GenericSharedUser = user;
        SessionHandler previousSessions = Program.Sessions;
        string previousPath = Program.ServerSettings.Paths.OutputPath;
        bool previousAppend = Program.ServerSettings.Paths.AppendUserNameToOutputPath, noPersist = Program.NoPersist;
        string temp = Path.Combine(Path.GetTempPath(), "llma-member-instructions-" + Guid.NewGuid().ToString("N"));
        try
        {
            Program.Sessions = handler;
            Program.NoPersist = false;
            Program.ServerSettings.Paths.OutputPath = temp;
            Program.ServerSettings.Paths.AppendUserNameToOutputPath = true;
            JArray members = [];
            for (int i = 0; i < 16; i++)
            {
                string name = $"member{i:D2}", id = WorkspaceService.Create(user, name, out _);
                Workspace workspace = WorkspaceService.Resolve(user, id);
                string file = i == 1 ? "CLAUDE.md" : "AGENTS.md";
                File.WriteAllText(Path.Combine(workspace.Root, file), $"MEMBER-{i:D2}-RULE\n" + new string('x', 5_000));
                Directory.CreateDirectory(Path.Combine(workspace.Root, ".llma"));
                File.WriteAllText(Path.Combine(workspace.Root, ".llma", "AGENTS.local.md"), $"LOCAL-{i:D2}-RULE\n" + new string('y', 1_000));
                members.Add(new JObject { ["alias"] = name, ["workspaceId"] = id });
            }
            (JObject project, string error) = ProjectStore.Change(user, new JObject { ["action"] = "create", ["name"] = "Large project", ["members"] = members });
            Assert.Null(error);
            JObject thread = new() { ["mode"] = "code", ["workspace"] = "user:member00", ["projectId"] = project["id"], ["projectRevision"] = project["revision"] };
            thread["scopeToken"] = WorkspaceScope.Compute(user, thread);
            JObject[] tools = [new JObject { ["handlerId"] = ToolConstants.CodeRead }];
            ToolRegistryService.RegisterHandler(new CustomWorkspaceTool());
            JObject[] customAlias = [new JObject { ["id"] = "custom_alias", ["handlerId"] = "instruction_extension_handler" }];
            Assert.True(ProjectInstructionsService.HasCodeTool(customAlias));
            Assert.True(ProjectInstructionsService.HasCodeTool([new JObject { ["id"] = "todo_alias", ["handlerId"] = ToolConstants.CodeTodo }]));
            // Imported/legacy chats may explicitly carry JSON null rather than omit the project field.
            JObject legacy = ThreadStorageService.CreateThread(user, "default", "Legacy", "code", "user:member00");
            legacy = ThreadStorageService.Mutate(user, legacy.Value<string>("id"), current => { current["projectId"] = JValue.CreateNull(); return true; });
            Assert.NotNull(WorkspaceService.ResolveForThread(user, legacy));
            Assert.Contains("MEMBER-00-RULE", ProjectInstructionsService.Append("BASE", user, legacy, tools));
            Assert.Null(ThreadStorageService.GetThreadIndex(user).OfType<JObject>().Single(row => row.Value<string>("id") == legacy.Value<string>("id"))["projectId"]);
            Assert.NotNull(ThreadStorageService.SetWorkspace(user, legacy.Value<string>("id"), "user:member01"));
            JObject malformed = (JObject)legacy.DeepClone();
            malformed["projectId"] = 42;
            Assert.Null(WorkspaceService.ResolveForThread(user, malformed));
            Assert.Equal("BASE", ProjectInstructionsService.Append("BASE", user, malformed, tools));
            string result = ProjectInstructionsService.Append("BASE", user, thread, tools);
            string customResult = ProjectInstructionsService.Append("BASE", user, thread, customAlias);
            Assert.Contains("MEMBER-00-RULE", customResult);
            Assert.Contains("LOCAL-01-RULE", customResult);
            Assert.True(result.Length <= "BASE\n\n".Length + ProjectInstructionsService.MaxProjectChars);
            Assert.Contains("apply only to the workspace ID", result);
            for (int i = 0; i < 16; i++)
            {
                Assert.Contains($"workspaceId: user:member{i:D2}", result);
                Assert.Contains($"MEMBER-{i:D2}-RULE", result);
                Assert.Contains($"LOCAL-{i:D2}-RULE", result);
            }
            Assert.Contains("CLAUDE.md", result);
            Assert.Contains("[truncated]", result);
            string compact = ProjectInstructionsService.Append("BASE", user, thread, tools, window: 8192);
            Assert.True(compact.Length <= "BASE\n\n".Length + ProjectInstructionsService.MaxCompactProjectChars);
            for (int i = 0; i < 16; i++)
            {
                Assert.Contains($"workspaceId: user:member{i:D2}", compact);
                Assert.Contains($"MEMBER-{i:D2}-RULE", compact);
                Assert.Contains($"LOCAL-{i:D2}-RULE", compact);
            }
            // A linked task may use a different project from its source conversation. Its
            // conversation history comes from the source, but guidance must come from its run.
            JArray targetMembers = new(members[2].DeepClone(), members[3].DeepClone());
            (JObject targetProject, string targetError) = ProjectStore.Change(user,
                new JObject { ["action"] = "create", ["name"] = "Target project", ["members"] = targetMembers });
            Assert.Null(targetError);
            JObject binding = new() { ["mode"] = "code", ["workspace"] = "user:member02", ["projectId"] = targetProject["id"], ["projectRevision"] = targetProject["revision"] };
            string targetScope = WorkspaceScope.Compute(user, binding);
            JObject scheduled = ThreadStorageService.CreateThread(user, "default", "Scheduled", "code", "user:member02",
                targetProject.Value<string>("id"), targetProject.Value<long>("revision"), targetScope);
            JObject source = (JObject)thread.DeepClone();
            source["messages"] = new JArray(new JObject { ["id"] = "source-message", ["role"] = "user", ["content"] = "source history" });
            source["activeLeafId"] = "source-message";
            JObject linked = TaskRuntime.LinkedTurnContext(source, scheduled, "default", true, "scheduled task");
            string linkedPrompt = ProjectInstructionsService.Append("BASE", user, linked, tools);
            Assert.Contains("MEMBER-02-RULE", linkedPrompt);
            Assert.Contains("MEMBER-03-RULE", linkedPrompt);
            Assert.DoesNotContain("MEMBER-00-RULE", linkedPrompt);
            Assert.DoesNotContain("MEMBER-01-RULE", linkedPrompt);
            Assert.Equal(scheduled.Value<string>("id"), linked.Value<string>("id"));
            Assert.Equal("source history", linked["messages"][0].Value<string>("content"));
            thread["scopeToken"] = "stale";
            Assert.Equal("BASE", ProjectInstructionsService.Append("BASE", user, thread, tools));
            thread["scopeToken"] = WorkspaceScope.Compute(user, thread);
            Assert.Equal("BASE", ProjectInstructionsService.Append("BASE", user, thread, []));
            thread["projectRevision"] = 999;
            Assert.Equal("BASE", ProjectInstructionsService.Append("BASE", user, thread, tools));
        }
        finally
        {
            Program.Sessions = previousSessions;
            Program.NoPersist = noPersist;
            Program.ServerSettings.Paths.OutputPath = previousPath;
            Program.ServerSettings.Paths.AppendUserNameToOutputPath = previousAppend;
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }
}
