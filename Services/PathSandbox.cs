using System.IO;
using System.Text.RegularExpressions;
using SwarmUI.Core;

namespace Hartsy.Extensions.LLMAssistant.Services;

/// <summary>Keeps a path inside a root folder. One check, used by everything that takes a path from a model: it refuses a path that climbs out
/// with <c>..</c>, an absolute path that is not inside the root, names the host reserves (Windows device names, alternate data streams,
/// UNC shares), and, unlike a purely textual check, follows symbolic links and junctions, so a link inside the root that points outside it
/// cannot be used to reach what lies beyond. Whatever the root, it never gives a path in SwarmUI's own data (see <see cref="BlockedPaths"/>).</summary>
public static class PathSandbox
{
    /// <summary>Windows device names, which open a device rather than a file whatever their extension.</summary>
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>What a refusal of one of <see cref="BlockedPaths"/> says.</summary>
    private const string BlockedError = "SwarmUI's data folder is not available to tools.";

    /// <summary>The shape of a Windows short (8.3) name such as <c>BACKEN~1.FDS</c>, another spelling of a longer name.</summary>
    private static readonly Regex ShortName = new(@"^(?=[^.]{1,8}(\.|$))[^.]*~\d+(\.[^.]{0,3})?$", RegexOptions.Compiled);

    /// <summary>How path text compares on this host: names are not case-sensitive on Windows.</summary>
    private static StringComparison Comparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Resolves <paramref name="requested"/> (relative to <paramref name="root"/>, or absolute and inside it; empty means the root itself) to a full
    /// path inside the root. Returns false with the reason in <paramref name="error"/> (written for the model, never naming host paths) when it cannot, or when the path is one of <see cref="BlockedPaths"/>.</summary>
    public static bool TryResolve(string root, string requested, out string fullPath, out string error)
        => TryResolve(root, requested, BlockedPaths(root), out fullPath, out error);

