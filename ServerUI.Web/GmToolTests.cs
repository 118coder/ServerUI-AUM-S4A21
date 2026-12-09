using System;
using System.IO;
using ServerUI.Web.Bridge;

namespace ServerUI.Web;

/// <summary>
/// `--gmtest`：GM 工具「自愈启动」验收（对真实部署目录，只做启动+端口探测，不改数据、不建库）。
/// 故意在 publish 目录塞入假的 hostfxr/coreclr/hostpolicy（模拟更新覆盖后的“混合残留”），
/// 断言 GmToolLauncher 能删掉残留并成功监听 5051。跑完会结束测试进程。
/// </summary>
internal static class GmToolTests
{
    internal static int Run(string[] args)
    {
        try
        {
            var exe = Paths.GmToolExe;
            var dir = Path.GetDirectoryName(exe);
            Console.WriteLine("gmExe=" + exe);
            if (!File.Exists(exe)) { Console.WriteLine("FAIL: GM 工具不存在（请用 AUM_AD_ROOT 指向真实 AUM 管理组件目录）"); return 2; }
            Console.WriteLine("frameworkDependent=" + GmToolLauncher.IsFrameworkDependent());

            int planted = 0;
            if (GmToolLauncher.IsFrameworkDependent())
            {
                foreach (var n in new[] { "hostfxr.dll", "coreclr.dll", "hostpolicy.dll" })
                {
                    var p = Path.Combine(dir, n);
                    if (!File.Exists(p)) { File.WriteAllText(p, ""); planted++; }
                }
            }
            Console.WriteLine("plantedStaleFiles=" + planted);

            var r = GmToolLauncher.Start(Paths.DistDir, 9000);
            Console.WriteLine("ok=" + r.Ok + " listening=" + r.Listening + " method=" + r.Method + " usedDotnet=" + r.UsedDotnet + " pid=" + r.Pid);
            Console.WriteLine("repaired=" + string.Join(",", r.Repaired));
            if (!string.IsNullOrWhiteSpace(r.Output)) Console.WriteLine("output=" + r.Output.Replace("\r", " ").Replace("\n", " | "));
            if (!string.IsNullOrWhiteSpace(r.Error)) Console.WriteLine("error=" + r.Error);

            bool staleGone = true;
            foreach (var n in new[] { "hostfxr.dll", "coreclr.dll", "hostpolicy.dll" })
                if (File.Exists(Path.Combine(dir, n))) staleGone = false;
            Console.WriteLine("staleGone=" + staleGone);

            try { GmToolLauncher.KillExisting(); } catch { }

            bool pass = r.Ok && r.Listening && staleGone;
            Console.WriteLine(pass ? "GMTOOL TEST PASS" : "GMTOOL TEST FAIL");
            return pass ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine("GMTOOL TEST ERROR: " + ex.Message);
            return 3;
        }
    }
}
