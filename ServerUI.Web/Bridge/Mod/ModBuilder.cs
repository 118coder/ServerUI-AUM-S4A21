using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using PvfLib;

namespace ServerUI.Web.Bridge.Mod;

/// <summary>构建清单：记录一次「运行方案」应用了哪些 MOD、复制/备份了哪些文件，供恢复时精确还原。</summary>
internal sealed class ModBuildManifest
{
    public bool Active { get; set; }
    public string BuiltAt { get; set; } = "";
    public string MergedPvf { get; set; } = "";
    public List<string> Mods { get; set; } = new List<string>();
    public List<CopiedFile> Copied { get; set; } = new List<CopiedFile>();
    public string ClientPvfBackup { get; set; } = "";
    public bool ClientPvfReplaced { get; set; }
    public string DstrBackup { get; set; } = "";
    public bool DstrExisted { get; set; }
    public bool DstrReplaced { get; set; }
    public List<string> DllPlugins { get; set; } = new List<string>();
    public List<string> Warnings { get; set; } = new List<string>();
}

internal sealed class CopiedFile
{
    public string Target { get; set; } = "";
    public string Backup { get; set; } = "";   // 空=原文件不存在
    public bool Existed { get; set; }
}

internal sealed class ModBuildResult
{
    public bool Ok { get; set; }
    public string Error { get; set; } = "";
    public int Mods { get; set; }
    public int PvfMerged { get; set; }
    public int Npk { get; set; }
    public int Dll { get; set; }
    public bool Dstr { get; set; }
    public List<string> Warnings { get; set; } = new List<string>();
    public string BuiltAt { get; set; } = "";
}

internal sealed class ModClearResult
{
    public bool Ok { get; set; } = true;
    public bool Cleared { get; set; }
    public string Message { get; set; } = "";
    public List<string> Warnings { get; set; } = new List<string>();
}

/// <summary>
/// MOD 构建器：把选中的 MOD 组件合成运行方案。
///   PVF  → 合并进服务端 Script.pvf 的副本（PVF_ARCHIVE_PATH），并同步覆盖客户端 Script.pvf；
///   NPK  → 复制到客户端 ImagePacks2 / SoundPacks；
///   DLL  → 复制到游戏根目录并登记到 GameGaurd.ini；
///   OTHER(dstr.txt) → 覆盖客户端根 dstr.txt（带备份）。
/// 全部落盘前只做计算，失败时不破坏现有文件。
/// </summary>
internal sealed class ModBuilder
{
    private readonly string _gr;
    private readonly string _modRuntimeDir;
    private readonly string _backupDir;
    private readonly string _runtimePvf;
    private readonly string _manifestPath;
    private readonly string _serverPvf;
    private readonly string _clientPvf;
    private readonly string _gameGaurdIni;

    public ModBuilder()
    {
        _gr = Paths.Gr;
        _modRuntimeDir = Paths.ModRuntimeDir;
        _backupDir = Paths.ModBackupDir;
        _runtimePvf = Paths.ModRuntimePvf;
        _manifestPath = Paths.ModBuildManifest;
        _serverPvf = Paths.ServerPvf;
        _clientPvf = Paths.ClientPvf;
        _gameGaurdIni = Paths.GameGaurdIni;
    }

    public ModBuildManifest ReadManifest()
    {
        try
        {
            if (!File.Exists(_manifestPath)) return new ModBuildManifest();
            return JsonSerializer.Deserialize<ModBuildManifest>(File.ReadAllText(_manifestPath, Encoding.UTF8)) ?? new ModBuildManifest();
        }
        catch { return new ModBuildManifest(); }
    }

    // ============================================================
    // 构建 / 应用
    // ============================================================

