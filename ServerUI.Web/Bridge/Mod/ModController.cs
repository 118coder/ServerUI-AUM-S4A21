using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace ServerUI.Web.Bridge.Mod;

/// <summary>
/// MOD 管理控制器（桥命令 mod.*）。
///   · 识别 / 校验 MOD 目录里的合集 ZIP；
///   · 启用/禁用子项、排序、齿轮参数；
///   · 构建运行方案（合并 PVF、复制 NPK/DLL/OTHER），成功后提示是否重启服务端。
/// </summary>
internal sealed class ModController
{
    private readonly IUi _ui;
    private readonly Func<bool> _serverRunning;
    private readonly DllController _dll;
    private readonly ModRepository _repo;
    private readonly ModBuilder _builder = new ModBuilder();

    public ModController(IUi ui, Func<bool> serverRunning, DllController dll)
    {
        _ui = ui;
        _serverRunning = serverRunning;
        _dll = dll;
        _repo = new ModRepository(Paths.ModDir, Path.Combine(Paths.DataRoot, "mod-state.json"));
    }

    private static string L(string m) => ">>> [MOD] " + m;

    // ============================================================
    // 状态
    // ============================================================

    public object State()
    {
        var cols = _repo.ScanAll();
        var st = _repo.LoadState();
        var enabledSet = new HashSet<string>(st.Enabled ?? new List<string>(), StringComparer.OrdinalIgnoreCase);

        var collections = new List<object>();
        int enabled = 0, blocked = 0, available = 0;

        foreach (var c in cols)
        {
            var mods = new List<object>();
            var orderedModules = ComputeOrdered(new List<ModCollection> { c }, st);
            foreach (var m in orderedModules)
            {
                bool isBlocked = c.IsBlocked || m.IsBlocked;
                bool on = enabledSet.Contains(m.Id) && !isBlocked;
                if (on) enabled++;
                if (isBlocked) blocked++;
                else if (m.HasResource) available++;

                var ps = new List<object>();
                foreach (var p in m.Meta.PvfParameters)
                {
                    string cur = null;
                    if (st.Params != null && st.Params.TryGetValue(m.Id, out var kv) && kv.TryGetValue(p.Id, out var v)) cur = v;
                    ps.Add(new
                    {
                        id = p.Id, label = string.IsNullOrWhiteSpace(p.Label) ? p.Id : p.Label,
                        path = p.Path, tag = p.Tag, min = p.Min, max = p.Max, @default = p.Default,
                        value = cur ?? p.Default.ToString()
                    });
                }

                mods.Add(new
                {
                    id = m.Id, name = m.Name, folder = m.Folder,
                    version = m.Meta.Version, author = m.Meta.Author, description = m.Meta.Description,
                    types = m.Types, enabled = on, blocked = isBlocked,
                    hasResource = m.HasResource,
                    issues = IssuesJson(m.Issues),
                    parameters = ps
                });
            }

            collections.Add(new
            {
                id = c.Id, name = c.Name, fileName = c.FileName,
                version = c.Meta?.Version ?? "", author = c.Meta?.Author ?? "", description = c.Meta?.Description ?? "",
                valid = !c.IsBlocked, issues = IssuesJson(c.Issues), modules = mods,
                moduleOrder = EffectiveModuleOrder(c, st)
            });
        }

        bool planActive = ModRuntime.HasActivePlan(out var pvf);
        var manifest = _builder.ReadManifest();

        var status = $"{cols.Count} 个合集 · 启用 {enabled} · 可加入方案 {available} · 被阻止 {blocked}"
                     + (planActive ? " · 运行方案：已生成" : " · 运行方案：未生成");

        return new
        {
            ok = true,
            modDir = Paths.ModDir,
            collections,
            enabled,
            available,
            blocked,
            planActive,
            planMods = manifest.Active ? manifest.Mods : new List<string>(),
            planBuiltAt = manifest.Active ? manifest.BuiltAt : "",
            status
        };
    }

    public object Detail(string collectionId)
    {
        var cols = _repo.ScanAll();
        var c = cols.FirstOrDefault(x => x.Id.Equals(collectionId ?? "", StringComparison.OrdinalIgnoreCase));
        if (c == null) return new { ok = false, error = "未找到合集：" + collectionId };
        var st = _repo.LoadState();
        var enabledSet = new HashSet<string>(st.Enabled ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
        return new
        {
            ok = true,
            id = c.Id, name = c.Name, fileName = c.FileName,
            version = c.Meta?.Version, author = c.Meta?.Author, description = c.Meta?.Description,
            updatedAt = c.Meta?.UpdatedAt, languagePack = c.Meta?.LanguagePack ?? false,
            issues = IssuesJson(c.Issues),
            modules = ComputeOrdered(new List<ModCollection> { c }, st).Select(m => new
            {
                id = m.Id, name = m.Name, folder = m.Folder, version = m.Meta.Version,
                author = m.Meta.Author, description = m.Meta.Description, types = m.Types,
                enabled = enabledSet.Contains(m.Id) && !(c.IsBlocked || m.IsBlocked),
                blocked = c.IsBlocked || m.IsBlocked,
                files = new { pvf = m.PvfFiles, npk = m.NpkFiles, dll = m.DllFiles, other = m.OtherFiles },
                dependencies = m.Meta.Dependencies.Select(d => new { id = d.Id, minVersion = d.MinVersion }),
                parameters = m.Meta.PvfParameters.Select(p => new { id = p.Id, label = p.Label, path = p.Path, tag = p.Tag, min = p.Min, max = p.Max, @default = p.Default }),
                issues = IssuesJson(m.Issues)
            })
        };
    }

