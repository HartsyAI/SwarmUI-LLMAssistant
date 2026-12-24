using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.WebAPI;
using System.IO;
using System.Runtime.CompilerServices;
using LiteDB;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Core;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

[Collection("Schedule store isolation")]
public class WorkspaceDisclosureTests
{
    [Fact]
    public void AUserWorkspaceIsSharedWhenOutputPathsAreShared()
    {
        Workspace workspace = new("user:example", "example", "unused", true);
        JObject shared = WorkspaceEndpoints.DescribeWorkspace(workspace, true);
        Assert.False(shared.Value<bool>("userOwned"));
        Assert.True(shared.Value<bool>("shared"));
        Assert.Equal("user:example", shared.Value<string>("id"));
        JObject separate = WorkspaceEndpoints.DescribeWorkspace(workspace, false);
        Assert.True(separate.Value<bool>("userOwned"));
        Assert.False(separate.Value<bool>("shared"));
        JObject allowed = WorkspaceEndpoints.DescribeWorkspace(new Workspace("root:shared", "shared", "unused", false), false);
        Assert.True(allowed.Value<bool>("shared"));
        Assert.False(allowed.Value<bool>("userOwned"));
    }

    [Fact]
    public async Task WorkspaceApiReflectsTheRealOutputPathSetting()
    {
        using LiteDatabase db = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = db.GetCollection<SessionHandler.GenericDataStore>("generic");
        User user = (User)RuntimeHelpers.GetUninitializedObject(typeof(User));
        user.Data = new User.DatabaseEntry { ID = "disclosure-" + Guid.NewGuid().ToString("N") };
        user.SessionHandlerSource = handler;
        user.MayCreateSessions = true;
        user.CalculatedRole = new Role("disclosure");
        user.CalculatedRole.Data.PermissionFlags.Add("*");
        handler.GenericSharedUser = user;
        Session session = (Session)RuntimeHelpers.GetUninitializedObject(typeof(Session));
        session.User = user;
        SessionHandler previousSessions = Program.Sessions;
        string previousPath = Program.ServerSettings.Paths.OutputPath;
        bool previousAppend = Program.ServerSettings.Paths.AppendUserNameToOutputPath;
        string temp = Path.Combine(Path.GetTempPath(), "llma-disclosure-" + Guid.NewGuid().ToString("N"));
        try
        {
            Program.Sessions = handler;
            Program.ServerSettings.Paths.OutputPath = temp;
            Program.ServerSettings.Paths.AppendUserNameToOutputPath = false;
            JObject shared = await WorkspaceEndpoints.LLMAssistantGetWorkspaces(session);
            Assert.True(shared.Value<bool>("sharedOutputWorkspaces"));
            JObject sharedDefault = ((JArray)shared["workspaces"]).OfType<JObject>().Single(w => w.Value<string>("id") == "user:default");
            Assert.True(sharedDefault.Value<bool>("shared"));
            Assert.False(sharedDefault.Value<bool>("userOwned"));
            Program.ServerSettings.Paths.AppendUserNameToOutputPath = true;
            JObject privateReply = await WorkspaceEndpoints.LLMAssistantGetWorkspaces(session);
            Assert.False(privateReply.Value<bool>("sharedOutputWorkspaces"));
            JObject ownDefault = ((JArray)privateReply["workspaces"]).OfType<JObject>().Single(w => w.Value<string>("id") == "user:default");
            Assert.False(ownDefault.Value<bool>("shared"));
            Assert.True(ownDefault.Value<bool>("userOwned"));
        }
        finally
        {
            Program.Sessions = previousSessions;
            Program.ServerSettings.Paths.OutputPath = previousPath;
            Program.ServerSettings.Paths.AppendUserNameToOutputPath = previousAppend;
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }
}
