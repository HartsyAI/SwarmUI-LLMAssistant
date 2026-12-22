using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Hartsy.Extensions.LLMAssistant.Services;
using Newtonsoft.Json.Linq;

namespace Hartsy.Extensions.LLMAssistant.Tools.BuiltIn;

/// <summary>One check a workspace declares: a name the model can pick and the command that runs it.</summary>
/// <param name="Name">What <c>code_check</c> takes as its <c>name</c> argument.</param>
/// <param name="Command">The shell command line, run in the workspace (or the requested subfolder).</param>
public sealed record CheckCommand(string Name, string Command);

/// <summary>code_check: runs the checks a workspace declares and reports what they found as diagnostics.
/// The checks come from <c>.llma.json</c> (<c>{"checks": ["dotnet build", {"name": "test", "command": "dotnet test"}]}</c>)
/// or, when that file declares none, from AGENTS.md front matter (<c>---</c> block with a <c>checks:</c> list).
/// The output is parsed into <c>{file, line, column, severity, message}</c> for the usual build and lint formats.</summary>
public sealed class CodeCheckTool : CodeToolBase
{
    /// <summary>Default and longest time one check may run, and the most output kept from each of standard output and standard error.</summary>
    public const int DefaultSeconds = 300, MaxSeconds = 600, MaxOutputChars = 30_000;

    /// <summary>The most diagnostics the result lists across all checks.</summary>
    public const int MaxReturned = 100;

    /// <summary>The most characters of a check's raw output kept when it produced no diagnostics.</summary>
    private const int OutputTailChars = 4_000;

    /// <inheritdoc/>
    public override string HandlerId => ToolConstants.CodeCheck;

    /// <inheritdoc/>
    public override ToolRisk Risk => ToolRisk.Exec;

    /// <inheritdoc/>
    public override TimeSpan TimeoutFor(JObject toolDef) => TimeSpan.FromSeconds(MaxSeconds + 10);

    /// <inheritdoc/>
    public override async Task<JObject> Execute(ToolExecutionContext ctx)
    {
        Workspace workspace = GetWorkspace(ctx, out JObject failure);
        if (workspace is null)
        {
            return failure;
        }
        return await Run(workspace, ctx.Args, ctx.Ct, ctx.Output);
    }

    /// <summary>Does the work in <paramref name="workspace"/>; separate from <see cref="Execute"/> so it can be run without a session.</summary>
    internal static async Task<JObject> Run(Workspace workspace, JObject args, CancellationToken ct, Action<string, string> onOutput = null)
    {
        List<CheckCommand> checks = Discover(workspace);
        if (checks.Count == 0)
        {
            return Fail("This workspace declares no checks. Add them to .llma.json as {\"checks\": [\"dotnet build\", {\"name\": \"test\", \"command\": \"dotnet test\"}]}, "
                + "or to AGENTS.md front matter, then call code_check again.");
        }
        List<CheckCommand> selected = Select(checks, args["name"]?.ToString(), out string error);
        if (selected is null)
        {
            return Fail(error);
        }
        JObject failure;
        string folder = ResolvePath(workspace, args["workingDirectory"]?.ToString(), out failure);
        if (folder is null)
        {
            return failure;
        }
        if (!Directory.Exists(folder))
        {
            return Fail("The working directory does not exist.");
        }
        int seconds = Math.Clamp(args["timeoutSeconds"]?.Value<int?>() ?? DefaultSeconds, 1, MaxSeconds);
        JArray results = [];
        int errors = 0, warnings = 0, notes = 0, diagnostics = 0;
        bool anyFailed = false;
        foreach (CheckCommand check in selected)
        {
            ct.ThrowIfCancellationRequested();
            JObject one = await RunOne(workspace, check, folder, seconds, ct, onOutput);
            results.Add(one);
            foreach (JToken diagnostic in (JArray)one["diagnostics"] ?? [])
            {
                diagnostics++;
                switch (diagnostic["severity"]?.ToString())
                {
                    case "error": errors++; break;
                    case "warning": warnings++; break;
                    default: notes++; break;
                }
            }
            anyFailed |= one["exitCode"]?.Value<int>() is < 0 || one["timedOut"]?.Value<bool>() == true;
        }
        return new JObject
        {
            ["success"] = true,
            ["checks"] = results,
            ["summary"] = new JObject { ["errors"] = errors, ["warnings"] = warnings, ["notes"] = notes, ["diagnostics"] = diagnostics },
            // A check that could not run at all is a failure of the call, not just of the project.
            ["error"] = anyFailed ? "A check did not run to completion; see its entry." : null,
        };
    }

