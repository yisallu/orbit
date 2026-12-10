using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Xml.Linq;
using Microsoft.Win32;

namespace OpenGamepadCompanion.Core.SystemIntegration;

public static class StartupManager
{
    public const string RunRegistryValueName = "Orbit";
    public const string ScheduledTaskName = "Orbit_ElevatedStartup";

    private const int ProcessMemoryPriorityClass = 0;
    private const int ProcessPowerThrottlingClass = 4;
    private const int ProcessIoPriorityClass = 33;
    private const uint MEMORY_PRIORITY_NORMAL = 5;
    private const int IO_PRIORITY_NORMAL = 2;
    private const uint PROCESS_POWER_THROTTLING_CURRENT_VERSION = 1;
    private const uint PROCESS_POWER_THROTTLING_EXECUTION_SPEED = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_POWER_THROTTLING_STATE
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessInformation(IntPtr hProcess, int processInformationClass, out uint processInformation, uint processInformationSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(IntPtr hProcess, int processInformationClass, ref uint processInformation, uint processInformationSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(IntPtr hProcess, int processInformationClass, ref PROCESS_POWER_THROTTLING_STATE processInformation, uint processInformationSize);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr processHandle, int processInformationClass, out int processInformation, int processInformationLength, out int returnLength);

    [DllImport("ntdll.dll")]
    private static extern int NtSetInformationProcess(IntPtr processHandle, int processInformationClass, ref int processInformation, int processInformationLength);

    /// <summary>
    /// Restores interactive CPU, Memory, and I/O priorities and disables Windows EcoQoS throttling.
    /// Crucial when Orbit is launched by Windows Task Scheduler (whose default Priority=7 imposes
    /// BelowNormal CPU, MemoryPriority=2, and IoPriority=1, causing severe paging and UI/input stalls).
    /// </summary>
    public static string EnsureInteractiveProcessPriority()
    {
        IntPtr hProc = GetCurrentProcess();
        string cpuBefore = "?";
        string cpuAfter = "?";
        uint memBefore = 0, memAfter = 0;
        int ioBefore = -1, ioAfter = -1;

        try
        {
            using var proc = Process.GetCurrentProcess();
            cpuBefore = proc.PriorityClass.ToString();
            if (proc.PriorityClass is ProcessPriorityClass.Idle or ProcessPriorityClass.BelowNormal or ProcessPriorityClass.Normal)
            {
                proc.PriorityClass = ProcessPriorityClass.AboveNormal;
            }
            cpuAfter = proc.PriorityClass.ToString();
        }
        catch
        {
            // Keep running even if OS denies priority boost
        }

        try
        {
            GetProcessInformation(hProc, ProcessMemoryPriorityClass, out memBefore, sizeof(uint));
            if (memBefore < MEMORY_PRIORITY_NORMAL)
            {
                uint desiredMem = MEMORY_PRIORITY_NORMAL;
                SetProcessInformation(hProc, ProcessMemoryPriorityClass, ref desiredMem, sizeof(uint));
            }
            GetProcessInformation(hProc, ProcessMemoryPriorityClass, out memAfter, sizeof(uint));
        }
        catch
        {
            // Ignore on older OS builds
        }

        try
        {
            NtQueryInformationProcess(hProc, ProcessIoPriorityClass, out ioBefore, sizeof(int), out _);
            if (ioBefore >= 0 && ioBefore < IO_PRIORITY_NORMAL)
            {
                int desiredIo = IO_PRIORITY_NORMAL;
                NtSetInformationProcess(hProc, ProcessIoPriorityClass, ref desiredIo, sizeof(int));
            }
            NtQueryInformationProcess(hProc, ProcessIoPriorityClass, out ioAfter, sizeof(int), out _);
        }
        catch
        {
            // Ignore if ntdll call fails
        }

        try
        {
            var throttle = new PROCESS_POWER_THROTTLING_STATE
            {
                Version = PROCESS_POWER_THROTTLING_CURRENT_VERSION,
                ControlMask = PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
                StateMask = 0 // Explicitly disable EcoQoS / Efficiency Mode
            };
            SetProcessInformation(hProc, ProcessPowerThrottlingClass, ref throttle, (uint)Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>());
        }
        catch
        {
            // Ignore on Windows versions without PowerThrottling API
        }

        return $"CPU={cpuBefore}->{cpuAfter}, Mem={memBefore}->{memAfter}, IO={ioBefore}->{ioAfter}";
    }

    public static bool IsRunningAsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static bool IsOriginalControllerCompanionRunning()
    {
        try
        {
            return Process.GetProcessesByName("ControllerCompanion").Length > 0;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsWindowsGameBarCapturingGuideButton()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\GameBar");
            if (key == null)
                return false;
            var val = key.GetValue("UseNexusForGameBarEnabled");
            return val is int i && i == 1;
        }
        catch
        {
            return false;
        }
    }

    public static bool SetWindowsGameBarGuideCapture(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\GameBar");
            key.SetValue("UseNexusForGameBarEnabled", enabled ? 1 : 0, RegistryValueKind.DWord);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsWindowsControllerToVkDisabled()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Input\Settings\ControllerProcessor\ControllerToVKMapping");
            var val = key?.GetValue("Enabled");
            return val is int i && i == 0;
        }
        catch
        {
            return false;
        }
    }

