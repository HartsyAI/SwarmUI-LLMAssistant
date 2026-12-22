using System.IO;
using System.Text;
using Hartsy.Extensions.LLMAssistant.Tools.BuiltIn;
using Newtonsoft.Json.Linq;

namespace Hartsy.Extensions.LLMAssistant.Services;

/// <summary>Git in a chat's workspace, shared by the <c>code_git</c> tool and the Changes tab's "vs HEAD" view.
/// Only whitelisted, read-mostly commands run: the model never gets push, fetch, reset or a force of any kind through here.</summary>
public static class WorkspaceGit
{
    /// <summary>The most changed files reported, and the most output kept from one git command.</summary>
    public const int MaxChanges = 500, MaxOutputChars = 60_000;

    /// <summary>How long one git command may run.</summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    /// <summary>One entry of <c>git status --porcelain</c>, paths workspace-relative with <c>/</c>.</summary>
    /// <param name="Path">The workspace-relative path.</param>
    /// <param name="Status"><c>created</c>, <c>modified</c> or <c>deleted</c> as against HEAD.</param>
    public sealed record Entry(string Path, string Status);

    /// <summary>The changes a "vs HEAD" listing found.</summary>
    /// <param name="Changes">One per changed file, in path order.</param>
    /// <param name="Truncated">More files changed than <see cref="MaxChanges"/>.</param>
    /// <param name="Error">Why nothing could be listed (not a repository, no git), or null.</param>
    public sealed record HeadChanges(List<ChangeJournalService.FileChange> Changes, bool Truncated, string Error);

    /// <summary>Runs one git command in the workspace. Never throws for a missing git or a bad repo; that is in the result.</summary>
    internal static async Task<ProcessResult> Run(Workspace workspace, IReadOnlyList<string> arguments, CancellationToken ct, int maxOutputChars = MaxOutputChars, string stdin = null)
        => await ProcessRunner.RunAsync("git", arguments, workspace.Root, stdin, Timeout, maxOutputChars, ct);

    /// <summary>Where the workspace sits in its repository: the repo's top folder, the workspace's path inside it ("" at the top),
    /// or an error when the workspace is not in a repository or git cannot run.</summary>
    internal static async Task<(string Top, string Prefix, string Error)> RepoInfo(Workspace workspace, CancellationToken ct)
    {
        ProcessResult top = await Run(workspace, ["rev-parse", "--show-toplevel"], ct, maxOutputChars: 8_000);
        if (top.StartError is not null)
        {
            return (null, null, $"git could not be run: {top.StartError}");
        }
        if (top.ExitCode != 0)
        {
            return (null, null, "The workspace is not inside a git repository.");
        }
        ProcessResult prefix = await Run(workspace, ["rev-parse", "--show-prefix"], ct, maxOutputChars: 8_000);
        return ParseRepoInfo(top, prefix);
    }

    /// <summary>Interprets the repository location only when the workspace prefix was obtained completely.</summary>
    internal static (string Top, string Prefix, string Error) ParseRepoInfo(ProcessResult top, ProcessResult prefix)
    {
        if (top.Truncated)
        {
            return (null, null, "Could not determine the repository root: git output was truncated.");
        }
        if (prefix.StartError is not null)
        {
            return (null, null, $"Could not determine the workspace's repository prefix: {prefix.StartError}");
        }
        if (prefix.TimedOut || prefix.Cancelled || prefix.ExitCode != 0 || prefix.Truncated)
        {
            string reason = prefix.TimedOut ? "git timed out" : prefix.Cancelled ? "git was cancelled" : prefix.Truncated ? "git output was truncated" : FirstLine(prefix.Stderr);
            return (null, null, $"Could not determine the workspace's repository prefix: {reason}");
        }
        string topPath = top.Stdout.TrimEnd('\r', '\n');
        // Git prints the top with forward slashes; on Windows it may differ in case from the workspace's own spelling.
        string prefixPath = prefix.Stdout.TrimEnd('\r', '\n').Replace('\\', '/').TrimEnd('/');
        return (topPath, prefixPath, null);
    }

    /// <summary>Every path under the workspace that differs from HEAD, as <see cref="Entry"/>s, or an error.</summary>
    /// <param name="onlyPath">When set, only this workspace-relative path is reported.</param>
    public static async Task<(List<Entry> Entries, bool Truncated, string Error)> StatusAsync(Workspace workspace, CancellationToken ct, string onlyPath = null)
    {
        (_, string prefix, string error) = await RepoInfo(workspace, ct);
        return error is not null ? (null, false, error) : await StatusParsed(workspace, prefix, onlyPath, ct);
    }

