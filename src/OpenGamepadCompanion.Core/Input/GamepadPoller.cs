using OpenGamepadCompanion.Core.Models;

namespace OpenGamepadCompanion.Core.Input;

public readonly record struct StickVector(float X, float Y)
{
    public float Magnitude => MathF.Sqrt(X * X + Y * Y);
    public static StickVector Zero => new(0f, 0f);
}

public sealed class NormalizedPadState
{
    public bool IsConnected { get; set; }
    public int ConnectedCount { get; set; }
    public ushort RawButtons { get; set; }
    public float LeftTrigger { get; set; }
    public float RightTrigger { get; set; }
    public bool LeftTriggerDigital { get; set; }
    public bool RightTriggerDigital { get; set; }
    public StickVector LeftStick { get; set; }
    public StickVector RightStick { get; set; }

    public bool IsControlDown(PadControl control) => control switch
    {
        PadControl.A => (RawButtons & XInputButtons.A) != 0,
        PadControl.B => (RawButtons & XInputButtons.B) != 0,
        PadControl.X => (RawButtons & XInputButtons.X) != 0,
        PadControl.Y => (RawButtons & XInputButtons.Y) != 0,
        PadControl.DPadUp => (RawButtons & XInputButtons.DPadUp) != 0,
        PadControl.DPadDown => (RawButtons & XInputButtons.DPadDown) != 0,
        PadControl.DPadLeft => (RawButtons & XInputButtons.DPadLeft) != 0,
        PadControl.DPadRight => (RawButtons & XInputButtons.DPadRight) != 0,
        PadControl.LeftShoulder => (RawButtons & XInputButtons.LeftShoulder) != 0,
        PadControl.RightShoulder => (RawButtons & XInputButtons.RightShoulder) != 0,
        PadControl.LeftThumb => (RawButtons & XInputButtons.LeftThumb) != 0,
        PadControl.RightThumb => (RawButtons & XInputButtons.RightThumb) != 0,
        PadControl.Start => (RawButtons & XInputButtons.Start) != 0,
        PadControl.BackButton => (RawButtons & XInputButtons.Back) != 0,
        PadControl.Guide => (RawButtons & XInputButtons.Guide) != 0,
        PadControl.LeftTrigger => LeftTriggerDigital,
        PadControl.RightTrigger => RightTriggerDigital,
        _ => false
    };

    public NormalizedPadState Clone() => (NormalizedPadState)MemberwiseClone();
}

public interface IGamepadPoller
{
    NormalizedPadState Poll(int leftDeadZone, int rightDeadZone);
    void TurnOffControllers();
    void RequestRescan() { }
}

public sealed class XInputGamepadPoller : IGamepadPoller, IDisposable
{
    public delegate bool TryGetStateFunc(uint userIndex, out XInputState state);

    private const byte TriggerPressThreshold = 45;
    private const byte TriggerReleaseThreshold = 30;
    private const int DisconnectGraceTicks = 4;
    // Empty-slot XInputGetState queries can stall 30-500ms on Windows PnP/Bluetooth stacks.
    // All empty-slot discovery runs exclusively on a background probe thread so EngineLoop never stalls!
    private const int StaggeredProbeIntervalMs = 5000;
    private const int IdleProbeIntervalMs = 1000;
    private const long RescanDebounceMs = 250;

    private static readonly NormalizedPadState DisconnectedState = new() { IsConnected = false };
    private static readonly NormalizedPadState GraceState = new() { IsConnected = true, ConnectedCount = 0 };

    private readonly TryGetStateFunc _tryGetState;
    private readonly AutoResetEvent _probeWakeEvent = new(false);
    private readonly CancellationTokenSource _cts = new();
    private readonly Thread _probeThread;

    private bool _prevLeftTriggerDigital;
    private bool _prevRightTriggerDigital;
    private readonly bool[] _slotConnected = new bool[4];
    private readonly int[] _slotMissCount = new int[4];
    private readonly XInputState[] _lastRawStates = new XInputState[4];
    private readonly bool[] _hasLastRawState = new bool[4];

    // Bitmasks coordinating slot ownership so EngineLoop and ProbeLoop never query the same slot concurrently:
    // - _activeSlotsMask: slots currently owned and polled by EngineLoop.Poll
    // - _discoveredMask: slots discovered as connected by ProbeLoop, handed off to EngineLoop.Poll
    private int _activeSlotsMask;
    private int _discoveredMask;
    private volatile bool _forceProbeAll = true;
    private bool _disposed;

    private NormalizedPadState? _cachedConnectedState;
    private int _cachedConnectedMask;
    private int _cachedLeftDeadZone = -1;
    private int _cachedRightDeadZone = -1;

    public XInputGamepadPoller() : this(XInputNative.TryGetState)
    {
    }

