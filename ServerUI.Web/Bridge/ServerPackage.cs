using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ServerUI.Web.Bridge.Aum;

namespace ServerUI.Web.Bridge;

/// <summary>
/// 服务端 / GM 工具的「预编译发行包」更新通道（v2.24+）。
///
/// 背景：旧通道是 update.ps1 拿 GitGud/Gitee 的私有 API 令牌拉源码再本地编译，
/// 令牌既暴露在脚本里，玩家也得装 SDK。这里改成：
///   · CI 用仓库 Secrets 里的只读令牌克隆上游，编译好二进制包
///   · 发布到固定 tag server-latest 的 server-latest.json + zip
///   · 客户端只按公开 Release 下载，校验 sha256，解压覆盖（Data/Pvf/DB 一律不碰）
///
/// 因此客户端完全不需要任何令牌，也不需要 .NET SDK。
/// </summary>
internal static class ServerPackage
{
    public const string RepoUrl = "https://github.com/118coder/ServerUI-AUM-S4A21";
    /// <summary>固定 tag：CI 每次覆盖上传，不参与 AUM 自身的 releases/latest。</summary>
    /// <summary>指针清单：始终指向最新构建，内容里的 tag 才是资产所在版本。</summary>
    public const string ManifestUrl = RepoUrl + "/releases/download/server-latest/server-latest.json";
    public const string DefaultAssetTag = "server-latest";
    public const string MarkerName = ".aum-server-version";

    private static readonly Regex Sha256Re = new Regex("^[0-9a-f]{64}$", RegexOptions.Compiled);

    public sealed class Outcome
    {
        /// <summary>是否由本通道接管（true 时调用方不要再走 ps1）。</summary>
        public bool Handled;
        public bool Ok;
        public bool UpToDate;
        public string Version;
        public string Commit;
        public string Error;
    }

    private sealed class Asset
    {
        public string Kind, Name, Sha256, Inner;
        public long Size;
    }

