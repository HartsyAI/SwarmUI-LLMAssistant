namespace Hartsy.Extensions.LLMAssistant.Services.Context;

/// <summary>The parts of a request that compete for a model's window, highest priority first. When the request is over budget the allocator trims the
/// lowest-priority slices first, and never below a slice's floor.</summary>
public enum BudgetSlice
{
    /// <summary>Room kept back for the model's reply.</summary>
    ReservedOutput,
    /// <summary>The system prompt's fixed parts: the instructions and the code-mode preamble.</summary>
    Instructions,
    /// <summary>The offered tools' definitions.</summary>
    ToolDefinitions,
    /// <summary>Per-thread working memory (survives compaction). Reserved for the working-memory phase.</summary>
    WorkingMemory,
    /// <summary>Project instructions (AGENTS.md and its local companion).</summary>
    ProjectInstructions,
    /// <summary>The newest messages, down to the profile's keep-recent floor.</summary>
    RecentTurns,
    /// <summary>Recalled long-term memory notes.</summary>
    MemoryNotes,
    /// <summary>The skills index.</summary>
    SkillsIndex,
    /// <summary>Attached document text.</summary>
    Documents,
    /// <summary>Older history that a summary would otherwise stand in for.</summary>
    OlderHistory,
}

/// <summary>One slice's claim on the window: the room it would like (<paramref name="Wanted"/>) and the least it can be given (<paramref name="Floor"/>).
/// A floor above the wanted size is taken as the wanted size.</summary>
public sealed record SliceRequest(BudgetSlice Slice, long Wanted, long Floor);

/// <summary>What one slice was given, and whether it got less than it wanted.</summary>
public sealed record SliceResult(BudgetSlice Slice, long Wanted, long Granted)
{
    /// <summary>Whether the slice got less than it asked for.</summary>
    public bool Trimmed => Granted < Wanted;
}

/// <summary>The outcome of fitting the slices into a window.</summary>
/// <param name="Window">The window in tokens, or 0 when unknown.</param>
/// <param name="Total">The tokens granted in all.</param>
/// <param name="Fits">Whether everything fits and leaves at least one token for the reply: <c>Total &lt; Window</c>. False when the window is unknown.</param>
/// <param name="Overflow">Whether the floors alone do not fit. Trimming cannot help: the caller must compact, or refuse the request.</param>
/// <param name="Slices">Each slice in priority order.</param>
public sealed record BudgetResult(long Window, long Total, bool Fits, bool Overflow, IReadOnlyList<SliceResult> Slices);

/// <summary>Divides a model's window among the parts of a request. Pure: it reads sizes and returns grants, and writes nothing.
/// <para>Each slice is first given its floor, in priority order. Whatever room is left goes to the wanted sizes, again in priority order, so a
/// lower-priority slice is the last to get room and the first to be trimmed. Room for the reply is kept back by the reserved-output slice, and a
/// request must stay strictly under the window (<see cref="BudgetResult.Fits"/>).</para></summary>
public static class ContextBudget
{
    /// <summary>Fits the requests into <paramref name="window"/> tokens. An unknown window (0 or less) grants nothing extra and never fits.</summary>
    public static BudgetResult Allocate(long window, IEnumerable<SliceRequest> requests)
    {
        // Priority order is the enum order. A slice named twice counts once, with its larger claim.
        // The larger claim is taken whole, so its floor stays with its wanted size.
        List<SliceRequest> ordered = requests
            .GroupBy(r => r.Slice)
            .Select(g => g.OrderByDescending(r => Math.Max(0, r.Wanted)).ThenByDescending(r => Math.Max(0, r.Floor)).First())
            .Select(r => new SliceRequest(r.Slice, Math.Max(0, r.Wanted), Math.Max(0, r.Floor)))
            .OrderBy(r => r.Slice)
            .ToList();
        List<SliceResult> results = ordered.Select(r => new SliceResult(r.Slice, r.Wanted, Math.Min(r.Floor, r.Wanted))).ToList();

        if (window <= 0)
        {
            return new BudgetResult(0, results.Sum(r => r.Granted), false, false, results);
        }

        // One token is kept back so the reply always has room: a request is strictly smaller than the window.
        long limit = window - 1;
        long floors = results.Sum(r => r.Granted);
        if (floors > limit)
        {
            return new BudgetResult(window, floors, false, true, results);
        }

        long spare = limit - floors;
        for (int i = 0; i < results.Count; i++)
        {
            SliceResult r = results[i];
            long extra = Math.Min(spare, r.Wanted - r.Granted);
            results[i] = r with { Granted = r.Granted + extra };
            spare -= extra;
        }
        long total = results.Sum(r => r.Granted);
        return new BudgetResult(window, total, total < window, false, results);
    }

    /// <summary>How many of the newest messages fit in <paramref name="budget"/> tokens, given each message's size, oldest first. The newest
    /// <paramref name="mustKeep"/> messages are kept whatever they cost; older ones are kept while the total still fits, and the first one that does not
    /// fit ends the count, so a trimmed history is always a contiguous run of the newest messages. Returns the count to keep from the end.</summary>
    public static int KeepNewest(IReadOnlyList<long> sizes, long budget, int mustKeep)
    {
        int count = Math.Min(Math.Max(0, mustKeep), sizes.Count);
        long used = 0;
        for (int i = sizes.Count - count; i < sizes.Count; i++)
        {
            used += Math.Max(0, sizes[i]);
        }
        for (int i = sizes.Count - count - 1; i >= 0; i--)
        {
            long next = used + Math.Max(0, sizes[i]);
            if (next > budget)
            {
                break;
            }
            used = next;
            count++;
        }
        return count;
    }

    /// <summary>Whether a fixed part of the prompt (instructions and tools) leaves room in the window, so that a summary of the conversation could make
    /// the request fit. Same rule as the allocator: strictly under the window, and an unknown window never fits.</summary>
    public static bool FixedFits(long window, long fixedTokens) => window > 0 && fixedTokens < window;
}
