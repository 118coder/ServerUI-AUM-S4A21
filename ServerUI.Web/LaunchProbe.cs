using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using ServerUI.Services;
using ServerUI.Web.Bridge;

namespace ServerUI.Web;

/// <summary>
/// `--launchtest`：验证 v2.30 的服务端启动链路（不依赖 bat），全程在沙箱里跑。
///
/// 沙箱结构（exe 所在目录必须有 launchtest.marker，否则拒绝执行）：
///   &lt;sandbox&gt;\launchtest.marker
///   &lt;sandbox&gt;\ServerUI.exe
///   &lt;sandbox&gt;\AUM管理组件\ServerS4A21-AUM\dist\win-x64\DfoServer.exe   （假服务端）
///
/// 覆盖三件事：
///   1. 直启：LaunchMode=direct，端口就绪前不返回（证明不会像旧版那样 5 秒就放行）
///   2. stderr 落盘 + 优雅停服：不走 bat 也能拿到错误输出、也能用 'q' 停掉
///   3. 兜底：把 exe 藏起来后必须自动回退到 start-server.bat
/// </summary>
internal static class LaunchProbe
{
    private const string MarkerName = "launchtest.marker";
    private const int FakePort = 7004;

    internal static int Run()
    {
        var sb = new StringBuilder();
        var baseDir = Paths.Base;
        if (!File.Exists(Path.Combine(baseDir, MarkerName)))
        {
            Console.WriteLine("{\"ok\":false,\"error\":\"拒绝执行：缺少 " + MarkerName + "（非沙箱目录）\"}");
            return 3;
        }

        var serverRoot = Path.Combine(baseDir, "AUM管理组件", "ServerS4A21-AUM");
        var distDir = Path.Combine(serverRoot, "dist", "win-x64");
        var realExe = Path.Combine(distDir, "DfoServer.exe");
        var parkedExe = Path.Combine(distDir, "DfoServer.exe.parked");
        var bat = Path.Combine(serverRoot, "start-server.bat");
        var stderrLog = Path.Combine(serverRoot, "server-stderr.log");
        var crashMarker = Path.Combine(distDir, "fake-crash.marker");

        if (!File.Exists(realExe))
        {
            Console.WriteLine("{\"ok\":false,\"error\":\"沙箱缺少假服务端 " + realExe + "\"}");
            return 3;
        }

        var svc = new ServerService { MainPort = FakePort, ReadyTimeoutMs = 30000 };
        var ok = true;
        var exit = 1;

        void Check(string name, bool pass, string detail)
        {
            sb.AppendLine((pass ? "PASS " : "FAIL ") + name + (detail == null ? "" : "  " + detail));
            if (!pass) ok = false;
        }

        try
        {
            // ---------- 1. 直启 + 等端口就绪 ----------
            var sw = Stopwatch.StartNew();
            svc.Start(serverRoot);
            var startMs = sw.ElapsedMilliseconds;
            Check("launchMode=direct", svc.LaunchMode == "direct", svc.LaunchMode);
            Check("launcherAlive", svc.IsBatRunning, "");

            // 假服务端要"加载"6 秒才开始监听；就绪返回前必须跨过这段时间
            var ready = svc.WaitUntilReady(0, null);
            sw.Stop();
            Check("ready", ready, "waitedMs=" + sw.ElapsedMilliseconds);
            Check("waitedColdLoad", sw.ElapsedMilliseconds >= 5000, "waitedMs=" + sw.ElapsedMilliseconds);
            Check("startReturnedFast", startMs < 4000, "startMs=" + startMs);

            // 直启路径故意不重定向 std 句柄（否则 Console.ReadKey 失效），
            // 诊断改由 server.log 承担 —— 这里验证"没有 stderr 也能说人话"。
            Thread.Sleep(300);
            var diag = svc.DiagnosticTail(5);
            Check("diagFromServerLog", diag.Contains("[FAKE]"), diag.Replace((char)13, ' ').Replace((char)10, '|'));
            Check("stderrLogNotUsed", svc.StderrLogPath == null, "stderrLog=" + (svc.StderrLogPath ?? "(null)"));

            // ---------- 2. 优雅停服（'q'）----------
            var sw2 = Stopwatch.StartNew();
            svc.Stop();
            sw2.Stop();
            Check("stopped", !svc.IsBatRunning, "stopMs=" + sw2.ElapsedMilliseconds);
            Check("gracefulQuit", sw2.ElapsedMilliseconds < 12000, "stopMs=" + sw2.ElapsedMilliseconds);
            Check("noGracefulFalsePositive", svc.UnexpectedExitUtc == null, "unexpectedExit=" + svc.UnexpectedExitUtc);

            // ---------- 3. 启动即崩：立刻失败 + 带出 stderr ----------
            File.WriteAllText(crashMarker, "1", new UTF8Encoding(false));
            // 崩溃时不要回退 bat（沙箱没有真 bat 语义），只验证「不空等超时」
            var svc2 = new ServerService { MainPort = FakePort, ReadyTimeoutMs = 30000 };
            svc2.Start(serverRoot);
            var sw3 = Stopwatch.StartNew();
            var ready2 = svc2.WaitUntilReady(0, null);
            sw3.Stop();
            Check("crashNotReady", !ready2, "");
            Check("crashFailsFast", sw3.ElapsedMilliseconds < 8000, "waitedMs=" + sw3.ElapsedMilliseconds);
            Check("crashDiag", svc2.DiagnosticTail(5).Contains("simulated startup crash"), svc2.DiagnosticTail(1));
            try { svc2.Stop(); } catch { }
            try { File.Delete(crashMarker); } catch { }

            // ---------- 4. 兜底：exe 不可用时回退 bat ----------
            File.WriteAllText(bat, "@echo off\r\necho [FAKEBAT] start-server.bat reached\r\nexit /b 0\r\n",
                new UTF8Encoding(false));
            File.Move(realExe, parkedExe);
            var svc3 = new ServerService { MainPort = FakePort, ReadyTimeoutMs = 1500 };
            try
            {
                svc3.Start(serverRoot);
                Check("fallbackToBat", svc3.LaunchMode == "bat", svc3.LaunchMode);
                // 假 bat 立刻退出 → 不应把 1500ms 等满
                var sw4 = Stopwatch.StartNew();
                var ready3 = svc3.WaitUntilReady(0, null);
                sw4.Stop();
                Check("batStubNotReady", !ready3, "");
                Check("batStubFailsFast", sw4.ElapsedMilliseconds < 1400, "waitedMs=" + sw4.ElapsedMilliseconds);
            }
            finally
            {
                try { svc3.Stop(); } catch { }
                try { if (File.Exists(parkedExe)) File.Move(parkedExe, realExe); } catch { }
                try { if (File.Exists(bat)) File.Delete(bat); } catch { }
            }

            // ---------- 5. 客户端：直启 DNF.exe（bat 只做兜底）----------
            var gameRoot = baseDir;
            var aumRoot = Path.Combine(baseDir, "AUM管理组件");
            var localBat = Path.Combine(gameRoot, "本地游戏S4.bat");
            var fakeDnf = Path.Combine(gameRoot, "DNF.exe");
            var argsLog = Path.Combine(gameRoot, "dnf-args.log");
            try
            {
                // 5a. 参数要从 bat 里解析（只读文本、不执行），bat 改了 IP/端口也能跟上
                File.WriteAllText(localBat,
                    "@echo off\r\nstart \"\" \"DNF.exe\" 7?10.20.30.40?7001?10038?tok-from-bat?1?0?0?0\r\n",
                    new UTF8Encoding(false));
                // 假客户端 = dist 目录里的 DNF.*（framework-dependent apphost 需要配套 dll/deps/runtimeconfig）
                var stubDnf = Path.Combine(distDir, "DNF.exe");
                if (!File.Exists(stubDnf))
                {
                    Check("clientStubPresent", false, stubDnf);
                }
                else
                {
                    foreach (var f in new[] { "DNF.exe", "DNF.dll", "DNF.deps.json", "DNF.runtimeconfig.json" })
                    {
                        var src = Path.Combine(distDir, f);
                        if (File.Exists(src)) File.Copy(src, Path.Combine(gameRoot, f), true);
                    }
                }
                try { if (File.Exists(argsLog)) File.Delete(argsLog); } catch { }

                var cli = new ClientService();
                var okCli = cli.Start(gameRoot, aumRoot);
                Check("clientDirect", okCli && cli.LaunchMode == "direct", cli.LaunchMode);
                Check("clientArgsFromBat",
                    cli.ArgsSource == "localBat" && cli.LaunchArgs.Contains("10.20.30.40"),
                    cli.ArgsSource + " " + cli.LaunchArgs);

                // 假客户端把收到的 argv 写进 dnf-args.log（cwd = 游戏根）
                var got = "";
                for (var i = 0; i < 30; i++)
                {
                    Thread.Sleep(200);
                    if (File.Exists(argsLog)) { got = File.ReadAllText(argsLog); if (got.Length > 0) break; }
                }
                Check("clientArgvDelivered",
                    got.Contains("argc=1") && got.Contains("10.20.30.40"),
                    got.Replace((char)13, ' ').Replace((char)10, '|'));
                Check("clientCwdIsGameRoot",
                    got.IndexOf(gameRoot, StringComparison.OrdinalIgnoreCase) >= 0, gameRoot);

                // 5b. bat 都不在 → 用内置默认参数（没有 bat 也能进游戏）
                try { File.Delete(localBat); } catch { }
                var cli2 = new ClientService();
                var okCli2 = cli2.Start(gameRoot, aumRoot);
                Check("clientBuiltinArgs",
                    okCli2 && cli2.ArgsSource == "builtin" && cli2.LaunchArgs == ClientService.DefaultArgs,
                    cli2.ArgsSource);

                // 5c. DNF.exe 不在 → 必须回退 bat，而且要真的执行到
                Thread.Sleep(600);   // 等 5b 那个 stub 进程彻底退出，否则文件被占用删不掉
                for (var i = 0; i < 10 && File.Exists(fakeDnf); i++)
                {
                    try { File.Delete(fakeDnf); } catch { }
                    if (File.Exists(fakeDnf)) Thread.Sleep(200);
                }
                Check("clientExeRemoved", !File.Exists(fakeDnf), fakeDnf);
                var ranMarker = Path.Combine(gameRoot, "bat-ran.log");
                try { if (File.Exists(ranMarker)) File.Delete(ranMarker); } catch { }
                File.WriteAllText(localBat, "@echo off\r\necho ran>" + ranMarker + "\r\n", new UTF8Encoding(false));
                var cli3 = new ClientService();
                var okCli3 = cli3.Start(gameRoot, aumRoot);
                Check("clientFallbackBat", okCli3 && cli3.LaunchMode == "local", cli3.LaunchMode);
                Thread.Sleep(1500);
                Check("clientBatExecuted", File.Exists(ranMarker), ranMarker);
                // 5d. bat 里只是 tasklist 提到 DNF.exe 时，不能被误当成启动参数
                File.WriteAllText(localBat,
                    "@echo off\r\ntasklist /fi \"imagename eq DNF.exe\" 2>nul\r\n",
                    new UTF8Encoding(false));
                var cli4 = new ClientService();
                cli4.ReadArgsFromBats(gameRoot, aumRoot);
                Check("clientNoFalsePositive", cli4.ArgsSource == "builtin", cli4.ArgsSource);

            }
            finally
            {
                try { if (File.Exists(fakeDnf)) File.Delete(fakeDnf); } catch { }
                try { if (File.Exists(localBat)) File.Delete(localBat); } catch { }
                try { if (File.Exists(argsLog)) File.Delete(argsLog); } catch { }
            }

            sb.AppendLine("ok: " + ok);
            exit = ok ? 0 : 1;
        }
        catch (Exception ex)
        {
            sb.AppendLine("error: " + ex);
            exit = 1;
        }
        finally
        {
            try { svc.Stop(); } catch { }
            try { if (File.Exists(parkedExe) && !File.Exists(realExe)) File.Move(parkedExe, realExe); } catch { }
        }

        Console.WriteLine(sb.ToString());
        return exit;
    }
}