    /// <summary><see cref="TryResolve(string, string, out string, out string)"/> with the refused paths given: real paths, or none for the extension's own folders.</summary>
    internal static bool TryResolve(string root, string requested, IReadOnlyList<string> blocked, out string fullPath, out string error)
    {
        try
        {
            if (!ResolveInside(root, requested, out fullPath, out error))
            {
                return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            fullPath = null;
            error = "The path cannot be followed.";
            return false;
        }
        if (IsBlocked(fullPath, blocked))
        {
            fullPath = null;
            error = BlockedError;
            return false;
        }
        return true;
    }

    /// <summary>SwarmUI's own data, which no tool path may reach whatever folder it starts from: the data folder (settings, backends and their keys, users), and the settings and backends files
    /// where those are kept elsewhere. What a model may know of it comes from core's API, for the calling user's session. Give the <paramref name="root"/> a path is resolved in, so that a folder of the users'
    /// output is not refused where the output folder is itself kept in the data folder (see <see cref="Allowing"/>).</summary>
    public static List<string> BlockedPaths(string root = null)
    {
        List<string> blocked = [];
        string backends = Program.Backends?.SaveFilePath;
        // The last is the copy of the backends file the extension's own backend migration keeps, keys and all.
        foreach (string path in new[] { Program.DataDir, Program.SettingsFilePath, backends, backends is null ? null : $"{backends}.before-anthropic-migration.bak" })
        {
            if (!string.IsNullOrWhiteSpace(path))
            {
                blocked.Add(RealPath(Path.GetFullPath(path)));
            }
        }
        string output = Program.ServerSettings?.Paths?.OutputPath;
        return root is null || string.IsNullOrWhiteSpace(output) ? blocked : Allowing(blocked, RealPath(Path.GetFullPath(root)), RealPath(Path.GetFullPath(output)));
    }

    /// <summary><paramref name="blocked"/> without what holds the output folder, when <paramref name="root"/> is inside that folder (all real paths): the users' output stays theirs wherever it is kept, and
    /// nothing beside it opens, since a path never leaves its root.</summary>
    internal static List<string> Allowing(List<string> blocked, string root, string output)
        => IsBlocked(root, [output]) ? [.. blocked.Where(entry => !IsBlocked(output, [entry]))] : blocked;

    /// <summary>Whether <paramref name="fullPath"/> (a real path) is one of <paramref name="blocked"/> or under one. Case is ignored on every host: some file systems ignore it, and refusing a look-alike costs nothing.</summary>
    public static bool IsBlocked(string fullPath, IReadOnlyList<string> blocked)
    {
        string path = TrimEnd(Path.GetFullPath(fullPath));
        foreach (string entry in blocked)
        {
            string no = TrimEnd(Path.GetFullPath(entry));
            // A drive's root keeps its separator.
            string under = Path.EndsInDirectorySeparator(no) ? no : no + Path.DirectorySeparatorChar;
            if (path.Equals(no, StringComparison.OrdinalIgnoreCase) || path.StartsWith(under, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>The checks that keep a requested path inside the root.</summary>
    private static bool ResolveInside(string root, string requested, out string fullPath, out string error)
    {
        fullPath = null;
        error = null;
        string rootFull = TrimEnd(Path.GetFullPath(root));
        requested = (requested ?? "").Trim().Replace('\\', '/');
        if (requested.Length == 0 || requested == ".")
        {
            fullPath = RealPath(rootFull);
            return Verify(rootFull, ref fullPath, out error);
        }
        if (requested.StartsWith("//", StringComparison.Ordinal))
        {
            error = "Network paths are not allowed.";
            return false;
        }
        if (requested.Contains('\0'))
        {
            error = "The path contains an invalid character.";
            return false;
        }
        bool rooted = Path.IsPathRooted(requested);
        string relative = rooted ? "" : requested;
        foreach (string segment in requested.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".")
            {
                continue;
            }
            if (segment == "..")
            {
                error = "The path may not contain '..'. Use a path inside the workspace.";
                return false;
            }
            // A drive letter opens an absolute path; any other colon names an alternate data stream (or is not valid on Windows).
            bool driveLetter = rooted && segment.Length == 2 && segment[1] == ':' && char.IsLetter(segment[0]);
            if (!driveLetter && segment.Contains(':'))
            {
                error = "The path contains an invalid character (':').";
                return false;
            }
            if (!driveLetter && !IsAcceptableName(segment, out error))
            {
                return false;
            }
        }
        string candidate;
        try
        {
            candidate = rooted ? Path.GetFullPath(requested) : Path.GetFullPath(Path.Combine(rootFull, relative));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = "The path is not valid.";
            return false;
        }
        if (!IsInside(rootFull, candidate))
        {
            error = "The path is outside the workspace.";
            return false;
        }
        // A short name would spell a folder or file in a way the checks on names do not see.
        if (OperatingSystem.IsWindows() && UsesShortName(rootFull, candidate))
        {
            error = "Short (8.3) names are not allowed. Use the full name.";
            return false;
        }
        fullPath = RealPath(candidate);
        return Verify(rootFull, ref fullPath, out error);
    }

    /// <summary>Whether <paramref name="fullPath"/> is <paramref name="root"/> or something under it, by path text alone.</summary>
    public static bool IsInside(string root, string fullPath)
    {
        string rootFull = TrimEnd(Path.GetFullPath(root));
        string path = TrimEnd(Path.GetFullPath(fullPath));
        return path.Equals(rootFull, Comparison)
            || path.StartsWith(rootFull + Path.DirectorySeparatorChar, Comparison)
            || path.StartsWith(rootFull + Path.AltDirectorySeparatorChar, Comparison);
    }

    /// <summary>The path relative to the root, with forward slashes, for showing to the model. Empty for the root itself.</summary>
    public static string Relative(string root, string fullPath)
    {
        string relative = Path.GetRelativePath(root, fullPath).Replace('\\', '/');
        return relative == "." ? "" : relative;
    }

    /// <summary>After links are followed, the path must still be inside the root's own real location.</summary>
    private static bool Verify(string rootFull, ref string fullPath, out string error)
    {
        error = null;
        string realRoot = RealPath(rootFull);
        if (!IsInside(realRoot, fullPath))
        {
            fullPath = null;
            error = "The path leads outside the workspace (through a link).";
            return false;
        }
        return true;
    }

    /// <summary>Whether <paramref name="folder"/>, a folder of the extension's own under <paramref name="root"/> (itself wherever it is kept), is reached through no link below the root. For what is deleted or written
    /// by a fixed name rather than by a path someone gave: a link standing in the folder's place would send that somewhere else.</summary>
    public static bool HasNoLinkBelow(string root, string folder)
    {
        try
        {
            string real = TrimEnd(Path.Combine(RealPath(Path.GetFullPath(root)), Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(folder))));
            return IsInside(root, folder) && RealPath(Path.GetFullPath(folder)).Equals(real, Comparison);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The most links followed for one path before it is taken to go round in a circle.</summary>
    private const int MaxLinks = 40;

    /// <summary>The path with every symbolic link and junction on the way to it replaced by what it points at, links met inside a link's target included. A part that does not exist yet
    /// (a file about to be written) is kept as it is.</summary>
    /// <exception cref="IOException">The links go round, or one leads somewhere that cannot be told.</exception>
    internal static string RealPath(string fullPath)
    {
        string current = Path.GetPathRoot(fullPath) ?? "";
        LinkedList<string> pending = new(Segments(fullPath[current.Length..]));
        int followed = 0;
        while (pending.First is not null)
        {
            string segment = pending.First.Value;
            pending.RemoveFirst();
            if (segment == ".")
            {
                continue;
            }
            // Only a link's target holds these, and they apply to where the links before them really led.
            if (segment == "..")
            {
                current = Path.GetDirectoryName(current) ?? current;
                continue;
            }
            string next = Path.Combine(current, segment);
            // Read whether or not the target exists: a link whose target is missing does not "exist", but writing through it would create the target.
            FileSystemInfo info = Directory.Exists(next) ? new DirectoryInfo(next) : new FileInfo(next);
            string target = info.LinkTarget;
            if (target is null)
            {
                current = next;
                continue;
            }
            if (++followed > MaxLinks)
            {
                throw new IOException("The path goes through too many links.");
            }
            target = PlainTarget(target);
            if (Path.IsPathFullyQualified(target))
            {
                current = Path.GetPathRoot(target);
                target = target[current.Length..];
            }
            else if (Path.IsPathRooted(target))
            {
                // From the top of the drive the link is on.
                current = Path.GetPathRoot(current);
                target = target.TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            foreach (string part in Enumerable.Reverse(Segments(target)))
            {
                pending.AddFirst(part);
            }
        }
        return TrimEnd(current);
    }

    /// <summary>The names a path is made of.</summary>
    private static string[] Segments(string path) => path.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);

    /// <summary>A link's target without the prefix Windows may store before it.</summary>
    private static string PlainTarget(string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            return target;
        }
        foreach (string prefix in new[] { @"\??\", @"\\?\" })
        {
            if (target.StartsWith(prefix, StringComparison.Ordinal))
            {
                string rest = target[prefix.Length..];
                if (rest.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase))
                {
                    return @"\\" + rest[4..];
                }
                target = rest;
                break;
            }
        }
        // A volume named by its id, or a device, says nothing about which folder it is. The prefix is usually gone by the time the target is read, which leaves these looking like a relative path.
        foreach (string unknown in new[] { "Volume{", @"GLOBALROOT\" })
        {
            if (target.StartsWith(unknown, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException("The path goes through a link that cannot be followed.");
            }
        }
        return target;
    }

    /// <summary>Whether a name under <paramref name="root"/> on the way to <paramref name="candidate"/> is a Windows short name standing for another: it has that shape, it opens something, and no entry is listed under it.</summary>
    private static bool UsesShortName(string root, string candidate)
    {
        string current = root;
        foreach (string segment in Segments(Path.GetRelativePath(root, candidate)))
        {
            string next = Path.Combine(current, segment);
            if (ShortName.IsMatch(segment) && (File.Exists(next) || Directory.Exists(next))
                && !Directory.EnumerateFileSystemEntries(current).Any(entry => Path.GetFileName(entry).Equals(segment, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
            current = next;
        }
        return false;
    }

    /// <summary>Whether one path segment is an acceptable file or folder name.</summary>
    private static bool IsAcceptableName(string name, out string error)
    {
        error = null;
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            error = "The path contains an invalid character.";
            return false;
        }
        if (OperatingSystem.IsWindows())
        {
            string stem = name.Contains('.') ? name[..name.IndexOf('.')] : name;
            if (ReservedNames.Contains(stem.TrimEnd()))
            {
                error = $"'{name}' is a reserved name.";
                return false;
            }
            if (name.EndsWith('.') || name.EndsWith(' '))
            {
                error = "A name cannot end with a dot or a space.";
                return false;
            }
        }
        return true;
    }

    /// <summary>The path without a trailing separator (a drive or filesystem root keeps its own).</summary>
    private static string TrimEnd(string path)
    {
        string trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return trimmed.Length == 0 || (OperatingSystem.IsWindows() && trimmed.Length == 2 && trimmed[1] == ':') ? path : trimmed;
    }
}