    public static async Task<Outcome> TryUpdateAsync(
        string distDir, string gmToolDir, Action<string> log,
        Action<double, string> progress, CancellationToken token,
        string updateLogPath = null)
    {
        var r = new Outcome();
        try
        {
            if (!Directory.Exists(distDir))
            {
                r.Handled = true;
                r.Error = "服务端目录不存在：" + distDir;
                return r;
            }

            using var http = AumNet.CreateClient();
            var (ok, body, err) = await AumNet.GetStringAsync(
                http, AumNetPolicy.Strict, ManifestUrl, 256 * 1024, token).ConfigureAwait(false);
            if (!ok)
            {
                r.Handled = true;
                r.Error = "服务端发行包清单不可用：" + err;
                log?.Invoke("[服务端更新] 发行包通道不可用：" + err);
                return r;
            }

            var parsed = Parse(body, out var parseError);
            if (parsed == null)
            {
                r.Handled = true;
                r.Error = "服务端清单校验失败：" + parseError;
                return r;
            }
            r.Version = parsed.Version;
            r.Commit = parsed.Commit;
            var assetTag = string.IsNullOrWhiteSpace(parsed.Tag) ? DefaultAssetTag : parsed.Tag.Trim();

            var marker = Path.Combine(distDir, MarkerName);
            var local = ReadMarker(marker);
            // 必须 commit + 版本都一致才算最新：
            // CI 用 --force 重建（上游 commit 不变、只是重新编译）时，版本号会变，
            // 只比 commit 会让客户端永远卡在旧包上，修好的二进制到不了玩家手里。
            var localCommit = MarkerLine(local, 0);
            var localVersion = MarkerLine(local, 1);
            if (!string.IsNullOrEmpty(localCommit) &&
                string.Equals(localCommit, parsed.Commit, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(localVersion, parsed.Version, StringComparison.OrdinalIgnoreCase))
            {
                r.Handled = true;
                r.Ok = true;
                r.UpToDate = true;
                // 已是最新也补一次日志：CI 强制重建会换版本号，此时日志里还没有这一条，
                // 否则玩家看到的更新日志永远停在很久以前。
                RefreshLogIfMissing(updateLogPath, parsed, log);
                log?.Invoke("[服务端更新] 已是发行包最新版本 " + parsed.Version + "（commit " + parsed.Commit + "）");
                return r;
            }

            log?.Invoke("[服务端更新] 使用预编译发行包 " + parsed.Version + "（commit " + parsed.Commit + "）");

            var tmp = Path.Combine(Path.GetTempPath(), "AUM-ServerPkg-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(tmp);
            try
            {
                var serverAsset = parsed.Assets.FirstOrDefault(a => a.Kind == "server");
                if (serverAsset == null) { r.Handled = true; r.Error = "清单缺少 server 资产"; return r; }

                var serverZip = Path.Combine(tmp, "server.zip");
                progress?.Invoke(8, "下载服务端发行包");
                var d1 = await DownloadAsync(http, assetTag, serverAsset, serverZip, token).ConfigureAwait(false);
                if (!d1.Ok) { r.Handled = true; r.Error = d1.Error; return r; }

                progress?.Invoke(55, "解压服务端");
                var stageServer = Path.Combine(tmp, "server");
                if (!ExtractSafe(serverZip, stageServer, out var exErr)) { r.Handled = true; r.Error = exErr; return r; }

                // 备份当前服务端主程序（只备份 exe，避免整目录拷贝）
                var serverExe = Path.Combine(distDir, serverAsset.Inner);
                if (File.Exists(serverExe))
                {
                    var bak = serverExe + ".bak-pkg-" + DateTime.Now.ToString("yyyyMMddHHmmss");
                    try { File.Copy(serverExe, bak, true); } catch { }
                }
                CopyOver(stageServer, distDir);

                var gmAsset = parsed.Assets.FirstOrDefault(a => a.Kind == "gmtool");
                if (gmAsset != null && !string.IsNullOrEmpty(gmToolDir))
                {
                    progress?.Invoke(78, "下载 GM 工具");
                    var gmZip = Path.Combine(tmp, "gmtool.zip");
                    var d2 = await DownloadAsync(http, assetTag, gmAsset, gmZip, token).ConfigureAwait(false);
                    if (!d2.Ok) { r.Handled = true; r.Error = d2.Error; return r; }

                    var stageGm = Path.Combine(tmp, "gmtool");
                    if (!ExtractSafe(gmZip, stageGm, out var gmErr)) { r.Handled = true; r.Error = gmErr; return r; }

                    var gmTarget = Path.Combine(gmToolDir, "publish");
                    // 关键：GM 工具目录必须「先清空再覆盖」，不能单纯 copy-over。
                    // 否则旧的「自包含运行时」文件会残留，混进新的「框架依赖」程序里，
                    // 导致 apphost 误判 → "No frameworks were found" → GM 工具打不开。
                    ReplaceDirectoryClean(stageGm, gmTarget, keepFile: "config.ini");
                    log?.Invoke("[服务端更新] GM 工具已更新到 " + gmTarget);
                }

                File.WriteAllText(marker, parsed.Commit + "\r\n" + parsed.Version + "\r\n",
                    new UTF8Encoding(false));

                // 更新日志（CI 用 git log 生成）：置顶写入，旧内容保留
                if (!string.IsNullOrWhiteSpace(parsed.UpdateLog) && !string.IsNullOrEmpty(updateLogPath))
                {
                    WriteUpdateLog(updateLogPath, parsed.UpdateLog);
                    log?.Invoke("[服务端更新] 更新日志已写入 " + updateLogPath);
                }

                progress?.Invoke(100, "服务端发行包更新完成");
                log?.Invoke("[服务端更新] 完成：" + parsed.Version + "（已跳过 Data / Pvf / *.db / *.pvf）");
                r.Handled = true;
                r.Ok = true;
                return r;
            }
            finally
            {
                try { Directory.Delete(tmp, true); } catch { }
            }
        }
        catch (Exception ex)
        {
            r.Handled = true;
            r.Error = ex.Message;
            log?.Invoke("[服务端更新] 发行包通道异常：" + ex.Message);
            return r;
        }
    }

    // ------------------------------------------------------------------ 清单

    private sealed class Manifest
    {
        public string Version, Commit, Tag;
        public string UpdateLog;
        public int CommitCount;
        public readonly List<Asset> Assets = new List<Asset>();
    }

    private static Manifest Parse(string body, out string error)
    {
        error = null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) { error = "清单不是对象"; return null; }

            if (!root.TryGetProperty("schema", out var s) || s.ValueKind != JsonValueKind.Number || s.GetInt32() != 1)
            { error = "schema 不是 1"; return null; }

            var m = new Manifest
            {
                Version = Str(root, "version"),
                Commit = Str(root, "commit"),
                Tag = Str(root, "tag"),
                UpdateLog = Str(root, "updateLog")
            };
            if (root.TryGetProperty("commitCount", out var cc) && cc.ValueKind == JsonValueKind.Number)
                m.CommitCount = cc.GetInt32();
            if (string.IsNullOrWhiteSpace(m.Commit) || m.Commit.Length < 6) { error = "commit 缺失或过短"; return null; }
            if (string.IsNullOrWhiteSpace(m.Version)) m.Version = m.Commit;

            if (!root.TryGetProperty("assets", out var arr) || arr.ValueKind != JsonValueKind.Array)
            { error = "assets 缺失"; return null; }

            foreach (var el in arr.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                var a = new Asset
                {
                    Kind = (Str(el, "kind") ?? "").Trim().ToLowerInvariant(),
                    Name = Str(el, "name"),
                    Sha256 = (Str(el, "sha256") ?? "").Trim().ToLowerInvariant(),
                    Inner = Str(el, "inner")
                };
                if (el.TryGetProperty("size", out var sz) && sz.ValueKind == JsonValueKind.Number) a.Size = sz.GetInt64();

                if (a.Kind != "server" && a.Kind != "gmtool") { error = "资产 kind 非法：" + a.Kind; return null; }
                if (!SafeName(a.Name) || !a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                { error = "资产名非法：" + (a.Name ?? "缺失"); return null; }
                if (!SafeName(a.Inner) || !a.Inner.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                { error = "包内文件名非法：" + (a.Inner ?? "缺失"); return null; }
                if (!Sha256Re.IsMatch(a.Sha256)) { error = "资产 sha256 非法：" + a.Name; return null; }
                if (a.Size < 1 || a.Size > 400L * 1024 * 1024) { error = "资产 size 越界：" + a.Name; return null; }

                m.Assets.Add(a);
            }
            if (m.Assets.Count == 0) { error = "assets 为空"; return null; }
            return m;
        }
        catch (Exception ex) { error = ex.Message; return null; }
    }

    private static string Str(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool SafeName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 120) return false;
        if (name.Contains("..")) return false;
        if (name[0] == '.') return false;
        if (name[name.Length - 1] == '.' || name[name.Length - 1] == ' ') return false;
        foreach (var c in name)
        {
            if (c < 0x20 || c == 0x7F) return false;
            switch (c)
            {
                case '/': case '\\': case ':': case '*': case '?':
                case '"': case '<': case '>': case '|':
                    return false;
            }
        }
        return true;
    }

    // ------------------------------------------------------------------ 下载 / 解压

    private static async Task<(bool Ok, string Error)> DownloadAsync(
        System.Net.Http.HttpClient http, string assetTag, Asset a, string dest, CancellationToken token)
    {
        var url = RepoUrl + "/releases/download/" + assetTag + "/" + a.Name;
        var d = await AumNet.DownloadAsync(http, AumNetPolicy.Strict, url, dest,
            a.Size, a.Size, a.Sha256, null, null, token).ConfigureAwait(false);
        return (d.Ok, d.Error);
    }

    /// <summary>
    /// 解压到 staging。拒绝路径穿越，并跳过 Data/Pvf 与数据库/资源文件——
    /// 这些是玩家自己的存档与资源，绝不能被发行包覆盖。
    /// </summary>
    private static bool ExtractSafe(string zipPath, string stageDir, out string error)
    {
        error = null;
        try
        {
            Directory.CreateDirectory(stageDir);
            using var zip = ZipFile.OpenRead(zipPath);
            if (zip.Entries.Count > 5000) { error = "包内文件过多"; return false; }

            var root = Path.GetFullPath(stageDir).TrimEnd('\\') + "\\";
            foreach (var e in zip.Entries)
            {
                if (string.IsNullOrEmpty(e.Name)) continue;      // 目录项
                var rel = e.FullName.Replace('/', '\\').TrimStart('\\');
                if (rel.Contains("..")) { error = "包内路径非法（含 ..）"; return false; }
                if (Path.IsPathRooted(rel) || rel.Length > 1 && rel[1] == ':') { error = "包内绝对路径"; return false; }

                if (IsProtected(rel)) continue;                   // Data/Pvf/DB 一律不动

                var target = Path.GetFullPath(Path.Combine(stageDir, rel));
                if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                { error = "包内路径越界：" + rel; return false; }

                Directory.CreateDirectory(Path.GetDirectoryName(target));
                e.ExtractToFile(target, true);
            }
            return true;
        }
        catch (Exception ex) { error = "解压失败：" + ex.Message; return false; }
    }

    private static bool IsProtected(string rel)
    {
        var p = rel.Replace('/', '\\');
        if (p.StartsWith("Data\\", StringComparison.OrdinalIgnoreCase)) return true;
        if (p.StartsWith("Pvf\\", StringComparison.OrdinalIgnoreCase)) return true;
        var ext = Path.GetExtension(p).ToLowerInvariant();
        return ext == ".db" || ext == ".pvf" || ext == ".cra" || ext == ".etc";
    }

    /// <summary>先清空目标目录再整体复制（可保留一个用户配置文件），避免旧文件残留造成“框架依赖+自包含”混合态。</summary>
    private static void ReplaceDirectoryClean(string srcDir, string dstDir, string keepFile = null)
    {
        string keepTmp = null;
        if (!string.IsNullOrEmpty(keepFile))
        {
            var cur = Path.Combine(dstDir, keepFile);
            if (File.Exists(cur))
            {
                keepTmp = Path.Combine(Path.GetTempPath(), "aum-keep-" + Guid.NewGuid().ToString("N") + ".tmp");
                try { File.Copy(cur, keepTmp, true); } catch { keepTmp = null; }
            }
        }
        try { if (Directory.Exists(dstDir)) Directory.Delete(dstDir, true); } catch { }
        Directory.CreateDirectory(dstDir);
        CopyOver(srcDir, dstDir);
        if (keepTmp != null && File.Exists(keepTmp))
        {
            try { File.Copy(keepTmp, Path.Combine(dstDir, keepFile), true); } catch { }
            try { File.Delete(keepTmp); } catch { }
        }
    }

    private static void CopyOver(string srcDir, string dstDir)
    {
        var srcRoot = Path.GetFullPath(srcDir).TrimEnd('\\');
        foreach (var f in Directory.GetFiles(srcDir, "*", SearchOption.AllDirectories))
        {
            var rel = f.Substring(srcRoot.Length).TrimStart('\\');
            if (IsProtected(rel)) continue;
            var dst = Path.Combine(dstDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dst));
            File.Copy(f, dst, true);
        }
    }

