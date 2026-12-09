using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace ServerUI.Web.Bridge.Mod;

/// <summary>
/// MOD 仓库：扫描 MOD 目录下的合集 ZIP、解析两级 version.json、校验资源结构、
/// 以及持久化「启用状态 / 排序 / 齿轮参数」（mod-state.json）。
/// 校验严格对齐 90JP 统一格式；任何结构性问题都会变成带级别的 ModIssue。
/// </summary>
internal sealed class ModRepository
{
    private const long MaxZipBytes = 2L * 1024 * 1024 * 1024;      // 单包上限 2GB
    private const int MaxEntries = 20000;
    private readonly string _modDir;
    private readonly string _stateFile;

    public ModRepository(string modDir, string stateFile)
    {
        _modDir = modDir;
        _stateFile = stateFile;
    }

    public string ModDir => _modDir;

    public void EnsureModDir()
    {
        try { Directory.CreateDirectory(_modDir); } catch { }
    }

    // ============================================================
    // 扫描
    // ============================================================

    /// <summary>扫描全部 ZIP（返回的合集已带校验问题；跨包重复 ID 也在这里标记）。</summary>
    public List<ModCollection> ScanAll()
    {
        var collections = new List<ModCollection>();
        EnsureModDir();
        string[] files;
        try { files = Directory.GetFiles(_modDir, "*.zip", SearchOption.TopDirectoryOnly); }
        catch { files = Array.Empty<string>(); }
        Array.Sort(files, StringComparer.OrdinalIgnoreCase);

        foreach (var zip in files)
        {
            ModCollection col;
            try { col = ScanOne(zip); }
            catch (Exception ex)
            {
                col = new ModCollection { ZipPath = zip, FileName = Path.GetFileName(zip) };
                col.Issues.Add(ModIssue.Blocker("zip.read", "无法读取合集：" + ex.Message));
            }
            collections.Add(col);
        }

        // 跨包重复 ID（合集 ID / 子项 ID 全库唯一）
        var colIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var subIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in collections)
        {
            if (!string.IsNullOrEmpty(c.Id))
            {
                if (colIds.TryGetValue(c.Id, out var other))
                    c.Issues.Add(ModIssue.Blocker("dup.collection", $"合集 ID「{c.Id}」与 {other} 重复"));
                else colIds[c.Id] = c.FileName;
            }
            foreach (var m in c.Modules)
            {
                if (string.IsNullOrEmpty(m.Id)) continue;
                if (subIds.TryGetValue(m.Id, out var other))
                    m.Issues.Add(ModIssue.Blocker("dup.module", $"子项 ID「{m.Id}」与 {other} 重复"));
                else subIds[m.Id] = c.FileName + "/" + m.Folder;
            }
        }