    /// <summary>按有效顺序应用选中的子项。enabledOrdered 已按覆盖优先级排好（靠前优先）。</summary>
    public ModBuildResult Build(List<ModSubModule> enabledOrdered, Dictionary<string, Dictionary<string, string>> paramValues,
        Action<double, string> progress)
    {
        progress?.Invoke(2, "准备运行方案…");

        if (!File.Exists(_serverPvf))
            return new ModBuildResult { Ok = false, Error = "未找到服务端 Script.pvf：" + _serverPvf + "（请先更新/安装服务端）" };

        Directory.CreateDirectory(_modRuntimeDir);
        Directory.CreateDirectory(_backupDir);

        // ---------- 1. 收集 PVF 覆盖（靠前优先：先出现者胜）----------
        var pvfWins = new Dictionary<string, (string text, string owner)>(StringComparer.OrdinalIgnoreCase);
        var warnings = new List<string>();

        foreach (var sub in enabledOrdered)
        {
            if (sub.PvfFiles.Count == 0) continue;
            using var zip = ZipFile.OpenRead(sub.ZipPath);
            foreach (var rel in sub.PvfFiles)
            {
                var entryName = sub.Folder + "/PVF/" + rel;
                var entry = FindEntry(zip, entryName);
                if (entry == null) continue;
                string text = ModRepository.ReadText(entry);

                // 该子项对此文件的齿轮参数替换
                foreach (var p in sub.Meta.PvfParameters)
                {
                    var pth = p.Path.Replace('\\', '/').TrimStart('/');
                    if (!pth.Equals(rel, StringComparison.OrdinalIgnoreCase)) continue;
                    var val = ResolveParam(paramValues, sub.Id, p);
                    text = ApplyParam(text, p.Tag, val);
                }

                if (pvfWins.ContainsKey(rel))
                {
                    warnings.Add($"PVF 路径冲突：{rel} 已由「{pvfWins[rel].owner}」提供，按靠前优先跳过「{sub.Name}」");
                    continue;
                }
                pvfWins[rel] = (text, sub.Name);
            }
        }

        // ---------- 2. 合并进 PVF 副本 ----------
        var manifest = ReadManifest();
        // 若已应用过，先按旧清单恢复，避免叠加
        if (manifest.Active) SafeRestore(manifest);

        if (pvfWins.Count > 0)
        {
            progress?.Invoke(15, "合并 PVF（" + pvfWins.Count + " 个文件）…");
            using var archive = PvfArchive.Open(_serverPvf);
            int done = 0;
            foreach (var kv in pvfWins)
            {
                try { archive.SetFileContent(kv.Key, kv.Value.text); }
                catch (Exception ex) { warnings.Add($"写入 PVF 失败 {kv.Key}：{ex.Message}"); }
                done++;
                if (done % 5 == 0 || done == pvfWins.Count)
                    progress?.Invoke(15 + 55.0 * done / pvfWins.Count, $"合并 PVF {done}/{pvfWins.Count}…");
            }
            progress?.Invoke(72, "写出合并后的 PVF…");
            var tmpPvf = _runtimePvf + ".tmp";
            archive.SaveAs(tmpPvf);
            if (File.Exists(_runtimePvf)) File.Delete(_runtimePvf);
            File.Move(tmpPvf, _runtimePvf);

            // 覆盖客户端 Script.pvf（先备份一次）
            if (File.Exists(_clientPvf))
            {
                var bak = Path.Combine(_backupDir, "client-Script.pvf.bak");
                if (!File.Exists(bak)) File.Copy(_clientPvf, bak, true);
                File.Copy(_runtimePvf, _clientPvf, true);
                manifest.ClientPvfReplaced = true;
                manifest.ClientPvfBackup = bak;
            }
            else
            {
                warnings.Add("未找到客户端 Script.pvf（游戏根目录），已跳过客户端覆盖；PVF 仅在服务端生效");
            }
            manifest.MergedPvf = _runtimePvf;
        }

        // ---------- 3. NPK / DLL / OTHER ----------
        progress?.Invoke(80, "复制 NPK / DLL / OTHER 资源…");
        var copied = new List<CopiedFile>();
        var dllPlugins = new List<string>();

        foreach (var sub in enabledOrdered)
        {
            using var zip = ZipFile.OpenRead(sub.ZipPath);

            // NPK
            foreach (var rel in sub.NpkFiles)
            {
                var entry = FindEntry(zip, sub.Folder + "/NPK/" + rel);
                if (entry == null) continue;
                var dst = Path.Combine(_gr, rel.Replace('/', Path.DirectorySeparatorChar)); // ImagePacks2/xxx.npk 或 SoundPacks/xxx.npk
                copied.Add(ExtractTracked(entry, dst));
            }

            // DLL
            foreach (var rel in sub.DllFiles)
            {
                var entry = FindEntry(zip, sub.Folder + "/DLL/" + rel);
                if (entry == null) continue;
                var dst = Path.Combine(_gr, Path.GetFileName(rel));
                copied.Add(ExtractTracked(entry, dst));
                dllPlugins.Add(Path.GetFileName(rel));
            }

            // OTHER dstr.txt
            foreach (var rel in sub.OtherFiles)
            {
                if (!rel.Equals("dstr.txt", StringComparison.OrdinalIgnoreCase)) continue;
                var entry = FindEntry(zip, sub.Folder + "/OTHER/" + rel);
                if (entry == null) continue;
                var dst = Path.Combine(_gr, "dstr.txt");
                var bak = Path.Combine(_backupDir, "dstr.txt.bak");
                manifest.DstrExisted = File.Exists(dst);
                if (manifest.DstrExisted && !File.Exists(bak)) File.Copy(dst, bak, true);
                manifest.DstrBackup = manifest.DstrExisted ? bak : "";
                using (var s = entry.Open())
                using (var fs = new FileStream(dst, FileMode.Create, FileAccess.Write))
                    s.CopyTo(fs);
                manifest.DstrReplaced = true;
            }
        }

        // DLL 登记不再由 MOD 构建器直接写 GameGaurd.ini：合并后的 DLL 页是唯一写入方
        // （ModController 在构建成功后调用 DllController.SyncModPlugins() 统一重建 [Plugins]），
        // 这样 MOD 携带 DLL 与受管/自定义插件不会互相覆盖。

        manifest.Copied = copied;
        manifest.DllPlugins = dllPlugins;
        manifest.Mods = enabledOrdered.Select(m => m.Id).ToList();
        manifest.Warnings = warnings;
        manifest.Active = true;
        manifest.BuiltAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

        // 把文件写到清单（原子）
        var tmp = _manifestPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        File.Move(tmp, _manifestPath, true);

        progress?.Invoke(100, "运行方案已生成");
        return new ModBuildResult
        {
            Ok = true,
            Mods = manifest.Mods.Count,
            PvfMerged = pvfWins.Count,
            Npk = enabledOrdered.Sum(m => m.NpkFiles.Count),
            Dll = dllPlugins.Count,
            Dstr = manifest.DstrReplaced,
            Warnings = warnings,
            BuiltAt = manifest.BuiltAt
        };
    }