    /// <summary>日志里还没有这一版的信息时补写一条（用于"已是最新版"的分支）。</summary>
    private static void RefreshLogIfMissing(string path, Manifest parsed, Action<string> log)
    {
        if (string.IsNullOrWhiteSpace(parsed.UpdateLog) || string.IsNullOrEmpty(path)) return;
        try
        {
            var current = File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : "";
            if (current.IndexOf(parsed.Version, StringComparison.OrdinalIgnoreCase) >= 0) return;
            WriteUpdateLog(path, parsed.UpdateLog);
            log?.Invoke("[服务端更新] 更新日志已补写 " + path);
        }
        catch { /* 日志写失败不影响更新本身 */ }
    }

    /// <summary>新日志置顶 + 旧内容保留；总大小封顶 512 KB，避免无限增长。</summary>
    private static void WriteUpdateLog(string path, string fresh)
    {
        try
        {
            var old = "";
            if (File.Exists(path))
            {
                try { old = File.ReadAllText(path, Encoding.UTF8); } catch { }
            }
            var text = fresh.TrimEnd() + "\r\n\r\n" + old.TrimStart();
            const int cap = 512 * 1024;
            if (text.Length > cap) text = text.Substring(0, cap) + "\r\n…（日志过长已截断）\r\n";
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, text, new UTF8Encoding(false));
        }
        catch { /* 日志写失败不影响更新本身 */ }
    }

    private static string ReadMarker(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : null; }
        catch { return null; }
    }

    /// <summary>取标记文件第 n 行（0=commit，1=版本）；缺失返回空串。</summary>
    private static string MarkerLine(string markerText, int index)
    {
        if (string.IsNullOrEmpty(markerText)) return "";
        var parts = markerText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        return index < parts.Length ? parts[index].Trim() : "";
    }
}