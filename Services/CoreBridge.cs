using System.Collections.Concurrent;
using System.IO;
using Hartsy.Extensions.LLMAssistant.Backends;
using SwarmUI.Core;
using SwarmUI.Text2Image;
using SwarmUI.Utils;
using SwarmUI.WebAPI;

namespace Hartsy.Extensions.LLMAssistant.Services;

/// <summary>The one place this extension touches SwarmUI core through something that is not a documented extension point.
/// <para>Core offers no registration hook for these three things, so each is a small mutation of a public static, kept here with
/// the reason, so a core change has one file to fix and one proposal to track. See <c>docs/UPSTREAM-PROPOSALS.md</c> for the
/// core change that would remove each one. Everything else the extension does goes through documented hooks (API routes,
/// permissions, tabs, assets, user generic data, backend and parameter registration).</para></summary>
public static class CoreBridge
{
    /// <summary>Only update the model set owned by this extension.</summary>
    private static T2IModelHandler LocalModels;

    /// <summary>Lets users store a per-user API key of this type.
    /// <para>Core's key registry (<c>UserUpstreamApiKeys.Register</c>, a documented hook) draws the User tab field, but the route that
    /// saves a key checks a second, separate set, so a registered type is refused ("Invalid key type") until it is added there too.</para></summary>
    public static void AcceptApiKeyType(string keyType)
    {
        BasicAPIFeatures.AcceptedAPIKeyTypes.Add(keyType);
    }

    /// <summary>Runs <paramref name="handler"/> on a generation's parameters before core parses prompt tags and wildcards.
    /// <para>Core's own tag pass is the first entry of its late-handler list and consumes the <c>&lt;llmprompt&gt;</c> tags, so a handler
    /// added the documented way (at the end) would never see them. Inserting first is the only ordering the list offers.</para></summary>
    public static void RunBeforeCorePromptParsing(Action<T2IParamInput> handler)
    {
        T2IParamInput.LateSpecialParameterHandlers.Insert(0, handler);
    }

    /// <summary>Share discovery with the host browser. Running the host's recursive metadata scan as well
    /// would block startup and follow junction cycles before the picker could display its first page.</summary>
    public static void RegisterLocalModels()
    {
        HartsyLocalLLMProvider.Catalog.Published += PublishModels;
        Program.ModelPathsChangedEvent += RegisterModelSet;
        Program.ModelRefreshEvent += RefreshModels;
        RegisterModelSet();
    }

    public static void Shutdown()
    {
        Program.ModelPathsChangedEvent -= RegisterModelSet;
        Program.ModelRefreshEvent -= RefreshModels;
        HartsyLocalLLMProvider.Catalog.Published -= PublishModels;
        LocalModels = null;
    }

    private static void RefreshModels()
    {
        HartsyLocalLLMProvider.StreamingCatalog.Invalidate();
        HartsyLocalLLMProvider.Catalog.Open(ModelFolders("llm"), refresh: true);
    }

    /// <summary>Mirror file names up to Swarm's browser limit. The paged picker searches the full index.</summary>
    private static void PublishModels(string[] roots, LocalModelCatalog.Index index)
    {
        T2IModelHandler handler = LocalModels;
        if (handler is null || !roots.SequenceEqual(ModelFolders("llm")))
        {
            return;
        }
        ConcurrentDictionary<string, T2IModel> models = new();
        int limit = Program.ServerSettings.Performance.ModelListSanityCap;
        foreach (LocalModelDiscovery.Entry entry in index.Page("", 0, Math.Max(0, limit)).Rows)
        {
            if (entry.Checkpoint is not null)
            {
                continue;
            }
            string root = roots.First(r => entry.FullPath.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.Ordinal));
            string name = Path.GetRelativePath(root, entry.FullPath).Replace(Path.DirectorySeparatorChar, '/');
            if (models.TryGetValue(name, out T2IModel existing))
            {
                existing.OtherPaths.Add(entry.FullPath);
                continue;
            }
            models[name] = new T2IModel(handler, root, entry.FullPath, name)
            {
                Title = entry.Id,
                Description = "",
                PreviewImage = "imgs/model_placeholder.jpg"
            };
        }
        lock (handler.ModificationLock)
        {
            handler.Models = models;
        }
    }

    /// <summary>Use the same trimmed model roots as SwarmUI's built-in model sets, including spaces after separators.</summary>
    internal static string[] ModelFolders(string subfolder) => Program.ServerSettings.Paths.ModelRoot
        .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(root => Path.GetFullPath(Path.Combine(root, subfolder))).ToArray();

    /// <summary>Core rebuilds its model sets when paths change. Preserve download and folder deletion
    /// safeguards, but replace this handler's automatic refresh subscription with our shared scan.</summary>
    private static void RegisterModelSet()
    {
        if (Program.T2IModelSets.ContainsKey("LLM"))
        {
            return;
        }
        T2IModelHandler handler = new() { ModelType = "LLM" };
        Program.ModelRefreshEvent -= handler.Refresh;
        List<string> paths = [];
        foreach (string path in ModelFolders("llm"))
        {
            try
            {
                Directory.CreateDirectory(path);
                paths.Add(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logs.Warning($"[LLMAssistant] Cannot open model folder '{path}': {ex.Message}");
            }
        }
        if (paths.Count > 0)
        {
            handler.FolderPaths = [.. paths];
            handler.DownloadFolderPath = paths[0];
        }
        Program.T2IModelSets["LLM"] = LocalModels = handler;
        RefreshModels();
        Logs.Info($"[LLMAssistant] Registered LLM model type with {paths.Count} folder(s).");
    }
}
