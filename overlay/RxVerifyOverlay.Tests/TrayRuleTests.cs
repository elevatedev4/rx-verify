using RxVerifyOverlay.Integrated;
using Xunit;

namespace RxVerifyOverlay.Tests;

/// <summary>
/// Unit tests for TrayRule (Integrated/TrayRule.cs): when PioneerRx is not
/// open, Rx Verify goes to the system tray (Will, HQ MSG#1839). Covers the
/// transitions: startup, steady state, the Pioneer-gone edge, a short
/// restart gap, and coming back. Synthetic booleans only.
/// </summary>
public class TrayRuleTests
{
    /// <summary>Feeds a sequence of probes and returns every decision, so a test can assert how many times it fired.</summary>
    private static List<TrayDecision> Run(TrayState start, params bool[] pioneerExistsSequence)
    {
        var decisions = new List<TrayDecision>();
        var state = start;
        foreach (var exists in pioneerExistsSequence)
        {
            var decision = TrayRule.Decide(state, exists);
            decisions.Add(decision);
            state = decision.NewState;
        }
        return decisions;
    }

    [Fact]
    public void StartupWithPioneerClosedEntersTheTrayImmediately()
    {
        var decision = TrayRule.Decide(TrayState.Initial, pioneerExists: false);

        Assert.True(decision.EnterTray);
        Assert.False(decision.ExitTray);
        Assert.True(decision.NewState.InTray);
    }

    [Fact]
    public void StartupWithPioneerOpenDoesNothing()
    {
        var decision = TrayRule.Decide(TrayState.Initial, pioneerExists: true);

        Assert.False(decision.EnterTray);
        Assert.False(decision.ExitTray);
        Assert.False(decision.NewState.InTray);
        Assert.Equal(PioneerPhase.Present, decision.NewState.Phase);
    }

    [Fact]
    public void EnteringTheTrayHappensOnceNotEveryTick()
    {
        var decisions = Run(TrayState.Initial, false, false, false, false, false, false, false, false, false, false);

        Assert.Equal(1, decisions.Count(d => d.EnterTray));
        Assert.Equal(0, decisions.Count(d => d.ExitTray));
        Assert.True(decisions[0].EnterTray);
    }

    [Fact]
    public void WindowOpenedFromTheTrayIsNotReHiddenByLaterTicks()
    {
        // After the single Enter, every further "still closed" probe is
        // silent, so the controller never touches a window the user opened.
        var afterEnter = TrayRule.Decide(TrayState.Initial, pioneerExists: false).NewState;

        var decisions = Run(afterEnter, false, false, false, false, false);

        Assert.All(decisions, d => Assert.False(d.EnterTray));
        Assert.All(decisions, d => Assert.False(d.ExitTray));
        Assert.All(decisions, d => Assert.True(d.NewState.InTray));
    }

    [Fact]
    public void PioneerGoingAwayEntersTheTrayOnceAfterTheDebounce()
    {
        var present = TrayRule.Decide(TrayState.Initial, pioneerExists: true).NewState;
        var sequence = Enumerable.Repeat(false, TrayRule.GoneDebounceProbes + 6).ToArray();

        var decisions = Run(present, sequence);

        Assert.Equal(1, decisions.Count(d => d.EnterTray));
        // Not on any probe before the debounce is satisfied.
        Assert.All(decisions.Take(TrayRule.GoneDebounceProbes - 1), d => Assert.False(d.EnterTray));
        Assert.True(decisions[TrayRule.GoneDebounceProbes - 1].EnterTray);
    }

    [Fact]
    public void ShortPioneerGapUnderTheDebounceNeverEntersTheTray()
    {
        // PioneerRx restart: gone for fewer probes than the debounce, then back.
        var present = TrayRule.Decide(TrayState.Initial, pioneerExists: true).NewState;
        var sequence = Enumerable.Repeat(false, TrayRule.GoneDebounceProbes - 1).Append(true).ToArray();

        var decisions = Run(present, sequence);

        Assert.All(decisions, d => Assert.False(d.EnterTray));
        Assert.All(decisions, d => Assert.False(d.ExitTray));
        Assert.False(decisions[^1].NewState.InTray);
    }

    [Fact]
    public void RepeatedShortGapsDoNotAccumulateTowardTheDebounce()
    {
        // gone, gone, back, gone, gone, back ... the counter resets each time.
        var present = TrayRule.Decide(TrayState.Initial, pioneerExists: true).NewState;
        var pattern = new[] { false, false, true, false, false, true, false, false, true };

        var decisions = Run(present, pattern);

        Assert.All(decisions, d => Assert.False(d.EnterTray));
    }

    [Fact]
    public void PioneerComingBackExitsTheTrayOnceAndImmediately()
    {
        var inTray = TrayRule.Decide(TrayState.Initial, pioneerExists: false).NewState;

        var decisions = Run(inTray, true, true, true);

        Assert.True(decisions[0].ExitTray);
        Assert.False(decisions[0].NewState.InTray);
        Assert.Equal(1, decisions.Count(d => d.ExitTray));
        Assert.All(decisions, d => Assert.False(d.EnterTray));
    }

    [Fact]
    public void PioneerOpenAndStayingOpenIsSilent()
    {
        var present = TrayRule.Decide(TrayState.Initial, pioneerExists: true).NewState;

        var decisions = Run(present, true, true, true, true);

        Assert.All(decisions, d => Assert.False(d.EnterTray));
        Assert.All(decisions, d => Assert.False(d.ExitTray));
    }

    [Fact]
    public void FullCycleClosedOpenClosedEntersExitsEntersExactlyOnceEach()
    {
        var gone = Enumerable.Repeat(false, TrayRule.GoneDebounceProbes + 2);
        var sequence = new[] { false, false }.Concat(new[] { true, true }).Concat(gone).ToArray();

        var decisions = Run(TrayState.Initial, sequence);

        Assert.Equal(2, decisions.Count(d => d.EnterTray));
        Assert.Equal(1, decisions.Count(d => d.ExitTray));
    }

    [Fact]
    public void EnterAndExitAreNeverRaisedTogether()
    {
        var sequence = new[] { false, true, false, false, false, false, false, true, true, false };

        var decisions = Run(TrayState.Initial, sequence);

        Assert.All(decisions, d => Assert.False(d.EnterTray && d.ExitTray));
    }
}
