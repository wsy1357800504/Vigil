using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace GuanlanGuard;

/// <summary>
/// Guanlan Vigil 看门狗（隐藏计划任务 GuanlanVigilGuard，SYSTEM 身份，开机 / 登录自动启动）：
/// · 不再注册为 Windows 服务，因此不会出现在「服务」列表（包括火绒启动项管理 → 服务项）中；
/// · 放在任务计划程序的隐藏任务中（Hidden=true，IgnoreNew，每分钟重复触发一次兜底），
///   在活动用户会话中启动主程序（--minimized）并设置高优先级；
/// · 主程序被任务管理器等结束后自动重新拉起（除非主程序退出前写入了 allow_exit.flag）；
/// · no_autostart.flag 存在时开机 / 登录时不自动启动（但手动启动后仍会被守护）；
/// · 主程序退出 / 卸载验证通过后写入 allow_exit.flag，本看门狗消费后不再拉起。
/// · 兼容旧版：--install 会停止并删除旧的 GuanlanVigilGuard 服务；--uninstall 同时清理任务与旧服务。
/// </summary>
internal static class Program
{
    // 位于 \Microsoft\Windows\ 下的隐藏任务：火绒启动项管理（Autoruns）不显示系统目录下的计划任务，
    // 同时 Task Scheduler 中仍可正常管理；任务名/作者保持真实，不仿冒具体系统任务。
    private const string TaskFullName = @"\Microsoft\Windows\GuanlanVigil\Guard";
    private const string LegacyServiceName = "GuanlanVigilGuard";
    private const uint CREATE_UNICODE_ENVIRONMENT = 0x400, CREATE_NEW_PROCESS_GROUP = 0x200;
    private const uint MAXIMUM_ALLOWED = 0x02000000;
    private const int SecurityImpersonation = 2, TokenPrimary = 1;
    private const uint HIGH_PRIORITY_CLASS = 0x00000080;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct STARTUPINFO { public int cb; public string? lpReserved, lpDesktop, lpTitle; public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags; public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError; }
    [StructLayout(LayoutKind.Sequential)] private struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public uint dwProcessId, dwThreadId; }

    [DllImport("kernel32.dll")] private static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("wtsapi32.dll", SetLastError = true)] private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool DuplicateTokenEx(IntPtr existing, uint access, IntPtr attrs, int impLevel, int tokenType, out IntPtr newToken);
    [DllImport("userenv.dll", SetLastError = true)] private static extern bool CreateEnvironmentBlock(out IntPtr env, IntPtr token, bool inherit);
    [DllImport("userenv.dll", SetLastError = true)] private static extern bool DestroyEnvironmentBlock(IntPtr env);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool CreateProcessAsUser(IntPtr token, string? app, StringBuilder cmdLine, IntPtr procAttrs, IntPtr threadAttrs, bool inherit, uint flags, IntPtr env, string? cwd, ref STARTUPINFO si, out PROCESS_INFORMATION pi);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetPriorityClass(IntPtr hProcess, uint cls);

    private static volatile bool _stop;
    private static string _exe = "";
    private static string _dir = "";
    private static string TaskXmlPath => Path.Combine(_dir, "guard_task.xml");

    private static int Main(string[] args)
    {
        _dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "GuanlanVigilGuard");
        try { Directory.CreateDirectory(_dir); } catch { }
        if (args.Length >= 2 && args[0] == "--install") { _exe = args[1]; return InstallGuard(args[1]); }
        if (args.Length >= 1 && args[0] == "--uninstall") return UninstallGuard();
        if (args.Length >= 2 && (args[0] == "--daemon" || args[0] == "--run" || args[0] == "--service")) { _exe = args[1]; return RunDaemon(); }
        return 2;
    }

    // ---------------- 安装 / 卸载（计划任务） ----------------

    private static int InstallGuard(string appExe)
    {
        try
        {
            // 1) 停止并删除旧版 Windows 服务（若存在），并结束旧的守护进程
            StopAndDeleteLegacyService();
            KillOtherGuardProcesses();
            // 清理残留的“允许退出”标记：安装完成后看门狗应按开机自启设置正常拉起主程序
            try { File.Delete(Path.Combine(_dir, "allow_exit.flag")); } catch { }

            // 2) 生成隐藏计划任务 XML（SYSTEM 身份、最高权限、任务计划程序内隐藏）
            string guardExe = Environment.ProcessPath ?? "";
            if (string.IsNullOrEmpty(guardExe) || !File.Exists(guardExe)) return 2;
            string xml = BuildTaskXml(guardExe, appExe);
            try { File.WriteAllText(TaskXmlPath, xml, Encoding.Unicode); } catch { return 3; }

            // 3) 创建（或覆盖）任务并立即运行
            int rc = Run("schtasks.exe", $"/Create /TN \"{TaskFullName}\" /XML \"{TaskXmlPath}\" /F");
            if (rc != 0) return 4;
            Run("schtasks.exe", $"/Run /TN \"{TaskFullName}\"");
            return 0;
        }
        catch { return 9; }
    }

    private static int UninstallGuard()
    {
        try
        {
            Run("schtasks.exe", $"/End /TN \"{TaskFullName}\"");
            StopAndDeleteLegacyService();
            KillOtherGuardProcesses();
            Run("schtasks.exe", $"/Delete /TN \"{TaskFullName}\" /F");
            // 清理旧版根目录任务（若存在）
            Run("schtasks.exe", "/Delete /TN \"\\GuanlanVigilGuard\" /F");
            try { File.Delete(TaskXmlPath); } catch { }
            return 0;
        }
        catch { return 0; }
    }

    private static string BuildTaskXml(string guardExe, string appExe)
    {
        string escGuard = XmlEscape(guardExe);
        string escArgs = XmlEscape($"--daemon \"{appExe}\"");
        string escDir = XmlEscape(Path.GetDirectoryName(guardExe) ?? "");
        return $@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.4"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <RegistrationInfo>
    <Author>Guanlan Vigil</Author>
    <Description>Guanlan Vigil 看门狗：在活动用户会话启动主程序（高优先级），主程序被结束后自动重新拉起。</Description>
    <URI>{TaskFullName}</URI>
  </RegistrationInfo>
  <Triggers>
    <BootTrigger>
      <Enabled>true</Enabled>
      <Delay>PT20S</Delay>
      <Repetition>
        <Interval>PT1M</Interval>
        <StopAtDurationEnd>false</StopAtDurationEnd>
      </Repetition>
    </BootTrigger>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <Delay>PT5S</Delay>
      <Repetition>
        <Interval>PT1M</Interval>
        <StopAtDurationEnd>false</StopAtDurationEnd>
      </Repetition>
    </LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id=""Author"">
      <UserId>S-1-5-18</UserId>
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
    <Hidden>true</Hidden>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <UseUnifiedSchedulingEngine>true</UseUnifiedSchedulingEngine>
    <WakeToRun>false</WakeToRun>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>7</Priority>
  </Settings>
  <Actions Context=""Author"">
    <Exec>
      <Command>{escGuard}</Command>
      <Arguments>{escArgs}</Arguments>
      <WorkingDirectory>{escDir}</WorkingDirectory>
    </Exec>
  </Actions>
</Task>
";
    }

    private static string XmlEscape(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;").Replace("'", "&apos;");
    }

    private static void StopAndDeleteLegacyService()
    {
        try
        {
            Run("sc.exe", $"stop {LegacyServiceName}");
            Thread.Sleep(700);
            Run("sc.exe", $"delete {LegacyServiceName}");
        }
        catch { }
    }

    private static void KillOtherGuardProcesses()
    {
        try
        {
            int self = Environment.ProcessId;
            foreach (var p in Process.GetProcessesByName("GuanlanGuard"))
            {
                try
                {
                    if (p.Id == self) continue;
                    p.Kill(true);
                    try { p.WaitForExit(1500); } catch { }
                }
                catch { }
                finally { try { p.Dispose(); } catch { } }
            }
        }
        catch { }
    }

    private static int Run(string file, string args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = file,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using var p = Process.Start(psi);
            if (p == null) return -1;
            if (!p.WaitForExit(30000)) return -2;
            return p.ExitCode;
        }
        catch { return -1; }
    }

    // ---------------- 守护主循环 ----------------

    private static int RunDaemon()
    {
        var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); _stop = true; };
        WorkerLoop(cts.Token);
        return 0;
    }

    private static void Log(string msg)
    {
        try
        {
            string f = Path.Combine(_dir, "guard.log");
            if (File.Exists(f) && new FileInfo(f).Length > 150 * 1024) File.Delete(f);
            File.AppendAllText(f, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {msg}\r\n", Encoding.UTF8);
        }
        catch { }
    }

    private static void WorkerLoop(CancellationToken ct)
    {
        // 启动时读取一次“开机自启”开关：关闭时不主动拉起主程序（之后用户手动启动仍会被守护）
        bool autoStartAllowed = true;
        try { autoStartAllowed = !File.Exists(Path.Combine(_dir, "no_autostart.flag")); } catch { }
        bool awaitingInitialLaunch = autoStartAllowed;
        bool seenRunning = false;
        long pausedUntil = 0;
        long lastFailLog = 0;
        Log("guard loop started (" + TaskFullName + "), exe=" + _exe + ", autoStart=" + autoStartAllowed);
        while (!_stop && !ct.IsCancellationRequested)
        {
            try
            {
                string allowFlag = Path.Combine(_dir, "allow_exit.flag");
                if (File.Exists(allowFlag))
                {
                    try { File.Delete(allowFlag); } catch { }
                    seenRunning = false;
                    awaitingInitialLaunch = false;
                    pausedUntil = Environment.TickCount64 + 8000;
                    Log("allow_exit consumed");
                }
                bool running = IsAppRunning();
                if (running)
                {
                    if (!seenRunning) Log("app running");
                    seenRunning = true;
                    awaitingInitialLaunch = false;
                }
                else
                {
                    bool paused = Environment.TickCount64 < pausedUntil;
                    if (!paused && (seenRunning || awaitingInitialLaunch))
                    {
                        if (LaunchApp())
                        {
                            seenRunning = true;
                            awaitingInitialLaunch = false;
                            Log("launched app");
                        }
                        else
                        {
                            long nowTicks = Environment.TickCount64;
                            if (nowTicks - lastFailLog > 15000)
                            {
                                lastFailLog = nowTicks;
                                Log("launch pending (no active user session yet?), err=" + Marshal.GetLastWin32Error());
                            }
                        }
                    }
                }
            }
            catch (Exception ex) { Log("loop error: " + ex.Message); }
            Thread.Sleep(1500);
        }
        Log("guard loop stopped");
    }

    private static bool IsAppRunning()
    {
        try
        {
            string name = Path.GetFileNameWithoutExtension(_exe);
            var ps = Process.GetProcessesByName(name);
            bool any = ps.Length > 0;
            foreach (var p in ps) { try { p.Dispose(); } catch { } }
            return any;
        }
        catch { return false; }
    }

    private static bool LaunchApp()
    {
        if (string.IsNullOrEmpty(_exe) || !File.Exists(_exe)) return false;
        uint session = WTSGetActiveConsoleSessionId();
        if (session == 0xFFFFFFFF) return false;
        if (!WTSQueryUserToken(session, out IntPtr userToken)) return false;
        IntPtr primary = IntPtr.Zero, env = IntPtr.Zero;
        try
        {
            if (!DuplicateTokenEx(userToken, MAXIMUM_ALLOWED, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out primary)) return false;
            CreateEnvironmentBlock(out env, primary, false);
            var si = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>() };
            var cmd = new StringBuilder($"\"{_exe}\" --minimized");
            string cwd = Path.GetDirectoryName(_exe) ?? "";
            bool ok = CreateProcessAsUser(primary, _exe, cmd, IntPtr.Zero, IntPtr.Zero, false, CREATE_UNICODE_ENVIRONMENT | CREATE_NEW_PROCESS_GROUP, env, cwd, ref si, out PROCESS_INFORMATION pi);
            if (ok)
            {
                try { SetPriorityClass(pi.hProcess, HIGH_PRIORITY_CLASS); } catch { }
                try { CloseHandle(pi.hThread); CloseHandle(pi.hProcess); } catch { }
            }
            return ok;
        }
        finally
        {
            if (env != IntPtr.Zero) { try { DestroyEnvironmentBlock(env); } catch { } }
            if (primary != IntPtr.Zero) CloseHandle(primary);
            CloseHandle(userToken);
        }
    }
}
