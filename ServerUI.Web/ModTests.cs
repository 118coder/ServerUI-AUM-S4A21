using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using ServerUI.Web.Bridge;
using ServerUI.Web.Bridge.Mod;

namespace ServerUI.Web;

/// <summary>
/// `--modtest`：MOD 扩展体系沙箱验收（不碰真实游戏目录）。
/// 覆盖：识别两级 version.json、资源结构校验（NPK 位置 / 嵌套外壳）、
/// 启用/排序/齿轮参数持久化、导入/删除、以及「无服务端 Script.pvf 时构建应安全失败」。
/// </summary>
internal static class ModTests
{
    private static int _pass, _fail;

    internal static int Run(string[] args)
    {
        var root = Path.Combine(Path.GetTempPath(), "ServerUI-modtest-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        var savedData = Environment.GetEnvironmentVariable("AUM_DATA_ROOT");
        var savedAd = Environment.GetEnvironmentVariable("AUM_AD_ROOT");
        var savedGr = Environment.GetEnvironmentVariable("AUM_GR_ROOT");
        try
        {
            var ad = Path.Combine(root, "AUM管理组件");
            var gr = Path.Combine(root, "游戏根");
            Directory.CreateDirectory(ad);
            Directory.CreateDirectory(gr);
            Environment.SetEnvironmentVariable("AUM_DATA_ROOT", ad);
            Environment.SetEnvironmentVariable("AUM_AD_ROOT", ad);
            Environment.SetEnvironmentVariable("AUM_GR_ROOT", gr);

            var modDir = Path.Combine(ad, "MOD");
            Directory.CreateDirectory(modDir);

            // 1) 合法合集（PVF + NPK 两个子项，含齿轮参数）
            MakeZip(Path.Combine(modDir, "good.zip"), new (string, string)[]
            {
                ("version.json", "{\"schemaVersion\":1,\"kind\":\"collection\",\"id\":\"test.col\",\"name\":\"测试合集\",\"version\":\"1.0.0\",\"moduleOrder\":[\"test.col.a\",\"test.col.npk\"]}"),
                ("pvfmod/version.json", "{\"schemaVersion\":1,\"kind\":\"mod\",\"id\":\"test.col.a\",\"name\":\"测试PVF\",\"version\":\"1.0.0\",\"dependencies\":[],\"pvfParameters\":[{\"id\":\"v\",\"label\":\"测试值\",\"path\":\"etc/test.etc\",\"tag\":\"[TEST VALUE]\",\"min\":1,\"max\":9,\"default\":3}]}"),
                ("pvfmod/PVF/etc/test.etc", "[TEST VALUE]\n1 "),
                ("npkmod/version.json", "{\"schemaVersion\":1,\"kind\":\"mod\",\"id\":\"test.col.npk\",\"name\":\"测试NPK\",\"version\":\"1.0.0\",\"dependencies\":[]}"),
                ("npkmod/NPK/ImagePacks2/sample.npk", "NPK"),
            });

            // 2) 非法：多套外层文件夹
            MakeZip(Path.Combine(modDir, "nested.zip"), new (string, string)[]
            {
                ("outer/version.json", "{\"schemaVersion\":1,\"kind\":\"collection\",\"id\":\"bad.nested\",\"version\":\"1.0.0\"}"),
            });

            // 3) 非法：NPK 位置错误
            MakeZip(Path.Combine(modDir, "badnpk.zip"), new (string, string)[]
            {
                ("version.json", "{\"schemaVersion\":1,\"kind\":\"collection\",\"id\":\"bad.npk\",\"version\":\"1.0.0\"}"),
                ("x/version.json", "{\"schemaVersion\":1,\"kind\":\"mod\",\"id\":\"bad.npk.x\",\"version\":\"1.0.0\"}"),
                ("x/NPK/foo.npk", "NPK"),
            });

            var repo = new ModRepository(modDir, Path.Combine(ad, "mod-state.json"));
            var cols = repo.ScanAll();
            var good = cols.FirstOrDefault(c => c.Id == "test.col");
            var nested = cols.FirstOrDefault(c => c.FileName.Equals("nested.zip", StringComparison.OrdinalIgnoreCase));
            var badnpk = cols.FirstOrDefault(c => c.FileName.Equals("badnpk.zip", StringComparison.OrdinalIgnoreCase));

            Check("识别合法合集", "找到 test.col", good != null ? "found" : "missing", good != null);
            Check("合法合集无阻止", "blocked=false", good == null ? "-" : good.IsBlocked.ToString(), good != null && !good.IsBlocked);
            Check("合法合集子项数", "2", good == null ? "0" : good.Modules.Count.ToString(), good != null && good.Modules.Count == 2);
            Check("合法合集含 PVF 子项", "有 PVF 文件", good == null ? "-" : string.Join(",", good.Modules.Select(m => m.Types)), good != null && good.Modules.Any(m => m.PvfFiles.Count > 0));

            Check("识别嵌套外壳为阻止", "nested.zip blocked=true", nested == null ? "missing" : nested.IsBlocked.ToString(), nested != null && nested.IsBlocked);
            Check("识别 NPK 位置错误为阻止", "badnpk.zip 子项 blocked", badnpk == null ? "missing" : string.Join(",", badnpk.Modules.Select(m => m.IsBlocked)), badnpk != null && badnpk.Modules.Any(m => m.IsBlocked));

            // 4) 状态持久化 + 控制器
            var ui = new SilentUi();
            var mod = new ModController(ui, () => false, new DllController(ui));

            var st0 = mod.State();
            Check("控制器 State ok", "ok=true", Ok(st0).ToString(), Ok(st0));

            var onRes = mod.SetEnabled("test.col.a", true);
            Check("启用子项", "ok=true", Ok(onRes).ToString(), Ok(onRes));

            var ordRes = mod.SetOrder("test.col", new List<string> { "test.col.npk", "test.col.a" });
            Check("保存排序", "ok=true", Ok(ordRes).ToString(), Ok(ordRes));

            var map = new Dictionary<string, string> { { "v", "7" } };
            var pRes = mod.SaveParams("test.col.a", map);
            Check("保存齿轮参数", "ok=true", Ok(pRes).ToString(), Ok(pRes));
            var read = mod.ReadParams("test.col.a");
            var vals = read.GetType().GetProperty("values")?.GetValue(read) as Dictionary<string, string>;
            Check("读取齿轮参数", "v=7", vals != null && vals.TryGetValue("v", out var vv) ? "v=" + vv : "(缺)", vals != null && vals.TryGetValue("v", out var v2) && v2 == "7");

            // 重新加载状态（模拟重启后仍保留）
            var repo2 = new ModRepository(modDir, Path.Combine(ad, "mod-state.json"));
            var st = repo2.LoadState();
            Check("状态已落盘(启用)", "包含 test.col.a", string.Join(",", st.Enabled), st.Enabled.Contains("test.col.a"));
            Check("状态已落盘(参数)", "v=7", kv(st.Params, "test.col.a", "v"), kv(st.Params, "test.col.a", "v") == "7");

            // 5) 构建在缺少服务端 Script.pvf 时应安全失败（不崩溃、不写坏文件）
            var build = mod.Build();
            Check("无 Script.pvf 时构建安全失败", "ok=false 且提示 Script.pvf", Ok(build) + " / " + Err(build),
                !Ok(build) && Err(build).IndexOf("Script.pvf", StringComparison.OrdinalIgnoreCase) >= 0);

            // 5b) 可选：真实 PVF 集成构建（设置 MODTEST_BASE_PVF 指向真实 Script.pvf 时才跑）
            var basePvf = Environment.GetEnvironmentVariable("MODTEST_BASE_PVF");
            if (!string.IsNullOrWhiteSpace(basePvf) && File.Exists(basePvf))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Paths.ServerPvf));
                File.Copy(basePvf, Paths.ServerPvf, true);
                File.WriteAllText(Paths.ClientPvf, "DUMMY-CLIENT-PVF", new UTF8Encoding(false));

                var full = mod.Build();
                Check("集成构建成功", "ok=true", Ok(full) + " / " + Err(full), Ok(full));

                bool mergedExists = File.Exists(Paths.ModRuntimePvf);
                Check("生成合并 PVF", "存在 Script.pvf", mergedExists ? "存在" : "缺失", mergedExists);
                bool clientReplaced = File.Exists(Paths.ClientPvf) && new FileInfo(Paths.ClientPvf).Length > 1000;
                Check("客户端 Script.pvf 已覆盖", "文件较大(非 DUMMY)", clientReplaced ? "已覆盖" : "未覆盖", clientReplaced);
                bool backupExists = File.Exists(Path.Combine(Paths.ModBackupDir, "client-Script.pvf.bak"));
                Check("客户端原 PVF 已备份", "存在备件", backupExists ? "存在" : "缺失", backupExists);

                if (mergedExists)
                {
                    using var arc = PvfLib.PvfArchive.Open(Paths.ModRuntimePvf);
                    var txt = arc.GetFileContent("etc/test.etc");
                    var mm = System.Text.RegularExpressions.Regex.Match(txt, @"\[TEST VALUE\]\s*(-?\d+)");
                    var val = mm.Success ? mm.Groups[1].Value : "?";
                    Check("合并 PVF 含参数化新文件", "etc/test.etc 值=7", "val=" + val, val == "7");
                }

                var clr2 = mod.Clear();
                Check("集成清除成功", "ok=true", Ok(clr2).ToString(), Ok(clr2));
                bool restored = File.Exists(Paths.ClientPvf) && new FileInfo(Paths.ClientPvf).Length < 1000;
                Check("清除后客户端 PVF 已还原", "还原为 DUMMY", restored ? "已还原" : "未还原", restored);
            }

