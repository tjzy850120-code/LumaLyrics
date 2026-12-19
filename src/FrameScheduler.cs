using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Luma;

// A single outstanding wakeup keeps active frames on the playback timeline.
// Slow draws skip missed deadlines rather than queuing redraws on the UI thread.
sealed class FrameScheduler : IDisposable
{
    sealed class FrameTimer : WaitHandle
    {
        [DllImport("kernel32.dll")]
        static extern SafeWaitHandle CreateWaitableTimerExW(nint attributes, nint name, uint flags, uint access);
        [DllImport("kernel32.dll")]
        static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long due, int period, nint callback, nint arg, bool resume);

        public FrameTimer() => SafeWaitHandle = CreateWaitableTimerExW(0, 0, 2, 0x100002); // high resolution, synchronize + modify
        public bool Arm(double ms)
        {
            long due = -Math.Max(1, (long)Math.Ceiling(ms * TimeSpan.TicksPerMillisecond));
            return SetWaitableTimer(SafeWaitHandle, ref due, 0, 0, 0, false);
        }
    }

    readonly FrameTimer timer = new();
    readonly DispatcherTimer wake = new(DispatcherPriority.Render);
    readonly RegisteredWaitHandle? wait;
    readonly Action draw;
    double deadline;
    bool active, disposed;
    public bool IsEnabled => active || wake.IsEnabled;

    public FrameScheduler(Action draw)
    {
        this.draw = draw;
        wake.Tick += (_, _) => { wake.Stop(); if (!disposed) draw(); };
        var dispatcher = Dispatcher.CurrentDispatcher;
        if (!timer.SafeWaitHandle.IsInvalid)
            wait = ThreadPool.RegisterWaitForSingleObject(timer, (_, _) =>
                dispatcher.InvokeAsync(Tick, DispatcherPriority.Render), null, Timeout.Infinite, false);
    }

    void Tick()
    {
        if (!active || disposed) return;
        double now = PlayClock.Milliseconds;
        if (now < deadline) { Arm(now); return; }
        deadline += (1 + Math.Floor((now - deadline) / Reveal.FrameMs)) * Reveal.FrameMs;
        draw();
    }

    void Arm(double now)
    {
        if (wait != null && timer.Arm(deadline - now)) return;
        active = false;
        wake.Interval = TimeSpan.FromMilliseconds(Reveal.FrameMs);
        wake.Start();
    }

    public void Schedule(double delay)
    {
        if (disposed) return;
        wake.Stop();
        if (delay <= Reveal.FrameMs)
        {
            double now = PlayClock.Milliseconds;
            if (!active) deadline = now + Reveal.FrameMs;
            active = true;
            Arm(now);
            return;
        }
        active = false;
        if (!double.IsFinite(delay)) return;
        wake.Interval = TimeSpan.FromMilliseconds(Math.Min(delay, 60000));
        wake.Start();
    }

    public void Dispose()
    {
        disposed = true;
        wake.Stop();
        wait?.Unregister(null);
        timer.Dispose();
    }
}