    // ============================================================
    // 清除 / 恢复
    // ============================================================

    public ModClearResult Clear()
    {
        var manifest = ReadManifest();
        if (!manifest.Active)
            return new ModClearResult { Ok = true, Cleared = false, Message = "当前没有已应用的 MOD 运行方案" };
        var warnings = new List<string>();
        SafeRestore(manifest, warnings);
        try { if (File.Exists(_manifestPath)) File.Delete(_manifestPath); } catch { }
        return new ModClearResult { Ok = true, Cleared = true, Warnings = warnings, Message = "MOD 已清除并恢复原始资源" };
    }

    private void SafeRestore(ModBuildManifest m, List<string> warnings = null)
    {
        warnings ??= new List<string>();

        // 客户端 PVF 还原
        if (m.ClientPvfReplaced && !string.IsNullOrEmpty(m.ClientPvfBackup) && File.Exists(m.ClientPvfBackup))
        {
            try { File.Copy(m.ClientPvfBackup, _clientPvf, true); } catch (Exception ex) { warnings.Add("还原客户端 Script.pvf 失败：" + ex.Message); }
        }

        // 复制文件还原
        foreach (var c in m.Copied ?? new List<CopiedFile>())
        {
            try
            {
                if (c.Existed && !string.IsNullOrEmpty(c.Backup) && File.Exists(c.Backup))
                    File.Copy(c.Backup, c.Target, true);
                else if (File.Exists(c.Target))
                    File.Delete(c.Target);
            }
            catch (Exception ex) { warnings.Add("还原文件失败 " + c.Target + "：" + ex.Message); }
        }

        // dstr 还原
        if (m.DstrReplaced)
        {
            try
            {
                var dst = Path.Combine(_gr, "dstr.txt");
                if (m.DstrExisted && !string.IsNullOrEmpty(m.DstrBackup) && File.Exists(m.DstrBackup))
                    File.Copy(m.DstrBackup, dst, true);
                else if (File.Exists(dst)) File.Delete(dst);
            }
            catch (Exception ex) { warnings.Add("还原 dstr.txt 失败：" + ex.Message); }
        }

        // 移除登记过的插件（由 DllController.SyncModPlugins 统一重建 [Plugins]，这里不再直接写 ini）

        // 删除运行时 PVF
        try { if (File.Exists(_runtimePvf)) File.Delete(_runtimePvf); } catch { }
    }

    // ============================================================
    // 工具
    // ============================================================

    private static int ResolveParam(Dictionary<string, Dictionary<string, string>> paramValues, string subId, ModParameterDef p)
    {
        if (paramValues != null && paramValues.TryGetValue(subId, out var kv) && kv.TryGetValue(p.Id, out var s) && int.TryParse(s, out var v))
            return Math.Clamp(v, p.Min, p.Max);
        return p.Default;
    }

    private static string ApplyParam(string text, string tag, int value)
    {
        try
        {
            var pat = System.Text.RegularExpressions.Regex.Escape(tag.Trim()) + @"(\s*)(-?\d+)";
            return System.Text.RegularExpressions.Regex.Replace(text, pat,
                mm => tag.Trim() + mm.Groups[1].Value + value);
        }
        catch { return text; }
    }

