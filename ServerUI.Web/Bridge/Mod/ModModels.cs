using System;
using System.Collections.Generic;
using System.Text.Json;

namespace ServerUI.Web.Bridge.Mod;

// ============================================================
// MOD 体系数据模型（严格遵循 90JP 统一 ZIP 合集格式）
//   合集 ZIP → 根 version.json(kind=collection) + 子项目录/version.json(kind=mod)
//   子项资源：PVF / NPK(ImagePacks2|SoundPacks/*.npk) / DLL(*.dll) / OTHER(dstr.txt)
// ============================================================

internal sealed class ModIssue
{
    // blocker=阻止；major=强烈建议；minor=提示
    public string Level { get; set; } = "minor";
    public string Code { get; set; } = "";
    public string Message { get; set; } = "";
    public string Where { get; set; } = "";

    public static ModIssue Blocker(string code, string msg, string where = "") => new ModIssue { Level = "blocker", Code = code, Message = msg, Where = where };
    public static ModIssue Major(string code, string msg, string where = "") => new ModIssue { Level = "major", Code = code, Message = msg, Where = where };
    public static ModIssue Minor(string code, string msg, string where = "") => new ModIssue { Level = "minor", Code = code, Message = msg, Where = where };
}

internal sealed class ModDependency
{
    public string Id { get; set; } = "";
    public string MinVersion { get; set; } = "";
}

internal sealed class ModParameterDef
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public string Path { get; set; } = "";   // 相对本子项 PVF/ 的路径
    public string Tag { get; set; } = "";    // 带方括号的完整标签，如 [RAID START MINIMUM MEMBER]
    public int Min { get; set; } = 1;
    public int Max { get; set; } = 10;
    public int Default { get; set; } = 1;
}

internal sealed class ModMeta
{
    public int SchemaVersion { get; set; } = 0;
    public string Kind { get; set; } = "";       // collection / mod
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string Version { get; set; } = "";
    public string Author { get; set; } = "";
    public string UpdatedAt { get; set; } = "";
    public string Cover { get; set; } = "";
    public bool LanguagePack { get; set; }
    public List<string> ModuleOrder { get; } = new List<string>();
    public List<ModDependency> Dependencies { get; } = new List<ModDependency>();
    public List<ModParameterDef> PvfParameters { get; } = new List<ModParameterDef>();
    public string DllEntry { get; set; } = "";

    /// <summary>从 version.json 文本解析；兼容 camelCase / snake_case。解析失败抛异常。</summary>
    public static ModMeta Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        if (r.ValueKind != JsonValueKind.Object) throw new FormatException("version.json 根节点不是对象");

        var m = new ModMeta
        {
            SchemaVersion = JUtil.Int(r, "schemaVersion", "schema_version"),
            Kind = JUtil.Str(r, "kind"),
            Id = JUtil.Str(r, "id"),
            Name = JUtil.Str(r, "name"),
            Description = JUtil.Str(r, "description"),
            Version = JUtil.Str(r, "version"),
            Author = JUtil.Str(r, "author"),
            UpdatedAt = JUtil.Str(r, "updatedAt", "updated_at"),
            Cover = JUtil.Str(r, "cover"),
            LanguagePack = JUtil.Bool(r, "languagePack", "language_pack"),
        };

        var mo = JUtil.Arr(r, "moduleOrder", "module_order");
        if (mo != null) foreach (var e in mo.Value.EnumerateArray()) if (e.ValueKind == JsonValueKind.String) m.ModuleOrder.Add(e.GetString());

        var deps = JUtil.Arr(r, "dependencies");
        if (deps != null)
        {
            foreach (var e in deps.Value.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object) continue;
                var d = new ModDependency { Id = JUtil.Str(e, "id"), MinVersion = JUtil.Str(e, "minVersion", "min_version") };
                if (!string.IsNullOrWhiteSpace(d.Id)) m.Dependencies.Add(d);
            }
        }

        var ps = JUtil.Arr(r, "pvfParameters", "pvf_parameters");
        if (ps != null)
        {
            foreach (var e in ps.Value.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object) continue;
                var p = new ModParameterDef
                {
                    Id = JUtil.Str(e, "id"),
                    Label = JUtil.Str(e, "label"),
                    Path = JUtil.Str(e, "path"),
                    Tag = JUtil.Str(e, "tag"),
                    Min = JUtil.IntOr(e, 1, "min"),
                    Max = JUtil.IntOr(e, 10, "max"),
                    Default = JUtil.IntOr(e, 1, "default"),
                };
                if (!string.IsNullOrWhiteSpace(p.Id)) m.PvfParameters.Add(p);
            }
        }

        var dll = JUtil.Obj(r, "dll");
        if (dll.HasValue && dll.Value.ValueKind == JsonValueKind.Object)
            m.DllEntry = JUtil.Str(dll.Value, "entry");

        return m;
    }
}

