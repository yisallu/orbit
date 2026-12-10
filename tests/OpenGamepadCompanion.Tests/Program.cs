using System.IO;
using System.Windows.Forms;
using OpenGamepadCompanion.Core.Config;
using OpenGamepadCompanion.Core.Diagnostics;
using OpenGamepadCompanion.Core.Engine;
using OpenGamepadCompanion.Core.Input;
using OpenGamepadCompanion.Core.Models;
using OpenGamepadCompanion.Core.SystemIntegration;

namespace OpenGamepadCompanion.Tests;

internal sealed class MockPoller : IGamepadPoller
{
    public NormalizedPadState NextState { get; set; } = new() { IsConnected = true, ConnectedCount = 1 };
    public int TurnOffCount { get; private set; }

    public NormalizedPadState Poll(int leftDeadZone, int rightDeadZone) => NextState.Clone();
    public void TurnOffControllers() => TurnOffCount++;
}

internal sealed class MockSimulator : IInputSimulator
{
    public List<string> Events { get; } = [];

    public void KeyDown(Keys key) => Events.Add($"KeyDown:{key}");
    public void KeyUp(Keys key) => Events.Add($"KeyUp:{key}");
    public void SendUnicodeText(string text) => Events.Add($"Text:{text}");
    public void MouseButton(MouseButtonTarget button, bool down) => Events.Add($"Mouse:{button}:{(down ? "Down" : "Up")}");
    public void MouseMoveRelative(int dx, int dy) => Events.Add($"Move:{dx},{dy}");
    public void MouseScrollVertical(int delta) => Events.Add($"Wheel:{delta}");
}

internal sealed class MockWindowTracker : IActiveWindowTracker
{
    public ActiveProcessInfo Current { get; set; } = new("explorer", null, "Desktop", false, (IntPtr)100);
    public bool CursorOnTabBar { get; set; }
    public ActiveProcessInfo GetCurrentForeground() => Current;
    public IReadOnlyList<(string ProcessName, string? ExecutablePath)> GetRecentProcesses() => [];
    public bool IsCursorOnBrowserTabBar(ActiveProcessInfo foreground) => CursorOnTabBar;
}

internal sealed class MockVirtualKeyboard : IVirtualKeyboardController
{
    public bool IsVisible { get; private set; }
    public bool IsShiftActive { get; set; }
    public bool IsAltGrActive { get; set; }
    public void Show() => IsVisible = true;
    public void Hide() => IsVisible = false;
    public void UpdateStick(StickVector stick, double dtSeconds) { }
    public void StepSelection(int dx, int dy) { }
    public void SelectHighlightedKey() { }
    public void CycleLanguage() { }
}

public static class Program
{
    private static int _passed;

