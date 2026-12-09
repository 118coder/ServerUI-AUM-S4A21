using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace ServerUI.Web.Bridge;

/// <summary>
/// GM 工具启动器（自愈 + 多路回退）。
///
/// 背景：GM 工具是「框架依赖」发布（runtimeconfig 里是 frameworks），但历史更新曾把
/// 一整套「自包含」运行时文件（hostfxr/coreclr/hostpolicy…）残留在 publish 目录里。
/// apphost（DfoGmTool.exe）看到同目录的 hostfxr.dll 就按自包含方式找运行时 → "No frameworks were found" → 打不开。
///
/// 这里在启动前做「自愈」：仅当判定为框架依赖时，删除这些残留运行时文件（无害，框架依赖本就不该有）；
/// 然后按「dotnet xx.dll → 原生 apphost」顺序尝试，谁能真正监听 5051 就用谁。
/// 这样无论更新过程怎样覆盖，用户点【GM工具】都能被自动修好并启动，无需懂源码/重编译。
/// </summary>
internal static class GmToolLauncher
{
    internal const int Port = 5051;

    // 只删这些“运行时装载器/核心”文件：框架依赖程序绝不应自带，残留时会让 apphost 误判为自包含。
    private static readonly string[] StaleRuntimeFiles =
    {
        "hostfxr.dll", "hostpolicy.dll", "coreclr.dll", "clrjit.dll",
        "System.Private.CoreLib.dll", "System.Private.CoreLib.ni.dll",
        "mscordaccore.dll", "mscordbi.dll", "createdump.exe"
    };

    internal sealed class Result
    {
        public bool Ok { get; set; }
        public bool Listening { get; set; }
        public bool UsedDotnet { get; set; }
        public string Method { get; set; } = "";
        public string Error { get; set; } = "";
        public List<string> Repaired { get; set; } = new List<string>();
        public string Output { get; set; } = "";
        public int Pid { get; set; }
    }

    internal static string PublishDir() => Path.GetDirectoryName(Paths.GmToolExe);
    internal static string DllPath() => Path.Combine(PublishDir(), "DfoGmTool.dll");

    /// <summary>是否为框架依赖发布（runtimeconfig 有 frameworks 且无 includedFrameworks）。</summary>
    internal static bool IsFrameworkDependent()
    {
        try
        {
            var rc = Path.Combine(PublishDir(), "DfoGmTool.runtimeconfig.json");
            if (!File.Exists(rc)) return false;
            var t = File.ReadAllText(rc);
            return t.IndexOf("\"frameworks\"", StringComparison.Ordinal) >= 0
                && t.IndexOf("\"includedFrameworks\"", StringComparison.Ordinal) < 0;
        }
        catch { return false; }
    }

    /// <summary>删除残留运行时文件（仅框架依赖时）。返回被删除清单。</summary>
    internal static List<string> RepairStaleRuntime()
    {
        var removed = new List<string>();
        if (!IsFrameworkDependent()) return removed;
        var dir = PublishDir();
        foreach (var name in StaleRuntimeFiles)
        {
            var p = Path.Combine(dir, name);
            try
            {
                if (File.Exists(p)) { File.Delete(p); removed.Add(name); }
            }
            catch { /* 被占用则忽略，后续 dotnet 启动不受影响 */ }
        }
        return removed;
    }

