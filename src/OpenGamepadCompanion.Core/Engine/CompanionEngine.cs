using System.Diagnostics;
using System.Media;
using System.Windows.Forms;
using OpenGamepadCompanion.Core.Config;
using OpenGamepadCompanion.Core.Diagnostics;
using OpenGamepadCompanion.Core.Input;
using OpenGamepadCompanion.Core.Models;

namespace OpenGamepadCompanion.Core.Engine;

public enum CompanionStatus
{
    Disconnected,
    Enabled,
    DisabledManual,
    DisabledPerProcess,
    DisabledFullscreen
}

public interface IVirtualKeyboardController
{
    bool IsVisible { get; }
    bool IsShiftActive { get; set; }
    bool IsAltGrActive { get; set; }
    void Show();
    void Hide();
    void UpdateStick(StickVector stick, double dtSeconds);
    void StepSelection(int dx, int dy);
    void SelectHighlightedKey();
    void CycleLanguage();
}

public sealed class CompanionEngine : IDisposable
{
    private const double InitialRepeatDelaySeconds = 0.42;
    private const double RepeatIntervalSeconds = 0.055;
    private const float DirectionalStickThreshold = 0.38f;
    private const int ScrollStepDelta = 120;
    private const double ClickTapMaxHoldSeconds = 0.25;
    private const double DoubleClickStabilizeWindowSeconds = 0.18;
    private const double LeftDownMicroFreezeSeconds = 0.09;
    private const float DoubleClickBreakoutStickThreshold = 0.35f;

    private double _leftClickPressedAt = -10.0;
    private double _doubleClickStabilizeUntil = -10.0;
    private bool _leftDragIntentStarted;

    private readonly ConfigManager _config;
    private readonly IGamepadPoller _poller;
    private readonly IInputSimulator _input;
    private readonly IActiveWindowTracker _windowTracker;
    private readonly MousePhysics _mousePhysics = new();

    private readonly HashSet<Keys> _heldPhysicalKeys = new();
    private readonly HashSet<MouseButtonTarget> _heldMouseButtons = new();
    private readonly Dictionary<PadSlot, double> _nextRepeatAt = new();
    private uint _prevDownMask;
    private readonly Dictionary<PadControl, BindingEntry> _activeBoundEntryByControl = new();

    private string? _cachedProfileProcName;
    private int _cachedConfigVersion = -1;
    private int _cachedProfilesCount = -1;
    private ProcessProfile? _cachedProfile;

    private Thread? _loopThread;
    private volatile bool _running;
    private double _totalSeconds;
    private double _lastActiveInputSeconds = -10.0;
    private bool _mouseMovementNeedsReset;
    private bool _vkStickWasActive;

    private bool _manualDisabledSystemWide;
    private IntPtr _fullscreenOverriddenWindow;
    private bool _toggleComboLatched;
    private CompanionStatus _lastStatus = CompanionStatus.Disconnected;
    private string _activeProfileTitle = "桌面";

    public IVirtualKeyboardController? VirtualKeyboard { get; set; }

    public CompanionStatus CurrentStatus => _lastStatus;
    public string ActiveProfileTitle => _activeProfileTitle;
    public NormalizedPadState LastPadState { get; private set; } = new();
    public ActiveProcessInfo LastForeground { get; private set; } = new("", null, "", false, IntPtr.Zero);

    public event Action<CompanionStatus, string>? StatusChanged;
    public event Action<string, string>? BalloonNotificationRequested;
    public event Action? ToggleHelpRequested;

    public CompanionEngine(
        ConfigManager config,
        IGamepadPoller poller,
        IInputSimulator input,
        IActiveWindowTracker windowTracker)
    {
        _config = config;
        _poller = poller;
        _input = input;
        _windowTracker = windowTracker;
    }

    public void Start()
    {
        if (_running)
            return;

        _running = true;
        _loopThread = new Thread(LoopMain)
        {
            Name = "OpenGamepadCompanion.EngineLoop",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal
        };
        _loopThread.Start();
    }

    public void Stop()
    {
        _running = false;
        _loopThread?.Join(500);
        ReleaseAllHeldOutputs();
    }

    public void SetManualEnabled(bool enabled)
    {
        if (_config.Settings.DisablerSettings.PerProcessDisable)
        {
            var fg = _windowTracker.GetCurrentForeground();
            if (!string.IsNullOrWhiteSpace(fg.ProcessName))
            {
                if (enabled)
                    _config.DisabledProcesses.Remove(fg.ProcessName);
                else
                    _config.DisabledProcesses.Add(fg.ProcessName);
                _config.SaveDisabledProcesses();
                OrbitLogger.Info("Toggle", $"SetManualEnabled({enabled}) per-process='{fg.ProcessName}'");
            }
        }
        else
        {
            _manualDisabledSystemWide = !enabled;
            OrbitLogger.Info("Toggle", $"SetManualEnabled({enabled}) system-wide disabled={_manualDisabledSystemWide}");
        }

        if (!enabled)
            ReleaseAllHeldOutputs();
    }