    public XInputGamepadPoller(TryGetStateFunc tryGetState)
    {
        _tryGetState = tryGetState;
        _probeThread = new Thread(ProbeLoop)
        {
            Name = "Orbit.XInputSlotProbe",
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal
        };
        _probeThread.Start();
    }

    public void RequestRescan()
    {
        _forceProbeAll = true;
        try { _probeWakeEvent.Set(); } catch (ObjectDisposedException) { }
    }

    private void ProbeLoop()
    {
        var token = _cts.Token;
        var waitHandles = new WaitHandle[] { token.WaitHandle, _probeWakeEvent };
        int nextProbeSlot = 0;
        long lastFullScanMs = -RescanDebounceMs;

        while (!token.IsCancellationRequested)
        {
            try
            {
                bool forceAll = _forceProbeAll;
                if (forceAll)
                {
                    long nowMs = Environment.TickCount64;
                    long sinceLast = nowMs - lastFullScanMs;
                    if (sinceLast < RescanDebounceMs)
                    {
                        WaitHandle.WaitAny(waitHandles, (int)(RescanDebounceMs - sinceLast));
                        if (token.IsCancellationRequested)
                            break;
                    }
                    _forceProbeAll = false;
                    lastFullScanMs = Environment.TickCount64;
                }

                int ownedMask = Volatile.Read(ref _activeSlotsMask) | Volatile.Read(ref _discoveredMask);
                bool anyOwned = ownedMask != 0;

                if (forceAll || !anyOwned)
                {
                    for (uint i = 0; i < 4 && !token.IsCancellationRequested; i++)
                    {
                        if ((ownedMask & (1 << (int)i)) != 0)
                            continue;

                        if (_tryGetState(i, out _))
                        {
                            Interlocked.Or(ref _discoveredMask, 1 << (int)i);
                            ownedMask |= 1 << (int)i;
                        }
                    }
                }
                else if (ownedMask != 0b1111)
                {
                    for (int step = 0; step < 4; step++)
                    {
                        int candidate = (nextProbeSlot + step) & 3;
                        if ((ownedMask & (1 << candidate)) == 0)
                        {
                            nextProbeSlot = (candidate + 1) & 3;
                            if (_tryGetState((uint)candidate, out _))
                            {
                                Interlocked.Or(ref _discoveredMask, 1 << candidate);
                            }
                            break;
                        }
                    }
                }
            }
            catch
            {
                // Keep background slot probe alive
            }

            if (_forceProbeAll)
                continue;

            int postOwned = Volatile.Read(ref _activeSlotsMask) | Volatile.Read(ref _discoveredMask);
            int waitMs = postOwned == 0 ? IdleProbeIntervalMs : StaggeredProbeIntervalMs;
            try
            {
                WaitHandle.WaitAny(waitHandles, waitMs);
            }
            catch (ObjectDisposedException)
            {
                break;
            }
        }
    }

    private static bool RawStatesEqual(in XInputState a, in XInputState b) =>
        a.dwPacketNumber == b.dwPacketNumber &&
        a.Gamepad.wButtons == b.Gamepad.wButtons &&
        a.Gamepad.bLeftTrigger == b.Gamepad.bLeftTrigger &&
        a.Gamepad.bRightTrigger == b.Gamepad.bRightTrigger &&
        a.Gamepad.sThumbLX == b.Gamepad.sThumbLX &&
        a.Gamepad.sThumbLY == b.Gamepad.sThumbLY &&
        a.Gamepad.sThumbRX == b.Gamepad.sThumbRX &&
        a.Gamepad.sThumbRY == b.Gamepad.sThumbRY;

