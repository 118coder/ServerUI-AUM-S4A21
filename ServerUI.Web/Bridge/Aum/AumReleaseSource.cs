using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace ServerUI.Web.Bridge.Aum;

/// <summary>一个候选 Release（已通过 draft/prerelease/tag 形式过滤）。</summary>
internal sealed class AumReleaseCandidate
{
    public string Version;          // 2.21
    public string Tag;              // v2.21
    public string ManifestUrl;      // latest.json 下载地址
    public string SourceZipUrl;     // 该 tag 的源码 zip
    public string VersionFileUrl;   // 该 tag 的 AUM-version.txt
    public string ReleasePageUrl;
    /// <summary>ListAsync 已经拿到的清单原文（有则跳过二次下载）。</summary>
    public string ManifestText;
    public Dictionary<string, string> AssetDigests = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Release 发现 + 清单获取。生产环境用 <see cref="AumGitHubSource"/>；
/// <c>--updatetest</c> 用 <see cref="AumStaticSource"/>（本地 127.0.0.1）。
/// </summary>
internal interface IAumReleaseSource
{
    string Name { get; }

    /// <summary>返回按版本降序排列的候选；空列表表示仓库没有任何可用 Release。</summary>
    Task<(List<AumReleaseCandidate> Items, string Error)> ListAsync(
        HttpClient http, AumNetPolicy policy, CancellationToken token, Action<string> log);

    /// <summary>取清单原文（可能来自 latest.json 资产）。</summary>
    Task<(bool Ok, string Body, string Error)> GetManifestTextAsync(
        HttpClient http, AumNetPolicy policy, AumReleaseCandidate c, CancellationToken token);

    /// <summary>取该 tag 的 AUM-version.txt 原文。</summary>
    Task<(bool Ok, string Body, string Error)> GetVersionFileAsync(
        HttpClient http, AumNetPolicy policy, AumReleaseCandidate c, CancellationToken token);

    /// <summary>下载发行包资产到 destPath。</summary>
    Task<AumNet.DownloadOutcome> DownloadAssetAsync(
        HttpClient http, AumNetPolicy policy, AumReleaseCandidate c, AumAsset asset,
        string destPath, Action<string> log, Action<long, long> onProgress, CancellationToken token);

    /// <summary>下载源码 zip（用于源码编译路径；大小未知）。</summary>
    Task<AumNet.DownloadOutcome> DownloadSourceAsync(
        HttpClient http, AumNetPolicy policy, AumReleaseCandidate c, string destPath,
        Action<string> log, Action<long, long> onProgress, CancellationToken token);
}

internal sealed class AumGitHubSource : IAumReleaseSource
{
    public const string Repo = "118coder/ServerUI-AUM-S4A21";
    public const string RepoUrl = "https://github.com/" + Repo;

    /// <summary>latest 资产的固定短链：不经过 GitHub API、不需要任何令牌。</summary>
    public static string LatestManifestUrl => RepoUrl + "/releases/latest/download/latest.json";

    private const long MaxSourceZipBytes = 200L * 1024 * 1024;

    public string Name => "GitHub " + Repo;

    public async Task<(List<AumReleaseCandidate> Items, string Error)> ListAsync(
        HttpClient http, AumNetPolicy policy, CancellationToken token, Action<string> log)
    {
        var list = new List<AumReleaseCandidate>();

        // 唯一发现入口：latest 资产直链。不列 releases、不调 api.github.com、不带令牌。
        var (ok, body, err) = await AumNet.GetStringAsync(
            http, policy, LatestManifestUrl, 256 * 1024, token).ConfigureAwait(false);

        if (ok)
        {
            var c = CandidateFromManifest(body, LatestManifestUrl, log);
            if (c != null) list.Add(c);
            else err = "latest.json 的 version 字段非法";
        }
        else
        {
            log?.Invoke("[AUM更新] latest.json 不可用（" + err + "），改用 releases/latest 单一入口");
        }

        // 兜底：读 /releases/latest 的 302 Location 拿 tag（同样不需要令牌）
        if (list.Count == 0)
        {
            var single = await ResolveLatestRedirectAsync(http, policy, token, log).ConfigureAwait(false);
            if (single != null) list.Add(single);
        }

        // 候选排序（v2.29）：版本降序 → 同版本时已拿到清单原文的优先（少一次请求、已校验）
        // → tag 降序做稳定兜底；同版本去重，避免同一个版本被重复校验两次。
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ordered = list.Where(c => seen.Add(c.Version)).ToList();
        ordered.Sort((a, b) => {
            var cmp = AumVersion.Compare(b.Version, a.Version);
            if (cmp != 0) return cmp;
            cmp = (string.IsNullOrEmpty(b.ManifestText) ? 0 : 1)
                .CompareTo(string.IsNullOrEmpty(a.ManifestText) ? 0 : 1);
            if (cmp != 0) return cmp;
            return string.Compare(b.Tag, a.Tag, StringComparison.OrdinalIgnoreCase);
        });
        return (ordered, ordered.Count == 0 ? (err ?? "仓库没有可用 Release") : null);
    }