    private void LoopMain()
    {
        using var pacer = new HighResFramePacer();
        OrbitLogger.Info("Engine", $"EngineLoop started: adaptive 240Hz active / 60Hz idle / 20Hz paused / 8Hz disconnected, pacer={pacer.ModeDescription}");

        long activePeriodTicks = (long)Math.Round(Stopwatch.Frequency / 240.0);
        long connectedIdlePeriodTicks = (long)Math.Round(Stopwatch.Frequency / 60.0);
        long pausedPeriodTicks = (long)Math.Round(Stopwatch.Frequency / 20.0);
        long disconnectedPeriodTicks = (long)Math.Round(Stopwatch.Frequency / 8.0);

        long prevStepTicks = Stopwatch.GetTimestamp();
        long nextDeadlineTicks = prevStepTicks + disconnectedPeriodTicks;
        long lastPeriodTicks = disconnectedPeriodTicks;
        long lastStallLogMs = -10_000;
        long lastErrorLogMs = -10_000;

        while (_running)
        {
            long stepStartTicks = Stopwatch.GetTimestamp();
            double dt = Math.Clamp((stepStartTicks - prevStepTicks) / (double)Stopwatch.Frequency, 0.0005, 0.05);
            prevStepTicks = stepStartTicks;

            try
            {
                Step(dt);
            }
            catch (Exception ex)
            {
                long errNowMs = Environment.TickCount64;
                if (errNowMs - lastErrorLogMs >= 2000)
                {
                    lastErrorLogMs = errNowMs;
                    OrbitLogger.Error("Engine", "Unhandled exception in EngineLoop.Step", ex);
                }
            }

            long afterStepTicks = Stopwatch.GetTimestamp();
            double stepMs = (afterStepTicks - stepStartTicks) * 1000.0 / Stopwatch.Frequency;
            if (stepMs > 25.0)
            {
                long stallNowMs = Environment.TickCount64;
                if (stallNowMs - lastStallLogMs >= 2000)
                {
                    lastStallLogMs = stallNowMs;
                    OrbitLogger.Warn("Engine", $"Frame stall: step={stepMs:F1}ms, dt={dt * 1000.0:F1}ms, status={_lastStatus}, fg={LastForeground.ProcessName}");
                }
            }

            long period;
            if (!LastPadState.IsConnected)
            {
                period = disconnectedPeriodTicks;
            }
            else if (_lastStatus != CompanionStatus.Enabled)
            {
                period = pausedPeriodTicks;
            }
            else
            {
                bool isRecentlyActive = (_totalSeconds - _lastActiveInputSeconds) <= 0.40 ||
                                        _heldMouseButtons.Count > 0 ||
                                        _heldPhysicalKeys.Count > 0;
                period = isRecentlyActive ? activePeriodTicks : connectedIdlePeriodTicks;
            }

            if (period != lastPeriodTicks)
            {
                lastPeriodTicks = period;
                nextDeadlineTicks = afterStepTicks + period;
            }
            else
            {
                nextDeadlineTicks += period;
                if (nextDeadlineTicks < afterStepTicks - period * 2)
                    nextDeadlineTicks = afterStepTicks + period;
            }

            pacer.WaitUntil(nextDeadlineTicks, allowMicroSpin: false);
        }

        OrbitLogger.Info("Engine", "EngineLoop stopped");
    }

    private ProcessProfile? ResolveCachedProfile(string? processName)
    {
        int ver = _config.Version;
        int count = _config.Profiles.Count;
        if (ver == _cachedConfigVersion &&
            count == _cachedProfilesCount &&
            string.Equals(_cachedProfileProcName, processName, StringComparison.OrdinalIgnoreCase))
        {
            return _cachedProfile;
        }

        _cachedConfigVersion = ver;
        _cachedProfilesCount = count;
        _cachedProfileProcName = processName;
        _cachedProfile = _config.FindProfileForProcess(processName);
        return _cachedProfile;
    }

    private static uint ControlBit(PadControl ctrl) => 1u << (int)ctrl;

    private bool WasControlDown(PadControl ctrl) => (_prevDownMask & ControlBit(ctrl)) != 0;

