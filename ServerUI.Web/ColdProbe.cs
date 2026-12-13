using System;
using System.Diagnostics;
using ServerUI.Services;
using ServerUI.Web.Bridge;

namespace ServerUI.Web;

/// <summary>
/// `--coldtest`：真实目录冷启动体检。
///
/// 必须显式设置 AUM_COLD_TEST=1 才会执行，且服务端必须没在跑（否则拒绝）。
/// 作用：在真实部署目录上量出「启动 → 端口就绪」到底多久、走的是哪条链路、
/// 停服是不是真的优雅退出。改过启动链路之后拿它回归，比看日志猜靠谱得多。
/// </summary>
internal static class ColdProbe
{
    internal static int Run()
    {
        if (Environment.GetEnvironmentVariable("AUM_COLD_TEST") != "1")
        {
            Console.WriteLine("{\"ok\":false,\"error\":\"rejected: AUM_COLD_TEST=1 required\"}");
            return 3;
        }

        var svc = new ServerService();
        if (svc.IsBatRunning || ServerService.IsDfoServerRunning(Paths.DistDir))
        {
            Console.WriteLine("{\"ok\":false,\"error\":\"server already running, stop it first\"}");
            return 3;
        }

        var sw = Stopwatch.StartNew();
        svc.Start(Paths.ServerRoot);
        var startMs = sw.ElapsedMilliseconds;

        var ready = svc.WaitUntilReady(0, m => Console.WriteLine("  " + m));
        sw.Stop();
        var readyMs = sw.ElapsedMilliseconds;

        Console.WriteLine("launchMode=" + svc.LaunchMode
            + " startMs=" + startMs
            + " ready=" + ready
            + " readyMs=" + readyMs
            + " port=" + svc.MainPort);

        if (!ready)
        {
            Console.WriteLine("diag=" + svc.DiagnosticTail(10));
            try { svc.Stop(); } catch { }
            return 1;
        }

        var sw2 = Stopwatch.StartNew();
        svc.Stop();
        sw2.Stop();
        Console.WriteLine("stopMs=" + sw2.ElapsedMilliseconds + " stillRunning=" + svc.IsBatRunning);
        return 0;
    }
}