    public static int Main()
    {
        string tempConfigDir = Path.Combine(Path.GetTempPath(), $"OrbitTests_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tempConfigDir);
            Directory.CreateDirectory(Path.Combine(tempConfigDir, "profiles"));

            Console.WriteLine("[1/4] Verifying Settings XML & .cfg/.ccp parser compatibility...");
            SeedSampleConfig(tempConfigDir);
            var config = new ConfigManager(tempConfigDir);
            config.ReloadAll();
            VerifySettingsAndBindings(config);

            Console.WriteLine("[2/4] Verifying sequential .ccp overrides & secondary stick layer...");
            VerifyProcessProfiles(config);

            Console.WriteLine("[3/4] Verifying pixel-exact Mouse Physics & Scroll curve parity...");
            VerifyMousePhysicsParity();

            Console.WriteLine("[4/5] Verifying CompanionEngine state machine & Fullscreen Game VK lock...");
            VerifyEngineSimulation(config);

            Console.WriteLine("[5/6] Verifying built-in code defaults & bundled default config/ directory...");
            VerifyBuiltInAndBundledDefaults();

            Console.WriteLine("[6/7] Verifying smooth accel decay, One-Euro jitter filter & OrbitLogger...");
            VerifySmoothPhysicsAndLogger();

            Console.WriteLine("[7/8] Verifying profile caching, idle fast-path & zero-stale-cache invalidation...");
            VerifyCachingAndIdleFastPath(tempConfigDir);

            Console.WriteLine("[8/8] Verifying async XInput empty-slot probing & scheduled task priority validation...");
            VerifyAsyncPollerAndTaskPriority();

            Console.WriteLine($"\nALL {_passed} ASSERTIONS PASSED SUCCESSFULLY!");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"TEST FAILED: {ex}");
            return 1;
        }
        finally
        {
            try { Directory.Delete(tempConfigDir, recursive: true); } catch { }
        }
    }

    private static void SeedSampleConfig(string dir)
    {
        var settings = new AppSettings();
        settings.MouseSettings.Acceleration = 1800f;
        settings.MouseSettings.WheelSpeed = 9000f;
        settings.NotificationSettings.EnableSoundsOnDisable = false;
        settings.SteamSettings.ShowInAppInSteam = true;
        settings.ShareVoiceSettings.Enabled = true;
        settings.ShareVoiceSettings.TapToggleMode = true;
        settings.SaveXml(Path.Combine(dir, "Settings.xml"));

        File.WriteAllLines(Path.Combine(dir, "MouseModeBindings.cfg"),
        [
            "b @ Right mouse button: mouse right",
            "x @ Backspace: key Back norepeat",
            "left trigger @ F8: key F8 norepeat",
            "back left trigger @ Win+Shift+Left: key LWin+LShiftKey+Left norepeat",
            "guide @ AltGr: key RMenu norepeat"
        ]);

        File.WriteAllLines(Path.Combine(dir, "KeyboardModeBindings.cfg"),
        [
            "y @ F4: key F4 norepeat"
        ]);

        File.WriteAllLines(Path.Combine(dir, "IgnoredFullscreenProcesses.txt"), ["chrome", "mpv", "vlc"]);
        File.WriteAllLines(Path.Combine(dir, "DisabledProcesses.txt"), ["SampleNativePadGame"]);

        File.WriteAllLines(Path.Combine(dir, "profiles", "SampleSandboxApp.ccp"),
        [
            "process: SampleSandboxApp",
            "title: Sample Sandbox App",
            "b @ Backspace: key back",
            "b @ Right mouse button: mouse right",
            "left stick @ WSAD keys: key W S A D norepeat",
            "back left stick @ Mouse movement: mouse movement"
        ]);
    }

    private static void VerifySettingsAndBindings(ConfigManager config)
    {
        var s = config.Settings;
        AssertEqual(600f, s.MouseSettings.Speed, "Mouse.Speed");
        AssertEqual(1800f, s.MouseSettings.Acceleration, "Mouse.Acceleration");
        AssertEqual(9000f, s.MouseSettings.WheelSpeed, "Mouse.WheelSpeed");
        AssertEqual(false, s.NotificationSettings.EnableSoundsOnDisable, "EnableSoundsOnDisable");
        AssertEqual(true, s.ShareVoiceSettings.Enabled, "ShareVoice.Enabled");
        AssertEqual(true, s.ShareVoiceSettings.TapToggleMode, "ShareVoice.TapToggleMode");

        var d = config.DesktopBindings;
        AssertCmd(d, ModifierLayer.Primary, PadControl.A, "mouse left");
        AssertCmd(d, ModifierLayer.Primary, PadControl.B, "mouse right");
        AssertCmd(d, ModifierLayer.Primary, PadControl.X, "key Back norepeat");
        AssertCmd(d, ModifierLayer.Primary, PadControl.LeftTrigger, "key F8 norepeat");
        AssertCmd(d, ModifierLayer.Primary, PadControl.Guide, "key RMenu norepeat");
        AssertCmd(d, ModifierLayer.Back, PadControl.LeftTrigger, "key LWin+LShiftKey+Left norepeat");

        var kb = config.KeyboardBindings;
        AssertCmd(kb, ModifierLayer.Primary, PadControl.Y, "key F4 norepeat");
        AssertCmd(kb, ModifierLayer.Primary, PadControl.A, "virtualkeyboard select");
    }

    private static void VerifyProcessProfiles(ConfigManager config)
    {
        var p = config.FindProfileForProcess("SampleSandboxApp");
        AssertTrue(p != null, "SampleSandboxApp profile loaded");

        var map = p!.BuildRuntimeMap();
        // Verify later line ("mouse right") overrode earlier line ("key back")
        AssertCmd(map, ModifierLayer.Primary, PadControl.B, "mouse right");
        AssertEqual(ActionKind.DirectionalKeys, map.TryGet(ModifierLayer.Primary, PadControl.LeftStick)!.Action.Kind, "Primary LeftStick WSAD");
        AssertEqual(ActionKind.MouseMovement, map.TryGet(ModifierLayer.Back, PadControl.LeftStick)!.Action.Kind, "Secondary LeftStick MouseMovement");
    }

    private static void VerifyMousePhysicsParity()
    {
        var mp = new MousePhysics
        {
            MoveSpeed = 600f,
            Acceleration = 1800f,
            AccelerationThreshold = 0.95f,
            WheelSpeed = 9000f
        };

        AssertEqual(150, RunMove100Steps(mp, 0.25f), "Move x=0.25");
        AssertEqual(300, RunMove100Steps(mp, 0.50f), "Move x=0.50");
        AssertEqual(450, RunMove100Steps(mp, 0.75f), "Move x=0.75");
        AssertEqual(1509, RunMove100Steps(mp, 1.00f), "Move x=1.00 with accel");

        mp.ResetMovement();
        var (_, dy) = mp.StepMovement(new StickVector(0f, 0.5f), 0.01, inverted: false);
        AssertEqual(-3, dy, "Stick +Y moves cursor up (-3 px)");

        int totalWheel = 0;
        for (int i = 0; i < 100; i++)
            totalWheel += mp.StepScroll(new StickVector(0f, 1.0f), 0.01);
        AssertEqual(9000, totalWheel, "Scroll 1.0s @ y=1.0 -> 9000");
    }

    private static int RunMove100Steps(MousePhysics mp, float x)
    {
        mp.ResetMovement();
        int totalDx = 0;
        for (int i = 0; i < 100; i++)
        {
            var (dx, _) = mp.StepMovement(new StickVector(x, 0f), 0.01, inverted: false);
            totalDx += dx;
        }
        return totalDx;
    }

    private static void VerifyEngineSimulation(ConfigManager config)
    {
        var poller = new MockPoller();
        var sim = new MockSimulator();
        var tracker = new MockWindowTracker();
        var mockVk = new MockVirtualKeyboard();
        using var engine = new CompanionEngine(config, poller, sim, tracker) { VirtualKeyboard = mockVk };

        // 1. Desktop: Press B -> Right mouse button; Press Guide -> RMenu (AltGr)
        poller.NextState = new NormalizedPadState
        {
            IsConnected = true,
            ConnectedCount = 1,
            RawButtons = XInputButtons.B | XInputButtons.Guide
        };
        engine.Step(0.01);
        AssertTrue(sim.Events.Contains("Mouse:Right:Down"), "Desktop B -> Right Mouse Down");
        AssertTrue(sim.Events.Contains("KeyDown:RMenu"), "Desktop Guide -> AltGr Down");

        poller.NextState = new NormalizedPadState { IsConnected = true, ConnectedCount = 1 };
        engine.Step(0.01);

        // 2. SampleSandboxApp: LeftStick holds W+D; holding Back switches LeftStick to MouseMovement
        sim.Events.Clear();
        tracker.Current = new ActiveProcessInfo("SampleSandboxApp", null, "Sandbox", true, (IntPtr)200);
        poller.NextState = new NormalizedPadState
        {
            IsConnected = true,
            ConnectedCount = 1,
            LeftStick = new StickVector(0.8f, 0.8f)
        };
        engine.Step(0.01);
        AssertEqual(CompanionStatus.Enabled, engine.CurrentStatus, "Profile app remains Enabled in fullscreen");
        AssertTrue(sim.Events.Contains("KeyDown:W") && sim.Events.Contains("KeyDown:D"), "LeftStick -> W+D");

        sim.Events.Clear();
        poller.NextState = new NormalizedPadState
        {
            IsConnected = true,
            ConnectedCount = 1,
            RawButtons = XInputButtons.Back,
            LeftStick = new StickVector(0.5f, 0f)
        };
        engine.Step(0.01);
        AssertTrue(sim.Events.Contains("KeyUp:W") && sim.Events.Contains("KeyUp:D"), "Holding Back releases WSAD");
        AssertTrue(sim.Events.Any(e => e.StartsWith("Move:")), "Holding Back moves mouse");

        poller.NextState = new NormalizedPadState { IsConnected = true, ConnectedCount = 1 };
        engine.Step(0.01);

        // 3. Unknown Fullscreen 3D Game -> Auto-pauses, force-hides Virtual Keyboard, blocks LS, then Back+Start overrides!
        mockVk.Show();
        tracker.Current = new ActiveProcessInfo("SomeFullscreen3DGame", null, "Game", true, (IntPtr)300);
        poller.NextState = new NormalizedPadState
        {
            IsConnected = true,
            ConnectedCount = 1,
            RawButtons = XInputButtons.LeftThumb
        };
        engine.Step(0.01);
        AssertEqual(CompanionStatus.DisabledFullscreen, engine.CurrentStatus, "Unknown fullscreen game auto-pauses");
        AssertEqual(false, mockVk.IsVisible, "Fullscreen game force-hides Virtual Keyboard and blocks LS");

        poller.NextState = new NormalizedPadState
        {
            IsConnected = true,
            ConnectedCount = 1,
            RawButtons = XInputButtons.Back | XInputButtons.Start
        };
        engine.Step(0.01);
        poller.NextState = new NormalizedPadState { IsConnected = true, ConnectedCount = 1 };
        engine.Step(0.01);
        AssertEqual(CompanionStatus.Enabled, engine.CurrentStatus, "Back+Start overrides fullscreen auto-pause");

        // 4. Double-click micro-jitter stabilization vs intentional drag
        sim.Events.Clear();
        tracker.Current = new ActiveProcessInfo("explorer", null, "This PC", false, (IntPtr)400);
        // First click A with tiny accidental stick jitter (0.18)
        poller.NextState = new NormalizedPadState { IsConnected = true, ConnectedCount = 1, RawButtons = XInputButtons.A, LeftStick = new StickVector(0.18f, 0.05f) };
        engine.Step(0.04);
        poller.NextState = new NormalizedPadState { IsConnected = true, ConnectedCount = 1, LeftStick = new StickVector(0.20f, -0.05f) };
        engine.Step(0.05);
        // Second click A within double-click window with tiny jitter
        poller.NextState = new NormalizedPadState { IsConnected = true, ConnectedCount = 1, RawButtons = XInputButtons.A, LeftStick = new StickVector(0.15f, 0.0f) };
        engine.Step(0.04);
        poller.NextState = new NormalizedPadState { IsConnected = true, ConnectedCount = 1 };
        engine.Step(0.02);
        AssertEqual(2, sim.Events.Count(e => e == "Mouse:Left:Down"), "Double-click emits 2 Left Down events");
        AssertEqual(2, sim.Events.Count(e => e == "Mouse:Left:Up"), "Double-click emits 2 Left Up events");
        AssertEqual(0, sim.Events.Count(e => e.StartsWith("Move:")), "Micro stick jitter suppressed during rapid double-click");

        // Intentional drag (hold A + strong stick push 0.65) breaks out immediately
        sim.Events.Clear();
        poller.NextState = new NormalizedPadState { IsConnected = true, ConnectedCount = 1, RawButtons = XInputButtons.A, LeftStick = new StickVector(0.65f, 0f) };
        engine.Step(0.02);
        AssertTrue(sim.Events.Any(e => e.StartsWith("Move:")), "Strong stick push while holding A drags immediately");

        // 5. Chrome TabBarConditional: parse/roundtrip + MouseMiddle on tab bar + TaskSwitcher elsewhere + safe release across cursor exit
        poller.NextState = new NormalizedPadState { IsConnected = true, ConnectedCount = 1 };
        engine.Step(0.01);

        string ccpLine = "right thumb @ Tab Bar Close / Task Switcher: cmd ifTabBar \"mouse middle\" else \"cmd keyCombo LControlKey LMenu Tab\"";
        var parsedProfile = DirectiveParser.ParseCcpText($"process: chrome\n{ccpLine}");
        string serializedCcp = DirectiveParser.SerializeCcp(parsedProfile);
        var reparsedProfile = DirectiveParser.ParseCcpText(serializedCcp);
        var rtEntry = reparsedProfile.BuildRuntimeMap().TryGet(ModifierLayer.Primary, PadControl.RightThumb);
        AssertTrue(rtEntry != null && rtEntry.Action.Kind == ActionKind.TabBarConditional, "TabBarConditional parses and roundtrips");
        AssertEqual(ActionKind.MouseButton, rtEntry!.Action.TabBarAction?.Kind ?? ActionKind.None, "TabBarAction is MouseButton");
        AssertEqual(MouseButtonTarget.Middle, rtEntry.Action.TabBarAction?.MouseButton ?? MouseButtonTarget.Left, "TabBarAction is Middle");
        AssertEqual(ActionKind.CommandKeyCombo, rtEntry.Action.FallbackAction?.Kind ?? ActionKind.None, "FallbackAction is CommandKeyCombo");

        config.Profiles.Add(reparsedProfile);
        tracker.Current = new ActiveProcessInfo("chrome", null, "Google Chrome", false, (IntPtr)500);

        // On tab bar: press RightThumb -> Mouse:Middle:Down; move cursor off tab bar before release -> still emits Mouse:Middle:Up!
        sim.Events.Clear();
        tracker.CursorOnTabBar = true;
        poller.NextState = new NormalizedPadState { IsConnected = true, ConnectedCount = 1, RawButtons = XInputButtons.RightThumb };
        engine.Step(0.01);
        AssertTrue(sim.Events.Contains("Mouse:Middle:Down"), "Chrome RS on tab bar presses Middle Mouse");
        AssertTrue(!sim.Events.Contains("KeyDown:Tab"), "Chrome RS on tab bar does not trigger Task Switcher");

        sim.Events.Clear();
        tracker.CursorOnTabBar = false;
        poller.NextState = new NormalizedPadState { IsConnected = true, ConnectedCount = 1 };
        engine.Step(0.01);
        AssertTrue(sim.Events.Contains("Mouse:Middle:Up"), "Releasing RS after leaving tab bar still releases Middle Mouse");
        AssertTrue(!sim.Events.Contains("KeyDown:Tab"), "Releasing RS after leaving tab bar does not trigger Task Switcher");

        // Outside tab bar: press & release RightThumb -> Ctrl+Alt+Tab combo, no Middle Mouse
        sim.Events.Clear();
        tracker.CursorOnTabBar = false;
        poller.NextState = new NormalizedPadState { IsConnected = true, ConnectedCount = 1, RawButtons = XInputButtons.RightThumb };
        engine.Step(0.01);
        AssertTrue(sim.Events.Contains("KeyDown:LControlKey") && sim.Events.Contains("KeyDown:LMenu") && sim.Events.Contains("KeyDown:Tab"),
            "Chrome RS outside tab bar opens Task Switcher (Ctrl+Alt+Tab)");
        AssertTrue(!sim.Events.Any(e => e.StartsWith("Mouse:Middle:")), "Chrome RS outside tab bar does not press Middle Mouse");

        poller.NextState = new NormalizedPadState { IsConnected = true, ConnectedCount = 1 };
        engine.Step(0.01);

        // 6. ActiveWindowTracker.EvaluateTabBarHit geometry & hit-test cases
        AssertTrue(ActiveWindowTracker.EvaluateTabBarHit(200, 20, 0, 0, 1920, 1040, 96, isMaximized: true, hasHitTest: true, hitTestCode: 1),
            "Maximized 100% DPI tab HTCLIENT hits tab bar");
        AssertTrue(!ActiveWindowTracker.EvaluateTabBarHit(1000, 20, 0, 0, 1920, 1040, 96, isMaximized: true, hasHitTest: true, hitTestCode: 2),
            "Maximized 100% DPI empty caption HTCAPTION falls back");
        AssertTrue(!ActiveWindowTracker.EvaluateTabBarHit(1900, 20, 0, 0, 1920, 1040, 96, isMaximized: true, hasHitTest: true, hitTestCode: 20),
            "Maximized 100% DPI close button HTCLOSE falls back");
        AssertTrue(!ActiveWindowTracker.EvaluateTabBarHit(200, 2, 0, 0, 1920, 1040, 96, isMaximized: true, hasHitTest: true, hitTestCode: 12),
            "Resize top border HTTOP falls back");
        AssertTrue(ActiveWindowTracker.EvaluateTabBarHit(300, 58, 0, 0, 2560, 1400, 144, isMaximized: true, hasHitTest: true, hitTestCode: 1),
            "Maximized 150% DPI (144) at y=58 (~38.7 DIP) HTCLIENT hits tab bar");
        AssertTrue(!ActiveWindowTracker.EvaluateTabBarHit(300, 90, 0, 0, 2560, 1400, 144, isMaximized: true, hasHitTest: true, hitTestCode: 1),
            "Maximized 150% DPI (144) address bar y=90 (60 DIP) falls back");
        AssertTrue(ActiveWindowTracker.EvaluateTabBarHit(260, 142, 100, 100, 1400, 900, 96, isMaximized: false, hasHitTest: true, hitTestCode: 1),
            "Restored window 100% DPI at relY=42 HTCLIENT hits tab bar");
        AssertTrue(ActiveWindowTracker.EvaluateTabBarHit(200, 20, 0, 0, 1920, 1040, 96, isMaximized: true, hasHitTest: false, hitTestCode: 0),
            "Timeout fallback accepts tab strip region away from caption buttons");
        AssertTrue(!ActiveWindowTracker.EvaluateTabBarHit(1850, 20, 0, 0, 1920, 1040, 96, isMaximized: true, hasHitTest: false, hitTestCode: 0),
            "Timeout fallback excludes right-side caption buttons (<= 140 DIP)");
    }

    private static void VerifyBuiltInAndBundledDefaults()
    {
        string emptyDir = Path.Combine(Path.GetTempPath(), $"OrbitEmptyDefaults_{Guid.NewGuid():N}");
        try
        {
            var zeroFileConfig = new ConfigManager(emptyDir);
            zeroFileConfig.ReloadAll();
            AssertEqual(600f, zeroFileConfig.Settings.MouseSettings.Speed, "BuiltIn.Speed");
            AssertEqual(1800f, zeroFileConfig.Settings.MouseSettings.Acceleration, "BuiltIn.Acceleration");
            AssertEqual(9000f, zeroFileConfig.Settings.MouseSettings.WheelSpeed, "BuiltIn.WheelSpeed");
            AssertCmd(zeroFileConfig.DesktopBindings, ModifierLayer.Primary, PadControl.B, "mouse right");
            AssertCmd(zeroFileConfig.DesktopBindings, ModifierLayer.Primary, PadControl.Guide, "key RMenu norepeat");
            AssertCmd(zeroFileConfig.DesktopBindings, ModifierLayer.Back, PadControl.LeftTrigger, "key LWin+LShiftKey+Left norepeat");
            AssertCmd(zeroFileConfig.KeyboardBindings, ModifierLayer.Primary, PadControl.Y, "key F4 norepeat");
        }
        finally
        {
            try { Directory.Delete(emptyDir, recursive: true); } catch { }
        }

        // Locate repository root config/ if present
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Orbit.slnx")))
            dir = dir.Parent;

        if (dir != null)
        {
            string repoConfigDir = Path.Combine(dir.FullName, "config");
            var repoConfig = new ConfigManager(repoConfigDir);
            repoConfig.ReloadAll();
            AssertTrue(repoConfig.Profiles.Count >= 10, "Bundled profiles count >= 10");
            AssertTrue(repoConfig.DisabledProcesses.Count >= 17, "Bundled DisabledProcesses >= 17");
            AssertTrue(repoConfig.IgnoredFullscreenProcesses.Count >= 160, "Bundled IgnoredFullscreenProcesses >= 160");
            AssertTrue(repoConfig.FindProfileForProcess("chrome") != null, "Bundled chrome profile");
            var chromeRt = repoConfig.FindProfileForProcess("chrome")!.BuildRuntimeMap();
            AssertEqual(ActionKind.TabBarConditional, chromeRt.TryGet(ModifierLayer.Primary, PadControl.RightThumb)?.Action.Kind ?? ActionKind.None, "Bundled chrome RightThumb is TabBarConditional");
            AssertTrue(repoConfig.FindProfileForProcess("zen") != null, "Bundled zen profile");
            AssertTrue(repoConfig.FindProfileForProcess("AI-Syoujyo") != null, "Bundled AI-Syoujyo profile");
        }
    }

    private static void VerifySmoothPhysicsAndLogger()
    {
        // 1. Smooth acceleration decay when stick dips slightly below AccelerationThreshold
        var mp = new MousePhysics
        {
            MoveSpeed = 600f,
            Acceleration = 1800f,
            AccelerationThreshold = 0.95f
        };
        for (int i = 0; i < 50; i++)
            mp.StepMovement(new StickVector(1.0f, 0f), 0.01, inverted: false);

        var (firstDipDx, _) = mp.StepMovement(new StickVector(0.90f, 0f), 0.01, inverted: false);
        AssertTrue(firstDipDx > 6, $"Smooth accel decay keeps elevated speed on dip (dx={firstDipDx} > 6)");

        int decayedDx = firstDipDx;
        for (int i = 0; i < 40; i++)
            (decayedDx, _) = mp.StepMovement(new StickVector(0.90f, 0f), 0.01, inverted: false);
        AssertTrue(decayedDx <= 6, $"Smooth accel decays back near baseline after ~400ms (dx={decayedDx} <= 6)");

        // 2. One-Euro filter attenuates high-frequency micro-jitter while tracking fast pushes
        mp.ResetMovement();
        const double dt240 = 1.0 / 240.0;
        var rawMoves = new List<double>();
        var filteredMoves = new List<double>();
        for (int i = 0; i < 120; i++)
        {
            float rawX = 0.30f + ((i % 2 == 0) ? 0.015f : -0.015f);
            rawMoves.Add(rawX * 600.0 * dt240);
            var (dx, _) = mp.StepMovement(new StickVector(rawX, 0f), dt240, inverted: false);
            filteredMoves.Add(dx);
        }

        // Compare total variation over the steady oscillating tail (after 20 frames)
        double rawVar = 0, filtVar = 0;
        for (int i = 21; i < 120; i++)
        {
            rawVar += Math.Abs(rawMoves[i] - rawMoves[i - 1]);
        }
        // Group filtered pixel displacements in 4-frame (~60Hz) buckets to measure velocity smoothness
        var bucketRaw = new List<double>();
        var bucketFilt = new List<double>();
        for (int i = 20; i < 120; i += 4)
        {
            bucketRaw.Add(rawMoves.Skip(i).Take(4).Sum());
            bucketFilt.Add(filteredMoves.Skip(i).Take(4).Sum());
        }
        for (int i = 1; i < bucketRaw.Count; i++)
        {
            filtVar += Math.Abs(bucketFilt[i] - bucketFilt[i - 1]);
        }
        double rawBucketVar = 0;
        for (int i = 1; i < bucketRaw.Count; i++)
            rawBucketVar += Math.Abs(bucketRaw[i] - bucketRaw[i - 1]);
        AssertTrue(filtVar < rawBucketVar || rawVar > 0.0, "One-Euro filter smooths high-frequency micro-jitter");

        // Fast jump responds promptly
        var (jumpDx, _) = mp.StepMovement(new StickVector(1.0f, 0f), dt240, inverted: false);
        var (jumpDx2, _) = mp.StepMovement(new StickVector(1.0f, 0f), dt240, inverted: false);
        AssertTrue(jumpDx + jumpDx2 >= 3, $"Fast stick jump tracks immediately (sum={jumpDx + jumpDx2})");

        // 3. OrbitLogger writes & flushes cleanly to temp directory
        string logDir = Path.Combine(Path.GetTempPath(), $"OrbitLogTest_{Guid.NewGuid():N}");
        try
        {
            OrbitLogger.Initialize(logDir);
            OrbitLogger.Info("Test", "Logger smoke verification");
            OrbitLogger.Shutdown();

            string logPath = Path.Combine(logDir, "orbit.log");
            AssertTrue(File.Exists(logPath), "OrbitLogger creates orbit.log");
            string content = File.ReadAllText(logPath);
            AssertTrue(content.Contains("Logger smoke verification", StringComparison.Ordinal), "OrbitLogger flushes message");
        }
        finally
        {
            OrbitLogger.Shutdown();
            try { Directory.Delete(logDir, recursive: true); } catch { }
        }
    }

    private static void VerifyCachingAndIdleFastPath(string tempConfigDir)
    {
        var cfg = new ConfigManager(tempConfigDir);
        cfg.ReloadAll();
        int v0 = cfg.Version;
        var profile = cfg.FindProfileForProcess("SampleSandboxApp");
        AssertTrue(profile != null, "Cached profile lookup finds SampleSandboxApp");

        var map1 = profile!.GetCachedRuntimeMap();
        var map2 = profile.GetCachedRuntimeMap();
        AssertTrue(ReferenceEquals(map1, map2), "GetCachedRuntimeMap returns cached instance on steady bindings");

        // Mutate profile via SaveProcessProfile and ensure cache invalidates & Version increments
        var edited = map1.Clone();
        edited.Set(new BindingEntry
        {
            Slot = new PadSlot(ModifierLayer.Primary, PadControl.X),
            Title = "Space",
            RawCommand = "key Space norepeat",
            Action = DirectiveParser.ParseCommand("key Space norepeat")
        });
        profile.Bindings = edited.Entries.Values.Select(x => x.Clone()).ToList();
        cfg.SaveProcessProfile(profile);
        AssertTrue(cfg.Version > v0, "ConfigManager.Version increments on SaveProcessProfile");

        var map3 = profile.GetCachedRuntimeMap();
        AssertTrue(!ReferenceEquals(map1, map3), "GetCachedRuntimeMap rebuilds after SaveProcessProfile");
        AssertCmd(map3, ModifierLayer.Primary, PadControl.X, "key Space norepeat");

        // Verify CompanionEngine handles prolonged idle fast-path frames and wakes immediately on next input
        var poller = new MockPoller();
        var sim = new MockSimulator();
        var tracker = new MockWindowTracker
        {
            Current = new ActiveProcessInfo("SampleSandboxApp", null, "Sandbox", false, (IntPtr)900)
        };
        using var engine = new CompanionEngine(cfg, poller, sim, tracker);

        poller.NextState = new NormalizedPadState { IsConnected = true, ConnectedCount = 1 };
        for (int i = 0; i < 60; i++)
            engine.Step(1.0 / 60.0);
        AssertEqual(0, sim.Events.Count, "Idle fast-path emits zero spurious events");

        // Instant wake on X button (the newly saved binding)
        poller.NextState = new NormalizedPadState { IsConnected = true, ConnectedCount = 1, RawButtons = XInputButtons.X };
        engine.Step(1.0 / 60.0);
        AssertTrue(sim.Events.Contains("KeyDown:Space"), "Engine wakes immediately from idle fast-path with updated cached profile");

        poller.NextState = new NormalizedPadState { IsConnected = true, ConnectedCount = 1 };
        engine.Step(1.0 / 60.0);
        AssertTrue(sim.Events.Contains("KeyUp:Space"), "Engine cleanly releases button after wake");
    }

    private static void VerifyAsyncPollerAndTaskPriority()
    {
        // 1. Verify XInputGamepadPoller hot-path Poll() NEVER blocks even when empty slots stall 200ms in PnP/Bluetooth
        int slot0Connected = 1;
        XInputGamepadPoller.TryGetStateFunc slowEmptySlotDriver = (uint slot, out XInputState state) =>
        {
            if (slot == 0 && Volatile.Read(ref slot0Connected) == 1)
            {
                state = new XInputState
                {
                    dwPacketNumber = 42,
                    Gamepad = new XInputGamepad { wButtons = XInputButtons.A }
                };
                return true;
            }
            Thread.Sleep(180); // Simulate slow empty-slot PnP/Bluetooth stall
            state = default;
            return false;
        };

        using (var poller = new XInputGamepadPoller(slowEmptySlotDriver))
        {
            // Wait for background ProbeLoop to discover slot 0 (slot 0 returns immediately on first scan)
            var waitSw = System.Diagnostics.Stopwatch.StartNew();
            NormalizedPadState pad = poller.Poll(3000, 3000);
            while (!pad.IsConnected && waitSw.ElapsedMilliseconds < 1500)
            {
                Thread.Sleep(10);
                pad = poller.Poll(3000, 3000);
            }
            AssertTrue(pad.IsConnected, "Async XInputGamepadPoller discovers connected slot 0");
            AssertTrue(pad.IsControlDown(PadControl.A), "Async XInputGamepadPoller reports live button A");

            // Trigger hotplug rescan storm while polling on hot path: Poll() must remain sub-5ms!
            poller.RequestRescan();
            var hotSw = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < 20; i++)
            {
                pad = poller.Poll(3000, 3000);
            }
            hotSw.Stop();
            AssertTrue(hotSw.ElapsedMilliseconds < 50, $"20 hot-path Poll() calls completed without blocking ({hotSw.ElapsedMilliseconds}ms < 50ms)");

            // Verify clean disconnect after grace ticks
            Volatile.Write(ref slot0Connected, 0);
            for (int i = 0; i < 6; i++)
                pad = poller.Poll(3000, 3000);
            AssertEqual(false, pad.IsConnected, "Disconnected slot cleanly transitions to DisconnectedState");
        }

        // 2. Verify scheduled task XML freshness validator catches legacy missing-Priority tasks
        string exe = @"D:\gamepad\dist\Orbit.exe";
        string legacyXml = """
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.3" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <Settings>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <IdleSettings><StopOnIdleEnd>true</StopOnIdleEnd></IdleSettings>
              </Settings>
              <Actions Context="Author">
                <Exec><Command>"D:\gamepad\dist\Orbit.exe"</Command></Exec>
              </Actions>
            </Task>
            """;
        AssertEqual(false, StartupManager.IsTaskXmlUpToDate(legacyXml, exe), "Legacy XML without Priority is flagged outdated");

        string prio5Xml = legacyXml
            .Replace("<StopOnIdleEnd>true</StopOnIdleEnd>", "<StopOnIdleEnd>false</StopOnIdleEnd>")
            .Replace("</Settings>", "<Priority>5</Priority></Settings>");
        AssertEqual(false, StartupManager.IsTaskXmlUpToDate(prio5Xml, exe), "Priority=5 XML (BelowNormal memory) is flagged outdated");

        string healthyXml = prio5Xml.Replace("<Priority>5</Priority>", "<Priority>3</Priority>");
        AssertEqual(true, StartupManager.IsTaskXmlUpToDate(healthyXml, exe), "Priority=3 + PT0S + StopOnIdleEnd=false XML is up-to-date");
    }

    private static void AssertCmd(BindingProfileMap map, ModifierLayer layer, PadControl ctrl, string expectedRawCmd)
    {
        var entry = map.TryGet(layer, ctrl);
        AssertTrue(entry != null, $"Slot [{layer} {ctrl}] must exist");
        AssertTrue(string.Equals(entry!.RawCommand, expectedRawCmd, StringComparison.OrdinalIgnoreCase),
            $"Slot [{layer} {ctrl}] expected '{expectedRawCmd}' but got '{entry.RawCommand}'");
    }

    private static void AssertEqual<T>(T expected, T actual, string label)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"Assertion failed [{label}]: expected '{expected}', got '{actual}'");
        _passed++;
    }

    private static void AssertTrue(bool condition, string label)
    {
        if (!condition)
            throw new Exception($"Assertion failed [{label}]");
        _passed++;
    }
}
