using System.IO;
using System.Text;
using Newtonsoft.Json.Linq;

namespace Hartsy.Extensions.LLMAssistant.Services;

/// <summary>Starter instructions for a workspace, so a model working in it knows the project's layout, rules and check commands from the first turn.
/// <para>A workspace with no instructions file gets <c>AGENTS.md</c>. One that already has the project's own (<c>AGENTS.md</c> or <c>CLAUDE.md</c>, as a real
/// checkout does) is never changed: the text goes to <see cref="ProjectInstructionsService.LocalFileName"/> instead, which is read after the project's file.
/// When that exists too, nothing is written.</para>
/// <para>The built-in texts live here; an admin can replace one in the shared settings (<c>codeMode.templates.&lt;id&gt;</c>).</para></summary>
public static class ProjectInstructionsScaffold
{
    /// <summary>No starter file.</summary>
    public const string Blank = "blank";

    /// <summary>The template for work on SwarmUI.</summary>
    public const string SwarmUI = "swarmui";

    /// <summary>The template ids, in the order they are offered.</summary>
    public static readonly string[] TemplateIds = [Blank, SwarmUI];

    /// <summary>The longest template text written.</summary>
    public const int MaxTemplateChars = 32_000;

    /// <summary>The built-in SwarmUI template. It summarizes SwarmUI's own AGENTS.md (layout and code rules) and adds what a workspace needs on top: how to
    /// check work, and that SwarmUI's own file wins inside a real checkout.</summary>
    public const string SwarmUITemplate = """
        # Agent instructions: SwarmUI work

        This workspace holds work for SwarmUI, a modular AI media generation platform: a JavaScript/HTML frontend in the browser, a C# (.NET 8) server, and a Python backend (mostly ComfyUI).
        Inside a real SwarmUI checkout, SwarmUI's own AGENTS.md is the authority: follow it where it differs from this file (it limits which developers may use agents, and says agents never run builds there).

        ## Where things go (in a SwarmUI checkout)

        - `src/wwwroot/js`: browser JavaScript. `src/wwwroot/css`: stylesheets. `src/Pages`: `.cshtml` Razor pages. These are usually changed together.
        - New genpage scripts are added to `src/Pages/Text2Image.cshtml` in the `@section Scripts` block; dependencies load first.
        - `src/*.cs` and folders under `src/`: the C# server. `src/BuiltinExtensions`: built-in extensions.
        - `src/Extensions/<name>`: an installed extension. When working on one, change only that extension's folder.
        - `SwarmUITests/`: NUnit unit tests.
        - Never touch: `Data/`, `Output/`, `Models/` (user data), `src/bin`, `src/obj`, `.git/` (generated), `dlbackend/` and `src/BuiltinExtensions/ComfyUIBackend/DLNodes` (downloaded upstream code), `docs/APIRoutes` (generated). Treat the launch scripts (`*.sh`, `*.bat`, `*.ps1`, `launchtools/`) with great care.

        ## Checking work

        - JavaScript syntax: `node --check path/to/file.js`, when Node is installed.
        - C#: `dotnet build src/SwarmUI.csproj --configuration Release -o src/bin/live_release` from the checkout's root, but only where SwarmUI's own AGENTS.md allows it (in the main repo it does not: ask the user to build).
        - Unit tests: `launchtools/run_tests.sh` (Linux, macOS) or `launchtools/run_tests.bat` (Windows).
        - The interface needs a real browser check by the user; say what to look at.
        - Make the smallest change that does the job: SwarmUI is large and changes have side effects.

        ## JavaScript rules

        - Always `let`, never `var` or `const`. Avoid `===` and `!==` unless the logic needs them.
        - Full braced blocks, never one-line `if` bodies; `else {` on its own line, never `} else {`.
        - A `/** ... */` doc comment on every function. Plain `for (...)` loops, not `forEach`. `async` where it fits.
        - New code goes in classes; a singleton is `class MyThingHelper { ... } myThingHelper = new MyThingHelper();`.
        - Check `util.js` and `site.js` before writing a helper (for example `createDiv(id, classes, html)` and `escapeHtml(text)`).
        - Must work in current Chrome, Firefox and Safari, on desktop and mobile.

        ## CSS rules

        - Standard CSS. Select by class (`.name`), never by id (`#name`).

        ## C# rules

        - C# 12 on .NET 8. Never `var`: always the explicit type. Full braced blocks.
        - A `///` XML doc comment on every field. Plain fields, not `{ get; set; }` properties, unless a property really does something.
        - Use FreneticUtilities helpers where they exist (for example `ToLowerFast`).
        """;

    /// <summary>The text of template <paramref name="id"/>: the admin's replacement from <paramref name="codeSettings"/> when set, else the built-in text;
    /// null for <see cref="Blank"/> and unknown ids.</summary>
    public static string TemplateText(string id, JObject codeSettings)
    {
        string normalized = (id ?? "").Trim().ToLowerInvariant();
        if (normalized != SwarmUI)
        {
            return null;
        }
        string custom = (codeSettings?["templates"] as JObject)?[normalized]?.ToString()?.Replace("\r\n", "\n").Trim();
        string text = string.IsNullOrEmpty(custom) ? SwarmUITemplate : custom;
        return text.Length > MaxTemplateChars ? text[..MaxTemplateChars] : text;
    }

    /// <summary>Where a starter file would go in <paramref name="workspace"/>: <c>AGENTS.md</c> when the workspace has no project instructions file,
    /// else <see cref="ProjectInstructionsService.LocalFileName"/>; null when both exist.</summary>
    public static string TargetFor(Workspace workspace)
    {
        bool hasProjectFile = ProjectInstructionsService.FileNames.Any(name => Exists(workspace, name));
        if (!hasProjectFile)
        {
            return ProjectInstructionsService.FileNames[0];
        }
        return Exists(workspace, ProjectInstructionsService.LocalFileName) ? null : ProjectInstructionsService.LocalFileName;
    }

    /// <summary>Writes template <paramref name="templateId"/> into <paramref name="workspace"/> (see <see cref="TargetFor"/>). Returns the relative path written,
    /// or null with the reason in <paramref name="error"/>. Never replaces a file.</summary>
    public static string Write(Workspace workspace, string templateId, JObject codeSettings, out string error)
    {
        error = null;
        string text = TemplateText(templateId, codeSettings);
        if (text is null)
        {
            error = $"There is no instructions template named '{templateId}'.";
            return null;
        }
        string target = TargetFor(workspace);
        if (target is null)
        {
            error = $"This workspace already has its instructions and {ProjectInstructionsService.LocalFileName}; edit those instead.";
            return null;
        }
        if (!PathSandbox.TryResolve(workspace.Root, target, out string full, out error))
        {
            return null;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        // CreateNew: a file that appeared since the check above is never replaced.
        try
        {
            using FileStream stream = new(full, FileMode.CreateNew, FileAccess.Write);
            byte[] bytes = new UTF8Encoding(false).GetBytes(text + "\n");
            stream.Write(bytes, 0, bytes.Length);
        }
        catch (IOException) when (File.Exists(full))
        {
            error = $"{target} already exists in this workspace.";
            return null;
        }
        return target;
    }

    /// <summary>Whether <paramref name="relativePath"/> names a file inside the workspace.</summary>
    private static bool Exists(Workspace workspace, string relativePath)
        => PathSandbox.TryResolve(workspace.Root, relativePath, out string full, out _) && File.Exists(full);
}