    public NormalizedPadState Poll(int leftDeadZone, int rightDeadZone)
    {
        int discovered = Volatile.Read(ref _discoveredMask);
        int connectedMask = 0;
        int connectedCount = 0;
        bool anyRawChanged = false;
        bool anySlotDropped = false;

        // Hot path: ONLY query slots already active or newly discovered by background ProbeLoop.
        // Never synchronously probe disconnected slots on the 240Hz engine thread!
        for (uint i = 0; i < 4; i++)
        {
            int bit = 1 << (int)i;
            bool newlyDiscovered = !_slotConnected[i] && (discovered & bit) != 0;
            if (!_slotConnected[i] && !newlyDiscovered)
                continue;

            if (newlyDiscovered)
            {
                Interlocked.Or(ref _activeSlotsMask, bit);
            }

            if (_tryGetState(i, out var raw))
            {
                if (!_slotConnected[i] || !_hasLastRawState[i] || !RawStatesEqual(_lastRawStates[i], raw))
                {
                    _lastRawStates[i] = raw;
                    _hasLastRawState[i] = true;
                    anyRawChanged = true;
                }
                _slotConnected[i] = true;
                _slotMissCount[i] = 0;
                connectedMask |= bit;
                connectedCount++;
            }
            else
            {
                if (_slotConnected[i])
                {
                    _slotMissCount[i]++;
                    anyRawChanged = true;
                    if (_slotMissCount[i] >= DisconnectGraceTicks)
                    {
                        _slotConnected[i] = false;
                        _slotMissCount[i] = 0;
                        _hasLastRawState[i] = false;
                        Interlocked.And(ref _activeSlotsMask, ~bit);
                        Interlocked.And(ref _discoveredMask, ~bit);
                        anySlotDropped = true;
                    }
                }
                else
                {
                    // Newly handed-off slot failed immediately -> return ownership to ProbeLoop
                    Interlocked.And(ref _activeSlotsMask, ~bit);
                    Interlocked.And(ref _discoveredMask, ~bit);
                }
            }
        }

        if (anySlotDropped)
        {
            try { _probeWakeEvent.Set(); } catch (ObjectDisposedException) { }
        }

        if (connectedCount == 0)
        {
            bool stillInGrace = _slotConnected[0] || _slotConnected[1] || _slotConnected[2] || _slotConnected[3];
            if (stillInGrace)
            {
                _cachedConnectedState = null;
                return GraceState;
            }

            _prevLeftTriggerDigital = false;
            _prevRightTriggerDigital = false;
            _cachedConnectedState = null;
            _cachedConnectedMask = 0;
            return DisconnectedState;
        }

        // Fast zero-allocation path when controller input & deadzones are completely unchanged
        if (!anyRawChanged &&
            _cachedConnectedState != null &&
            connectedMask == _cachedConnectedMask &&
            leftDeadZone == _cachedLeftDeadZone &&
            rightDeadZone == _cachedRightDeadZone)
        {
            return _cachedConnectedState;
        }

        ushort mergedButtons = 0;
        byte maxLT = 0;
        byte maxRT = 0;
        StickVector bestLeft = StickVector.Zero;
        StickVector bestRight = StickVector.Zero;

        for (int i = 0; i < 4; i++)
        {
            if ((connectedMask & (1 << i)) == 0)
                continue;

            ref readonly var g = ref _lastRawStates[i].Gamepad;
            mergedButtons |= g.wButtons;
            if (g.bLeftTrigger > maxLT) maxLT = g.bLeftTrigger;
            if (g.bRightTrigger > maxRT) maxRT = g.bRightTrigger;

            var ls = ApplyRadialDeadZone(g.sThumbLX, g.sThumbLY, leftDeadZone);
            if (ls.Magnitude > bestLeft.Magnitude) bestLeft = ls;

            var rs = ApplyRadialDeadZone(g.sThumbRX, g.sThumbRY, rightDeadZone);
            if (rs.Magnitude > bestRight.Magnitude) bestRight = rs;
        }

        _prevLeftTriggerDigital = _prevLeftTriggerDigital
            ? maxLT > TriggerReleaseThreshold
            : maxLT >= TriggerPressThreshold;

        _prevRightTriggerDigital = _prevRightTriggerDigital
            ? maxRT > TriggerReleaseThreshold
            : maxRT >= TriggerPressThreshold;

        var state = new NormalizedPadState
        {
            IsConnected = true,
            ConnectedCount = connectedCount,
            RawButtons = mergedButtons,
            LeftTrigger = maxLT / 255f,
            RightTrigger = maxRT / 255f,
            LeftTriggerDigital = _prevLeftTriggerDigital,
            RightTriggerDigital = _prevRightTriggerDigital,
            LeftStick = bestLeft,
            RightStick = bestRight
        };

        _cachedConnectedState = state;
        _cachedConnectedMask = connectedMask;
        _cachedLeftDeadZone = leftDeadZone;
        _cachedRightDeadZone = rightDeadZone;
        return state;
    }

    public void TurnOffControllers() => XInputNative.PowerOffAllControllers();

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        _cts.Cancel();
        try { _probeWakeEvent.Set(); } catch (ObjectDisposedException) { }
        try { _probeThread.Join(300); } catch { }
        _probeWakeEvent.Dispose();
        _cts.Dispose();
    }

    public static StickVector ApplyRadialDeadZone(short rawX, short rawY, int deadZone)
    {
        float x = Math.Clamp(rawX / 32767f, -1f, 1f);
        float y = Math.Clamp(rawY / 32767f, -1f, 1f);
        float dz = Math.Clamp(deadZone / 32767f, 0f, 0.95f);

        float mag = MathF.Sqrt(x * x + y * y);
        if (mag <= dz || mag < 1e-5f)
            return StickVector.Zero;

        float normalizedMag = Math.Min(1f, (mag - dz) / (1f - dz));
        float scale = normalizedMag / mag;
        return new StickVector(x * scale, y * scale);
    }
}