/// <summary>一次性扫描得到的子项（含组件文件清单与校验问题）。</summary>
internal sealed class ModSubModule
{
    public ModMeta Meta { get; set; }
    public string Folder { get; set; } = "";          // ZIP 内一级目录名
    public string CollectionId { get; set; } = "";
    public string ZipPath { get; set; } = "";         // 所属合集 ZIP 绝对路径
    public List<string> PvfFiles { get; } = new List<string>();     // 相对 PVF/ 的路径
    public List<string> NpkFiles { get; } = new List<string>();     // 相对 NPK/ 的路径
    public List<string> DllFiles { get; } = new List<string>();     // 相对 DLL/ 的文件名
    public List<string> OtherFiles { get; } = new List<string>();   // 相对 OTHER/ 的路径
    public List<ModIssue> Issues { get; } = new List<ModIssue>();

    public string Id => Meta?.Id ?? "";
    public string Name => string.IsNullOrWhiteSpace(Meta?.Name) ? Folder : Meta.Name;
    public bool HasResource => PvfFiles.Count + NpkFiles.Count + DllFiles.Count + OtherFiles.Count > 0;
    public bool IsBlocked => Issues.Exists(i => i.Level == "blocker");
    /// <summary>组件类型摘要，如 "PVF+NPK"。</summary>
    public string Types
    {
        get
        {
            var t = new List<string>();
            if (PvfFiles.Count > 0) t.Add("PVF");
            if (NpkFiles.Count > 0) t.Add("NPK");
            if (DllFiles.Count > 0) t.Add("DLL");
            if (OtherFiles.Count > 0) t.Add("OTHER");
            return t.Count == 0 ? "空" : string.Join("+", t);
        }
    }
}

internal sealed class ModCollection
{
    public ModMeta Meta { get; set; }
    public string ZipPath { get; set; } = "";
    public string FileName { get; set; } = "";
    public List<ModSubModule> Modules { get; } = new List<ModSubModule>();
    public List<ModIssue> Issues { get; } = new List<ModIssue>();
    public bool IsBlocked => Issues.Exists(i => i.Level == "blocker");
    public string Id => Meta?.Id ?? "";
    public string Name => string.IsNullOrWhiteSpace(Meta?.Name) ? FileName : Meta.Name;
}

/// <summary>JSON 读取小工具（容忍 snake_case / camelCase 与类型不符）。</summary>
internal static class JUtil
{
    private static bool TryGet(JsonElement o, out JsonElement v, params string[] names)
    {
        v = default;
        if (o.ValueKind != JsonValueKind.Object) return false;
        foreach (var n in names)
            if (o.TryGetProperty(n, out v)) return true;
        return false;
    }

    public static string Str(JsonElement o, params string[] names)
    {
        if (!TryGet(o, out var v, names)) return "";
        if (v.ValueKind == JsonValueKind.String) return v.GetString() ?? "";
        if (v.ValueKind == JsonValueKind.Number) return v.GetRawText();
        return "";
    }

    public static int Int(JsonElement o, params string[] names) => IntOr(o, 0, names);

    public static int IntOr(JsonElement o, int def, params string[] names)
    {
        if (!TryGet(o, out var v, names)) return def;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i)) return i;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out var s)) return s;
        return def;
    }

    public static bool Bool(JsonElement o, params string[] names)
    {
        if (!TryGet(o, out var v, names)) return false;
        if (v.ValueKind == JsonValueKind.True) return true;
        if (v.ValueKind == JsonValueKind.False) return false;
        if (v.ValueKind == JsonValueKind.String) return string.Equals(v.GetString(), "true", StringComparison.OrdinalIgnoreCase);
        return false;
    }

    public static JsonElement? Arr(JsonElement o, params string[] names)
        => TryGet(o, out var v, names) && v.ValueKind == JsonValueKind.Array ? v : (JsonElement?)null;

    public static JsonElement? Obj(JsonElement o, params string[] names)
        => TryGet(o, out var v, names) && v.ValueKind == JsonValueKind.Object ? v : (JsonElement?)null;
}

/// <summary>点分十进制版本比较（1.2 == 1.2.0）。非法返回 null。</summary>
internal static class ModVersion
{
    public static int Compare(string a, string b)
    {
        var pa = Parts(a); var pb = Parts(b);
        if (pa == null || pb == null) return 0;
        int n = Math.Max(pa.Length, pb.Length);
        for (int i = 0; i < n; i++)
        {
            int x = i < pa.Length ? pa[i] : 0;
            int y = i < pb.Length ? pb[i] : 0;
            if (x != y) return x < y ? -1 : 1;
        }
        return 0;
    }

    public static bool IsAtLeast(string version, string min)
    {
        if (string.IsNullOrWhiteSpace(min)) return true;
        return Compare(version, min) >= 0;
    }

    private static int[] Parts(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var seg = s.Trim().Split('.');
        var arr = new int[seg.Length];
        for (int i = 0; i < seg.Length; i++)
            if (!int.TryParse(seg[i], out arr[i])) return null;
        return arr;
    }
}
