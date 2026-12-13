/*
 * ==================================================================
 * 游戏客户端启动服务 (ClientService) — v2.30
 * ==================================================================
 *
 * 【为什么要它】
 *   旧逻辑是 Process.Start("本地游戏S4.bat")，等于把"怎么开游戏"这件事完全外包给 bat：
 *     - bat 里写着 `start "" "DNF.exe" 9?127.0.0.1?7001?...`，管理器看不见也管不了；
 *     - bat 缺失/被杀软删/内容被人改坏 → 管理器直接失效，只能报"未找到"；
 *     - 多一层 cmd 意味着再叠一份 GBK/UTF-8 编码风险（本项目在中文路径上踩过坑）。
 *   现在改成：管理器自己 CreateProcess 直启 DNF.exe，把 bat 里那串参数照样传过去；
 *   参数还能从 bat 里**解析**（只读文本，不执行），bat 将来改了 IP/端口/令牌也跟得上。
 *   bat 只保留为兜底。
 *
 * 【bat 里的两种写法】
 *   本地游戏S4.bat      : start "" "DNF.exe" 9?127.0.0.1?7001?...
 *   启动本地游戏.bat 尾部: ws.Run """DNF.exe"" 99?127.0.0.1?7001?..."
 *   所以解析用宽松正则：找 DNF.exe 后面的第一个非空 token，并去掉引号。
 *
 * 【不重定向任何标准输入输出】
 *   游戏是 GUI 程序，但它会自己开控制台/日志；重定向 std 句柄只会带来
 *   父进程句柄继承问题（ServerService 里已经踩过 Console.ReadKey 那个坑），这里同样不碰。
 * ==================================================================
 */
using System;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace ServerUI.Services;

public class ClientService
{
    /// <summary>
    /// 内置默认启动参数 —— 与游戏根目录「本地游戏S4.bat」里的内容保持一致。
    /// bat 不存在或解析失败时用它，保证"没有 bat 也能进游戏"。
    /// 结构：客户端大区/地址/端口/…/客户端标识串，用 '?' 分隔。
    /// </summary>
    public const string DefaultArgs =
        "9?127.0.0.1?7001?10038?de509f65e9ccaae621cb7278fc2b8e6c"
        + "?1?0?6?0?2?1???0?0?0?9n2b1c8r3w7y?0?0?0?0?0?2?0?0?0?0?0?0?0?0?0?0?0?4D87";

    /// <summary>实际走的链路：direct（直启 DNF.exe）/ bat（兜底）/ none。</summary>
    public string LaunchMode { get; private set; } = "none";

    /// <summary>启动参数的来源：localBat / singleBat / builtin。</summary>
    public string ArgsSource { get; private set; } = "builtin";

    /// <summary>本次真正传给 DNF.exe 的参数（诊断用）。</summary>
    public string LaunchArgs { get; private set; } = DefaultArgs;

    /// <summary>启动的 DNF.exe 完整路径（直启时有效）。</summary>
    public string ClientExe { get; private set; }

    /// <summary>客户端进程 PID（0 = 未启动）。</summary>
    public int LastPid { get; private set; }

    /// <summary>
    /// 找 DNF.exe —— 顺序对齐「启动本地游戏.bat」：AUM 目录 → 游戏根 → 根的上层。
    /// </summary>
    public static string FindClientExe(string gameRoot, string aumRoot)
    {
        try
        {
            var cands = new System.Collections.Generic.List<string>();
            if (!string.IsNullOrEmpty(aumRoot)) cands.Add(Path.Combine(aumRoot, "DNF.exe"));
            if (!string.IsNullOrEmpty(gameRoot))
            {
                cands.Add(Path.Combine(gameRoot, "DNF.exe"));
                var up = Directory.GetParent(gameRoot);
                if (up != null) cands.Add(Path.Combine(up.FullName, "DNF.exe"));
            }
            foreach (var c in cands)
                if (File.Exists(c)) return c;
        }
        catch { }
        return null;
    }