        return collections;
    }

    private ModCollection ScanOne(string zipPath)
    {
        var col = new ModCollection { ZipPath = zipPath, FileName = Path.GetFileName(zipPath) };
        var fi = new FileInfo(zipPath);
        if (fi.Length > MaxZipBytes) { col.Issues.Add(ModIssue.Blocker("zip.size", "合集超过 2GB 上限")); return col; }

        using var zip = ZipFile.OpenRead(zipPath);
        if (zip.Entries.Count > MaxEntries) { col.Issues.Add(ModIssue.Blocker("zip.entries", "ZIP 条目过多（>20000）")); return col; }

        // 归一化条目名（统一 '/'），并做穿越检查
        var entries = new List<ZipArchiveEntry>();
        foreach (var e in zip.Entries)
        {
            var name = (e.FullName ?? "").Replace('\\', '/');
            if (name.EndsWith("/")) continue;  // 目录
            if (IsUnsafe(name)) { col.Issues.Add(ModIssue.Blocker("zip.traversal", "包含非法路径：" + name)); return col; }
            if (e.Length > 512L * 1024 * 1024) { col.Issues.Add(ModIssue.Blocker("zip.filebig", "单文件超过 512MB：" + name)); return col; }
            entries.Add(e);
        }

        string Norm(ZipArchiveEntry e) => (e.FullName ?? "").Replace('\\', '/');

        // 根 version.json 必须位于 ZIP 第一层
        var rootEntry = entries.FirstOrDefault(e => Norm(e).Equals("version.json", StringComparison.OrdinalIgnoreCase));
        if (rootEntry == null)
        {
            // 常见错误：多套了一层外层文件夹
            var nestedRoot = entries.Any(e =>
            {
                var n = Norm(e);
                var parts = n.Split('/');
                return parts.Length == 2 && parts[1].Equals("version.json", StringComparison.OrdinalIgnoreCase);
            });
            col.Issues.Add(ModIssue.Blocker("zip.rootmissing",
                nestedRoot ? "根 version.json 不在 ZIP 第一层（疑似多套了外层文件夹）：请从包含 version.json 的目录内部压缩"
                           : "缺少根 version.json"));
            return col;
        }

        // 解析根元数据
        try
        {
            col.Meta = ModMeta.Parse(ReadText(rootEntry));
        }
        catch (Exception ex)
        {
            col.Issues.Add(ModIssue.Blocker("meta.root", "根 version.json 解析失败：" + ex.Message));
            return col;
        }
        ValidateMeta(col.Meta, isRoot: true, col.Issues);

        // 一级子目录集合
        var topDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in entries)
        {
            var n = Norm(e);
            var slash = n.IndexOf('/');
            if (slash > 0) topDirs.Add(n.Substring(0, slash));
        }
        topDirs.Remove("assets");

        foreach (var dir in topDirs.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            var sub = ScanSubModule(zip, entries, Norm, dir, col);
            col.Modules.Add(sub);
        }

        if (col.Modules.Count == 0)
            col.Issues.Add(ModIssue.Blocker("col.empty", "合集内没有任何子项目录"));

        // moduleOrder 指向检查
        if (col.Meta != null)
        {
            var ids = new HashSet<string>(col.Modules.Select(m => m.Id), StringComparer.OrdinalIgnoreCase);
            var folders = new HashSet<string>(col.Modules.Select(m => m.Folder), StringComparer.OrdinalIgnoreCase);
            foreach (var orderId in col.Meta.ModuleOrder)
            {
                if (ids.Contains(orderId)) continue;
                if (folders.Contains(orderId))
                    col.Issues.Add(ModIssue.Minor("order.folder", $"moduleOrder 里的「{orderId}」是目录名，应填子项 ID"));
                else
                    col.Issues.Add(ModIssue.Minor("order.missing", $"moduleOrder 引用了不存在的子项 ID：{orderId}"));
            }
        }

        return col;
    }

    private ModSubModule ScanSubModule(ZipArchive zip, List<ZipArchiveEntry> entries, Func<ZipArchiveEntry, string> norm,
        string dir, ModCollection col)
    {
        var sub = new ModSubModule { Folder = dir, ZipPath = col.ZipPath, CollectionId = col.Id };
        var prefix = dir + "/";

        var metaEntry = entries.FirstOrDefault(e => norm(e).Equals(prefix + "version.json", StringComparison.OrdinalIgnoreCase));
        if (metaEntry == null)
        {
            sub.Meta = new ModMeta { Id = "", Kind = "mod" };
            sub.Issues.Add(ModIssue.Blocker("meta.missing", "子项缺少 version.json", dir));
            return sub;
        }

        try { sub.Meta = ModMeta.Parse(ReadText(metaEntry)); }
        catch (Exception ex)
        {
            sub.Meta = new ModMeta { Kind = "mod" };
            sub.Issues.Add(ModIssue.Blocker("meta.parse", "子项 version.json 解析失败：" + ex.Message, dir));
            return sub;
        }
        ValidateMeta(sub.Meta, isRoot: false, sub.Issues);
        sub.Meta.Author = string.IsNullOrWhiteSpace(sub.Meta.Author) && col.Meta != null ? col.Meta.Author : sub.Meta.Author;

        foreach (var e in entries)
        {
            var n = norm(e);
            if (!n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var rel = n.Substring(prefix.Length);           // 相对子项根
            if (rel.Equals("version.json", StringComparison.OrdinalIgnoreCase)) continue;

            var comp = ComponentOf(rel);                     // "PVF" / "NPK" / "DLL" / "OTHER" / null
            if (comp == null)
            {
                if (rel.StartsWith("assets/", StringComparison.OrdinalIgnoreCase)) continue; // 子项封面目录允许
                sub.Issues.Add(ModIssue.Major("sub.extraneous", $"子项根出现未归类文件/目录：{rel}（应放入 PVF/NPK/DLL/OTHER）", dir));
                continue;
            }

            var inner = rel.Substring(comp.Length + 1);      // 去掉 "PVF/" 前缀
            switch (comp)
            {
                case "PVF":
                    if (inner.Length == 0) break;
                    if (inner.StartsWith("overlay/", StringComparison.OrdinalIgnoreCase) ||
                        inner.StartsWith("append/", StringComparison.OrdinalIgnoreCase))
                        sub.Issues.Add(ModIssue.Minor("pvf.wrap", $"PVF 路径带包装层：{inner}（不建议加 overlay/ append/）", dir));
                    sub.PvfFiles.Add(inner);
                    break;
                case "NPK":
                    var ln = inner.ToLowerInvariant();
                    if (!ln.EndsWith(".npk"))
                        sub.Issues.Add(ModIssue.Blocker("npk.ext", $"NPK 组件只允许 .npk：{inner}", dir));
                    else if (!(ln.StartsWith("imagepacks2/") || ln.StartsWith("soundpacks/")))
                        sub.Issues.Add(ModIssue.Blocker("npk.loc", $"NPK 只能在 ImagePacks2/ 或 SoundPacks/：{inner}", dir));
                    else
                        sub.NpkFiles.Add(inner);
                    break;
                case "DLL":
                    if (!inner.ToLowerInvariant().EndsWith(".dll"))
                        sub.Issues.Add(ModIssue.Blocker("dll.ext", $"DLL 组件只允许 .dll：{inner}", dir));
                    else
                        sub.DllFiles.Add(inner);
                    break;
                case "OTHER":
                    if (!inner.Equals("dstr.txt", StringComparison.OrdinalIgnoreCase))
                        sub.Issues.Add(ModIssue.Blocker("other.file", $"OTHER 目前只支持 dstr.txt：{inner}", dir));
                    else
                        sub.OtherFiles.Add(inner);
                    break;
            }
        }

        if (!sub.HasResource && !sub.IsBlocked)
            sub.Issues.Add(ModIssue.Blocker("sub.empty", "子项没有任何有效资源（PVF/NPK/DLL/OTHER）", dir));

        // DLL 入口
        if (!string.IsNullOrWhiteSpace(sub.Meta.DllEntry))
        {
            if (!sub.DllFiles.Any(f => f.Equals(sub.Meta.DllEntry, StringComparison.OrdinalIgnoreCase)))
                sub.Issues.Add(ModIssue.Blocker("dll.entry", $"dll.entry 指向的「{sub.Meta.DllEntry}」在 DLL/ 中不存在", dir));
        }
        else if (sub.DllFiles.Count > 1)
        {
            sub.Issues.Add(ModIssue.Major("dll.multi", "含多个 DLL，建议在 version.json 声明 dll.entry 指定入口", dir));
        }

        // PVF 齿轮参数校验
        ValidateParameters(sub, entries, norm, prefix, dir);

        return sub;
    }

    private void ValidateParameters(ModSubModule sub, List<ZipArchiveEntry> entries, Func<ZipArchiveEntry, string> norm, string prefix, string dir)
    {
        if (sub.Meta.PvfParameters.Count == 0) return;
        if (sub.Meta.PvfParameters.Count > 32)
            sub.Issues.Add(ModIssue.Blocker("param.count", "PVF 参数超过 32 个上限", dir));
        if (sub.DllFiles.Count > 0)
            sub.Issues.Add(ModIssue.Blocker("param.dll", "含 DLL 组件的子项不能使用 PVF 整数参数", dir));
        if (sub.Meta.LanguagePack)
            sub.Issues.Add(ModIssue.Blocker("param.lang", "语言子项不能使用 PVF 整数参数", dir));

        foreach (var p in sub.Meta.PvfParameters)
        {
            if (p.Min > p.Max)
                sub.Issues.Add(ModIssue.Blocker("param.range", $"参数「{p.Id}」min>max", dir));
            if (p.Default < p.Min || p.Default > p.Max)
                sub.Issues.Add(ModIssue.Blocker("param.default", $"参数「{p.Id}」default 不在 [min,max] 内", dir));
            if (string.IsNullOrWhiteSpace(p.Tag) || !p.Tag.TrimStart().StartsWith("["))
                sub.Issues.Add(ModIssue.Blocker("param.tag", $"参数「{p.Id}」tag 必须是带方括号的完整标签", dir));
            if (string.IsNullOrWhiteSpace(p.Path))
            {
                sub.Issues.Add(ModIssue.Blocker("param.path", $"参数「{p.Id}」缺少 path", dir));
                continue;
            }

            var normPath = p.Path.Replace('\\', '/').TrimStart('/');
            var match = sub.PvfFiles.FirstOrDefault(f => f.Equals(normPath, StringComparison.OrdinalIgnoreCase));
            if (match == null)
            {
                sub.Issues.Add(ModIssue.Blocker("param.pathmiss", $"参数「{p.Id}」的 path「{p.Path}」不在本子项 PVF/ 中", dir));
                continue;
            }

            var entry = entries.FirstOrDefault(e => norm(e).Equals(prefix + "PVF/" + match, StringComparison.OrdinalIgnoreCase));
            if (entry == null) continue;
            string text;
            try { text = ReadText(entry); }
            catch { continue; }

            var pat = Regex.Escape(p.Tag.Trim());
            var m = Regex.Matches(text, pat + @"\s*(-?\d+)");
            if (m.Count != 1)
                sub.Issues.Add(ModIssue.Blocker("param.tagcount", $"参数「{p.Id}」的标签「{p.Tag}」在文件中出现 {m.Count} 次（必须恰好 1 次且后跟单个整数）", dir));
        }
    }

    private static void ValidateMeta(ModMeta meta, bool isRoot, List<ModIssue> issues)
    {
        if (meta.SchemaVersion != 1)
            issues.Add(ModIssue.Blocker("meta.schema", $"schemaVersion 必须为 1（当前 {meta.SchemaVersion}）"));
        if (isRoot && !meta.Kind.Equals("collection", StringComparison.OrdinalIgnoreCase))
            issues.Add(ModIssue.Blocker("meta.kind", $"根 kind 必须为 collection（当前「{meta.Kind}」）"));
        if (!isRoot && !meta.Kind.Equals("mod", StringComparison.OrdinalIgnoreCase))
            issues.Add(ModIssue.Blocker("meta.kind", $"子项 kind 必须为 mod（当前「{meta.Kind}」）"));
        if (string.IsNullOrWhiteSpace(meta.Id))
            issues.Add(ModIssue.Blocker("meta.id", "缺少稳定 ID"));
        else if (!Regex.IsMatch(meta.Id, @"^[A-Za-z0-9._\-]+$"))
            issues.Add(ModIssue.Blocker("meta.idchars", $"ID「{meta.Id}」只能使用英文字母、数字、点、下划线、连字符"));
    }

    // ============================================================
    // 应用状态持久化（启用 / 排序 / 参数）
    // ============================================================

    internal sealed class ModState
    {
        public List<string> Enabled { get; set; } = new List<string>();
        public Dictionary<string, List<string>> ModuleOrder { get; set; } = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, Dictionary<string, string>> Params { get; set; } = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
    }

    public ModState LoadState()
    {
        try
        {
            if (!File.Exists(_stateFile)) return new ModState();
            var json = File.ReadAllText(_stateFile, Encoding.UTF8);
            var st = System.Text.Json.JsonSerializer.Deserialize<ModState>(json);
            return st ?? new ModState();
        }
        catch { return new ModState(); }
    }

    public void SaveState(ModState st)
    {
        try
        {
            var dir = Path.GetDirectoryName(_stateFile);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = _stateFile + ".tmp";
            File.WriteAllText(tmp, System.Text.Json.JsonSerializer.Serialize(st,
                new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            File.Move(tmp, _stateFile, true);
        }
        catch { }
    }

    // ============================================================
    // 工具
    // ============================================================

    private static bool IsUnsafe(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return true;
        if (name.StartsWith("/") || Regex.IsMatch(name, @"^[A-Za-z]:")) return true;
        foreach (var seg in name.Split('/')) if (seg == "..") return true;
        return false;
    }

    private static string ComponentOf(string rel)
    {
        var slash = rel.IndexOf('/');
        if (slash <= 0) return null;
        var head = rel.Substring(0, slash);
        if (head.Equals("PVF", StringComparison.OrdinalIgnoreCase)) return "PVF";
        if (head.Equals("NPK", StringComparison.OrdinalIgnoreCase)) return "NPK";
        if (head.Equals("DLL", StringComparison.OrdinalIgnoreCase)) return "DLL";
        if (head.Equals("OTHER", StringComparison.OrdinalIgnoreCase)) return "OTHER";
        return null;
    }

    internal static string ReadText(ZipArchiveEntry e)
    {
        using var s = e.Open();
        using var sr = new StreamReader(s, new UTF8Encoding(false), true);
        return sr.ReadToEnd();
    }
}