    /// <summary>
    /// Executes a single deterministic engine frame (exposed publicly for automated tests).
    /// </summary>
    public void Step(double dtSeconds)
    {
        _totalSeconds += dtSeconds;
        var settings = _config.Settings;

        var pad = _poller.Poll(
            settings.ControllerSettings.LeftStickDeadZone,
            settings.ControllerSettings.RightStickDeadZone);
        LastPadState = pad;

        var fg = _windowTracker.GetCurrentForeground();
        LastForeground = fg;

        if (fg.WindowHandle != _fullscreenOverriddenWindow && !fg.IsFullscreen)
        {
            _fullscreenOverriddenWindow = IntPtr.Zero;
        }

        if (!pad.IsConnected)
        {
            if (_prevDownMask != 0 || _heldMouseButtons.Count > 0 || _heldPhysicalKeys.Count > 0 || _mouseMovementNeedsReset)
                ReleaseAllHeldOutputs();
            _prevDownMask = 0;
            _toggleComboLatched = false;
            UpdateStatus(CompanionStatus.Disconnected, "已断开连接");
            return;
        }

        // Check Back + Start toggle chord BEFORE anything else (works even while disabled!)
        bool backDown = pad.IsControlDown(PadControl.BackButton);
        bool startDown = pad.IsControlDown(PadControl.Start);
        if (backDown && startDown)
        {
            _lastActiveInputSeconds = _totalSeconds;
            if (!_toggleComboLatched)
            {
                _toggleComboLatched = true;
                HandleBackStartToggle(fg);
            }
            // Swallow Start/Back outputs during the toggle chord
            ReleaseAllHeldOutputs();
            SyncPrevControls(pad);
            return;
        }
        else if (!backDown && !startDown)
        {
            _toggleComboLatched = false;
        }

        // Resolve matching process profile (cached -> zero alloc on steady foreground)
        var procProfile = ResolveCachedProfile(fg.ProcessName);

        // Check Disablers (exact Controller Companion MasterManualDisablingLooper + FullScreenLoopDisabler order)
        var status = EvaluateEnabledStatus(fg, procProfile);
        string profileLabel = procProfile != null ? procProfile.DisplayLabel : "桌面";
        UpdateStatus(status, profileLabel);

        if (status != CompanionStatus.Enabled)
        {
            // When auto-paused by a fullscreen game or disabled, force-hide virtual keyboard & block all simulated inputs!
            if (_prevDownMask != 0 || _heldMouseButtons.Count > 0 || _heldPhysicalKeys.Count > 0 || _mouseMovementNeedsReset || VirtualKeyboard?.IsVisible == true)
                ReleaseAllHeldOutputs(hideVirtualKeyboard: true);
            SyncPrevControls(pad);
            return;
        }

        bool vkVisible = VirtualKeyboard?.IsVisible == true;
        bool hasAnyRawInput = pad.RawButtons != 0 ||
                              pad.LeftTriggerDigital ||
                              pad.RightTriggerDigital ||
                              pad.LeftStick.X != 0f || pad.LeftStick.Y != 0f ||
                              pad.RightStick.X != 0f || pad.RightStick.Y != 0f;

        if (hasAnyRawInput)
        {
            _lastActiveInputSeconds = _totalSeconds;
        }
        else if (_prevDownMask == 0 &&
                 _heldMouseButtons.Count == 0 &&
                 _heldPhysicalKeys.Count == 0 &&
                 _activeDirectionalStickKeys.Count == 0 &&
                 _activeBoundEntryByControl.Count == 0 &&
                 _nextVkDpadRepeatAt == 0)
        {
            // Pure idle fast path (works even while Virtual Keyboard is open with sticks/buttons centered)
            if (_vkStickWasActive)
            {
                VirtualKeyboard?.UpdateStick(StickVector.Zero, dtSeconds);
                _vkStickWasActive = false;
            }
            if (_mouseMovementNeedsReset)
            {
                _mousePhysics.ResetMovement();
                _mouseMovementNeedsReset = false;
            }
            return;
        }

        // Choose active BindingProfileMap (VirtualKeyboard mode vs Process profile vs Desktop MouseMode)
        BindingProfileMap activeMap;
        if (vkVisible)
        {
            activeMap = _config.KeyboardBindings;
        }
        else if (procProfile != null)
        {
            activeMap = procProfile.GetCachedRuntimeMap();
        }
        else
        {
            activeMap = _config.DesktopBindings;
        }

        // Sync mouse physics parameters (allowing per-profile overrides!)
        _mousePhysics.MoveSpeed = procProfile?.MouseSpeed ?? settings.MouseSettings.Speed;
        _mousePhysics.Acceleration = procProfile?.MouseAcceleration ?? settings.MouseSettings.Acceleration;
        _mousePhysics.AccelerationThreshold = settings.MouseSettings.AccelerationThreshold;
        _mousePhysics.WheelSpeed = procProfile?.MouseWheelSpeed ?? settings.MouseSettings.WheelSpeed;

        // Determine active modifier layer (Primary, Back, Alt1, Alt2)
        ModifierLayer activeLayer = (pad.RawButtons != 0 || pad.LeftTriggerDigital || pad.RightTriggerDigital)
            ? ResolveActiveModifierLayer(pad, activeMap)
            : ModifierLayer.Primary;

        // Compute mouse speed scaler if any held button binds MouseSpeedScale
        float speedScale = 1.0f;
        if (pad.RawButtons != 0 || pad.LeftTriggerDigital || pad.RightTriggerDigital)
        {
            var allCtrls = PadSlot.AllControls;
            for (int i = 0; i < allCtrls.Count; i++)
            {
                var ctrl = allCtrls[i];
                if (!ctrl.IsStickControl() && pad.IsControlDown(ctrl))
                {
                    var entry = ResolveSlotEntry(activeMap, activeLayer, ctrl);
                    if (entry?.Action.Kind == ActionKind.MouseSpeedScale)
                        speedScale *= entry.Action.SpeedScale;
                }
            }
        }
        _mousePhysics.SpeedScale = speedScale;

        // Process buttons & triggers
        if (vkVisible && activeLayer == ModifierLayer.Primary)
        {
            ProcessVirtualKeyboardDpad(pad);
        }
        ProcessButtons(pad, activeMap, activeLayer, procProfile?.CanLaunchPrograms ?? true, vkVisible);

        // Process Left & Right Sticks
        ProcessStick(PadControl.LeftStick, pad.LeftStick, activeMap, activeLayer, dtSeconds);
        ProcessStick(PadControl.RightStick, pad.RightStick, activeMap, activeLayer, dtSeconds);

        SyncPrevControls(pad);
    }

