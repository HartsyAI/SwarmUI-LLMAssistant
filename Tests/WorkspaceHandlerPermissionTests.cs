using System.Runtime.CompilerServices;
using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.Tests.Fakes;
using Hartsy.Extensions.LLMAssistant.Tools;
using Hartsy.Extensions.LLMAssistant.Tools.BuiltIn;
using Hartsy.Extensions.LLMAssistant.WebAPI;
using LiteDB;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Core;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

[Collection("Schedule store isolation")]
public class WorkspaceHandlerPermissionTests
{
    private sealed class ExtensionWorkspaceTool : CodeToolBase
    {
        public override string HandlerId => "external_workspace_test";
        public bool Called;
        public override Task<JObject> Execute(ToolExecutionContext ctx) { Called = true; return Task.FromResult(new JObject { ["success"] = true }); }
    }

    [Fact]
    public async Task ServerFlagsResolvedHandlersAndDeniesWorkspaceHandlerAfterCodePermissionRevoked()
    {
        using LiteDatabase db = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = db.GetCollection<SessionHandler.GenericDataStore>("generic");
        User user = (User)RuntimeHelpers.GetUninitializedObject(typeof(User));
        user.Data = new User.DatabaseEntry { ID = "workspace-handler-" + Guid.NewGuid().ToString("N") };
        user.SessionHandlerSource = handler;
        user.MayCreateSessions = true;
        user.CalculatedRole = new Role("workspace-handler");
        user.CalculatedRole.Data.PermissionFlags.Add(LLMAssistantAPI.PermCodeMode.ID);
        handler.GenericSharedUser = user;
        Session session = (Session)RuntimeHelpers.GetUninitializedObject(typeof(Session));
        session.User = user;
        SessionHandler previousSessions = Program.Sessions;
        bool noPersist = Program.NoPersist;
        ExtensionWorkspaceTool extension = new();
        ToolRegistryService.RegisterHandler(extension);
        ToolRegistryService.RegisterHandler(new CodeTodoTool());
        try
        {
            Program.Sessions = handler;
            Program.NoPersist = false;
            JObject definition = new() { ["id"] = "extension_alias", ["handlerId"] = extension.HandlerId, ["handlerType"] = "builtin",
                ["enabled"] = true, ["workspaceScopeRequired"] = false, ["parameters"] = new JObject { ["type"] = "object", ["properties"] = new JObject() } };
            JObject todo = new() { ["id"] = "todo_alias", ["handlerId"] = ToolConstants.CodeTodo, ["workspaceScopeRequired"] = true };
            JObject settings = new() { ["tools"] = new JObject { ["extension_alias"] = definition.DeepClone(), ["todo_alias"] = todo.DeepClone() } };
            JArray client = ToolRegistryService.GetToolList(settings, user);
            Assert.True(client.OfType<JObject>().Single(t => t.Value<string>("id") == "extension_alias").Value<bool>("workspaceScopeRequired"));
            Assert.False(client.OfType<JObject>().Single(t => t.Value<string>("id") == "todo_alias").Value<bool>("workspaceScopeRequired"));
            Assert.False(definition.Value<bool>("workspaceScopeRequired")); // output annotation never mutates saved metadata
            Assert.Equal(LLMAssistantAPI.PermCodeMode, ToolExecutorService.RequiredPermission(extension.HandlerId));
            SettingsService.ReplaceUserSettings(user, settings);
            user.CalculatedRole.Data.PermissionFlags.Clear(); // revoked after the tool was installed and a chat could have been bound
            JObject denied = await ToolExecutorService.ExecuteTool("extension_alias", new JObject(), session);
            Assert.False(denied.Value<bool>("success"));
            Assert.Contains("permission", denied.Value<string>("error"), StringComparison.OrdinalIgnoreCase);
            Assert.False(extension.Called);
            JObject todoDenied = await ToolExecutorService.ExecuteTool("todo_alias", new JObject(), session);
            Assert.False(todoDenied.Value<bool>("success"));
            Assert.Contains("permission", todoDenied.Value<string>("error"), StringComparison.OrdinalIgnoreCase);
            user.CalculatedRole.Data.PermissionFlags.Add(LLMAssistantAPI.PermCodeMode.ID);
            JObject standalone = await ToolExecutorService.ExecuteTool("extension_alias", new JObject(), session);
            Assert.False(standalone.Value<bool>("success"));
            Assert.Contains("confirmed workspace", standalone.Value<string>("error"));
            Assert.False(extension.Called);
            JObject todoWithoutChat = await ToolExecutorService.ExecuteTool("todo_alias", new JObject(), session);
            Assert.False(todoWithoutChat.Value<bool>("success"));
            Assert.Contains("task list belongs to a chat", todoWithoutChat.Value<string>("error"), StringComparison.OrdinalIgnoreCase);
        }
        finally { Program.Sessions = previousSessions; Program.NoPersist = noPersist; }
    }
    [Fact]
    public async Task RevokedCodePermissionDuringApprovalPreventsCustomWorkspaceHandler()
    {
        using LiteDatabase db = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = db.GetCollection<SessionHandler.GenericDataStore>("generic");
        User user = (User)RuntimeHelpers.GetUninitializedObject(typeof(User));
        user.Data = new User.DatabaseEntry { ID = "permission-wait-" + Guid.NewGuid().ToString("N") };
        user.SessionHandlerSource = handler;
        user.MayCreateSessions = true;
        user.CalculatedRole = new Role("permission-wait");
        user.CalculatedRole.Data.PermissionFlags.Add(LLMAssistantAPI.PermCodeMode.ID);
        handler.GenericSharedUser = user;
        Session session = (Session)RuntimeHelpers.GetUninitializedObject(typeof(Session));
        session.User = user;
        SessionHandler previousSessions = Program.Sessions;
        string previousPath = Program.ServerSettings.Paths.OutputPath;
        bool previousAppend = Program.ServerSettings.Paths.AppendUserNameToOutputPath, noPersist = Program.NoPersist;
        string temp = Path.Combine(Path.GetTempPath(), "llma-permission-wait-" + Guid.NewGuid().ToString("N"));
        ExtensionWorkspaceTool extension = new();
        ToolRegistryService.RegisterHandler(extension);
        try
        {
            Program.Sessions = handler;
            Program.NoPersist = false;
            Program.ServerSettings.Paths.OutputPath = temp;
            Program.ServerSettings.Paths.AppendUserNameToOutputPath = true;
            Assert.NotNull(WorkspaceService.Create(user, "one", out _));
            SettingsService.ReplaceUserSettings(user, new JObject { ["tools"] = new JObject { ["extension_alias"] = new JObject {
                ["id"] = "extension_alias", ["handlerId"] = extension.HandlerId, ["handlerType"] = "builtin", ["enabled"] = true } } });
            JObject chat = ThreadStorageService.CreateThread(user, "default", "Permission", "code", "user:one");
            chat["scopeToken"] = WorkspaceScope.Compute(user, chat);
            ThreadStorageService.SaveThread(user, chat);
            string id = chat.Value<string>("id");
            string token = chat.Value<string>("scopeToken");
            Assert.False(string.IsNullOrEmpty(token));
            PendingRequestRegistry<string> pending = new();
            RecordingChatSink sink = new() { CanApprove = true };
            sink.OnApproval = request =>
            {
                user.CalculatedRole.Data.PermissionFlags.Clear();
                Assert.True(pending.TryResolve(user.UserID, request.Value<string>("approvalId"), "allow"));
                return Task.CompletedTask;
            };
            ToolApprovalGate gate = new("ask", user.UserID, id, sink, pending);
            JObject result = await ToolExecutorService.ExecuteTool("extension_alias", new JObject(), session,
                threadId: id, gate: gate, callId: "call", expectedScope: token);
            Assert.Contains("tool_approval:extension_alias", sink.Events);
            Assert.False(result.Value<bool>("success"));
            Assert.Contains("permission", result.Value<string>("error"), StringComparison.OrdinalIgnoreCase);
            Assert.False(extension.Called);
        }
        finally
        {
            Program.Sessions = previousSessions;
            Program.ServerSettings.Paths.OutputPath = previousPath;
            Program.ServerSettings.Paths.AppendUserNameToOutputPath = previousAppend;
            Program.NoPersist = noPersist;
            if (Directory.Exists(temp)) Directory.Delete(temp, true);
        }
    }

}