    /// <summary>The status listing once the repo's place is known.</summary>
    private static async Task<(List<Entry> Entries, bool Truncated, string Error)> StatusParsed(Workspace workspace, string prefix, string onlyPath, CancellationToken ct)
    {
        List<string> args = ["status", "--porcelain=v1", "-z", "--untracked-files=all"];
        if (onlyPath is not null)
        {
            args.AddRange(["--", onlyPath]);
        }
        else
        {
            // "-- ." keeps a workspace that is a subfolder of a repository to its own files.
            args.AddRange(["--", "."]);
        }
        ProcessResult result = await Run(workspace, args, ct);
        if (result.StartError is not null)
        {
            return (null, false, $"git could not be run: {result.StartError}");
        }
        if (result.ExitCode != 0)
        {
            return (null, false, $"git status failed: {FirstLine(result.Stderr)}");
        }
        List<Entry> entries = [];
        bool truncated = false;
        string[] fields = result.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < fields.Length; i++)
        {
            string field = fields[i];
            if (field.Length < 4 || field[2] != ' ')
            {
                continue;
            }
            char x = field[0], y = field[1];
            string repoPath = field[3..].Replace('\\', '/');
            // A rename or copy is "XY new\0old": the second field is the source, reported as deleted.
            if (x is 'R' or 'C')
            {
                if (i + 1 < fields.Length)
                {
                    i++;
                    AddEntry(entries, prefix, fields[i].Replace('\\', '/'), "deleted", ref truncated);
                }
                AddEntry(entries, prefix, repoPath, "created", ref truncated);
                continue;
            }
            string status = x == '?' && y == '?' ? "created"
                : x == 'D' || y == 'D' ? "deleted"
                : x == 'A' ? "created"
                : "modified";
            AddEntry(entries, prefix, repoPath, status, ref truncated);
        }
        entries.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
        return (entries, truncated, null);
    }

    /// <summary>Adds one repo-relative path to the list as a workspace-relative <see cref="Entry"/>, when it is inside the workspace.</summary>
    private static void AddEntry(List<Entry> entries, string prefix, string repoPath, string status, ref bool truncated)
    {
        if (entries.Count >= MaxChanges)
        {
            truncated = true;
            return;
        }
        string relative = repoPath;
        if (prefix.Length > 0)
        {
            if (!repoPath.StartsWith(prefix + "/", StringComparison.Ordinal))
            {
                // A status asked for one path can still name a neighbour through a rename's source.
                return;
            }
            relative = repoPath[(prefix.Length + 1)..];
        }
        if (relative.Length == 0)
        {
            return;
        }
        entries.Add(new Entry(relative, status));
    }

    /// <summary>The files a workspace changed against HEAD, shaped like the change journal's entries so the Changes tab draws them the same way.
    /// Diffs come from <see cref="TextDiff"/> over the HEAD blob and the file as it is now; nothing here is revertable (that is git's job, not the journal's).</summary>
    public static async Task<HeadChanges> HeadChangesAsync(Workspace workspace, CancellationToken ct, bool withDiff = false, string onlyPath = null)
    {
        (_, string prefix, string repoError) = await RepoInfo(workspace, ct);
        if (repoError is not null)
        {
            return new HeadChanges([], false, repoError);
        }
        (List<Entry> entries, bool truncated, string error) = await StatusParsed(workspace, prefix, onlyPath, ct);
        if (error is not null)
        {
            return new HeadChanges([], false, error);
        }
        List<ChangeJournalService.FileChange> changes = [];
        foreach (Entry entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            ChangeJournalService.FileChange change = await DescribeAsync(workspace, prefix, entry, withDiff, ct);
            if (change is not null)
            {
                changes.Add(change);
            }
        }
        return new HeadChanges(changes, truncated, null);
    }

    /// <summary>One status entry compared with HEAD and with the file now.</summary>
    private static async Task<ChangeJournalService.FileChange> DescribeAsync(Workspace workspace, string prefix, Entry entry, bool withDiff, CancellationToken ct)
    {
        string repoPath = prefix.Length > 0 ? prefix + "/" + entry.Path : entry.Path;
        string full = Path.Combine(workspace.Root, entry.Path.Replace('/', Path.DirectorySeparatorChar));
        bool exists = File.Exists(full) && new FileInfo(full).LinkTarget is null;
        if (!exists && entry.Status != "deleted")
        {
            // A link or a path that vanished between status and now: nothing honest to show.
            return null;
        }
        // The HEAD side: the blob at HEAD:repoPath, or none when the path is new.
        string before = null;
        ProcessResult head = await Run(workspace, ["show", $"HEAD:{repoPath}"], ct, maxOutputChars: (int)ChangeJournalService.MaxDiffBytes + 1_000);
        if (head.ExitCode == 0)
        {
            before = head.Stdout;
        }
        string after = "";
        bool binary = before?.Contains('\0') ?? false;
        bool large = head.Truncated || (before?.Length ?? 0) > ChangeJournalService.MaxDiffBytes;
        if (exists && !binary && !large)
        {
            try
            {
                using FileStream stream = new(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                long length = stream.Length;
                large = length > ChangeJournalService.MaxDiffBytes;
                if (!large)
                {
                    // Bound even a concurrent append. Probe for binary data before decoding the file.
                    byte[] bytes = new byte[(int)length + 1];
                    int read = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, cancellationToken: ct);
                    large = read == bytes.Length;
                    binary = Array.IndexOf(bytes, (byte)0, 0, read) >= 0;
                    if (!binary && !large)
                    {
                        using StreamReader reader = new(new MemoryStream(bytes, 0, read), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                        after = reader.ReadToEnd();
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
        if (binary || large)
        {
            return new ChangeJournalService.FileChange(entry.Path, entry.Status, null, null, binary, large, false, false, null, false);
        }
        TextDiff.Result diff = TextDiff.Compare(before ?? "", after);
        return new ChangeJournalService.FileChange(entry.Path, entry.Status, diff.Added, diff.Removed, false, false, false, false, withDiff ? diff.Text : null, diff.Truncated);
    }

    /// <summary>The first line of a git error, for a message a person can read.</summary>
    internal static string FirstLine(string text) => (text ?? "").Split('\n')[0].Trim();
}