    /// <summary>
    /// 从 bat 里解析启动参数（只读文本，不执行）。
    /// 解析顺序：游戏根的「本地游戏S4.bat」→ AUM 目录的「单机游戏启动.bat」→ 内置默认值。
    /// </summary>
    public string ReadArgsFromBats(string gameRoot, string aumRoot)
    {
        foreach (var (path, tag) in new[]
                 {
                     (SafeCombine(gameRoot, "本地游戏S4.bat"), "localBat"),
                     (SafeCombine(aumRoot, "单机游戏启动.bat"), "singleBat")
                 })
        {
            var args = TryParseArgs(path);
            if (!string.IsNullOrEmpty(args))
            {
                ArgsSource = tag;
                return args;
            }
        }
        ArgsSource = "builtin";
        return DefaultArgs;
    }

    private static string SafeCombine(string dir, string name)
        => string.IsNullOrEmpty(dir) ? null : Path.Combine(dir, name);

    /// <summary>
    /// 从 bat 文本里抓 DNF.exe 后面的参数 token。
    /// 容忍：双/单/三重引号、start 前缀、ws.Run 包装、CRLF/LF。
    ///
    /// 必须严格 —— 这些 bat 里还有别的 DNF.exe 字样，例如
    ///   tasklist /fi "imagename eq DNF.exe" 2>nul
    /// 松散匹配会把 `2^>nul')` 当成启动参数。所以要求参数以「数字+?」开头，
    /// 并且至少 5 段 '?' 分隔（真实参数是 35 段）。
    /// </summary>
    public static string TryParseArgs(string batPath)
    {
        try
        {
            if (string.IsNullOrEmpty(batPath) || !File.Exists(batPath)) return null;
            // bat 一般是 ANSI/GBK，按 UTF-8 读会替换非 ASCII 字节；我们要的部分全是 ASCII，不受影响
            var text = File.ReadAllText(batPath);
            var m = Regex.Match(text, @"DNF\.exe[""\s]*\s+(\d+\?[^\s""')]+)", RegexOptions.IgnoreCase);
            if (!m.Success) return null;
            var arg = m.Groups[1].Value.Trim();
            if (arg.Length < 20 || arg.Split('?').Length < 5) return null;
            return arg;
        }
        catch { return null; }
    }

    /// <summary>
    /// 启动游戏客户端：直启 DNF.exe（主路径）→ 失败则回退 本地游戏S4.bat / 单机游戏启动.bat。
    /// </summary>
    public bool Start(string gameRoot, string aumRoot)
    {
        LaunchArgs = ReadArgsFromBats(gameRoot, aumRoot);
        ClientExe = FindClientExe(gameRoot, aumRoot);

        // ---- 主路径：直启 ----
        if (ClientExe != null)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = ClientExe,
                    WorkingDirectory = Path.GetDirectoryName(ClientExe),
                    Arguments = LaunchArgs,
                    UseShellExecute = false,
                    // 游戏是 GUI 程序，不需要也不应该隐藏窗口；这里不设 WindowStyle。
                    CreateNoWindow = false
                };
                var p = Process.Start(psi);
                if (p != null)
                {
                    LastPid = p.Id;
                    LaunchMode = "direct";
                    return true;
                }
            }
            catch { /* 落到 bat 兜底 */ }
        }

        // ---- 兜底：原有的 bat 链路 ----
        foreach (var bat in new[]
                 {
                     SafeCombine(gameRoot, "本地游戏S4.bat"),
                     SafeCombine(aumRoot, "单机游戏启动.bat")
                 })
        {
            try
            {
                if (string.IsNullOrEmpty(bat) || !File.Exists(bat)) continue;
                Process.Start(new ProcessStartInfo
                {
                    FileName = bat,
                    WorkingDirectory = Path.GetDirectoryName(bat),
                    UseShellExecute = true
                });
                LaunchMode = bat.EndsWith("本地游戏S4.bat", StringComparison.OrdinalIgnoreCase) ? "local" : "single";
                return true;
            }
            catch { }
        }

        LaunchMode = "none";
        return false;
    }

    /// <summary>客户端进程是否还活着（只看本次启动的那个 PID）。</summary>
    public bool IsClientRunning
    {
        get
        {
            if (LastPid <= 0) return false;
            try { return !Process.GetProcessById(LastPid).HasExited; }
            catch { return false; }
        }
    }
}