    public static (bool Success, string Message) SetWindowsControllerToVkDisabled(bool disabled)
    {
        try
        {
            using var key = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Microsoft\Input\Settings\ControllerProcessor\ControllerToVKMapping");
            key.SetValue("Enabled", disabled ? 0 : 1, RegistryValueKind.DWord);
            return disabled
                ? (true, "✓ 已写入屏蔽系统摇杆方向键映射（重启电脑后完全生效）")
                : (true, "已恢复 Windows 默认手柄系统导航（重启电脑后生效）");
        }
        catch (UnauthorizedAccessException)
        {
            return (false, "需要管理员权限写入系统注册表，请以管理员身份运行 Orbit 后重试");
        }
        catch (Exception ex)
        {
            return (false, $"修改系统手柄导航设置失败: {ex.Message}");
        }
    }

    public static void RetireLegacyControllerCompanion()
    {
        try
        {
            foreach (var p in Process.GetProcessesByName("ControllerCompanion"))
            {
                try { p.Kill(); } catch { }
            }

            // Remove "controllercompanion" from HKCU Accessibility Configuration so atbroker.exe doesn't auto-launch it on login
            using (var accKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows NT\CurrentVersion\Accessibility", writable: true))
            {
                if (accKey?.GetValue("Configuration") is string cfg &&
                    cfg.Contains("controllercompanion", StringComparison.OrdinalIgnoreCase))
                {
                    var remaining = cfg
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Where(item => !item.Equals("controllercompanion", StringComparison.OrdinalIgnoreCase))
                        .ToArray();
                    accKey.SetValue("Configuration", string.Join(',', remaining), RegistryValueKind.String);
                }
            }

            using (var runKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true))
            {
                if (runKey != null)
                {
                    foreach (var name in runKey.GetValueNames())
                    {
                        if (name.Contains("ControllerCompanion", StringComparison.OrdinalIgnoreCase))
                            runKey.DeleteValue(name, throwOnMissingValue: false);
                    }
                }
            }
        }
        catch
        {
            // Ignore
        }
    }

    public static void RetireLegacyXboxDoubaoVoice()
    {
        try
        {
            foreach (var p in Process.GetProcessesByName("XboxDoubaoVoice"))
            {
                try { p.Kill(); } catch { }
            }
            using var runKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            runKey?.DeleteValue("XboxDoubaoVoice", throwOnMissingValue: false);
            RunSchtasks("/Change /TN \"XboxDoubaoVoice\" /Disable");
        }
        catch
        {
            // Ignore
        }
    }

    public static bool IsElevatedTaskInstalled()
    {
        return RunSchtasks($"/Query /TN \"{ScheduledTaskName}\"") == 0;
    }

    public static bool IsElevatedTaskUpToDate(string expectedExePath)
    {
        var (exitCode, xmlText) = RunSchtasksWithOutput($"/Query /TN \"{ScheduledTaskName}\" /XML");
        if (exitCode != 0 || string.IsNullOrWhiteSpace(xmlText))
            return false;

        return IsTaskXmlUpToDate(xmlText, expectedExePath);
    }