    private double _nextVkDpadRepeatAt;

    private void ProcessVirtualKeyboardDpad(NormalizedPadState pad)
    {
        int dx = (pad.IsControlDown(PadControl.DPadRight) ? 1 : 0) - (pad.IsControlDown(PadControl.DPadLeft) ? 1 : 0);
        int dy = (pad.IsControlDown(PadControl.DPadDown) ? 1 : 0) - (pad.IsControlDown(PadControl.DPadUp) ? 1 : 0);

        bool wasAnyDpad = WasControlDown(PadControl.DPadUp) ||
                          WasControlDown(PadControl.DPadDown) ||
                          WasControlDown(PadControl.DPadLeft) ||
                          WasControlDown(PadControl.DPadRight);

        if (dx == 0 && dy == 0)
        {
            _nextVkDpadRepeatAt = 0;
            return;
        }

        if (!wasAnyDpad)
        {
            VirtualKeyboard?.StepSelection(dx, dy);
            _nextVkDpadRepeatAt = _totalSeconds + 0.28;
        }
        else if (_totalSeconds >= _nextVkDpadRepeatAt)
        {
            VirtualKeyboard?.StepSelection(dx, dy);
            _nextVkDpadRepeatAt = _totalSeconds + 0.075;
        }
    }

    private CompanionStatus EvaluateEnabledStatus(ActiveProcessInfo fg, ProcessProfile? matchingProfile)
    {
        var settings = _config.Settings;

        if (settings.DisablerSettings.PerProcessDisable)
        {
            if (!string.IsNullOrWhiteSpace(fg.ProcessName) && _config.DisabledProcesses.Contains(fg.ProcessName))
                return CompanionStatus.DisabledPerProcess;
        }
        else
        {
            if (_manualDisabledSystemWide)
                return CompanionStatus.DisabledManual;
        }

        // Fullscreen auto-disable: ignored if user overrode with Back+Start, or process is in IgnoredFullscreenProcesses, or has an explicit process profile!
        if (fg.IsFullscreen &&
            fg.WindowHandle != _fullscreenOverriddenWindow &&
            matchingProfile == null &&
            (string.IsNullOrWhiteSpace(fg.ProcessName) || !_config.IgnoredFullscreenProcesses.Contains(fg.ProcessName)))
        {
            return CompanionStatus.DisabledFullscreen;
        }

        return CompanionStatus.Enabled;
    }