    /// <summary>Runs one declared check and shapes its result.</summary>
    private static async Task<JObject> RunOne(Workspace workspace, CheckCommand check, string folder, int seconds, CancellationToken ct, Action<string, string> onOutput)
    {
        bool windows = OperatingSystem.IsWindows();
        ProcessResult result = windows
            ? await ProcessRunner.RunAsync("cmd.exe", [], folder, null, TimeSpan.FromSeconds(seconds), MaxOutputChars, ct, rawArguments: $"/d /s /c \"{check.Command}\"", onOutput: onOutput)
            : await ProcessRunner.RunAsync("/bin/sh", ["-c", check.Command], folder, null, TimeSpan.FromSeconds(seconds), MaxOutputChars, ct, onOutput: onOutput);
        if (result.StartError is not null)
        {
            return new JObject { ["name"] = check.Name, ["command"] = check.Command, ["success"] = false, ["error"] = $"The check could not be started: {result.StartError}" };
        }
        // Diagnostics may land on either stream; parse them together, stdout first.
        string combined = string.IsNullOrEmpty(result.Stderr) ? result.Stdout : string.IsNullOrEmpty(result.Stdout) ? result.Stderr : result.Stdout + "\n" + result.Stderr;
        (List<Diagnostic> diagnostics, int total) = DiagnosticsParser.Parse(combined);
        JArray list = [];
        foreach (Diagnostic diagnostic in diagnostics.Take(MaxReturned))
        {
            list.Add(new JObject
            {
                ["file"] = Relativize(workspace, diagnostic.File, folder),
                ["line"] = diagnostic.Line,
                ["column"] = diagnostic.Column,
                ["severity"] = diagnostic.Severity,
                ["message"] = diagnostic.Message,
            });
        }
        JObject one = new()
        {
            ["name"] = check.Name,
            ["command"] = check.Command,
            ["success"] = !result.TimedOut,
            ["exitCode"] = result.ExitCode,
            ["timedOut"] = result.TimedOut,
            ["diagnostics"] = list,
            ["diagnosticsTotal"] = total,
            ["diagnosticsTruncated"] = total > list.Count,
            ["workingDirectory"] = PathSandbox.Relative(workspace.Root, folder),
            ["error"] = result.TimedOut ? $"The check was stopped after {seconds} seconds." : null,
        };
        if (list.Count == 0)
        {
            // Nothing parsed: the raw tail is the only account of what happened, so it is worth its space.
            string output = result.Stdout + (string.IsNullOrEmpty(result.Stderr) ? "" : "\n" + result.Stderr);
            one["output"] = output.Length > OutputTailChars ? "…" + output[^OutputTailChars..] : output;
        }
        return one;
    }