    /// <summary>只从清单里取 version/tag 做候选；清单原文缓存给 Plan 复用，避免二次下载。</summary>
    private static AumReleaseCandidate CandidateFromManifest(string body, string manifestUrl, Action<string> log)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            string ver = null;
            if (root.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String)
                ver = AumVersion.Normalize(v.GetString());
            if (!AumVersion.IsValid(ver)) return null;

            var tag = "v" + ver;
            if (root.TryGetProperty("tag", out var t) && t.ValueKind == JsonValueKind.String)
            {
                var tv = AumVersion.Normalize(t.GetString());
                if (AumVersion.IsValid(tv) && AumVersion.Compare(tv, ver) == 0) tag = "v" + tv;
            }

            return new AumReleaseCandidate
            {
                Version = ver,
                Tag = tag,
                ReleasePageUrl = RepoUrl + "/releases/tag/" + tag,
                ManifestUrl = manifestUrl,
                ManifestText = body
            };
        }
        catch (Exception ex)
        {
            log?.Invoke("[AUM更新] latest.json 解析失败：" + ex.Message);
            return null;
        }
    }

    /// <summary>GET /releases/latest（不自动跟跳）→ 从 Location 里取 tag。</summary>
    private async Task<AumReleaseCandidate> ResolveLatestRedirectAsync(
        HttpClient http, AumNetPolicy policy, CancellationToken token, Action<string> log)
    {
        try
        {
            var url = RepoUrl + "/releases/latest";
            if (!policy.TryValidate(url, out var uri, out var urlError))
            {
                log?.Invoke("[AUM更新] " + urlError);
                return null;
            }

            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            var code = (int)resp.StatusCode;
            var loc = resp.Headers.Location;
            if (code < 300 || code >= 400 || loc == null) return null;

            var target = loc.IsAbsoluteUri ? loc.ToString() : new Uri(uri, loc).ToString();
            var m = Regex.Match(target, @"/releases/tag/(v\d+(?:\.\d+){1,3})$", RegexOptions.IgnoreCase);
            if (!m.Success) return null;

            var tag = m.Groups[1].Value;
            var version = tag.Substring(1);
            log?.Invoke("[AUM更新] releases/latest → " + tag);
            return new AumReleaseCandidate
            {
                Version = version,
                Tag = tag,
                ReleasePageUrl = target,
                SourceZipUrl = RepoUrl + "/archive/refs/tags/" + tag + ".zip",
                ManifestUrl = RepoUrl + "/releases/download/" + tag + "/latest.json"
            };
        }
        catch (Exception ex)
        {
            log?.Invoke("[AUM更新] 解析 releases/latest 失败：" + ex.Message);
            return null;
        }
    }

    public Task<(bool Ok, string Body, string Error)> GetManifestTextAsync(
        HttpClient http, AumNetPolicy policy, AumReleaseCandidate c, CancellationToken token)
    {
        if (!string.IsNullOrEmpty(c.ManifestText))
            return Task.FromResult((true, c.ManifestText, (string)null));
        return AumNet.GetStringAsync(http, policy, c.ManifestUrl, 256 * 1024, token);
    }

    public async Task<(bool Ok, string Body, string Error)> GetVersionFileAsync(
        HttpClient http, AumNetPolicy policy, AumReleaseCandidate c, CancellationToken token)
    {
        var r = await AumNet.GetStringAsync(http, policy, c.VersionFileUrl, 4096, token).ConfigureAwait(false);
        return r.Ok ? (true, (r.Body ?? "").Trim(), null) : (false, null, r.Error);
    }

    public Task<AumNet.DownloadOutcome> DownloadAssetAsync(
        HttpClient http, AumNetPolicy policy, AumReleaseCandidate c, AumAsset asset,
        string destPath, Action<string> log, Action<long, long> onProgress, CancellationToken token)
    {
        var url = string.IsNullOrEmpty(c.Tag)
            ? RepoUrl + "/releases/latest/download/" + asset.Name
            : RepoUrl + "/releases/download/" + c.Tag + "/" + asset.Name;
        return AumNet.DownloadAsync(http, policy, url, destPath, asset.Size, asset.Size, asset.Sha256, log, onProgress, token);
    }

    public Task<AumNet.DownloadOutcome> DownloadSourceAsync(
        HttpClient http, AumNetPolicy policy, AumReleaseCandidate c, string destPath,
        Action<string> log, Action<long, long> onProgress, CancellationToken token)
        => AumNet.DownloadAsync(http, policy, c.SourceZipUrl, destPath, 0, MaxSourceZipBytes, null, log, onProgress, token);
}