    private void HandleBackStartToggle(ActiveProcessInfo fg)
    {
        var settings = _config.Settings;

        if (_lastStatus == CompanionStatus.DisabledFullscreen)
        {
            // Override fullscreen auto-disable for this fullscreen window!
            _fullscreenOverriddenWindow = fg.WindowHandle;
            OrbitLogger.Info("Toggle", $"Back+Start overrode fullscreen pause for proc='{fg.ProcessName}' hwnd=0x{fg.WindowHandle.ToInt64():X}");
            RaiseToggleFeedback(nowEnabled: true, "手柄控制已启用（已覆写全屏自动禁用）");
            return;
        }

        if (settings.DisablerSettings.PerProcessDisable)
        {
            if (!string.IsNullOrWhiteSpace(fg.ProcessName))
            {
                bool wasDisabled = _config.DisabledProcesses.Contains(fg.ProcessName);
                if (wasDisabled)
                {
                    _config.DisabledProcesses.Remove(fg.ProcessName);
                    _config.SaveDisabledProcesses();
                    OrbitLogger.Info("Toggle", $"Back+Start enabled per-process='{fg.ProcessName}'");
                    RaiseToggleFeedback(nowEnabled: true, $"已为进程 {fg.ProcessName} 启用手柄控制");
                }
                else
                {
                    _config.DisabledProcesses.Add(fg.ProcessName);
                    _config.SaveDisabledProcesses();
                    OrbitLogger.Info("Toggle", $"Back+Start disabled per-process='{fg.ProcessName}'");
                    RaiseToggleFeedback(nowEnabled: false, $"已为进程 {fg.ProcessName} 禁用手柄控制");
                }
            }
        }
        else
        {
            _manualDisabledSystemWide = !_manualDisabledSystemWide;
            OrbitLogger.Info("Toggle", $"Back+Start system-wide disabled={_manualDisabledSystemWide} proc='{fg.ProcessName}'");
            RaiseToggleFeedback(
                nowEnabled: !_manualDisabledSystemWide,
                _manualDisabledSystemWide ? "控制已禁用（Back + Start）" : "控制已启用（Back + Start）");
        }
    }

    private void RaiseToggleFeedback(bool nowEnabled, string message)
    {
        if (!nowEnabled && _config.Settings.NotificationSettings.EnableSoundsOnDisable)
        {
            try { SystemSounds.Asterisk.Play(); } catch { }
        }

        if (_config.Settings.NotificationSettings.ShowBalloonTips)
        {
            BalloonNotificationRequested?.Invoke("Orbit", message);
        }
    }

    private static ModifierLayer ResolveActiveModifierLayer(NormalizedPadState pad, BindingProfileMap map)
    {
        foreach (var ctrl in PadSlot.AllControls)
        {
            if (ctrl.IsStickControl() || !pad.IsControlDown(ctrl))
                continue;

            var primary = map.TryGet(ModifierLayer.Primary, ctrl);
            if (primary?.Action.Kind == ActionKind.ModifierHold)
                return primary.Action.TargetModifier;
        }
        return ModifierLayer.Primary;
    }

    private static BindingEntry? ResolveSlotEntry(BindingProfileMap map, ModifierLayer activeLayer, PadControl control)
    {
        var entry = map.TryGet(activeLayer, control);
        if (entry != null)
            return entry;

        // For sticks, if no secondary stick binding exists, keep primary stick movement/scroll active while Back is held!
        if (control.IsStickControl() && activeLayer != ModifierLayer.Primary)
            return map.TryGet(ModifierLayer.Primary, control);

        return null;
    }

    private BindingEntry? ResolveRuntimeEntry(BindingEntry entry)
    {
        if (entry.Action.Kind != ActionKind.TabBarConditional)
            return entry;

        bool onTabBar = _windowTracker.IsCursorOnBrowserTabBar(LastForeground);
        var chosen = onTabBar ? entry.Action.TabBarAction : entry.Action.FallbackAction;
        if (chosen == null || chosen.Kind == ActionKind.None)
            return null;

        return new BindingEntry
        {
            Slot = entry.Slot,
            Title = entry.Title,
            RawCommand = entry.RawCommand,
            Action = chosen
        };
    }

