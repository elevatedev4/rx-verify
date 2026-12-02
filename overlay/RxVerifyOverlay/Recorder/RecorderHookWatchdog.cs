namespace RxVerifyOverlay.Recorder;

/// <summary>
/// Notices that Windows silently removed the low-level mouse hook (it does that when a callback takes too
/// long). Called every couple of seconds with the cursor position and the number of mouse messages the hook
/// has seen so far: a cursor that keeps moving while that number does not change means the hook is gone.
/// It needs two such checks in a row, and reports only once. Pure (unit tested).
/// </summary>
public sealed class RecorderHookWatchdog
{
    public const int ChecksNeeded = 2;

    private int _lastX, _lastY;
    private long _lastCount = -1;
    private int _strikes;
    private bool _reported;

    /// <summary>True exactly once, when the hook looks dead.</summary>
    public bool Check(int cursorX, int cursorY, long mouseMessagesSeen)
    {
        if (_lastCount < 0)
        {
            _lastX = cursorX; _lastY = cursorY; _lastCount = mouseMessagesSeen;
            return false;
        }

        var moved = cursorX != _lastX || cursorY != _lastY;
        var silent = mouseMessagesSeen == _lastCount;
        _strikes = moved && silent ? _strikes + 1 : 0;
        _lastX = cursorX; _lastY = cursorY; _lastCount = mouseMessagesSeen;

        if (_strikes >= ChecksNeeded && !_reported)
        {
            _reported = true;
            return true;
        }
        return false;
    }
}