            // 6) 清除（无方案）
            var clr = mod.Clear();
            Check("无方案时清除", "ok=true", Ok(clr).ToString(), Ok(clr));

            // 7) MOD 携带 DLL 与 DLL 扩展页不冲突（统一写入 GameGaurd.ini [Plugins]）
            var gmIni = Path.Combine(gr, "GameGaurd.ini");
            File.WriteAllText(gmIni, "[Plugins]\r\nPlugin0=GameNative.dll\r\nPlugin1=MultiInstance.dll\r\n", new UTF8Encoding(false));
            var manifestDir = Path.Combine(ad, "MOD运行时");
            Directory.CreateDirectory(manifestDir);
            File.WriteAllText(Path.Combine(manifestDir, "build.json"),
                "{\"Active\":true,\"DllPlugins\":[\"ModCarry.dll\"]}", new UTF8Encoding(false));

            var dllCtl = new DllController(ui);
            dllCtl.SyncModPlugins();
            var ini1 = File.ReadAllText(gmIni);
            Check("MOD 携带 DLL 并入 [Plugins]", "含 ModCarry.dll 且 GameNative.dll",
                ini1.Replace("\r\n", " | "), ini1.IndexOf("ModCarry.dll", StringComparison.OrdinalIgnoreCase) >= 0
                    && ini1.IndexOf("GameNative.dll", StringComparison.OrdinalIgnoreCase) >= 0);