    private void ProcessButtons(
        NormalizedPadState pad,
        BindingProfileMap map,
        ModifierLayer activeLayer,
        bool canLaunchPrograms,
        bool vkVisible = false)
    {
        foreach (var ctrl in PadSlot.AllControls)
        {
            if (ctrl.IsStickControl())
                continue;

            // When Virtual Keyboard is open on Primary layer, D-Pad steps keyboard selection instead of sending raw arrow keys
            if (vkVisible && activeLayer == ModifierLayer.Primary &&
                ctrl is PadControl.DPadUp or PadControl.DPadDown or PadControl.DPadLeft or PadControl.DPadRight)
            {
                continue;
            }

            bool isDown = pad.IsControlDown(ctrl);
            bool wasDown = WasControlDown(ctrl);

            if (isDown && !wasDown)
            {
                // Newly pressed: bind to current active layer!
                var entry = ResolveSlotEntry(map, activeLayer, ctrl);
                if (entry != null && entry.Action.Kind != ActionKind.None && entry.Action.Kind != ActionKind.ModifierHold)
                {
                    var effectiveEntry = ResolveRuntimeEntry(entry);
                    if (effectiveEntry != null)
                    {
                        _activeBoundEntryByControl[ctrl] = effectiveEntry;
                        OnButtonPressed(effectiveEntry, canLaunchPrograms);
                    }
                }
            }
            else if (isDown && wasDown)
            {
                // Held down: check if the bound layer is still valid or handle auto-repeat
                if (_activeBoundEntryByControl.TryGetValue(ctrl, out var activeEntry))
                {
                    OnButtonHeld(activeEntry);
                }
            }
            else if (!isDown && wasDown)
            {
                // Released: release whatever action was started when this button went down!
                if (_activeBoundEntryByControl.Remove(ctrl, out var activeEntry))
                {
                    OnButtonReleased(activeEntry);
                }
            }
        }
    }

    private void OnButtonPressed(BindingEntry entry, bool canLaunchPrograms)
    {
        var action = entry.Action;
        switch (action.Kind)
        {
            case ActionKind.MouseButton:
                if (action.MouseButton == MouseButtonTarget.Left)
                {
                    _leftClickPressedAt = _totalSeconds;
                    _leftDragIntentStarted = false;
                }
                _input.MouseButton(action.MouseButton, down: true);
                _heldMouseButtons.Add(action.MouseButton);
                break;

            case ActionKind.MouseScrollStep:
                _input.MouseScrollVertical(action.ScrollDirection * ScrollStepDelta);
                if (action.AutoRepeat)
                    _nextRepeatAt[entry.Slot] = _totalSeconds + InitialRepeatDelaySeconds;
                break;

            case ActionKind.KeyChord:
                PressChordDown(action.Keys);
                if (action.AutoRepeat)
                    _nextRepeatAt[entry.Slot] = _totalSeconds + InitialRepeatDelaySeconds;
                break;

            case ActionKind.CommandKeyCombo:
                // Press all down in order, then release in reverse order
                foreach (var k in action.Keys)
                    _input.KeyDown(k);
                for (int i = action.Keys.Count - 1; i >= 0; i--)
                    _input.KeyUp(action.Keys[i]);
                break;

            case ActionKind.CommandProcess:
                if (canLaunchPrograms && !string.IsNullOrWhiteSpace(action.ProcessTarget))
                {
                    LaunchProcessSafe(action.ProcessTarget, action.ProcessArguments);
                }
                break;

            case ActionKind.CommandTurnOffController:
                _poller.TurnOffControllers();
                break;

            case ActionKind.CommandToggleHelp:
                ToggleHelpRequested?.Invoke();
                break;

            case ActionKind.VirtualKeyboard:
                ExecuteVirtualKeyboardAction(action.VkCommand, isDown: true);
                if (action.VkCommand == VirtualKeyboardCommand.Select)
                    _nextRepeatAt[entry.Slot] = _totalSeconds + InitialRepeatDelaySeconds;
                break;
        }
    }

    private void OnButtonHeld(BindingEntry entry)
    {
        var action = entry.Action;
        bool isRepeatableVkSelect = action.Kind == ActionKind.VirtualKeyboard && action.VkCommand == VirtualKeyboardCommand.Select;
        if (!action.AutoRepeat && !isRepeatableVkSelect)
            return;

        if (!_nextRepeatAt.TryGetValue(entry.Slot, out double dueTime) || _totalSeconds < dueTime)
            return;

        _nextRepeatAt[entry.Slot] = _totalSeconds + RepeatIntervalSeconds;

        if (isRepeatableVkSelect)
        {
            VirtualKeyboard?.SelectHighlightedKey();
        }
        else if (action.Kind == ActionKind.KeyChord && action.Keys.Count > 0)
        {
            // Repeat the final key in the chord while keeping modifier keys held!
            Keys mainKey = action.Keys[^1];
            _input.KeyUp(mainKey);
            _input.KeyDown(mainKey);
        }
        else if (action.Kind == ActionKind.MouseScrollStep)
        {
            _input.MouseScrollVertical(action.ScrollDirection * ScrollStepDelta);
        }
    }

