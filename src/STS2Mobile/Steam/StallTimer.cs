using System;

namespace STS2Mobile.Steam;

// Measures how long nothing has arrived. Call QuietMs regularly from the main
// loop: it stands still while the app is in the background, and that time must
// not count.
public class StallTimer
{
    private const int MaxStepMs = 1000;

    private long _lastCall = Environment.TickCount64;
    private long _lastActivity;
    private long _quietMs;

    // lastActivity: anything that changes whenever something arrives.
    public long QuietMs(long lastActivity)
    {
        var now = Environment.TickCount64;
        _quietMs =
            lastActivity != _lastActivity ? 0 : _quietMs + Math.Min(now - _lastCall, MaxStepMs);
        _lastActivity = lastActivity;
        _lastCall = now;
        return _quietMs;
    }
}
