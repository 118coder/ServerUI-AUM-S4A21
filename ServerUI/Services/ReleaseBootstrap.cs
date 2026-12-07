/*
 * ==================================================================
 * 过渡版（v2.17）专用：发行包下载器 ReleaseBootstrap
 * ==================================================================
 *
 * 【为什么需要它】
 *   2.16 及更早的【更新AUM】只会「下载源码 → 本地编译」，不认识新架构的
 *   Release 资产。2.16 用户点更新时，main 上的旧工程固定编译出 2.17（本版本），
 *   本版本再用这里的能力把用户送进新架构：
 *
 *       2.16 --(源码编译)--> 2.17 --(本文件)--> 最新发行包（新 UI）
 *
 * 【安全边界】
 *   · 只访问 github.com / objects.githubusercontent.com / release-assets.githubusercontent.com
 *   · 不调用 GitHub API，不携带任何令牌（公开 Release 的固定短链）
 *   · 只认 latest.json 里声明的资产：sha256 + size 必须逐字节一致
 *   · 下载后校验 PE（x64）与 FileVersion（Major.Minor 必须等于清单版本）
 *   · 替换前跑新版 `--healthcheck`，自检通过才落盘；旧文件保留为 .bak-* 可回滚
 *
 * 【兼容性】
 *   本文件同时被 net10.0-windows（ServerUI.csproj）与 net48（ServerUI-Win7.csproj）编译，
 *   因此不使用 .NET 5+ 专有 API（如 Convert.ToHexString / Span 重载）。
 * ==================================================================
 */
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace ServerUI.Services;

public sealed class ReleaseBootstrap
{
    public const string Repo = "118coder/ServerUI-AUM-S4A21";
    public static readonly string RepoUrl = "https://github.com/" + Repo;
    /// <summary>固定短链：永远指向最新正式 Release 的 latest.json，不经过 API。</summary>
    public static readonly string LatestManifestUrl = RepoUrl + "/releases/latest/download/latest.json";

    private static readonly string[] AllowedHosts =
    {
        "github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com"
    };

    private static readonly Regex Sha256Re = new Regex("^[0-9a-f]{64}$", RegexOptions.Compiled);
    private static readonly Regex VersionRe = new Regex(@"^\d+(?:\.\d+){1,3}$", RegexOptions.Compiled);

    private const long MaxAssetBytes = 200L * 1024 * 1024;
    private const int MaxRedirects = 5;

    public sealed class Asset
    {
        public string Kind;
        public string Name;
        public string Sha256;
        public long Size;
        public string Inner;
    }

    public string LatestVersion { get; private set; }
    public string LatestTag { get; private set; }
    public string LatestNotesUrl { get; private set; }
    public Asset ChosenAsset { get; private set; }
    public string Error { get; private set; }

    /// <summary>实时日志（与旧界面日志区同一条流）。</summary>
    public event Action<string> OutputReceived;

    private void Say(string text) { try { OutputReceived?.Invoke(text); } catch { } }