    private void OnButtonReleased(BindingEntry entry)
    {
        _nextRepeatAt.Remove(entry.Slot);
        var action = entry.Action;

        switch (action.Kind)
        {
            case ActionKind.MouseButton:
                if (_heldMouseButtons.Remove(action.MouseButton))
                {
                    _input.MouseButton(action.MouseButton, down: false);
                    if (action.MouseButton == MouseButtonTarget.Left &&
                        !_leftDragIntentStarted &&
                        (_totalSeconds - _leftClickPressedAt) <= ClickTapMaxHoldSeconds)
                    {
                        _doubleClickStabilizeUntil = _totalSeconds + DoubleClickStabilizeWindowSeconds;
                    }
                }
                break;

            case ActionKind.KeyChord:
                ReleaseChordUp(action.Keys);
                break;

            case ActionKind.VirtualKeyboard:
                ExecuteVirtualKeyboardAction(action.VkCommand, isDown: false);
                break;
        }
    }

    private readonly HashSet<Keys> _activeDirectionalStickKeys = new();

    private void ProcessStick(
        PadControl stickCtrl,
        StickVector vec,
        BindingProfileMap map,
        ModifierLayer activeLayer,
        double dtSeconds)
    {
        var entry = ResolveSlotEntry(map, activeLayer, stickCtrl);
        if (entry == null || entry.Action.Kind == ActionKind.None)
        {
            if (stickCtrl == PadControl.LeftStick)
                ReleaseStickDirectionalKeys();
            return;
        }

        switch (entry.Action.Kind)
        {
            case ActionKind.MouseMovement:
            {
                if (stickCtrl == PadControl.LeftStick)
                    ReleaseStickDirectionalKeys();

                bool inLeftDownFreeze = _heldMouseButtons.Contains(MouseButtonTarget.Left)
                                        && !_leftDragIntentStarted
                                        && (_totalSeconds - _leftClickPressedAt) <= LeftDownMicroFreezeSeconds;
                bool inPostClickWindow = _totalSeconds <= _doubleClickStabilizeUntil;

                if (inLeftDownFreeze || inPostClickWindow)
                {
                    if (vec.Magnitude >= DoubleClickBreakoutStickThreshold)
                    {
                        _leftDragIntentStarted = true;
                        _doubleClickStabilizeUntil = -10.0;
                    }
                    else
                    {
                        _mousePhysics.ResetMovement();
                        break;
                    }
                }

                var (dx, dy) = _mousePhysics.StepMovement(vec, dtSeconds, entry.Action.Inverted);
                _mouseMovementNeedsReset = vec.X != 0f || vec.Y != 0f;
                if (dx != 0 || dy != 0)
                    _input.MouseMoveRelative(dx, dy);
                break;
            }

            case ActionKind.MouseScroll:
            {
                int wheel = _mousePhysics.StepScroll(vec, dtSeconds);
                if (wheel != 0)
                    _input.MouseScrollVertical(wheel);
                break;
            }

            case ActionKind.DirectionalKeys when entry.Action.Keys.Count == 4:
            {
                // Order verified from user's YuanShen.ccp ("key W S A D") and Workshop 596912498 ("key Up Down Left Right"):
                // [0] = Up (+Y), [1] = Down (-Y), [2] = Left (-X), [3] = Right (+X)
                Keys kUp = entry.Action.Keys[0];
                Keys kDown = entry.Action.Keys[1];
                Keys kLeft = entry.Action.Keys[2];
                Keys kRight = entry.Action.Keys[3];

                SetDirectionalKey(kUp, vec.Y >= DirectionalStickThreshold);
                SetDirectionalKey(kDown, vec.Y <= -DirectionalStickThreshold);
                SetDirectionalKey(kLeft, vec.X <= -DirectionalStickThreshold);
                SetDirectionalKey(kRight, vec.X >= DirectionalStickThreshold);
                break;
            }

            case ActionKind.VirtualKeyboard when entry.Action.VkCommand == VirtualKeyboardCommand.Move:
            {
                _vkStickWasActive = vec.Magnitude >= 0.22f;
                VirtualKeyboard?.UpdateStick(vec, dtSeconds);
                break;
            }
        }
    }

    private void SetDirectionalKey(Keys key, bool shouldHold)
    {
        if (shouldHold)
        {
            if (_activeDirectionalStickKeys.Add(key))
            {
                _heldPhysicalKeys.Add(key);
                _input.KeyDown(key);
            }
        }
        else
        {
            if (_activeDirectionalStickKeys.Remove(key))
            {
                _heldPhysicalKeys.Remove(key);
                _input.KeyUp(key);
            }
        }
    }

    private void ReleaseStickDirectionalKeys()
    {
        if (_activeDirectionalStickKeys.Count == 0)
            return;

        foreach (var k in _activeDirectionalStickKeys)
        {
            _heldPhysicalKeys.Remove(k);
            _input.KeyUp(k);
        }
        _activeDirectionalStickKeys.Clear();
    }

