using Hartsy.Extensions.LLMAssistant.Services;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.WebAPI;

namespace Hartsy.Extensions.LLMAssistant.WebAPI;

/// <summary>Personal code projects reference already-authorized workspaces; they do not grant folder access.</summary>
[API.APIClass("Personal code projects.")]
public static class ProjectEndpoints
{
    /// <summary>Lists this user's projects and their workspace IDs, including unavailable members.</summary>
    [API.APIDescription("Lists the current user's code projects.", "\"success\": true, \"projects\": []")]
    public static Task<JObject> LLMAssistantGetProjects(Session session)
    {
        (JArray projects, string error) = ProjectStore.List(session.User);
        return Task.FromResult(error is null
            ? new JObject { ["success"] = true, ["projects"] = projects }
            : new JObject { ["success"] = false, ["error"] = error });
    }

    /// <summary>Creates, updates or unlinks a project using an optimistic revision check.</summary>
    [API.APIDescription("Creates, updates or removes a personal code project; removing it never deletes workspace files.", "\"success\": true, \"project\": {}")]
    public static Task<JObject> LLMAssistantChangeProject(Session session, JObject rawInput)
    {
        (JObject project, string error) = ProjectStore.Change(session.User, rawInput?["command"] as JObject);
        return Task.FromResult(error is null
            ? new JObject { ["success"] = true, ["project"] = project }
            : new JObject { ["success"] = false, ["error"] = error });
    }
}
