using RxVerifyOverlay.Uia;
using Xunit;

namespace RxVerifyOverlay.Tests;

/// <summary>
/// Unit tests for the small pure helpers behind the check-speed work
/// (Will, MSG#1850): thin-read retry policy, screen identity / change
/// detection, WinEvent filtering, event throttle, attach memo. Synthetic
/// values only.
/// </summary>
public class ThinReadRetryPolicyTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void Retries_ThinReadsUpToTheLimit(int retriesSoFar)
    {
        Assert.True(ThinReadRetryPolicy.ShouldRetry(ThinReadKind.TooSparse, retriesSoFar));
        Assert.True(ThinReadRetryPolicy.ShouldRetry(ThinReadKind.ReadError, retriesSoFar));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(100)]
    public void NeverRetriesPastTheLimit(int retriesSoFar)
    {
        Assert.False(ThinReadRetryPolicy.ShouldRetry(ThinReadKind.TooSparse, retriesSoFar));
        Assert.False(ThinReadRetryPolicy.ShouldRetry(ThinReadKind.ReadError, retriesSoFar));
    }

    [Fact]
    public void NeverRetriesAUsableRead()
    {
        Assert.False(ThinReadRetryPolicy.ShouldRetry(ThinReadKind.None, 0));
    }

    [Fact]
    public void NegativeCounterDoesNotRetry()
    {
        Assert.False(ThinReadRetryPolicy.ShouldRetry(ThinReadKind.TooSparse, -1));
    }

    [Fact]
    public void LimitsMatchTheBrief()
    {
        Assert.Equal(3, ThinReadRetryPolicy.MaxRetries);
        Assert.Equal(150, ThinReadRetryPolicy.DelayMs);
    }

    [Fact]
    public void ChainTerminatesAfterMaxRetries()
    {
        var retries = 0;
        while (ThinReadRetryPolicy.ShouldRetry(ThinReadKind.TooSparse, retries))
        {
            retries++;
            Assert.True(retries <= ThinReadRetryPolicy.MaxRetries);
        }

        Assert.Equal(ThinReadRetryPolicy.MaxRetries, retries);
    }

    [Fact]
    public void SameScreen_WhenRxAndScreenUnchanged()
    {
        Assert.True(ThinReadRetryPolicy.IsSameScreen("1001", "Pre-Check Rx", true, "1001", "Pre-Check Rx"));
    }

    [Fact]
    public void NotSameScreen_WhenRxChanged()
    {
        Assert.False(ThinReadRetryPolicy.IsSameScreen("1001", "Pre-Check Rx", true, "1002", "Pre-Check Rx"));
    }

    [Fact]
    public void NotSameScreen_WhenScreenNameChanged()
    {
        Assert.False(ThinReadRetryPolicy.IsSameScreen("1001", "Pre-Check Rx", true, "1001", "Edit Rx"));
    }

    [Fact]
    public void NotSameScreen_WhenWindowGoneOrNoRxAtRead()
    {
        Assert.False(ThinReadRetryPolicy.IsSameScreen("1001", "Pre-Check Rx", false, null, null));
        Assert.False(ThinReadRetryPolicy.IsSameScreen(null, "Pre-Check Rx", true, null, "Pre-Check Rx"));
    }
}

public class ScreenIdentityTests
{
    [Theory]
    [InlineData("Pre-Check Rx - 1001 - Synthetic, Pat", "Pre-Check Rx")]
    [InlineData("Edit Rx - 1001", "Edit Rx")]
    [InlineData("  Order Entry  - x", "Order Entry")]
    [InlineData("Home", "Home")]
    public void ExtractsTheTextBeforeTheFirstSeparator(string title, string expected)
    {
        Assert.Equal(expected, ScreenIdentity.ExtractScreenName(title));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(" - 1001")]
    public void BlankTitlesGiveNoScreenName(string? title)
    {
        Assert.Null(ScreenIdentity.ExtractScreenName(title));
    }

    [Fact]
    public void SameScreen_IgnoresCaseAndPadding()
    {
        Assert.True(ScreenIdentity.SameScreen("Pre-Check Rx", " pre-check rx "));
        Assert.True(ScreenIdentity.SameScreen(null, null));
        Assert.False(ScreenIdentity.SameScreen("Pre-Check Rx", "Edit Rx"));
        Assert.False(ScreenIdentity.SameScreen("Pre-Check Rx", null));
    }

    [Fact]
    public void IsStale_WhenScreenDiffers()
    {
        Assert.True(ScreenIdentity.IsStale("Edit Rx", "Pre-Check Rx"));
    }

    [Fact]
    public void IsNotStale_WhenScreenMatches()
    {
        Assert.False(ScreenIdentity.IsStale("Pre-Check Rx", "pre-check rx"));
    }