    public static bool IsTaskXmlUpToDate(string xmlText, string expectedExePath)
    {
        try
        {
            var doc = XDocument.Parse(xmlText);
            var settings = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Settings");
            if (settings == null)
                return false;

            string? prioText = settings.Elements().FirstOrDefault(e => e.Name.LocalName == "Priority")?.Value?.Trim();
            if (!int.TryParse(prioText, out int prio) || prio > 4)
                return false;

            string? timeLimit = settings.Elements().FirstOrDefault(e => e.Name.LocalName == "ExecutionTimeLimit")?.Value?.Trim();
            if (!string.Equals(timeLimit, "PT0S", StringComparison.OrdinalIgnoreCase))
                return false;

            string? stopOnIdle = settings.Descendants().FirstOrDefault(e => e.Name.LocalName == "StopOnIdleEnd")?.Value?.Trim();
            if (string.Equals(stopOnIdle, "true", StringComparison.OrdinalIgnoreCase))
                return false;

            string? cmd = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Command")?.Value?.Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(cmd))
                return false;

            string normCmd = Path.GetFullPath(cmd);
            string normExpected = Path.GetFullPath(expectedExePath);
            return string.Equals(normCmd, normExpected, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static bool TryTriggerElevatedTask()
    {
        return RunSchtasks($"/Run /TN \"{ScheduledTaskName}\"") == 0;
    }

    public static bool TryRelaunchAsAdmin(string exePath, string arguments)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = arguments,
                UseShellExecute = true,
                Verb = "runas"
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Applies user startup registration.
    /// - If runOnAdminPopups is true, installs an elevated logon Scheduled Task (HIGHEST privileges) so SendInput works across UAC / admin windows!
    /// - Otherwise uses standard HKCU\Software\Microsoft\Windows\CurrentVersion\Run.
    /// </summary>
    public static (bool Success, string Message) ApplySystemStartup(string exePath, bool runOnStartup, bool runOnAdminPopups)
    {
        try
        {
            using var runKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);

            if (!runOnStartup && !runOnAdminPopups)
            {
                runKey?.DeleteValue(RunRegistryValueName, throwOnMissingValue: false);
                RunSchtasks($"/Delete /TN \"{ScheduledTaskName}\" /F");
                return (true, "已取消开机自启动注册。");
            }

            if (runOnAdminPopups)
            {
                // Register high-privilege logon scheduled task with ExecutionTimeLimit=PT0S and battery-safe settings
                // so mouse/keyboard simulation works over Administrator windows without 72h or battery auto-kill!
                runKey?.DeleteValue(RunRegistryValueName, throwOnMissingValue: false);
                int code = CreateElevatedScheduledTaskXml(exePath);
                if (code == 0)
                    return (true, "已注册管理员级登录自启计划任务（支持跨管理员窗口控制，无运行时长限制）。");

                // Fallback to HKCU Run if non-elevated process couldn't create RL HIGHEST task
                runKey?.SetValue(RunRegistryValueName, $"\"{exePath}\" --minimized");
                return (false, "当前非管理员权限，已先注册普通开机自启；如需注册管理员窗口自启计划任务，请以管理员身份运行本程序再点应用。");
            }
            else
            {
                RunSchtasks($"/Delete /TN \"{ScheduledTaskName}\" /F");
                runKey?.SetValue(RunRegistryValueName, $"\"{exePath}\" --minimized");
                return (true, "已注册开机自动运行。");
            }
        }
        catch (Exception ex)
        {
            return (false, $"设置启动项失败: {ex.Message}");
        }
    }

    private static int CreateElevatedScheduledTaskXml(string exePath)
    {
        string userId;
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            userId = id.Name;
        }
        catch
        {
            userId = Environment.UserName;
        }

        string escapedUser = SecurityElement.Escape(userId) ?? userId;
        string escapedExe = SecurityElement.Escape(exePath) ?? exePath;
        string xml = $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <Triggers>
                <LogonTrigger>
                  <Enabled>true</Enabled>
                </LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{escapedUser}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>true</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <IdleSettings>
                  <StopOnIdleEnd>false</StopOnIdleEnd>
                  <RestartOnIdle>false</RestartOnIdle>
                </IdleSettings>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <RunOnlyIfIdle>false</RunOnlyIfIdle>
                <WakeToRun>false</WakeToRun>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>3</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{escapedExe}</Command>
                  <Arguments>--minimized</Arguments>
                </Exec>
              </Actions>
            </Task>
            """;

        string tempPath = Path.Combine(Path.GetTempPath(), $"OrbitTask_{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(tempPath, xml, Encoding.Unicode);
            return RunSchtasks($"/Create /TN \"{ScheduledTaskName}\" /XML \"{tempPath}\" /F");
        }
        finally
        {
            try { File.Delete(tempPath); } catch { }
        }
    }

    private static int RunSchtasks(string arguments)
    {
        return RunSchtasksWithOutput(arguments).ExitCode;
    }

    private static (int ExitCode, string StdOut) RunSchtasksWithOutput(string arguments)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = arguments,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (proc == null)
                return (-1, "");
            var errTask = proc.StandardError.ReadToEndAsync();
            string output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(4000);
            try { errTask.Wait(500); } catch { }
            return (proc.ExitCode, output);
        }
        catch
        {
            return (-1, "");
        }
    }
}