    // ================================================================
    // 1. 检测：只读 latest.json
    // ================================================================
    public async Task<bool> CheckAsync(string currentVersion)
    {
        LatestVersion = null;
        LatestTag = null;
        ChosenAsset = null;
        Error = null;

        try
        {
            using var http = CreateClient();
            var (ok, body, err) = await GetStringAsync(http, LatestManifestUrl, 256 * 1024).ConfigureAwait(false);
            if (!ok) { Error = err; return false; }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) { Error = "latest.json 不是对象"; return false; }

            if (!root.TryGetProperty("schema", out var schemaEl) ||
                schemaEl.ValueKind != JsonValueKind.Number || schemaEl.GetInt32() != 1)
            { Error = "清单 schema 不是 1"; return false; }

            var ver = GetString(root, "version");
            if (ver == null || !VersionRe.Match(ver.Trim()).Success) { Error = "清单 version 非法"; return false; }
            ver = ver.Trim();
            LatestVersion = ver;

            var tag = GetString(root, "tag");
            LatestTag = string.IsNullOrWhiteSpace(tag) ? "v" + ver : tag.Trim();
            LatestNotesUrl = GetString(root, "notesUrl");

            if (CompareVersion(ver, currentVersion) <= 0) return false;

            // 选包：有 .NET 10 桌面运行时 → fd（小）；否则 sc（自带运行时）
            var assets = new List<Asset>();
            if (root.TryGetProperty("assets", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    if (el.ValueKind != JsonValueKind.Object) continue;
                    var a = new Asset
                    {
                        Kind = GetString(el, "kind"),
                        Name = GetString(el, "name"),
                        Sha256 = GetString(el, "sha256"),
                        Inner = GetString(el, "inner")
                    };
                    if (el.TryGetProperty("size", out var sz) && sz.ValueKind == JsonValueKind.Number) a.Size = sz.GetInt64();
                    if (a.Kind != null) a.Kind = a.Kind.Trim().ToLowerInvariant();
                    if (a.Sha256 != null) a.Sha256 = a.Sha256.Trim().ToLowerInvariant();
                    assets.Add(a);
                }
            }

            var want = HasDotNet10DesktopRuntime() ? "fd" : "sc";
            ChosenAsset = assets.FirstOrDefault(a => a.Kind == want)
                          ?? assets.FirstOrDefault(a => a.Kind == "sc")
                          ?? assets.FirstOrDefault(a => a.Kind == "fd");
            if (ChosenAsset == null) { Error = "清单里没有可用的 exe 发行包"; return false; }

            if (!IsSafeName(ChosenAsset.Name) || !ChosenAsset.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            { Error = "资产名非法：" + (ChosenAsset.Name ?? "缺失"); return false; }
            if (!IsSafeName(ChosenAsset.Inner) || !ChosenAsset.Inner.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            { Error = "包内文件名非法：" + (ChosenAsset.Inner ?? "缺失"); return false; }
            if (ChosenAsset.Sha256 == null || !Sha256Re.IsMatch(ChosenAsset.Sha256))
            { Error = "资产 sha256 非法"; return false; }
            if (ChosenAsset.Size < 1 || ChosenAsset.Size > MaxAssetBytes)
            { Error = "资产 size 超出范围：" + ChosenAsset.Size; return false; }

            Say("[AUM过渡] 发现新架构版本 v" + LatestVersion + "（当前 v" + currentVersion + "），使用 " +
                ChosenAsset.Kind + " 包");
            return true;
        }
        catch (Exception ex)
        {
            Error = "检测失败：" + ex.Message;
            return false;
        }
    }

    // ================================================================
    // 2. 执行：下载 → 校验 → 自检 → 备份 → 替换 → 重启
    // ================================================================
    /// <param name="currentVersion">当前（过渡版）版本号，用于备份命名</param>
    /// <param name="targetExePath">被替换的 exe（通常是 Application.ExecutablePath）</param>
    public async Task<bool> RunAsync(string currentVersion, string targetExePath, Action<double, string> progress)
    {
        if (ChosenAsset == null) { Error = "尚未成功检测，不能执行替换"; return false; }
        if (string.IsNullOrWhiteSpace(targetExePath) || !File.Exists(targetExePath))
        { Error = "找不到当前程序路径：" + targetExePath; return false; }

        var targetDir = Path.GetDirectoryName(Path.GetFullPath(targetExePath));
        var tmp = Path.Combine(Path.GetTempPath(), "AUMBridge-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        var zipPath = Path.Combine(tmp, "pkg.zip");
        string newExe = null;
        string backup = null;

        try
        {
            Directory.CreateDirectory(tmp);
            progress?.Invoke(0, "准备下载 v" + LatestVersion);

            using var http = CreateClient();
            var url = RepoUrl + "/releases/download/" + LatestTag + "/" + ChosenAsset.Name;
            var (dlOk, dlErr) = await DownloadVerifiedAsync(http, url, zipPath, ChosenAsset,
                p => progress?.Invoke(p * 0.8, "下载 " + ChosenAsset.Name + " " + (int)(p * 100) + "%")).ConfigureAwait(false);
            if (!dlOk) { Error = dlErr; return false; }

            progress?.Invoke(82, "校验包内文件");
            var staged = Path.Combine(tmp, "staged.exe");
            if (!ExtractInner(zipPath, ChosenAsset.Inner, staged, out var exErr))
            { Error = exErr; return false; }

            if (!CheckPe64(staged, out var peErr)) { Error = peErr; return false; }
            var fv = ReadFileVersion(staged);
            if (fv == null || !SameMajorMinor(fv, LatestVersion))
            { Error = "包内 exe 版本 " + (fv ?? "(读不到)") + " 与清单 " + LatestVersion + " 不一致"; return false; }

            progress?.Invoke(86, "新版本自检");
            newExe = Path.Combine(targetDir, Path.GetFileName(targetExePath) + ".new");
            SafeDelete(newExe);
            File.Copy(staged, newExe, true);

            var token = Path.Combine(tmp, "hc.json");
            if (!RunHealthCheck(newExe, token, LatestVersion, out var hcErr))
            {
                Error = hcErr;
                SafeDelete(newExe);
                return false;
            }

            progress?.Invoke(94, "备份并替换");
            backup = targetExePath + ".bak-" + SanitizeVersion(currentVersion) + "-" +
                     DateTime.Now.ToString("yyyyMMddHHmmss");
            if (File.Exists(backup)) SafeDelete(backup);

            var replaced = false;
            for (var attempt = 1; attempt <= 3 && !replaced; attempt++)
            {
                try
                {
                    File.Replace(newExe, targetExePath, backup, true);
                    replaced = true;
                }
                catch (Exception ex)
                {
                    if (attempt == 3) { Error = "替换失败：" + ex.Message; return false; }
                    Thread.Sleep(800);
                }
            }

            progress?.Invoke(100, "替换完成，正在重启");
            Say("[AUM过渡] 已替换为 v" + LatestVersion + "，备份：" + backup);

            try
            {
                Process.Start(new ProcessStartInfo(targetExePath)
                {
                    UseShellExecute = true,
                    WorkingDirectory = targetDir
                });
            }
            catch (Exception ex)
            {
                Say("[AUM过渡] 新版本已就位，但自动启动失败：" + ex.Message + "（请手动打开）");
            }
            return true;
        }
        catch (Exception ex)
        {
            Error = "更新失败：" + ex.Message;
            if (newExe != null) SafeDelete(newExe);
            return false;
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
        }
    }

    // ================================================================
    // 下载 / 校验
    // ================================================================
    private static HttpClient CreateClient()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = MaxRedirects,
            UseCookies = false
        };
        var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(300) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ServerUI-AUM-Bridge/2.17");
        return http;
    }

