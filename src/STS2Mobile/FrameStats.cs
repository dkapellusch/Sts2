using System;

namespace STS2Mobile;

// Frame times of one stretch of play.
public class FrameStats
{
    public const double SlowMs = 100;
    private const double DroppedMs = 34; // under 30 per second

    private int _frames;
    private int _dropped;
    private int _slow;
    private double _totalMs;
    private double _worstMs;
    private double _compileMs;

    public void Add(double frameMs, double compileMs)
    {
        _frames++;
        _totalMs += frameMs;
        _compileMs += compileMs;
        _worstMs = Math.Max(_worstMs, frameMs);
        if (frameMs >= DroppedMs)
            _dropped++;
        if (frameMs >= SlowMs)
            _slow++;
    }

    public void Reset()
    {
        _frames = _dropped = _slow = 0;
        _totalMs = _worstMs = _compileMs = 0;
    }

    public override string ToString() =>
        $"{_frames} frames, average {(_frames == 0 ? 0 : _totalMs / _frames):F1} ms, "
        + $"{_dropped} over {DroppedMs:F0} ms, {_slow} over {SlowMs:F0} ms, worst {_worstMs:F0} ms, "
        + $"compiling {_compileMs:F0} ms";
}
