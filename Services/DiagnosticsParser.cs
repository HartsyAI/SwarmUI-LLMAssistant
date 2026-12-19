using System.Text.RegularExpressions;

namespace Hartsy.Extensions.LLMAssistant.Services;

/// <summary>One problem a check command reported: where, how bad, and what.</summary>
/// <param name="File">The path as the tool printed it (made workspace-relative by the caller when it can be).</param>
/// <param name="Line">The 1-based line, or null.</param>
/// <param name="Column">The 1-based column, or null.</param>
/// <param name="Severity"><c>error</c>, <c>warning</c> or <c>note</c>.</param>
/// <param name="Message">What the tool said, cut to a readable length.</param>
public sealed record Diagnostic(string File, int? Line, int? Column, string Severity, string Message);

/// <summary>Reads compiler and linter output into <see cref="Diagnostic"/>s. It knows the shapes the usual workspace checks print:
/// <c>dotnet build</c> and <c>tsc</c> (<c>path(line,col): error CSxxxx: message</c>), GCC/clang (<c>path:line:col: error: message</c>),
/// eslint's stylish format (a path on its own line, then indented <c>line:col severity message rule</c> rows), and a bare
/// <c>error CSxxxx: message</c> with no location. Anything else is not a diagnostic; the raw output still reaches the model.</summary>
public static class DiagnosticsParser
{
    /// <summary>The most diagnostics kept from one run; the counts still cover everything found.</summary>
    public const int MaxDiagnostics = 100;

    /// <summary>The longest a message or path is kept at.</summary>
    private const int MaxMessageChars = 400, MaxPathChars = 500;

    /// <summary><c>path(line,col): severity CODE: message</c> — dotnet, tsc, and anything shaped like them.</summary>
    private static readonly Regex ParenForm = new(@"^(?<file>.+?)\((?<line>\d+)(?:,(?<col>\d+))?\)\s*:\s*(?<sev>\w+)\s*(?<code>[A-Za-z]{1,6}\d+)?\s*:?\s*(?<msg>.*)$", RegexOptions.Compiled);

    /// <summary><c>path:line:col: severity: message</c> and <c>path:line: severity: message</c> — gcc, clang, rustc and friends. The file part
    /// may hold colons (a Windows drive), so it is matched greedily up to the last numeric fields.</summary>
    private static readonly Regex ColonForm = new(@"^(?<file>.+?):(?<line>\d+):(?:(?<col>\d+):)?\s*(?<sev>error|warning|note|info|hint|fatal)\b:?\s*(?<msg>.*)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary><c>severity CODE: message</c> with no location — a build that failed before it could say where.</summary>
    private static readonly Regex BareForm = new(@"^(?<sev>error|warning|fatal)\s+(?<code>[A-Za-z]{1,6}\d+)\s*:?\s*(?<msg>.+)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>eslint stylish's problem row: indented <c>line:col severity message  rule</c>.</summary>
    private static readonly Regex LintRow = new(@"^\s+(?<line>\d+):(?<col>\d+)\s+(?<sev>error|warning|info)\s+(?<msg>.*?)\s{2,}\S+\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>A line that could be eslint's file header: not indented, no diagnostic shape of its own.</summary>
    private static readonly Regex LintFile = new(@"^\S.*\.(?:cs|csx|fs|fsx|vb|ts|tsx|js|jsx|mjs|cjs|py|go|rs|java|kt|kts|c|h|cc|cpp|hpp|css|scss|html|vue|svelte|json|ya?ml|toml|md|txt|sh|ps1|bat|cmd)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Parses every diagnostic line in <paramref name="output"/> (stdout and stderr joined by the caller), at most
    /// <see cref="MaxDiagnostics"/> of them, without repeats.</summary>
    /// <returns>The diagnostics and how many were found in all (which may be more than kept).</returns>
    public static (List<Diagnostic> Diagnostics, int Total) Parse(string output)
    {
        List<Diagnostic> found = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(output))
        {
            return (found, 0);
        }
        string pendingFile = null;
        foreach (string raw in output.Replace("\r\n", "\n").Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (line.Length == 0)
            {
                pendingFile = null;
                continue;
            }
            Diagnostic diagnostic = null;
            Match lint = LintRow.Match(line);
            if (lint.Success && pendingFile is not null)
            {
                diagnostic = new Diagnostic(pendingFile, int.Parse(lint.Groups["line"].Value), int.Parse(lint.Groups["col"].Value), Severity(lint.Groups["sev"].Value), Clip(lint.Groups["msg"].Value));
            }
            else
            {
                pendingFile = null;
                diagnostic = MatchForms(line);
            }
            if (diagnostic is not null && seen.Add($"{diagnostic.File}|{diagnostic.Line}|{diagnostic.Column}|{diagnostic.Severity}|{diagnostic.Message}"))
            {
                found.Add(diagnostic);
            }
            // eslint prints its file path on its own line right before its rows; remember it for them.
            if (LintFile.IsMatch(line) && !LintRow.IsMatch(line) && MatchForms(line) is null)
            {
                pendingFile = Clip(line.Trim());
            }
        }
        return (found.Count > MaxDiagnostics ? found[..MaxDiagnostics] : found, found.Count);
    }

    /// <summary>The first diagnostic shape a line matches, or null.</summary>
    private static Diagnostic MatchForms(string line)
    {
        Match paren = ParenForm.Match(line);
        if (paren.Success)
        {
            string severity = Severity(paren.Groups["sev"].Value);
            if (severity is not null)
            {
                // The code (CS1002, TS2322) is part of what the model needs, so it stays in the message.
                string code = paren.Groups["code"].Success ? paren.Groups["code"].Value + ": " : "";
                return new Diagnostic(CleanPath(paren.Groups["file"].Value), Int(paren.Groups["line"]), Int(paren.Groups["col"]), severity, Clip(code + paren.Groups["msg"].Value));
            }
        }
        Match colon = ColonForm.Match(line);
        if (colon.Success)
        {
            return new Diagnostic(CleanPath(colon.Groups["file"].Value), Int(colon.Groups["line"]), Int(colon.Groups["col"]), Severity(colon.Groups["sev"].Value), Clip(colon.Groups["msg"].Value));
        }
        Match bare = BareForm.Match(line);
        if (bare.Success)
        {
            return new Diagnostic(null, null, null, Severity(bare.Groups["sev"].Value), Clip($"{bare.Groups["code"].Value}: {bare.Groups["msg"].Value}".Trim()));
        }
        return null;
    }

    /// <summary>The severity word normalized to error, warning or note; null when the word is none of those.</summary>
    private static string Severity(string word)
    {
        string lower = (word ?? "").Trim().ToLowerInvariant();
        return lower switch
        {
            "error" or "err" or "fatal" or "failure" => "error",
            "warning" or "warn" => "warning",
            "note" or "info" or "hint" or "message" or "verbose" => "note",
            _ => null,
        };
    }

    /// <summary>A number group as an int, or null when absent.</summary>
    private static int? Int(Group group) => group.Success ? int.Parse(group.Value) : null;

    /// <summary>A path trimmed and cut to a sane length.</summary>
    private static string CleanPath(string path) => Clip(path.Trim().TrimEnd(':', ' '));

    /// <summary>Text cut to <see cref="MaxMessageChars"/>.</summary>
    private static string Clip(string text)
    {
        text = (text ?? "").Trim();
        return text.Length > MaxMessageChars ? text[..MaxMessageChars] + "…" : text;
    }
}