    // ============================================================
    // 启用 / 排序 / 参数
    // ============================================================

    public object SetEnabled(string id, bool on)
    {
        var st = _repo.LoadState();
        var set = new HashSet<string>(st.Enabled ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
        if (on) set.Add(id); else set.Remove(id);
        st.Enabled = set.ToList();
        _repo.SaveState(st);
        return State();
    }

    public object SetOrder(string collectionId, List<string> order)
    {
        var st = _repo.LoadState();
        st.ModuleOrder ??= new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        st.ModuleOrder[collectionId] = order ?? new List<string>();
        _repo.SaveState(st);
        return State();
    }

    public object SaveParams(string subId, Dictionary<string, string> values)
    {
        var st = _repo.LoadState();
        st.Params ??= new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        st.Params[subId] = values ?? new Dictionary<string, string>();
        _repo.SaveState(st);
        _ui.Log(AppController.LSuccess, L($"已保存参数：{subId}"));
        return new { ok = true };
    }

    public object ReadParams(string subId)
    {
        var st = _repo.LoadState();
        st.Params ??= new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        if (!st.Params.TryGetValue(subId, out var kv)) kv = new Dictionary<string, string>();
        return new { ok = true, values = kv };
    }

    // ============================================================
    // 构建 / 清除
    // ============================================================

    public object Build()
    {
        if (IsGameRunning())
            return new { ok = false, error = "检测到游戏客户端正在运行，请先完全退出游戏（DNF.exe）后再应用 MOD。" };

        var cols = _repo.ScanAll();
        var st = _repo.LoadState();
        var all = cols.SelectMany(c => c.Modules).ToList();
        var byId = all.Where(m => !string.IsNullOrEmpty(m.Id))
                      .GroupBy(m => m.Id, StringComparer.OrdinalIgnoreCase)
                      .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var enabledSet = new HashSet<string>(st.Enabled ?? new List<string>(), StringComparer.OrdinalIgnoreCase);

        var ordered = ComputeOrdered(cols, st);
        var used = new List<ModSubModule>();
        var skipped = new List<object>();

        foreach (var m in ordered)
        {
            if (!enabledSet.Contains(m.Id)) continue;
            if (m.IsBlocked) { skipped.Add(new { id = m.Id, reason = "校验未通过（存在阻止级问题）" }); continue; }

            // 依赖检查
            string depFail = null;
            foreach (var d in m.Meta.Dependencies)
            {
                if (!byId.TryGetValue(d.Id, out var dep)) { depFail = $"缺少依赖子项 {d.Id}"; break; }
                if (!enabledSet.Contains(dep.Id)) { depFail = $"依赖子项 {d.Id} 未启用"; break; }
                if (!ModVersion.IsAtLeast(dep.Meta.Version, d.MinVersion)) { depFail = $"依赖 {d.Id} 版本不足（需 ≥ {d.MinVersion}，实际 {dep.Meta.Version}）"; break; }
            }
            if (depFail != null) { skipped.Add(new { id = m.Id, reason = depFail }); continue; }

            used.Add(m);
        }

        _ui.Log(AppController.LInfo, L($"开始构建运行方案：选中 {used.Count} 个子项，跳过 {skipped.Count} 个"));

        if (used.Count == 0)
        {
            var msg = skipped.Count > 0
                ? "没有可应用的子项（全部被阻止或依赖不满足）：请查看被跳过的原因"
                : "没有已启用的 MOD 子项：请先勾选要应用的子项";
            _ui.Log(AppController.LWarning, L(msg));
            return new { ok = false, error = msg, skipped, serverRunning = SafeServerRunning() };
        }

        ModBuildResult res;
        try
        {
            _ui.Progress(0, "开始构建 MOD 运行方案…", true);
            res = _builder.Build(used, st.Params, (v, label) => _ui.Progress(v, label, true));
        }
        catch (Exception ex)
        {
            _ui.Log(AppController.LError, L("构建失败：" + ex.Message));
            return new { ok = false, error = "构建失败：" + ex.Message };
        }
        finally
        {
            _ui.Progress(0, "", false);
        }

        if (res.Ok)
        {
            _ui.Log(AppController.LSuccess, L($"运行方案已生成：应用 {res.Mods} 个子项，合并 PVF {res.PvfMerged} 个文件"));
            foreach (var w in res.Warnings) _ui.Log(AppController.LWarning, L(w));
            // 统一重建 GameGaurd.ini [Plugins]：纳入本方案携带的 DLL，避免和 DLL 扩展页互相覆盖
            try { _dll?.SyncModPlugins(); } catch { }
            _ui.ModChanged();
            _ui.DllChanged();
        }
        else
        {
            _ui.Log(AppController.LError, L(res.Error));
        }

