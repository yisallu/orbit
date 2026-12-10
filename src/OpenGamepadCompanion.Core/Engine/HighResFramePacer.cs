using System.Diagnostics;
using System.Runtime.InteropServices;

namespace OpenGamepadCompanion.Core.Engine;

public sealed class HighResFramePacer : IDisposable
{
    private const uint CREATE_WAITABLE_TIMER_MANUAL_RESET = 0x00000001;
    private const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x00000002;
    private const uint TIMER_ALL_ACCESS = 0x001F0003;
    private const uint INFINITE_WAIT_TIMEOUT_MS = 250;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWaitableTimerExW(
        IntPtr lpTimerAttributes,
        string? lpTimerName,
        uint dwFlags,
        uint dwDesiredAccess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetWaitableTimer(
        IntPtr hTimer,
        ref long pDueTime,
        int lPeriod,
        IntPtr pfnCompletionRoutine,
        IntPtr lpArgToCompletionRoutine,
        bool fResume);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint uPeriod);

    private IntPtr _timer;
    private bool _usedTimeBeginPeriod;
    private bool _disposed;

    public bool IsHighResolution { get; }
    public string ModeDescription { get; }

    public HighResFramePacer()
    {
        _timer = CreateWaitableTimerExW(
            IntPtr.Zero,
            null,
            CREATE_WAITABLE_TIMER_MANUAL_RESET | CREATE_WAITABLE_TIMER_HIGH_RESOLUTION,
            TIMER_ALL_ACCESS);

        if (_timer != IntPtr.Zero)
        {
            IsHighResolution = true;
            ModeDescription = "HighResWaitableTimer";
            return;
        }

        _timer = CreateWaitableTimerExW(
            IntPtr.Zero,
            null,
            CREATE_WAITABLE_TIMER_MANUAL_RESET,
            TIMER_ALL_ACCESS);

        try
        {
            if (timeBeginPeriod(1) == 0)
                _usedTimeBeginPeriod = true;
        }
        catch
        {
            // Ignore winmm failure
        }

        IsHighResolution = false;
        ModeDescription = _timer != IntPtr.Zero
            ? (_usedTimeBeginPeriod ? "WaitableTimer+TimeBeginPeriod(1)" : "WaitableTimer")
            : (_usedTimeBeginPeriod ? "ThreadSleep+TimeBeginPeriod(1)" : "ThreadSleep");
    }

    public void WaitUntil(long deadlineTicks, bool allowMicroSpin)
    {
        double remainingSec = (deadlineTicks - Stopwatch.GetTimestamp()) / (double)Stopwatch.Frequency;
        if (remainingSec <= 0.0001)
            return;

        if (_timer != IntPtr.Zero)
        {
            // High-resolution waitable timers on Windows 10/11 wake within ~0.5ms without CPU busy-spinning.
            // Avoid burning CPU in Thread.SpinWait loops; MousePhysics integrates exact dt with sub-pixel carryover.
            double sleepSec = (!IsHighResolution && allowMicroSpin) ? remainingSec - 0.00035 : remainingSec;
            if (sleepSec > 0.0001)
            {
                long dueTime100Ns = -(long)(sleepSec * 10_000_000.0);
                uint timeoutMs = Math.Max(INFINITE_WAIT_TIMEOUT_MS, (uint)(sleepSec * 1000.0) + 100u);
                if (dueTime100Ns < 0 && SetWaitableTimer(_timer, ref dueTime100Ns, 0, IntPtr.Zero, IntPtr.Zero, false))
                {
                    WaitForSingleObject(_timer, timeoutMs);
                }
            }

            if (!IsHighResolution && allowMicroSpin)
            {
                while (Stopwatch.GetTimestamp() < deadlineTicks)
                {
                    Thread.SpinWait(16);
                }
            }
            return;
        }

        int sleepMs = (int)(remainingSec * 1000.0);
        if (sleepMs >= 1)
            Thread.Sleep(sleepMs);
        else if (allowMicroSpin)
        {
            while (Stopwatch.GetTimestamp() < deadlineTicks)
                Thread.SpinWait(16);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (_timer != IntPtr.Zero)
        {
            CloseHandle(_timer);
            _timer = IntPtr.Zero;
        }

        if (_usedTimeBeginPeriod)
        {
            try { timeEndPeriod(1); } catch { }
            _usedTimeBeginPeriod = false;
        }
    }
}