    internal static string FindDotnet()
    {
        try
        {
            var env = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
            if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) return env;
        }
        catch { }
        try
        {
            var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var p = Path.Combine(pf, "dotnet", "dotnet.exe");
            if (File.Exists(p)) return p;
        }
        catch { }
        try
        {
            var p = Path.Combine(Paths.SdkDir, "dotnet.exe");
            if (File.Exists(p)) return p;
        }
        catch { }
        try
        {
            var path = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var d in path.Split(';'))
            {
                if (string.IsNullOrWhiteSpace(d)) continue;
                try { var p = Path.Combine(d.Trim(), "dotnet.exe"); if (File.Exists(p)) return p; } catch { }
            }
        }
        catch { }
        return null;
    }

    internal static bool IsListening(int timeoutMs = 300)
    {
        try
        {
            using var c = new TcpClient();
            var ar = c.BeginConnect("127.0.0.1", Port, null, null);
            if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) return false;
            c.EndConnect(ar);
            return true;
        }
        catch { return false; }
    }

    private static bool WaitListening(int ms)
    {
        var end = Environment.TickCount + ms;
        while (Environment.TickCount < end)
        {
            if (IsListening(300)) return true;
            Thread.Sleep(250);
        }
        return IsListening(300);
    }

    internal static void KillExisting()
    {
        // 优先按上次记录的 PID 结束（dotnet 宿主启动时进程名是 dotnet.exe，按名字杀不到）
        try
        {
            var pf = Path.Combine(PublishDir(), ".gm.pid");
            if (File.Exists(pf))
            {
                if (int.TryParse(File.ReadAllText(pf).Trim(), out var pid) && pid > 0)
                {
                    try { using var p = Process.GetProcessById(pid); p.Kill(); } catch { }
                }
                try { File.Delete(pf); } catch { }
            }
        }
        catch { }
        try
        {
            foreach (var p in Process.GetProcessesByName("DfoGmTool"))
            {
                try { p.Kill(); } catch { }
            }
        }
        catch { }
    }

    /// <summary>自愈并启动 GM 工具；返回首个真正监听 5051 的结果。</summary>
    internal static Result Start(string serverBin, int waitMs = 9000)
    {
        var r = new Result();
        var dir = PublishDir();
        if (!File.Exists(Paths.GmToolExe)) { r.Error = "未找到 GM 工具：" + Paths.GmToolExe; return r; }
        if (!File.Exists(DllPath())) { r.Error = "未找到 DfoGmTool.dll：" + DllPath(); return r; }

        KillExisting();
        Thread.Sleep(300);

        var candidates = new List<(string label, string host, string args, bool dotnet)>();
        if (IsFrameworkDependent())
        {
            r.Repaired = RepairStaleRuntime();
            // 先试原生 apphost（进程名 = DfoGmTool，便于再次启动时清理）；失败再走 dotnet。
            candidates.Add(("apphost", Paths.GmToolExe, "--server-bin \"" + serverBin + "\"", false));
            var dn = FindDotnet();
            if (dn != null)
                candidates.Add(("dotnet", dn, "\"" + DllPath() + "\" --server-bin \"" + serverBin + "\"", true));
        }
        else
        {
            candidates.Add(("self-contained", Paths.GmToolExe, "--server-bin \"" + serverBin + "\"", false));
        }

        var log = new StringBuilder();
        foreach (var c in candidates)
        {
            var proc = TryStart(c.host, c.args, dir, serverBin, log);
            if (proc == null) continue;
            if (WaitListening(waitMs))
            {
                r.Ok = true; r.Listening = true; r.UsedDotnet = c.dotnet;
                r.Method = c.label; r.Pid = SafePid(proc); r.Output = log.ToString();
                try { File.WriteAllText(Path.Combine(dir, ".gm.pid"), r.Pid.ToString()); } catch { }
                return r;
            }
            try { if (!proc.HasExited) proc.Kill(); } catch { }
            lock (log) log.AppendLine("[尝试失败] " + c.label + " 未监听 " + Port);
        }

        r.Ok = false; r.Listening = false;
        r.Error = "GM 工具未能启动（已尝试: " + string.Join(" / ", candidates.ConvertAll(x => x.label)) + "）";
        r.Output = log.ToString();
        return r;
    }

    private static Process TryStart(string host, string args, string workdir, string serverBin, StringBuilder log)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = host,
                Arguments = args,
                WorkingDirectory = workdir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.Environment["DFO_GM_SERVER_BIN"] = serverBin;
            psi.Environment["DOTNET_EnableCET"] = "0";
            var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
            p.OutputDataReceived += (s, e) => { if (e.Data != null) lock (log) log.AppendLine(e.Data); };
            p.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (log) log.AppendLine(e.Data); };
            p.Start();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            Thread.Sleep(350);
            if (p.HasExited && !IsListening(300))
            {
                int code = -1; try { code = p.ExitCode; } catch { }
                lock (log) log.AppendLine("[进程已退出] " + host + " code=" + code);
                return p;
            }
            return p;
        }
        catch (Exception ex)
        {
            lock (log) log.AppendLine("[启动异常] " + host + " : " + ex.Message);
            return null;
        }
    }

    private static int SafePid(Process p) { try { return p.Id; } catch { return 0; } }
}