        bool running = SafeServerRunning();
        return new
        {
            ok = res.Ok,
            error = res.Error,
            applied = used.Count,
            skipped,
            serverRunning = running,
            warnings = res.Warnings,
            builtAt = res.BuiltAt,
            message = res.Ok ? "MOD 运行方案已生成" : "构建失败"
        };
    }

    public object Clear()
    {
        if (IsGameRunning())
            return new { ok = false, error = "检测到游戏客户端正在运行，请先完全退出游戏后再清除 MOD。" };
        var res = _builder.Clear();
        try { _dll?.SyncModPlugins(); } catch { }
        _ui.ModChanged();
        _ui.DllChanged();
        _ui.Log(AppController.LSuccess, L(res.Message));
        return new
        {
            ok = res.Ok,
            cleared = res.Cleared,
            serverRunning = SafeServerRunning(),
            warnings = res.Warnings,
            message = res.Message
        };
    }

    // ============================================================
    // 载入 / 删除 / 打开目录
    // ============================================================

    public object Import(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return new { ok = false, error = "缺少文件路径" };
        if (!File.Exists(path)) return new { ok = false, error = "文件不存在：" + path };
        if (!path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return new { ok = false, error = "MOD 必须是 .zip 压缩包" };
        try
        {
            _repo.EnsureModDir();
            var dst = Path.Combine(Paths.ModDir, Path.GetFileName(path));
            if (string.Equals(Path.GetFullPath(path), Path.GetFullPath(dst), StringComparison.OrdinalIgnoreCase))
                return new { ok = true, state = State() };
            if (File.Exists(dst)) return new { ok = false, error = "MOD 目录已存在同名合集：" + Path.GetFileName(path) };
            File.Copy(path, dst, false);
            _ui.Log(AppController.LSuccess, L("已载入合集：" + Path.GetFileName(path)));
            _ui.ModChanged();
            return new { ok = true, state = State() };
        }
        catch (Exception ex) { return new { ok = false, error = ex.Message }; }
    }

    public object Delete(string fileName)
    {
        try
        {
            _repo.EnsureModDir();
            var p = Path.Combine(Paths.ModDir, Path.GetFileName(fileName ?? ""));
            if (!File.Exists(p)) return new { ok = false, error = "合集不存在：" + fileName };
            File.Delete(p);
            _ui.Log(AppController.LSuccess, L("已移除合集：" + fileName));
            _ui.ModChanged();
            return new { ok = true, state = State() };
        }
        catch (Exception ex) { return new { ok = false, error = ex.Message }; }
    }

    public object OpenDir()
    {
        try
        {
            _repo.EnsureModDir();
            Process.Start(new ProcessStartInfo { FileName = Paths.ModDir, UseShellExecute = true });
            return new { ok = true, path = Paths.ModDir };
        }
        catch (Exception ex) { return new { ok = false, error = ex.Message }; }
    }

    // ============================================================
    // 内部
    // ============================================================

    private static List<ModSubModule> ComputeOrdered(List<ModCollection> cols, ModRepository.ModState st)
    {
        var result = new List<ModSubModule>();
        foreach (var c in cols)
        {
            var byFolder = c.Modules.ToDictionary(m => m.Folder, m => m, StringComparer.OrdinalIgnoreCase);
            var byId = c.Modules.Where(m => !string.IsNullOrEmpty(m.Id)).ToDictionary(m => m.Id, m => m, StringComparer.OrdinalIgnoreCase);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1) 用户已保存顺序
            List<string> order = null;
            if (st.ModuleOrder != null && c.Id != null) st.ModuleOrder.TryGetValue(c.Id, out order);
            if (order == null && c.Meta != null) order = c.Meta.ModuleOrder;

            if (order != null)
            {
                foreach (var key in order)
                {
                    ModSubModule m = null;
                    if (byId.TryGetValue(key, out var m1)) m = m1;
                    else if (byFolder.TryGetValue(key, out var m2)) m = m2;
                    if (m != null && seen.Add(m.Folder)) result.Add(m);
                }
            }
            // 2) 其余子项按原顺序补齐
            foreach (var m in c.Modules)
                if (seen.Add(m.Folder)) result.Add(m);
        }
        return result;
    }

    private static string EffectiveModuleOrder(ModCollection c, ModRepository.ModState st)
    {
        var ordered = ComputeOrdered(new List<ModCollection> { c }, st);
        return string.Join(",", ordered.Select(m => m.Id));
    }

    private static bool IsGameRunning()
    {
        try
        {
            foreach (var name in new[] { "DNF", "dnf" })
                if (Process.GetProcessesByName(name).Length > 0) return true;
        }
        catch { }
        return false;
    }

    private bool SafeServerRunning()
    {
        try { return _serverRunning != null && _serverRunning(); } catch { return false; }
    }

    private static List<object> IssuesJson(List<ModIssue> issues)
        => (issues ?? new List<ModIssue>()).Select(i => (object)new { level = i.Level, code = i.Code, message = i.Message, where = i.Where }).ToList();
}
