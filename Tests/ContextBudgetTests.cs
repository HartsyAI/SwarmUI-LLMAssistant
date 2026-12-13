using Hartsy.Extensions.LLMAssistant.Services.Context;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

/// <summary>The window allocator: floors first, then room in priority order, so the lowest-priority slices are trimmed first.</summary>
public class ContextBudgetTests
{
    [Fact]
    public void EverythingWantedFitsWhenTheWindowIsBigEnough()
    {
        BudgetResult result = ContextBudget.Allocate(1000, [
            new SliceRequest(BudgetSlice.Instructions, 100, 100),
            new SliceRequest(BudgetSlice.RecentTurns, 300, 50),
            new SliceRequest(BudgetSlice.OlderHistory, 200, 0),
        ]);
        Assert.True(result.Fits);
        Assert.False(result.Overflow);
        Assert.Equal(600, result.Total);
        Assert.All(result.Slices, s => Assert.False(s.Trimmed));
    }

    [Fact]
    public void TheLowestPrioritySliceIsTrimmedFirst()
    {
        // 400 tokens of room (window 401, one kept back): instructions and recent turns get what they want; older history takes the cut.
        BudgetResult result = ContextBudget.Allocate(401, [
            new SliceRequest(BudgetSlice.Instructions, 100, 100),
            new SliceRequest(BudgetSlice.RecentTurns, 200, 50),
            new SliceRequest(BudgetSlice.OlderHistory, 300, 0),
        ]);
        Assert.True(result.Fits);
        Assert.Equal(100, Granted(result, BudgetSlice.Instructions));
        Assert.Equal(200, Granted(result, BudgetSlice.RecentTurns));
        Assert.Equal(100, Granted(result, BudgetSlice.OlderHistory));
        Assert.True(Trimmed(result, BudgetSlice.OlderHistory));
        Assert.False(Trimmed(result, BudgetSlice.RecentTurns));
    }

    [Fact]
    public void AFloorIsNeverTrimmedBelowItsSize()
    {
        // Window 400 leaves 399. Documents need 100 at least; recent turns take the rest of the room first, but the documents keep their floor.
        BudgetResult result = ContextBudget.Allocate(400, [
            new SliceRequest(BudgetSlice.RecentTurns, 500, 0),
            new SliceRequest(BudgetSlice.Documents, 300, 100),
        ]);
        Assert.True(result.Fits);
        Assert.Equal(100, Granted(result, BudgetSlice.Documents));
        Assert.Equal(299, Granted(result, BudgetSlice.RecentTurns));
    }

    [Fact]
    public void ReservedOutputIsKeptBeforeAnythingElse()
    {
        BudgetResult result = ContextBudget.Allocate(500, [
            new SliceRequest(BudgetSlice.OlderHistory, 800, 0),
            new SliceRequest(BudgetSlice.ReservedOutput, 200, 200),
        ]);
        Assert.Equal(200, Granted(result, BudgetSlice.ReservedOutput));
        Assert.Equal(299, Granted(result, BudgetSlice.OlderHistory));
    }

    [Fact]
    public void FloorsThatDoNotFitOverflowAndDoNotFit()
    {
        BudgetResult result = ContextBudget.Allocate(100, [
            new SliceRequest(BudgetSlice.Instructions, 90, 90),
            new SliceRequest(BudgetSlice.ToolDefinitions, 40, 40),
        ]);
        Assert.True(result.Overflow);
        Assert.False(result.Fits);
    }

    [Fact]
    public void AnUnknownWindowGrantsOnlyTheFloorsAndNeverFits()
    {
        BudgetResult result = ContextBudget.Allocate(0, [new SliceRequest(BudgetSlice.OlderHistory, 500, 0), new SliceRequest(BudgetSlice.Instructions, 50, 20)]);
        Assert.False(result.Fits);
        Assert.False(result.Overflow);
        Assert.Equal(20, Granted(result, BudgetSlice.Instructions));
        Assert.Equal(0, Granted(result, BudgetSlice.OlderHistory));
    }

    [Fact]
    public void AFloorAboveItsWantedSizeIsTakenAsTheWantedSize()
    {
        BudgetResult result = ContextBudget.Allocate(1000, [new SliceRequest(BudgetSlice.Documents, 10, 50)]);
        Assert.Equal(10, Granted(result, BudgetSlice.Documents));
    }

    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(0, 1, false)]
    [InlineData(10, 9, true)]
    [InlineData(10, 10, false)]
    [InlineData(10, 11, false)]
    [InlineData(-5, 1, false)]
    public void FixedFitsIsStrictlyUnderAKnownWindow(int window, int fixedTokens, bool expected)
    {
        Assert.Equal(expected, ContextBudget.FixedFits(window, fixedTokens));
    }

    /// <summary>The allocator's fit rule agrees with the check <c>CompactionDue</c> made before it was routed through <see cref="ContextBudget.FixedFits"/>.</summary>
    [Fact]
    public void FixedFitsMatchesTheCheckItReplaced()
    {
        for (int window = 0; window <= 40; window++)
        {
            for (int fixedTokens = 0; fixedTokens <= 45; fixedTokens++)
            {
                bool before = window > 0 && fixedTokens < window;
                Assert.Equal(before, ContextBudget.FixedFits(window, fixedTokens));
            }
        }
    }

    [Fact]
    public void ADuplicatedSliceCountsOnceWithItsLargerClaimAndItsOwnFloor()
    {
        BudgetResult result = ContextBudget.Allocate(1000, [
            new SliceRequest(BudgetSlice.Documents, 300, 0),
            new SliceRequest(BudgetSlice.Documents, 100, 80),
        ]);
        Assert.Single(result.Slices);
        Assert.Equal(300, Granted(result, BudgetSlice.Documents));
    }

    private static long Granted(BudgetResult result, BudgetSlice slice) => result.Slices.Single(s => s.Slice == slice).Granted;

    private static bool Trimmed(BudgetResult result, BudgetSlice slice) => result.Slices.Single(s => s.Slice == slice).Trimmed;
}
