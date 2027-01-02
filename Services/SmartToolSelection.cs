using System.Text.RegularExpressions;
using Hartsy.Extensions.LLMAssistant.Services.Memory;
using Hartsy.Extensions.LLMAssistant.Services.Sessions;
using Newtonsoft.Json.Linq;

namespace Hartsy.Extensions.LLMAssistant.Services;

/// <summary>Opt-in, request-local reduction of built-in schemas. Always start from the caller's enabled list.
/// Unknown tools stay available. No model, remote service or tool handler is called to classify the request.</summary>
internal static class SmartToolSelection
{
    /// <summary>Keep related tools together so a model can perform the next step in the same turn.</summary>
    private static readonly (string[] Cues, string[] Ids)[] Groups =
    [
        (["image", "images", "picture", "pictures", "photo", "photos", "draw", "paint", "illustrate", "render", "portrait", "caption",
          "preset", "presets", "lora", "loras", "wildcards", "img2img", "inpaint", "checkpoint", "checkpoints",
          "imagen", "imágenes", "dibuja", "foto", "fotos", "dessine", "bild", "bilder", "zeichne"],
         [ToolConstants.GenerateImage, ToolConstants.CaptionImage, ToolConstants.FuseImageDescriptions, ToolConstants.BatchCaptionFolder,
          ToolConstants.CreateImagePreset, ToolConstants.ListPresets, ToolConstants.ListImageModels, ToolConstants.ListLoras, ToolConstants.ListWildcards]),
        (["folder", "folders", "directory", "directories", "files", "file", "filename", "filenames", "txt", "csv", "markdown",
          "archivo", "archivos", "carpeta", "carpetas", "fichier", "fichiers", "dossier", "datei", "dateien", "ordner"],
         [ToolConstants.FileList, ToolConstants.FileRead, ToolConstants.FileWrite]),
        (["web", "internet", "online", "http", "https", "url", "website", "news", "weather", "search", "latest",
          "noticias", "actualités", "météo", "nachrichten", "wetter"],
         [ToolConstants.WebSearch, ToolConstants.HttpRequest]),
        (["swarmui", "swarm", "docs", "documentation", "backend", "backends", "documentación", "dokumentation"], [ToolConstants.SwarmDocs]),
        (["remember", "memory", "recall", "memories", "preferences", "recuerda", "memoria", "mémoire", "erinnere"], [ToolConstants.MemoryRead, ToolConstants.MemoryWrite]),
        (["library", "knowledge", "documents", "document", "search", "pdf"], [ToolConstants.SearchKnowledge]),
    ];

    /// <summary>Only replace untouched stock prose. Keep schemas and administrator edits intact.</summary>
    private static readonly Lazy<Dictionary<string, string>> DefaultDescriptions = new(() =>
        ToolRegistryService.BuildDefaultTools().Properties().ToDictionary(p => p.Name, p => p.Value.Value<string>("description")));

    /// <summary>Aliases, custom tools and unknown handlers are outside the built-in filter.</summary>
    internal static bool IsBuiltIn(JObject tool, string id) => id is not null && tool["isBuiltIn"]?.Type == JTokenType.Boolean
        && tool.Value<bool>("isBuiltIn") && id == tool.Value<string>("handlerId") && DefaultDescriptions.Value.ContainsKey(id);

    /// <summary>Reduce independent chat turns. Explicit generation already names its action, including on follow-ups.</summary>
    internal static List<JObject> Select(List<JObject> tools, JObject thread, string forcedId, InstructionPreview preview)
    {
        if (tools.Count == 0 || CodeModeService.IsCodeThread(thread) || SessionManager.IsSession(thread))
        {
            return tools;
        }
        if (!string.IsNullOrEmpty(forcedId))
        {
            if (string.Equals(forcedId, ToolConstants.GenerateImage, StringComparison.OrdinalIgnoreCase)
                && tools.Any(t => t.Value<string>("id") == ToolConstants.GenerateImage && IsBuiltIn(t, ToolConstants.GenerateImage)))
            {
                return Filter(tools, id => id != ToolConstants.GenerateImage, preview);
            }
            return tools;
        }
        List<JObject> path = ThreadStorageService.GetActivePath(thread);
        if (path.Count == 0 || path[^1].Value<string>("role") != Roles.User || !MemoryService.IsWrittenByUser(path[^1])
            || path.Count > 1 && path[^2]["toolCalls"] is JArray { Count: > 0 })
        {
            return tools;
        }
        string text = path[^1].Value<string>("content");
        if (string.IsNullOrWhiteSpace(text) || text.Length > 8192)
        {
            return tools;
        }
        HashSet<string> words = Regex.Matches(text, @"\w+").Select(match => match.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // A named file can be the input to another tool even when "file" isn't in the request.
        if (Regex.IsMatch(text, @"\w\.(?:md|json|ya?ml|tsv|log|xml)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
        {
            words.Add("file");
        }
        HashSet<string> needed = [];
        HashSet<string> unrelated = [];
        foreach ((string[] cues, string[] ids) in Groups)
        {
            if (cues.Any(words.Contains) || ids.Any(words.Contains))
            {
                needed.UnionWith(ids);
            }
            else
            {
                unrelated.UnionWith(ids);
            }
        }
        if (!tools.Any(tool => needed.Contains(tool.Value<string>("id"))))
        {
            return tools;
        }
        return Filter(tools, unrelated.Contains, preview);
    }

    private static List<JObject> Filter(List<JObject> tools, Func<string, bool> omit, InstructionPreview preview)
    {
        List<JObject> selected = [];
        foreach (JObject tool in tools)
        {
            string id = tool.Value<string>("id");
            if (!IsBuiltIn(tool, id))
            {
                selected.Add(tool);
            }
            else if (omit(id))
            {
                preview?.OmittedTools.Add(id);
            }
            else
            {
                selected.Add(Compact(tool, id));
            }
        }
        return selected;
    }

    internal static JObject Compact(JObject tool, string id)
    {
        string shortText = id switch
        {
            ToolConstants.GenerateImage => "Generate or edit images in SwarmUI. Returns URLs. Copy an exact prompt verbatim, without its surrounding JSON quotes or markup. Keep params separate. Use an installed model, preset or user default. Never guess names. Use images for variations and initImage for edits. Later presets override earlier ones, params override presets, aspect fills missing dimensions.",
            ToolConstants.ListImageModels => "List installed image models with exact names, resolutions and prompt tips. Use an exact name for generate_image.",
            ToolConstants.ListPresets => "List saved image presets and their settings. Pass an exact name to generate_image as preset.",
            ToolConstants.ListLoras => "List installed LoRAs and trigger words. Use exact names for image generation.",
            ToolConstants.FileList => "List files and folders in the assistant folder. Omit path for the top level.",
            ToolConstants.FileRead => "Read text inside the assistant folder only. Use file_list to find paths.",
            ToolConstants.WebSearch => "Search the web for current information. Returns snippets, titles and URLs.",
            _ => null
        };
        if (shortText is null || !DefaultDescriptions.Value.TryGetValue(id, out string original) || tool.Value<string>("description") != original)
        {
            return tool;
        }
        JObject copy = (JObject)tool.DeepClone();
        copy["description"] = shortText;
        return copy;
    }
}