/// <summary>
/// --updatetest 专用的静态源：所有内容都由本地 HTTP 服务提供。
/// 通过 Config 显式制造各种坏数据；正常运行路径不会构造这个类型。
/// </summary>
internal sealed class AumStaticSource : IAumReleaseSource
{
    internal sealed class Config
    {
        public string BaseUrl;
        public string TagOverride;            // 模拟 tag 与清单版本不符
        public string ManifestOverride;       // 直接替换清单正文
        public bool OmitManifest;             // 404
        public bool OmitVersionFile;
        public string VersionFileOverride;    // AUM-version.txt 内容
        public string SourcePath = "source.zip";
        public bool OmitSource;
        public string ManifestPath = "latest.json";
        public string AssetPathPrefix = "";   // 默认 /<name>
    }

    private readonly Config _cfg;
    public readonly List<string> Requests = new List<string>();

    public AumStaticSource(Config cfg) { _cfg = cfg; }

    public string Name => "静态测试源 " + _cfg.BaseUrl;

    public Task<(List<AumReleaseCandidate> Items, string Error)> ListAsync(
        HttpClient http, AumNetPolicy policy, CancellationToken token, Action<string> log)
    {
        var list = new List<AumReleaseCandidate>();
        if (_cfg.OmitManifest) return Task.FromResult((list, "测试配置：清单缺失"));

        var version = _cfg.TagOverride != null
            ? (_cfg.TagOverride.StartsWith("v") ? _cfg.TagOverride.Substring(1) : _cfg.TagOverride)
            : "0.0";
        var c = new AumReleaseCandidate
        {
            Version = version,
            Tag = "v" + version,
            ReleasePageUrl = _cfg.BaseUrl,
            ManifestUrl = _cfg.BaseUrl + "/" + _cfg.ManifestPath,
            VersionFileUrl = _cfg.BaseUrl + "/AUM-version.txt",
            SourceZipUrl = _cfg.BaseUrl + "/" + _cfg.SourcePath
        };
        list.Add(c);
        return Task.FromResult((list, (string)null));
    }

    public Task<(bool Ok, string Body, string Error)> GetManifestTextAsync(
        HttpClient http, AumNetPolicy policy, AumReleaseCandidate c, CancellationToken token)
    {
        Requests.Add(c.ManifestUrl);
        if (_cfg.ManifestOverride != null) return Task.FromResult((true, _cfg.ManifestOverride, (string)null));
        return AumNet.GetStringAsync(http, policy, c.ManifestUrl, 256 * 1024, token);
    }

    public Task<(bool Ok, string Body, string Error)> GetVersionFileAsync(
        HttpClient http, AumNetPolicy policy, AumReleaseCandidate c, CancellationToken token)
    {
        Requests.Add(c.VersionFileUrl);
        if (_cfg.OmitVersionFile) return Task.FromResult((false, (string)null, "测试配置：AUM-version.txt 缺失"));
        if (_cfg.VersionFileOverride != null) return Task.FromResult((true, _cfg.VersionFileOverride, (string)null));
        return AumNet.GetStringAsync(http, policy, c.VersionFileUrl, 4096, token);
    }

    public Task<AumNet.DownloadOutcome> DownloadAssetAsync(
        HttpClient http, AumNetPolicy policy, AumReleaseCandidate c, AumAsset asset,
        string destPath, Action<string> log, Action<long, long> onProgress, CancellationToken token)
    {
        var url = _cfg.BaseUrl + "/" + _cfg.AssetPathPrefix + asset.Name;
        Requests.Add(url);
        return AumNet.DownloadAsync(http, policy, url, destPath, asset.Size, asset.Size, asset.Sha256, log, onProgress, token);
    }

    public Task<AumNet.DownloadOutcome> DownloadSourceAsync(
        HttpClient http, AumNetPolicy policy, AumReleaseCandidate c, string destPath,
        Action<string> log, Action<long, long> onProgress, CancellationToken token)
    {
        Requests.Add(c.SourceZipUrl);
        if (_cfg.OmitSource)
        {
            return Task.FromResult(new AumNet.DownloadOutcome { Ok = false, Error = "测试配置：源码包缺失" });
        }
        return AumNet.DownloadAsync(http, policy, c.SourceZipUrl, destPath, 0, 200L * 1024 * 1024, null, log, onProgress, token);
    }
}