    private async Task<(bool Ok, string Body, string Error)> GetStringAsync(HttpClient http, string url, int maxBytes)
    {
        try
        {
            using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return (false, null, "HTTP " + (int)resp.StatusCode);
            if (!HostAllowed(resp.RequestMessage?.RequestUri)) return (false, null, "重定向到非白名单主机");
            var text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (text == null || text.Length == 0) return (false, null, "响应为空");
            if (Encoding.UTF8.GetByteCount(text) > maxBytes) return (false, null, "响应过大");
            return (true, text, null);
        }
        catch (Exception ex) { return (false, null, ex.Message); }
    }

    private static bool HostAllowed(Uri uri)
    {
        if (uri == null || uri.Scheme != "https") return false;
        return AllowedHosts.Any(h => string.Equals(uri.Host, h, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<(bool Ok, string Error)> DownloadVerifiedAsync(
        HttpClient http, string url, string destPath, Asset a, Action<double> onProgress)
    {
        try
        {
            using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return (false, "下载失败 HTTP " + (int)resp.StatusCode);
            if (!HostAllowed(resp.RequestMessage?.RequestUri)) return (false, "下载重定向到非白名单主机");

            var total = resp.Content.Headers.ContentLength ?? a.Size;
            if (total > 0 && total != a.Size)
                return (false, "包大小与清单不一致：HTTP " + total + " / 清单 " + a.Size);

            using (var src = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
            using (var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            using (var sha = SHA256.Create())
            {
                var buf = new byte[81920];
                long done = 0;
                int n;
                while ((n = await src.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false)) > 0)
                {
                    await dst.WriteAsync(buf, 0, n).ConfigureAwait(false);
                    sha.TransformBlock(buf, 0, n, null, 0);
                    done += n;
                    if (a.Size > 0) onProgress?.Invoke(Math.Min(1.0, (double)done / a.Size));
                    if (done > MaxAssetBytes) return (false, "下载超过大小上限");
                }
                sha.TransformFinalBlock(new byte[0], 0, 0);
                var hex = ToHex(sha.Hash);
                if (!string.Equals(hex, a.Sha256, StringComparison.OrdinalIgnoreCase))
                    return (false, "sha256 校验失败（文件被篡改或下载不完整）");
                if (done != a.Size) return (false, "下载字节数 " + done + " 与清单 " + a.Size + " 不一致");
            }
            return (true, null);
        }
        catch (Exception ex) { return (false, "下载异常：" + ex.Message); }
    }

    // ================================================================
    // 包校验
    // ================================================================
    private static bool ExtractInner(string zipPath, string innerName, string outPath, out string error)
    {
        error = null;
        try
        {
            using var zip = ZipFile.OpenRead(zipPath);
            var entry = zip.Entries.FirstOrDefault(e =>
                string.Equals(e.FullName, innerName, StringComparison.OrdinalIgnoreCase));
            if (entry == null) { error = "包内缺少 " + innerName; return false; }
            if (entry.Length <= 0 || entry.Length > MaxAssetBytes) { error = "包内文件大小异常"; return false; }

            using (var src = entry.Open())
            using (var dst = File.Create(outPath))
                src.CopyTo(dst);
            return true;
        }
        catch (Exception ex) { error = "解压失败：" + ex.Message; return false; }
    }

    private static bool CheckPe64(string path, out string error)
    {
        error = null;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var br = new BinaryReader(fs);
            if (fs.Length < 200 * 1024) { error = "包内 exe 太小，可能不是完整程序"; return false; }
            if (br.ReadUInt16() != 0x5A4D) { error = "包内 exe 不是 PE（MZ 头缺失）"; return false; }
            fs.Position = 0x3C;
            var pe = br.ReadInt32();
            if (pe <= 0 || pe + 6 > fs.Length) { error = "PE 头偏移非法"; return false; }
            fs.Position = pe;
            if (br.ReadUInt32() != 0x00004550) { error = "PE 签名缺失"; return false; }
            var machine = br.ReadUInt16();
            if (machine != 0x8664) { error = "包内 exe 不是 x64（machine=0x" + machine.ToString("X") + "）"; return false; }
            return true;
        }
        catch (Exception ex) { error = "PE 校验失败：" + ex.Message; return false; }
    }

    private static bool RunHealthCheck(string exe, string tokenFile, string expectVersion, out string error)
    {
        error = null;
        try
        {
            SafeDelete(tokenFile);
            using var p = Process.Start(new ProcessStartInfo(exe, "--healthcheck \"" + tokenFile + "\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(exe)
            });
            if (p == null) { error = "无法启动新版本自检"; return false; }
            if (!p.WaitForExit(45000)) { try { p.Kill(); } catch { } error = "新版本自检超时"; return false; }
            if (p.ExitCode != 0) { error = "新版本自检失败（exit=" + p.ExitCode + "）"; return false; }
            if (!File.Exists(tokenFile)) { error = "新版本自检未生成结果文件"; return false; }

            var text = File.ReadAllText(tokenFile, Encoding.UTF8);
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) { error = "自检结果格式非法"; return false; }
            if (root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.False)
            { error = "新版本自检返回 ok=false"; return false; }
            var fv = GetString(root, "fileVersion");
            if (fv != null && !SameMajorMinor(fv, expectVersion))
            { error = "自检版本 " + fv + " 与目标 " + expectVersion + " 不一致"; return false; }
            return true;
        }
        catch (Exception ex) { error = "自检异常：" + ex.Message; return false; }
    }

    // ================================================================
    // 小工具
    // ================================================================
    private static bool IsSafeName(string name)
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

    private static string GetString(JsonElement el, string name)
    {
        if (el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String) return v.GetString();
        return null;
    }

    private static string ToHex(byte[] bytes)
    {
        if (bytes == null) return "";
        var sb = new StringBuilder(bytes.Length * 2);
        foreach (var b in bytes) sb.Append(b.ToString("x2"));
        return sb.ToString();
    }

    private static string SanitizeVersion(string v)
    {
        if (string.IsNullOrEmpty(v)) return "0";
        var sb = new StringBuilder();
        foreach (var c in v) if (char.IsDigit(c) || c == '.') sb.Append(c);
        return sb.Length == 0 ? "0" : sb.ToString();
    }

    private static void SafeDelete(string path)
    {
        try { if (!string.IsNullOrEmpty(path) && File.Exists(path)) File.Delete(path); } catch { }
    }

    public static string ReadFileVersion(string path)
    {
        try
        {
            var vi = FileVersionInfo.GetVersionInfo(path);
            return vi.FileVersion;
        }
        catch { return null; }
    }

    public static bool SameMajorMinor(string a, string b)
    {
        var pa = ParseVersion(a);
        var pb = ParseVersion(b);
        if (pa.Count < 2 || pb.Count < 2) return false;
        return pa[0] == pb[0] && pa[1] == pb[1];
    }

    public static int CompareVersion(string a, string b)
    {
        var pa = ParseVersion(a);
        var pb = ParseVersion(b);
        var len = Math.Max(pa.Count, pb.Count);
        for (var i = 0; i < len; i++)
        {
            var x = i < pa.Count ? pa[i] : 0;
            var y = i < pb.Count ? pb[i] : 0;
            if (x != y) return x < y ? -1 : 1;
        }
        return 0;
    }

    private static List<int> ParseVersion(string s)
    {
        var list = new List<int>();
        if (string.IsNullOrWhiteSpace(s)) return list;
        foreach (Match m in Regex.Matches(s.Trim().TrimStart('v', 'V'), @"\d+"))
            if (int.TryParse(m.Value, out var n)) list.Add(n);
        return list;
    }

    /// <summary>没有 .NET 10 桌面运行时就必须用 sc 包，否则新 exe 起不来。</summary>
    private static bool HasDotNet10DesktopRuntime()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("dotnet", "--list-runtimes")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (p == null) return false;
            var text = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(4000)) { try { p.Kill(); } catch { } return false; }
            return text.IndexOf("Microsoft.WindowsDesktop.App 10.", StringComparison.OrdinalIgnoreCase) >= 0;
        }
        catch { return false; }
    }
}