    /// <summary>The checks to run: all of them, or the one named (a name, or a 1-based position in the list).</summary>
    internal static List<CheckCommand> Select(List<CheckCommand> checks, string name, out string error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(name))
        {
            return checks;
        }
        string wanted = name.Trim();
        CheckCommand match = checks.FirstOrDefault(c => string.Equals(c.Name, wanted, StringComparison.OrdinalIgnoreCase));
        if (match is null && int.TryParse(wanted, out int index) && index >= 1 && index <= checks.Count)
        {
            match = checks[index - 1];
        }
        if (match is null)
        {
            error = $"There is no check named '{wanted}'. The workspace declares: {string.Join(", ", checks.Select(c => c.Name))}.";
            return null;
        }
        return [match];
    }

    /// <summary>A diagnostic's path made relative to the workspace when it is inside it (tools often print absolute paths); else kept as printed.</summary>
    internal static string Relativize(Workspace workspace, string file, string folder = null)
    {
        if (string.IsNullOrEmpty(file) || file.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            return file;
        }
        try
        {
            string full = Path.GetFullPath(file, folder ?? workspace.Root);
            string relative = PathSandbox.Relative(workspace.Root, full);
            return relative == file ? file : relative;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return file;
        }
    }

    /// <summary>The checks the workspace declares: <c>.llma.json</c>'s <c>checks</c> when it has any, else AGENTS.md's front matter.</summary>
    internal static List<CheckCommand> Discover(Workspace workspace)
    {
        List<CheckCommand> checks = ReadConfig(workspace);
        return checks.Count > 0 ? checks : ReadAgentsFrontMatter(workspace);
    }

    /// <summary><c>.llma.json</c> at the workspace's top: <c>checks</c> is a list of command strings or <c>{name, command}</c> objects
    /// (a <c>check</c> string alone also works). Anything unreadable declares nothing.</summary>
    internal static List<CheckCommand> ReadConfig(Workspace workspace)
    {
        string path = Path.Combine(workspace.Root, ".llma.json");
        if (!File.Exists(path))
        {
            return [];
        }
        JObject config;
        try
        {
            config = JObject.Parse(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or Newtonsoft.Json.JsonException or UnauthorizedAccessException)
        {
            return [];
        }
        List<CheckCommand> checks = [];
        if (config["check"]?.ToString() is { Length: > 0 } single)
        {
            checks.Add(new CheckCommand("check", single.Trim()));
        }
        if (config["checks"] is JArray list)
        {
            int fallback = checks.Count + 1;
            foreach (JToken item in list)
            {
                string command = item.Type == JTokenType.String ? item.ToString() : item is JObject entry ? entry["command"]?.ToString() : null;
                if (string.IsNullOrWhiteSpace(command))
                {
                    continue;
                }
                string name = item is JObject named ? named["name"]?.ToString()?.Trim() : null;
                checks.Add(new CheckCommand(string.IsNullOrEmpty(name) ? $"check {fallback++}" : name, command.Trim()));
            }
        }
        return checks;
    }

    /// <summary>AGENTS.md's front matter: a <c>---</c> block at the top of the file holding a <c>checks:</c> list, each item a command
    /// or a <c>name:</c>/<c>command:</c> pair. Only read when <c>.llma.json</c> declares none.</summary>
    internal static List<CheckCommand> ReadAgentsFrontMatter(Workspace workspace)
    {
        string path = Path.Combine(workspace.Root, "AGENTS.md");
        if (!File.Exists(path) || new FileInfo(path).Length > MaxFileBytes)
        {
            return [];
        }
        string[] lines;
        try
        {
            lines = File.ReadAllText(path).Replace("\r\n", "\n").Split('\n');
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
        if (lines.Length < 2 || lines[0].Trim() != "---")
        {
            return [];
        }
        int end = Array.FindIndex(lines, 1, l => l.Trim() == "---");
        if (end < 0)
        {
            return [];
        }
        List<CheckCommand> checks = [];
        bool inChecks = false;
        CheckCommand pending = null;
        for (int i = 1; i < end; i++)
        {
            string line = lines[i];
            if (line.StartsWith("checks:", StringComparison.Ordinal))
            {
                inChecks = true;
                continue;
            }
            if (!inChecks)
            {
                continue;
            }
            if (!line.StartsWith(' ') && !line.StartsWith('-') && !string.IsNullOrWhiteSpace(line))
            {
                // Another top-level key ends the checks list.
                break;
            }
            Match item = Regex.Match(line, @"^\s*-\s+(.*)$");
            if (item.Success)
            {
                if (pending is not null)
                {
                    checks.Add(pending);
                }
                string rest = item.Groups[1].Value.Trim();
                Match named = Regex.Match(rest, @"^name\s*:\s*(.+?)\s*$");
                pending = named.Success
                    ? new CheckCommand(named.Groups[1].Value.Trim().Trim('"', '\''), "")
                    : new CheckCommand($"check {checks.Count + 1}", rest);
                continue;
            }
            Match field = Regex.Match(line, @"^\s+(name|command)\s*:\s*(.+?)\s*$");
            if (field.Success && pending is not null)
            {
                if (field.Groups[1].Value == "command" && pending.Command.Length == 0)
                {
                    pending = pending with { Command = field.Groups[2].Value.Trim().Trim('"', '\'') };
                }
                else if (field.Groups[1].Value == "name")
                {
                    pending = new CheckCommand(field.Groups[2].Value.Trim().Trim('"', '\''), pending.Command);
                }
            }
        }
        if (pending is not null)
        {
            checks.Add(pending);
        }
        // An item that never got a command (a bare "name:" with nothing after) is dropped.
        return checks.Where(c => c.Command.Length > 0).ToList();
    }
}