    [Fact]
    public void IsNotStale_WhenBothNull()
    {
        Assert.False(ScreenIdentity.IsStale(null, null));
    }

    [Fact]
    public void IsStale_WhenCurrentKnownButNothingVerified_OrViceVersa()
    {
        Assert.True(ScreenIdentity.IsStale("Pre-Check Rx", null));
        Assert.True(ScreenIdentity.IsStale(null, "Pre-Check Rx"));
    }

    [Fact]
    public void NeedsRefresh_WhenWindowJustAppeared()
    {
        Assert.True(ScreenIdentity.NeedsRefresh(false, null, null, "1001", "Pre-Check Rx"));
    }

    [Fact]
    public void NeedsRefresh_WhenRxNumberChanged()
    {
        Assert.True(ScreenIdentity.NeedsRefresh(true, "1001", "Pre-Check Rx", "1002", "Pre-Check Rx"));
    }

    [Fact]
    public void NeedsRefresh_WhenOnlyTheScreenNameChanged()
    {
        // Same Rx, Pre-Check -> Edit: the boxes for the old screen must go and a fresh check must run.
        Assert.True(ScreenIdentity.NeedsRefresh(true, "1001", "Pre-Check Rx", "1001", "Edit Rx"));
    }

    [Fact]
    public void DoesNotNeedRefresh_WhenNothingChanged()
    {
        Assert.False(ScreenIdentity.NeedsRefresh(true, "1001", "Pre-Check Rx", "1001", "Pre-Check Rx"));
        Assert.False(ScreenIdentity.NeedsRefresh(true, "1001", "Pre-Check Rx", "1001", "PRE-CHECK RX"));
    }
}

public class WinEventFilterTests
{
    private const int Window = WinEventFilter.ObjidWindow;
    private const int Self = WinEventFilter.ChildidSelf;

    [Fact]
    public void ClassifiesTheFourEventsAndNothingElse()
    {
        Assert.Equal(WinEventKind.NameChange, WinEventFilter.Classify(0x800C));
        Assert.Equal(WinEventKind.Destroy, WinEventFilter.Classify(0x8001));
        Assert.Equal(WinEventKind.Hide, WinEventFilter.Classify(0x8003));
        Assert.Equal(WinEventKind.Foreground, WinEventFilter.Classify(0x0003));
        Assert.Equal(WinEventKind.Other, WinEventFilter.Classify(0x8002));
        Assert.Equal(WinEventKind.Other, WinEventFilter.Classify(0));
    }

    [Fact]
    public void NullWindowNeverReacts()
    {
        foreach (var kind in new[] { WinEventKind.NameChange, WinEventKind.Destroy, WinEventKind.Hide, WinEventKind.Foreground })
        {
            Assert.False(WinEventFilter.ShouldReact(kind, Window, Self, true, true, true, true));
        }
    }

    [Fact]
    public void NameChange_KeepsItsOldBehavior_WindowLevelAnyProcess()
    {
        Assert.True(WinEventFilter.ShouldReact(WinEventKind.NameChange, Window, Self, false, false, false, false));
        Assert.False(WinEventFilter.ShouldReact(WinEventKind.NameChange, 5, Self, false, true, true, true));  // a control's name
        Assert.False(WinEventFilter.ShouldReact(WinEventKind.NameChange, Window, 3, false, true, true, true)); // a child element
    }

    [Theory]
    [InlineData(WinEventKind.Destroy)]
    [InlineData(WinEventKind.Hide)]
    public void DestroyAndHide_ReactOnlyToTheTrackedRxWindow(WinEventKind kind)
    {
        Assert.True(WinEventFilter.ShouldReact(kind, Window, Self, false, true, true, true));
        // Another PioneerRx window (menu, tooltip) and any other app's window: ignored.
        Assert.False(WinEventFilter.ShouldReact(kind, Window, Self, false, true, false, true));
        Assert.False(WinEventFilter.ShouldReact(kind, Window, Self, false, false, false, true));
        Assert.False(WinEventFilter.ShouldReact(kind, Window, Self, false, false, false, false));
    }

    [Theory]
    [InlineData(WinEventKind.Destroy)]
    [InlineData(WinEventKind.Hide)]
    public void DestroyAndHide_IgnoreControlLevelEvents(WinEventKind kind)
    {
        Assert.False(WinEventFilter.ShouldReact(kind, 4, Self, false, true, true, true));
        Assert.False(WinEventFilter.ShouldReact(kind, Window, 7, false, true, true, true));
    }

    [Fact]
    public void Foreground_ReactsWhenAnotherPioneerWindowTakesFocus()
    {
        Assert.True(WinEventFilter.ShouldReact(WinEventKind.Foreground, Window, Self, false, true, false, true));
        Assert.True(WinEventFilter.ShouldReact(WinEventKind.Foreground, Window, Self, false, true, false, false));
    }