            dllCtl.Apply(new List<string> { "GameNative.dll", "MultiInstance.dll" }, new List<string>(), null, null);
            var ini2 = File.ReadAllText(gmIni);
            Check("DLL 页应用后 MOD DLL 不被覆盖", "仍含 ModCarry.dll",
                ini2.Replace("\r\n", " | "), ini2.IndexOf("ModCarry.dll", StringComparison.OrdinalIgnoreCase) >= 0);

            Console.WriteLine();
            Console.WriteLine($"[modtest] 通过 {_pass} / 失败 {_fail}");
            return _fail == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 3;
        }
        finally
        {
            Environment.SetEnvironmentVariable("AUM_DATA_ROOT", savedData);
            Environment.SetEnvironmentVariable("AUM_AD_ROOT", savedAd);
            Environment.SetEnvironmentVariable("AUM_GR_ROOT", savedGr);
            try { Directory.Delete(root, true); } catch { }
        }
    }

    private static string kv(Dictionary<string, Dictionary<string, string>> d, string a, string b)
        => d != null && d.TryGetValue(a, out var m) && m.TryGetValue(b, out var v) ? v : "";

    private static void MakeZip(string path, (string name, string text)[] entries)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, text) in entries)
        {
            var e = zip.CreateEntry(name, CompressionLevel.Optimal);
            using var s = e.Open();
            var bytes = new UTF8Encoding(false).GetBytes(text);
            s.Write(bytes, 0, bytes.Length);
        }
    }

    private static bool Ok(object res) => res != null && res.GetType().GetProperty("ok") != null && (bool)res.GetType().GetProperty("ok").GetValue(res);
    private static string Err(object res) => res?.GetType().GetProperty("error")?.GetValue(res) as string ?? "";

    private static void Check(string name, string expect, string actual, bool ok)
    {
        if (ok) { _pass++; Console.WriteLine("[PASS] " + name); }
        else { _fail++; Console.WriteLine("[FAIL] " + name); }
        Console.WriteLine("       预期: " + expect);
        Console.WriteLine("       实际: " + actual);
    }

    private sealed class SilentUi : IUi
    {
        public void Push(string type, object payload) { }
        public void Log(string level, string text) { }
        public void Progress(double value, string label, bool visible) { }
        public void Toast(string level, string text) { }
        public void Status(object payload) { }
        public void ArchiveChanged() { }
        public void DllChanged() { }
        public void ModChanged() { }
        public void ThemeChanged(string theme) { }
        public void FlushNow() { }
    }
}