    private void ExecuteVirtualKeyboardAction(VirtualKeyboardCommand cmd, bool isDown)
    {
        var vk = VirtualKeyboard;
        if (vk == null)
            return;

        switch (cmd)
        {
            case VirtualKeyboardCommand.Show when isDown:
                vk.Show();
                break;
            case VirtualKeyboardCommand.Hide when isDown:
                vk.Hide();
                break;
            case VirtualKeyboardCommand.Select when isDown:
                vk.SelectHighlightedKey();
                break;
            case VirtualKeyboardCommand.Language when isDown:
                vk.CycleLanguage();
                break;
            case VirtualKeyboardCommand.Shift:
                vk.IsShiftActive = isDown;
                break;
            case VirtualKeyboardCommand.AltGr:
                vk.IsAltGrActive = isDown;
                break;
        }
    }

    private void PressChordDown(IReadOnlyList<Keys> keys)
    {
        foreach (var k in keys)
        {
            _heldPhysicalKeys.Add(k);
            _input.KeyDown(k);
        }
    }

    private void ReleaseChordUp(IReadOnlyList<Keys> keys)
    {
        for (int i = keys.Count - 1; i >= 0; i--)
        {
            var k = keys[i];
            _heldPhysicalKeys.Remove(k);
            _input.KeyUp(k);
        }
    }

    private void ReleaseAllHeldOutputs(bool hideVirtualKeyboard = false)
    {
        if (hideVirtualKeyboard && VirtualKeyboard?.IsVisible == true)
        {
            VirtualKeyboard.Hide();
        }

        foreach (var mb in _heldMouseButtons)
            _input.MouseButton(mb, down: false);
        _heldMouseButtons.Clear();

        foreach (var k in _heldPhysicalKeys)
            _input.KeyUp(k);
        _heldPhysicalKeys.Clear();
        _activeDirectionalStickKeys.Clear();
        _activeBoundEntryByControl.Clear();
        _nextRepeatAt.Clear();
        _doubleClickStabilizeUntil = -10.0;
        _leftDragIntentStarted = false;
        _mousePhysics.ResetMovement();
        _mouseMovementNeedsReset = false;
        _vkStickWasActive = false;
        _nextVkDpadRepeatAt = 0;
    }

    private void SyncPrevControls(NormalizedPadState pad)
    {
        if (pad.RawButtons == 0 && !pad.LeftTriggerDigital && !pad.RightTriggerDigital)
        {
            _prevDownMask = 0;
            return;
        }

        uint mask = 0;
        var allCtrls = PadSlot.AllControls;
        for (int i = 0; i < allCtrls.Count; i++)
        {
            var ctrl = allCtrls[i];
            if (!ctrl.IsStickControl() && pad.IsControlDown(ctrl))
                mask |= ControlBit(ctrl);
        }
        _prevDownMask = mask;
    }

    private void UpdateStatus(CompanionStatus newStatus, string profileLabel)
    {
        bool changed = newStatus != _lastStatus || !string.Equals(_activeProfileTitle, profileLabel, StringComparison.Ordinal);
        CompanionStatus prev = _lastStatus;
        _lastStatus = newStatus;
        _activeProfileTitle = profileLabel;

        if (changed)
        {
            string titleSnippet = Truncate(LastForeground.WindowTitle, 60);
            OrbitLogger.Info(
                "Status",
                $"{prev} -> {newStatus} | profile='{profileLabel}' | proc='{LastForeground.ProcessName}' | hwnd=0x{LastForeground.WindowHandle.ToInt64():X} | fullscreen={LastForeground.IsFullscreen}({LastForeground.FullscreenReason}) | title='{titleSnippet}'");

            StatusChanged?.Invoke(newStatus, profileLabel);

            if (prev == CompanionStatus.DisabledFullscreen && newStatus == CompanionStatus.Enabled &&
                _config.Settings.NotificationSettings.ShowBalloonTips)
            {
                BalloonNotificationRequested?.Invoke(
                    "Orbit",
                    "全屏结束后已自动恢复控制（全屏中可按 Back+Start 强制启用）");
            }
        }
    }

    private static string Truncate(string? value, int maxLen)
    {
        if (string.IsNullOrEmpty(value))
            return "";
        string singleLine = value.Replace('\r', ' ').Replace('\n', ' ');
        return singleLine.Length <= maxLen ? singleLine : singleLine[..maxLen] + "...";
    }

    private static void LaunchProcessSafe(string target, string args)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = target,
                Arguments = args,
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignore launch failures
        }
    }

    public void Dispose() => Stop();
}

internal static class PadControlExtensions
{
    public static bool IsStickControl(this PadControl control)
        => control is PadControl.LeftStick or PadControl.RightStick;
}