    [Fact]
    public void Foreground_ReactsWhenAnotherAppTakesFocusWhileAnRxWindowIsTracked()
    {
        Assert.True(WinEventFilter.ShouldReact(WinEventKind.Foreground, Window, Self, false, false, false, true));
    }

    [Fact]
    public void Foreground_IgnoresOtherAppsWhenNothingIsTracked()
    {
        Assert.False(WinEventFilter.ShouldReact(WinEventKind.Foreground, Window, Self, false, false, false, false));
    }

    [Fact]
    public void Foreground_IgnoresFocusReturningToTheTrackedWindow()
    {
        Assert.False(WinEventFilter.ShouldReact(WinEventKind.Foreground, Window, Self, false, true, true, true));
    }

    [Fact]
    public void OtherKindsNeverReact()
    {
        Assert.False(WinEventFilter.ShouldReact(WinEventKind.Other, Window, Self, false, true, true, true));
    }
}

public class EventThrottleTests
{
    [Fact]
    public void FirstEventAlwaysRuns()
    {
        Assert.True(EventThrottle.ShouldRunNow(null, 1000));
    }

    [Fact]
    public void EventInsideTheGapIsSkipped()
    {
        Assert.False(EventThrottle.ShouldRunNow(1000, 1000));
        Assert.False(EventThrottle.ShouldRunNow(1000, 1000 + EventThrottle.MinGapMs - 1));
    }

    [Fact]
    public void EventAtOrAfterTheGapRuns()
    {
        Assert.True(EventThrottle.ShouldRunNow(1000, 1000 + EventThrottle.MinGapMs));
        Assert.True(EventThrottle.ShouldRunNow(1000, 5000));
    }

    [Fact]
    public void ClockGoingBackwardsRuns()
    {
        Assert.True(EventThrottle.ShouldRunNow(5000, 100));
    }

    [Theory]
    [InlineData(1000, 1000, 30)]   // swallowed at once: wait the whole gap
    [InlineData(1000, 1010, 20)]
    [InlineData(1000, 1029, 1)]    // almost there: never zero
    public void TrailingCheck_LandsWhenTheGapHasPassed(long last, long now, long expectedDelay)
    {
        Assert.Equal(expectedDelay, EventThrottle.TrailingDelayMs(last, now));
        // ...and at that moment the throttle lets it through.
        Assert.True(EventThrottle.ShouldRunNow(last, now + expectedDelay));
    }

    [Fact]
    public void TrailingDelay_IsAlwaysWithinOneAndTheGap()
    {
        Assert.Equal(1, EventThrottle.TrailingDelayMs(null, 100));
        Assert.Equal(1, EventThrottle.TrailingDelayMs(5000, 100));    // clock went backwards
        Assert.Equal(1, EventThrottle.TrailingDelayMs(1000, 9000));   // gap long past
        Assert.Equal(EventThrottle.MinGapMs, EventThrottle.TrailingDelayMs(1000, 1000));
    }
}

public class AttachMemoPolicyTests
{
    [Fact]
    public void ReusesAFreshMemo()
    {
        Assert.True(AttachMemoPolicy.CanReuse(true, 1000, 1002, AttachMemoPolicy.MaxReuseAgeMs));
        Assert.True(AttachMemoPolicy.CanReuse(true, 1000, 1000, AttachMemoPolicy.MaxReuseAgeMs));
        Assert.True(AttachMemoPolicy.CanReuse(true, 1000, 1000 + AttachMemoPolicy.MaxReuseAgeMs, AttachMemoPolicy.MaxReuseAgeMs));
    }

    [Fact]
    public void DoesNotReuseAnOldMemo()
    {
        Assert.False(AttachMemoPolicy.CanReuse(true, 1000, 1000 + AttachMemoPolicy.MaxReuseAgeMs + 1, AttachMemoPolicy.MaxReuseAgeMs));
        Assert.False(AttachMemoPolicy.CanReuse(true, 1000, 1250, AttachMemoPolicy.MaxReuseAgeMs));
    }

    [Fact]
    public void DoesNotReuseWithoutAMemo()
    {
        Assert.False(AttachMemoPolicy.CanReuse(false, 1000, 1001, AttachMemoPolicy.MaxReuseAgeMs));
    }

    [Fact]
    public void ZeroOrNegativeMaxAgeNeverReuses()
    {
        // The default for every caller that has not opted in: always attach fresh.
        Assert.False(AttachMemoPolicy.CanReuse(true, 1000, 1000, 0));
        Assert.False(AttachMemoPolicy.CanReuse(true, 1000, 1000, -5));
    }

    [Fact]
    public void ClockGoingBackwardsDoesNotReuse()
    {
        Assert.False(AttachMemoPolicy.CanReuse(true, 5000, 100, AttachMemoPolicy.MaxReuseAgeMs));
    }
}