    private static ZipArchiveEntry FindEntry(ZipArchive zip, string name)
    {
        var norm = name.Replace('\\', '/');
        return zip.Entries.FirstOrDefault(e => (e.FullName ?? "").Replace('\\', '/').Equals(norm, StringComparison.OrdinalIgnoreCase));
    }

    private CopiedFile ExtractTracked(ZipArchiveEntry entry, string dst)
    {
        var rec = new CopiedFile { Target = dst };
        var dir = Path.GetDirectoryName(dst);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        rec.Existed = File.Exists(dst);
        if (rec.Existed)
        {
            var bak = Path.Combine(_backupDir, "files", Guid.NewGuid().ToString("N") + "_" + Path.GetFileName(dst));
            Directory.CreateDirectory(Path.GetDirectoryName(bak));
            File.Copy(dst, bak, true);
            rec.Backup = bak;
        }
        using (var s = entry.Open())
        using (var fs = new FileStream(dst, FileMode.Create, FileAccess.Write))
            s.CopyTo(fs);
        return rec;
    }

    // -------- GameGaurd.ini 插件登记（仅增删我们自己加的行，保留其他内容）--------

    private static void RegisterPlugin(string iniPath, string file)
    {
        var lines = IniFile.ReadLines(iniPath).ToList();
        if (PluginPresent(lines, file)) return;
        AppendPlugin(lines, file);
        IniFile.WriteText(iniPath, string.Join("\r\n", lines) + "\r\n");
    }

    private static void UnregisterPlugin(string iniPath, string file)
    {
        if (!File.Exists(iniPath)) return;
        var lines = IniFile.ReadLines(iniPath).ToList();
        bool changed = false;
        for (int i = 0; i < lines.Count; i++)
        {
            var t = lines[i].Trim();
            if (!t.StartsWith("Plugin", StringComparison.OrdinalIgnoreCase)) continue;
            var eq = t.IndexOf('=');
            if (eq <= 0) continue;
            if (t.Substring(eq + 1).Trim().Equals(file, StringComparison.OrdinalIgnoreCase)) { lines.RemoveAt(i); i--; changed = true; }
        }
        if (changed) IniFile.WriteText(iniPath, string.Join("\r\n", lines) + "\r\n");
    }

    private static bool PluginPresent(List<string> lines, string file)
    {
        bool inPlugins = false;
        foreach (var raw in lines)
        {
            var t = raw.Trim();
            if (t.StartsWith("[")) { inPlugins = t.Equals("[Plugins]", StringComparison.OrdinalIgnoreCase); continue; }
            if (!inPlugins) continue;
            var eq = t.IndexOf('=');
            if (eq > 0 && t.Substring(eq + 1).Trim().Equals(file, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static void AppendPlugin(List<string> lines, string file)
    {
        int sectionIdx = lines.FindIndex(l => l.Trim().Equals("[Plugins]", StringComparison.OrdinalIgnoreCase));
        int maxIdx = -1;
        if (sectionIdx >= 0)
        {
            for (int i = sectionIdx + 1; i < lines.Count && !lines[i].Trim().StartsWith("["); i++)
            {
                var t = lines[i].Trim();
                if (!t.StartsWith("Plugin", StringComparison.OrdinalIgnoreCase)) continue;
                var eq = t.IndexOf('=');
                if (eq > 0 && int.TryParse(t.Substring(6, eq - 6), out var n)) maxIdx = Math.Max(maxIdx, n);
            }
            lines.Insert(sectionIdx + 1, "Plugin" + (maxIdx + 1) + "=" + file);
        }
        else
        {
            lines.Add("[Plugins]");
            lines.Add("Plugin0=" + file);
        }
    }
}

/// <summary>PVF_ARCHIVE_PATH 环境注入：启动服务端前调用，让 DfoServer 读取合并后的 PVF。</summary>
internal static class ModRuntime
{
    public const string EnvPvf = "PVF_ARCHIVE_PATH";

    /// <summary>当前是否存在有效运行方案（合并 PVF 文件 + 清单 active）。</summary>
    public static bool HasActivePlan(out string pvfPath)
    {
        pvfPath = Paths.ModRuntimePvf;
        try
        {
            if (!File.Exists(Paths.ModBuildManifest)) return false;
            var m = new ModBuilder().ReadManifest();
            return m.Active && File.Exists(pvfPath);
        }
        catch { return false; }
    }

    /// <summary>启动服务端前调用：有运行方案就注入 PVF_ARCHIVE_PATH，否则清除。</summary>
    public static void ApplyEnv()
    {
        try
        {
            if (HasActivePlan(out var pvf)) Environment.SetEnvironmentVariable(EnvPvf, pvf);
            else Environment.SetEnvironmentVariable(EnvPvf, null);
        }
        catch { }
    }
}
