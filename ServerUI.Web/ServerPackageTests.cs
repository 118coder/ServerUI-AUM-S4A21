using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ServerUI.Web.Bridge;

namespace ServerUI.Web;

/// <summary>
/// `--servertest`：服务端/GM 预编译包的沙箱安装验收（真实网络、临时目录）。
///
/// 造一个假的服务端目录（含 Data/inventory.db），跑真实的 ServerPackage：
///   · 必须装到真实二进制（DfoServer.exe 变大）
///   · Data/inventory.db 必须原样保留
///   · 必须写 .aum-server-version 标记
///   · GM 工具必须落到 dfogmtool/publish
/// </summary>
internal static class ServerPackageTests
{
    internal static int Run(string[] args)
    {
        var root = Path.Combine(Path.GetTempPath(), "ServerUI-servertest-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        var dist = Path.Combine(root, "dist", "win-x64");
        var gm = Path.Combine(root, "dfogmtool");
        var pass = 0;
        var fail = 0;

        try
        {
            Directory.CreateDirectory(Path.Combine(dist, "Data"));
            File.WriteAllText(Path.Combine(dist, "DfoServer.exe"), "OLD");
            File.WriteAllText(Path.Combine(dist, "Data", "inventory.db"), "KEEP-ME");

            Console.WriteLine("servertest root: " + root);
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            var logPath = Path.Combine(root, "更新日志.txt");
            var outcome = ServerPackage.TryUpdateAsync(
                dist, gm,
                m => Console.WriteLine("[log] " + m),
                (p, l) => Console.WriteLine("[progress] " + (int)p + "% " + l),
                cts.Token, logPath).GetAwaiter().GetResult();

            Check(ref pass, ref fail, "通道接管", outcome.Handled, "handled=" + outcome.Handled);
            Check(ref pass, ref fail, "安装成功", outcome.Ok, "ok=" + outcome.Ok + " err=" + outcome.Error);

            var exe = Path.Combine(dist, "DfoServer.exe");
            var exeLen = File.Exists(exe) ? new FileInfo(exe).Length : 0;
            Check(ref pass, ref fail, "服务端 exe 已替换", exeLen > 100_000, "size=" + exeLen);

            var db = Path.Combine(dist, "Data", "inventory.db");
            var dbText = File.Exists(db) ? File.ReadAllText(db) : "(missing)";
            Check(ref pass, ref fail, "Data/inventory.db 未被覆盖", dbText == "KEEP-ME", "content=" + dbText);

            var marker = Path.Combine(dist, ServerPackage.MarkerName);
            var markerText = File.Exists(marker) ? File.ReadAllText(marker) : "";
            Check(ref pass, ref fail, "已写入版本标记", markerText.Contains(outcome.Commit ?? "\u0000"),
                "marker=" + markerText.Replace("\r", " ").Replace("\n", " "));

            var logText = File.Exists(logPath) ? File.ReadAllText(logPath) : "";
            Check(ref pass, ref fail, "更新日志已写入", logText.Contains("预编译发行包") && logText.Contains("更新历史"),
                "logLen=" + logText.Length);

            var gmExe = Path.Combine(gm, "publish", "DfoGmTool.exe");
            Check(ref pass, ref fail, "GM 工具已安装", File.Exists(gmExe),
                File.Exists(gmExe) ? "ok" : "(missing)");

            // 再跑一次：标记里 commit + 版本都匹配时必须判定"已是最新"（不应重复下载）
            var again = ServerPackage.TryUpdateAsync(
                dist, gm, m => Console.WriteLine("[log2] " + m), null, cts.Token, logPath)
                .GetAwaiter().GetResult();
            Check(ref pass, ref fail, "二次运行判定已是最新", again.Handled && again.Ok && again.UpToDate,
                "handled=" + again.Handled + " ok=" + again.Ok + " upToDate=" + again.UpToDate);
        }
        catch (Exception ex)
        {
            Console.WriteLine("[FAIL] 测试框架异常：" + ex.Message);
            fail++;
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }

        Console.WriteLine();
        Console.WriteLine("===== 汇总：" + pass + " 通过 / " + fail + " 失败 =====");
        return fail == 0 ? 0 : 1;
    }

    private static void Check(ref int pass, ref int fail, string name, bool ok, string actual)
    {
        if (ok) { pass++; Console.WriteLine("[PASS] " + name); }
        else { fail++; Console.WriteLine("[FAIL] " + name); }
        Console.WriteLine("       实际: " + actual);
    }
}