/*
 * ==================================================================
 * 服务端进程管理服务 (ServerService) — v1.85-1
 * ==================================================================
 * 
 * 【功能说明】
 *   管理 DNF 服务端的整个生命周期：启动、停止、状态检测、孤儿进程清理。
 *   核心设计：通过持有 start-server.bat 的 Process 句柄来控制进程树。
 * 
 * 【进程树结构】
 *   ServerUI.exe (本程序)
 *     └── powershell.exe (调用 update.ps1 时)
 *     └── cmd.exe (运行 start-server.bat)
 *           └── DfoServer.exe (实际服务端程序 — 这是关键进程)
 * 
 * 【双重检测机制】
 *   仅当 BOTH 条件满足时才视为"运行中":
 *   1. start-server.bat 进程（cmd.exe）仍在运行
 *   2. DfoServer.exe 进程仍在运行（且必须是本工具目录下的，不是系统其他程序）
 * 
 * 【生命周期】
 *   启动: MainForm.Go() → Start(baseDir) → 创建 cmd.exe 进程执行 start-server.bat
 *   停止: MainForm.Stop → Stop() → taskkill /F /T /PID 杀进程树 → CleanOrphans() 兜底
 *   退出: MainForm.Fc() → Stop() + 杀 DfoGmTool 进程
 *   异常: bat 意外退出时 Exited 事件自动触发 CleanOrphans()
 * 
 * 【新手修改指南】
 *   - 想隐藏 DfoServer 窗口? 改 CreateNoWindow = true（但不建议，用户要求可见）
 *   - 想修改检测间隔? 去 MainForm.cs 改 _st 定时器的 Interval（默认 2000ms）
 *   - 想支持远程服务端? 需要大幅改造，当前仅支持本地进程
 *   - 想用不同的服务端启动脚本? 改 Start() 中的 bat 路径
 * 
 * 【P/Invoke 说明】
 *   ShowWindow(hwnd, 0) — 调用 Windows API 隐藏控制台窗口
 *   参数: hwnd=窗口句柄, 0=SW_HIDE(隐藏)
 *   仅隐藏窗口界面，进程本身不中断
 *   这是唯一一处调用 Windows 原生 API 的代码
 * ==================================================================
 */
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace ServerUI.Services;

public class ServerService
{
    // ===== Windows API 导入 =====
    // ShowWindow: 显示/隐藏窗口，user32.dll 是 Windows 核心系统 DLL
    // nCmdShow 常用值: 0=SW_HIDE(隐藏), 1=SW_NORMAL(正常), 2=SW_MINIMIZE(最小化)
    [DllImport("user32.dll")]
    static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("kernel32.dll")]
    static extern IntPtr GetConsoleWindow();

    // ===== 控制台 API (优雅停服用) =====
    // DfoServer 是控制台程序, 提示 "Press 's' for statistics, 'q' to quit",
    // 强杀进程会导致数据库未正常落盘而回档; 优雅停服 = 向它的控制台输入
    // 缓冲区写入 'q' 按键, 让其自行保存并退出
    [DllImport("kernel32.dll")]
    static extern bool AttachConsole(uint dwProcessId);
    [DllImport("kernel32.dll")]
    static extern bool FreeConsole();
    [DllImport("kernel32.dll")]
    static extern IntPtr GetStdHandle(int nStdHandle);
    [DllImport("kernel32.dll")]
    static extern bool WriteConsoleInput(IntPtr hConsoleInput,
        INPUT_RECORD[] lpBuffer, uint nLength, out uint lpNumberOfEventsWritten);

    const int STD_INPUT_HANDLE = -10;
    const ushort KEY_EVENT = 0x0001;

    // v2.30: 附加控制台后直接打开 CONIN$ 写按键（GetStdHandle 在 GUI 进程里不可靠）
    const uint GENERIC_READ = 0x80000000;
    const uint GENERIC_WRITE = 0x40000000;
    const uint FILE_SHARE_READ = 0x00000001;
    const uint FILE_SHARE_WRITE = 0x00000002;
    const uint OPEN_EXISTING = 3;
    static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr hObject);

    [StructLayout(LayoutKind.Explicit)]
    struct INPUT_RECORD
    {
        [FieldOffset(0)] public ushort EventType;
        [FieldOffset(4)] public KEY_EVENT_RECORD KeyEvent;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct KEY_EVENT_RECORD
    {
        public int bKeyDown;        // BOOL = 4 字节 (不能用 C# bool, 会错位)
        public ushort wRepeatCount;
        public ushort wVirtualKeyCode;
        public ushort wVirtualScanCode;
        public char UnicodeChar;
        public uint dwControlKeyState;
    }

    // ===== 状态字段 =====
    // _launcher: 管理器拉起的「启动进程」句柄。
    //   v2.30 起主路径是直启 DfoServer.exe → 句柄就是服务端本体；
    //   兜底路径仍走 start-server.bat → 句柄是 cmd.exe，DfoServer 是它的子进程。
    // 通过这个句柄可以检测进程是否存活、杀进程、获取控制台窗口句柄。
    private Process _launcher;

    // 直启标志：true = 句柄是 DfoServer.exe 本体（没有 bat 那一层 cmd）
    private bool _directLaunch;

    // 停止中标志：用户主动停服时 Exited 事件不算「意外退出」
    private volatile bool _stopping;

    // 服务端自己的日志（dist\win-x64\server.log）：直启路径下唯一能看到启动过程的文件
    private string _serverLogPath;

    /// <summary>
    /// 本次启动实际走的路：direct（直启 exe）/ bat（兜底）/ none。
    /// 供日志与自测读取，便于玩家反馈里一眼看出走的哪条链路。
    /// </summary>
    public string LaunchMode { get; private set; } = "none";

    /// <summary>当前这条链路是不是「不带 cmd 的直启」（true = 句柄就是 DfoServer.exe 本体）。</summary>
    public bool IsDirectLaunch => _directLaunch;

    /// <summary>
    /// 服务端入口端口 —— 就绪判定 = 这个端口开始 LISTENING。
    /// 与 启动本地游戏.bat 里 `netstat ... ":7001 .*LISTENING"` 的判据保持同一标准；
    /// 客户端「本地游戏S4.bat」里写死的也是 7001。
    /// </summary>
    public int MainPort { get; set; } = 7001;

    /// <summary>
    /// 等待服务端就绪的最长时间（毫秒）。冷启动实测要 ~19 秒（PVF/装备目录全量加载），
    /// 给足 150 秒余量；自测/沙箱可调小。
    /// </summary>
    public int ReadyTimeoutMs { get; set; } = 150_000;

    // ===== 启动诊断 (v2.15) =====
    // 记录最近一次启动/意外退出信息, 供 UI 在服务端"启动即断联"时给出排查提示
    public DateTime? StartedAtUtc { get; private set; }
    public DateTime? UnexpectedExitUtc { get; private set; }
    public int LastExitCode { get; private set; } = -1;

    /// <summary>v2.26：本次启动的服务端 stderr 落盘路径（不存在则为 null）。</summary>
    public string StderrLogPath { get; private set; }

    // 服务端启动/异常退出通知 (MainForm 订阅后写入运行日志)
    public event Action<string> NoticeReceived;

    private void Notify(string msg) { try { NoticeReceived?.Invoke(msg); } catch { } }

    /*
     * 检测 bat 进程是否存活
     * 
     * 只检查通过 Start() 启动的那个特定 cmd.exe 进程
     * 不会误判系统中其他 cmd.exe 进程
     * 
     * 使用场景: UI 定时刷新状态、Start() 前检查是否已在运行
     */
    public bool IsBatRunning
    {
        get
        {
            try
            {
                return _launcher != null && !_launcher.HasExited;
            }
            catch { return false; }
        }
    }

    /// <summary>
    /// v2.30：语义更准确的名字。v2.30 之后不再一定有 bat —— 直启时这个进程就是 DfoServer.exe。
    /// 「管理器拉起的启动进程还活着」= 本管理器认为服务端归自己管。
    /// 界面上的「运行中 / 运行中(外部)」靠的就是这个区分，因此 IsBatRunning 保留为别名。
    /// </summary>
    public bool IsLauncherRunning => IsBatRunning;

    /*
     * 检测指定路径的 DfoServer.exe 是否在运行
     * 
     * 检测逻辑: 
     *   1. 先按进程名 "DfoServer" 搜索所有匹配进程
     *   2. 逐个检查进程的可执行文件路径（MainModule.FileName）
     *   3. 只有完全匹配 distDir\DfoServer.exe 的进程才算
     * 
     * 为什么需要路径匹配?
     *   防止把系统上其他也叫 DfoServer.exe 的程序（如果有的话）误判为本工具的服务端
     * 
     * 参数:
     *   distDir — dist\win-x64 目录的完整路径
     * 
     * 权限说明:
     *   MainModule.FileName 在跨位数访问时可能失败（32位程序查64位进程）
     *   catch 块会默默地跳过这些进程，不影响整体判断
     */
    public static bool IsDfoServerRunning(string distDir)
    {
        try
        {
            // 构造期望的完整 exe 路径
            var expected = Path.GetFullPath(Path.Combine(distDir, "DfoServer.exe"));
            foreach (var p in Process.GetProcessesByName("DfoServer"))
            {
                try
                {
                    // 读取进程的可执行文件路径
                    var exePath = p.MainModule?.FileName;
                    // 不区分大小写比较
                    if (exePath != null &&
                        string.Equals(exePath, expected, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                catch { /* 跨位数/权限问题，跳过这个进程继续检查下一个 */ }
            }
            return false;
        }
        catch { return false; }
    }

    /*
     * 双重检测快捷属性
     * 
     * 仅当 bat 和 DfoServer 同时存活时返回 true
     * 
     * 为什么需要双重检测?
     *   bat 退出但 DfoServer 残留 = 异常状态，不应该显示"运行中"
     *   用户看到的"运行"意味着"可以正常玩游戏"，两个进程缺一不可
     * 
     * 使用位置:
     *   - MainForm.Rs() — 每 2 秒刷新状态显示
     *   - MainForm.Play() — 启动后确认是否成功
     *   - MainForm.RI()/RF() — 更新前检查是否需要停服
     */
    public bool IsRunning => IsBatRunning && IsDfoServerRunning(GetDistDir());

    /*
     * 启动服务端
     * 
     * 执行步骤:
     *   1. 检查 bat 是否已在运行（避免重复启动）
     *   2. 找到 baseDir 下的 start-server.bat
     *   3. 创建新的 Process 对象，设置启动参数
     *   4. 注册 Exited 事件（bat 退出时自动清理 DfoServer 孤儿进程）
     *   5. 启动进程
     * 
     * 参数:
     *   baseDir — ServerS4A21-AUM 目录（不是 dist 目录！）
     * 
     * 关键设置:
     *   UseShellExecute = false  — 必须为 false 才能持有进程句柄
     *   CreateNoWindow = true    — 【v1.85-1】启动时不创建控制台窗口
     *                              DfoServer 在 cmd 共享控制台中运行，
     *                              MainWindowHandle 归属 cmd 而非 DfoServer，
     *                              事后 ShowWindow 无法可靠隐藏，故改为启动即隐藏。
     *   EnableRaisingEvents = true — 启用 Exited 事件
     */
    public void Start(string baseDir)
    {
        if (IsBatRunning) return;  // 已在运行，不重复启动

        // v2.15: 启动前清理残留的 DfoServer — 上次异常退出留下的孤儿进程会占住端口,
        // 新服务端绑定端口失败 → "启动即断联"。用户点开始游戏/重启 = 明确要全新启动
        var distDir = GetDistDir();
        if (IsDfoServerRunning(distDir))
        {
            Notify("[服务端] 检测到残留的服务端进程，正在清理后重新启动...");
            CleanOrphans();
            System.Threading.Thread.Sleep(1000);
        }

        // 启动诊断计时 (配合 UnexpectedExitUtc 供 UI 提示"启动即断联")
        StartedAtUtc = DateTime.UtcNow;
        UnexpectedExitUtc = null;
        LastExitCode = -1;
        _stopping = false;

        // 端口已被别的进程占住 → 服务端必然绑不上，先明确告诉用户，别让它含糊地"启动即退"
        if (PortListening(MainPort))
        {
            Notify($"[服务端] 警告: 端口 {MainPort} 已被其他进程占用，服务端可能无法启动。"
                 + "请先在【停止服务端】里清理，或重启电脑。");
        }

        // ------------------------------------------------------------------
        // v2.30 主路径：直启 DfoServer.exe（不再经过 cmd / start-server.bat）
        // ------------------------------------------------------------------
        // 为什么改直启：
        //   1. bat 那一层 cmd 只是"找 exe + 切工作目录 + 传 --server-ip"，这些管理器全会做，
        //      但它多了一层进程、多了一份 GBK/UTF-8 编码风险（中文路径踩过坑），
        //      出问题时也分不清是 cmd 挂了还是服务端挂了；
        //   2. bat 退出码会被 cmd 的 `exit /b %ERRORLEVEL%` 吃掉，导致日志里只剩 -1；
        //   3. 直启可以直接 RedirectStandardError 拿到未处理异常，不需要再生成临时 bat。
        // bat 保留为兜底：AUM_SERVER_LAUNCH=bat 可强制走老路径；直启不可用时自动回退。
        var exe = FindServerExe(baseDir);
        var forceBat = string.Equals(
            Environment.GetEnvironmentVariable("AUM_SERVER_LAUNCH"), "bat",
            StringComparison.OrdinalIgnoreCase);

        if (exe != null && !forceBat)
        {
            if (TryStartDirect(exe, baseDir))
            {
                // 直启成功但进程瞬间就没了（例如缺 .NET 运行时）→ 再用 bat 试一次，
                // 因为 bat 的启动环境（真实 cmd 控制台）和直启不完全一样。
                System.Threading.Thread.Sleep(1500);
                if (!IsBatRunning)
                {
                    var tail = DiagnosticTail(3);
                    Notify("[服务端] 直启后进程立即退出，改用 start-server.bat 重试。"
                         + (string.IsNullOrEmpty(tail) ? "" : " 错误输出: " + tail));
                }
                else
                {
                    HideConsoleSoon();
                    return;
                }
            }
            else
            {
                Notify("[服务端] 直启 DfoServer.exe 失败，回退到 start-server.bat。");
            }
        }
        else if (forceBat)
        {
            Notify("[服务端] AUM_SERVER_LAUNCH=bat：按配置使用 start-server.bat 启动。");
        }

        StartViaBat(baseDir);
    }

    /*
     * 直启 DfoServer.exe
     *
     * 参数与环境逐条对齐 start-server.bat：
     *   cd 到 exe 所在目录（dist\win-x64）→ 相对路径的数据/PVF 才能找到
     *   --server-ip 127.0.0.1            → 客户端连的地址
     *   DOTNET_EnableCET=0               → 规避 CET 启动即崩
     * 保持 CreateNoWindow=false + WindowStyle=Hidden：
     *   DfoServer 需要真实控制台（Console.ReadKey 收 'q' 优雅停服），
     *   但窗口必须不可见。CreateNoWindow=true 反而会让它启动即崩（历史踩坑）。
     *
     * 【重要：绝对不要在这里用 RedirectStandardError】
     *   自测实测（--launchtest）：只要设置了任意一个 Redirect*，.NET 就会给子进程
     *   带上 STARTF_USESTDHANDLES，并把没重定向的 stdin/stdout 填成父进程的句柄。
     *   管理器是 GUI 进程，父句柄常常是管道/NULL → 子进程 Console.IsInputRedirected=true
     *   → Console.ReadKey 抛 InvalidOperationException：优雅停服直接失效（Stop 白等 15 秒后强杀 = 回档），
     *   服务端若在启动阶段读键盘也会当场崩。
     *   所以直启路径干脆一个标准句柄都不碰，等它真跑起来再把窗口藏掉。
     *   崩溃诊断改由 server.log 尾部 + 兜底 bat 路径的 server-stderr.log 承担（见 DiagnosticTail）。
     */
    private bool TryStartDirect(string exe, string baseDir)
    {
        try
        {
            // 直启时没有 bat 那层 `2>` 重定向，stderr 拿不到；诊断退回到服务端自己的 server.log
            StderrLogPath = null;
            _serverLogPath = Path.Combine(Path.GetDirectoryName(exe) ?? baseDir, "server.log");

            var psi = new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = Path.GetDirectoryName(exe),
                Arguments = "--server-ip 127.0.0.1",
                UseShellExecute = false,
                CreateNoWindow = false,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            // v2.15: CET 规避 — 部分旧 CPU/Win11 24H2 组合下 CET 栈保护会让 .NET 程序启动即崩
            psi.EnvironmentVariables["DOTNET_EnableCET"] = "0";

            var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
            if (!p.Start()) { try { p.Dispose(); } catch { } return false; }

            _launcher = p;
            _directLaunch = true;
            LaunchMode = "direct";
            AttachExited(p);
            return true;
        }
        catch (Exception ex)
        {
            Notify("[服务端] 直启异常: " + ex.Message);
            try { _launcher?.Dispose(); } catch { }
            _launcher = null;
            _directLaunch = false;
            LaunchMode = "none";
            return false;
        }
    }

    /*
     * 兜底路径：走 start-server.bat（v2.26 起用一次性包装脚本把 stderr 落盘）
     *
     * 包装脚本内容全是 ASCII、用 %~dp0 定位，避免把含中文的绝对路径写进 bat
     * （cmd 按 GBK 读 UTF-8 内容会解析失败，历史踩过这个坑）。
     */
    private void StartViaBat(string baseDir)
    {
        var bat = Path.Combine(baseDir, "start-server.bat");
        if (!File.Exists(bat))
        {
            LaunchMode = "none";
            Notify("[服务端] 未找到 start-server.bat 与 DfoServer.exe，无法启动。请先执行一次【开始更新】。");
            return;
        }

        var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                // 不能 CreateNoWindow=true：DfoServer 需要真实控制台（无控制台会启动即崩），
                // 但窗口必须不可见 —— 用 WindowStyle=Hidden 让控制台存在但显示状态为隐藏。
                // 旧做法（CreateNoWindow=false + 事后 ShowWindow(MainWindowHandle)）不可靠：
                // 控制台窗口属于 conhost，cmd 的 MainWindowHandle 经常是 0，永远等不到句柄。
                FileName = bat,
                WorkingDirectory = baseDir,
                UseShellExecute = false,
                CreateNoWindow = false,
                WindowStyle = ProcessWindowStyle.Hidden
            },
            EnableRaisingEvents = true
        };

        try
        {
            var launchScript = Path.Combine(baseDir, "_aum_start_server.bat");
            var stderrLog = Path.Combine(baseDir, "server-stderr.log");
            StderrLogPath = stderrLog;
            _serverLogPath = Path.Combine(baseDir, "dist", "win-x64", "server.log");
            File.WriteAllText(launchScript, "@echo off\r\nrem generated by AUM: capture server stderr\r\n"
                + "call \"%~dp0start-server.bat\" %* 2>\"%~dp0server-stderr.log\"\r\n",
                new System.Text.UTF8Encoding(false));
            File.WriteAllText(stderrLog, "", new System.Text.UTF8Encoding(false));
            proc.StartInfo.FileName = launchScript;
        }
        catch { }

        proc.StartInfo.EnvironmentVariables["DOTNET_EnableCET"] = "0";

        _launcher = proc;
        _directLaunch = false;
        LaunchMode = "bat";
        AttachExited(proc);
        proc.Start();
    }

    /*
     * 注册「启动进程退出」处理
     *
     * v2.30 修复：旧实现闭包捕获的是字段 _batProcess，而不是本次启动的进程对象。
     * 若连续启动两次（第二次点得快），第一次的 Exited 回调会读到第二次的句柄 →
     * 误记"意外退出"，更糟的是 CleanOrphans() 会把刚起来的服务端杀掉。
     * 现在捕获局部变量 p，并只在 p 仍是当前启动器时才做清理。
     */
    private void AttachExited(Process p)
    {
        p.Exited += (s, e) =>
        {
            try { LastExitCode = p.ExitCode; } catch { LastExitCode = -1; }
            if (!ReferenceEquals(_launcher, p)) return;   // 已被新一次启动取代 / 已被 Stop 收尾
            if (!_stopping) UnexpectedExitUtc = DateTime.UtcNow;
            CleanOrphans();
            try { p.Dispose(); } catch { }
            _launcher = null;
        };
    }

    /*
     * 启动后尽快隐藏控制台
     *
     * WindowStyle=Hidden 已在创建时隐藏；这里再补一刀，覆盖极少数忽略
     * STARTUPINFO.wShowWindow 的环境。cmd/服务端共享同一控制台，
     * 隐藏主窗口即隐藏整个共享控制台。
     */
    private void HideConsoleSoon()
    {
        var p = _launcher;
        if (p == null) return;
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (DateTime.UtcNow < deadline)
                {
                    System.Threading.Thread.Sleep(120);
                    int pid;
                    try { if (p.HasExited) break; pid = p.Id; } catch { break; }
                    HideConsoleOfProcess(pid, out bool found);
                    if (found) break;
                }
            }
            catch { }
        });
    }

    /*
     * 找 DfoServer.exe —— 搜索顺序与 start-server.bat 完全一致
     *   1) ServerS4A21-AUM\DfoServer.exe（发布到根）
     *   2) ServerS4A21-AUM\dist\win-x64\DfoServer.exe（现行运行目录）
     *   3) ServerS4A21-AUM\Server\DfoServer\bin\Debug\DfoServer.exe（本机编译产物）
     */
    public static string FindServerExe(string baseDir)
    {
        try
        {
            foreach (var rel in new[]
                     {
                         "DfoServer.exe",
                         Path.Combine("dist", "win-x64", "DfoServer.exe"),
                         Path.Combine("Server", "DfoServer", "bin", "Debug", "DfoServer.exe")
                     })
            {
                var p = Path.Combine(baseDir, rel);
                if (File.Exists(p)) return p;
            }
        }
        catch { }
        return null;
    }

    /*
     * 等待服务端「真的能用」——就绪 = 入口端口开始 LISTENING
     *
     * 这是 v2.30 修「冷启动必定失败」的核心：
     *   冷启动时 PVF / 装备目录全量加载要 ~19 秒（实测 02:03:31 起 → 02:03:50 才监听），
     *   而旧实现固定等 5 秒就拉起客户端 → 客户端连 7001 被拒 → 首次必定失败；
     *   第二次能成功是因为服务端已经在跑了，走的"已运行"分支。
     *   启动本地游戏.bat 里原本就有这段等待（netstat 轮询 :7001 最多 30 秒），
     *   管理器把它补上。
     *
     * 参数:
     *   timeoutMs — 最长等待时间（默认 ReadyTimeoutMs）
     *   progress  — 进度回调（每 5 秒一次，供界面显示"已等待 Ns"）
     * 返回:
     *   true  = 端口已监听，可以拉起客户端
     *   false = 进程已退出 / 超时仍未就绪
     */
    public bool WaitUntilReady(int timeoutMs = 0, Action<string> progress = null)
    {
        if (timeoutMs <= 0) timeoutMs = ReadyTimeoutMs;
        var sw = Stopwatch.StartNew();
        var nextReport = 5;

        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (PortListening(MainPort)) return true;

            // 启动器已经没了 = 服务端已经退了，不必把超时等满
            if (!IsBatRunning && !IsDfoServerRunning(GetDistDir())) return false;

            var sec = (int)(sw.ElapsedMilliseconds / 1000);
            if (sec >= nextReport)
            {
                nextReport += 5;
                try { progress?.Invoke($">>> 服务端加载中… 已等待 {sec}s（端口 {MainPort} 尚未监听）"); } catch { }
            }
            System.Threading.Thread.Sleep(300);
        }
        return PortListening(MainPort);
    }

    /// <summary>探测本机端口是否已 LISTENING（等价于 bat 里的 netstat 判断）。</summary>
    public static bool PortListening(int port)
    {
        try
        {
            using var client = new System.Net.Sockets.TcpClient();
            var ar = client.BeginConnect("127.0.0.1", port, null, null);
            if (!ar.AsyncWaitHandle.WaitOne(400)) return false;
            client.EndConnect(ar);
            return client.Connected;
        }
        catch { return false; }
    }

    /// <summary>读 server-stderr.log 末尾 N 行（启动即退时直接告诉用户原因）。</summary>
    public string StderrTail(int maxLines)
    {
        try
        {
            if (string.IsNullOrEmpty(StderrLogPath) || !File.Exists(StderrLogPath)) return "";
            var lines = File.ReadAllLines(StderrLogPath)
                .Select(x => x.TrimEnd())
                .Where(x => x.Trim().Length > 0)
                .ToList();
            if (lines.Count == 0) return "";
            var take = lines.Skip(Math.Max(0, lines.Count - maxLines)).ToList();
            for (var i = 0; i < take.Count; i++)
                if (take[i].Length > 300) take[i] = take[i].Substring(0, 300) + " ...";
            return string.Join(" | ", take);
        }
        catch { return ""; }
    }

    /// <summary>
    /// v2.30：统一诊断尾巴 —— 优先 server-stderr.log（bat 兜底路径才有），
    /// 否则退回服务端自己的 server.log（直启路径下唯一能看到的东西）。
    /// 直启时故意不重定向 std 句柄（会把 Console.ReadKey 搞坏），代价就是拿不到 stderr，
    /// 所以这里必须有一条"没有 stderr 也能说人话"的退路。
    /// </summary>
    public string DiagnosticTail(int maxLines)
    {
        var s = StderrTail(maxLines);
        if (!string.IsNullOrEmpty(s)) return s;
        return LogTail(_serverLogPath, maxLines);
    }

    private static string LogTail(string path, int maxLines)
    {
        try
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return "";
            var lines = File.ReadAllLines(path)
                .Select(x => x.TrimEnd())
                .Where(x => x.Trim().Length > 0)
                .ToList();
            if (lines.Count == 0) return "";
            var take = lines.Skip(Math.Max(0, lines.Count - maxLines)).ToList();
            for (var i = 0; i < take.Count; i++)
                if (take[i].Length > 300) take[i] = take[i].Substring(0, 300) + " ...";
            return string.Join(" | ", take);
        }
        catch { return ""; }
    }

    /*
     * 停止服务端 (v2.031 优雅停服 / v2.15 修复竞态)
     *
     * 执行步骤（先优雅、后兜底）:
     *   1. 向 DfoServer.exe 控制台输入缓冲区写入 'q' 按键
     *      → DfoServer 自行保存数据并退出 (数据库正常落盘, 不再回档)
     *   2. 等待 DfoServer 进程真正退出 (最多 15 秒)
     *      v2.15: 旧逻辑只等 bat 句柄 — UI 重启过或服务端手动启动时 _batProcess
     *      为 null, 等待循环 0 秒即过, CleanOrphans 立刻强杀存盘中的 DfoServer,
     *      恰好复现了优雅停服要避免的回档。现在直接轮询 DfoServer 进程本体。
     *   3. 超时未退出 → taskkill /F /T 强杀兜底
     *   4. CleanOrphans() 最终兜底 (优雅退出生效时此处无残留)
     *
     * 使用场景:
     *   - 用户点击 [停止服务端] / [重启服务端]
     *   - 程序关闭时自动清理
     */
    public void Stop()
    {
        _stopping = true;   // 主动停服：Exited 事件不再记为"意外退出"
        bool graceful = SendQuitToDfoServer();

        if (graceful)
        {
            // 等待 DfoServer 自行退出 (保存数据) — 与启动器句柄无关
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                if (!IsDfoServerRunning(GetDistDir())) break;
                System.Threading.Thread.Sleep(250);
            }

            // 仍未退出 → 强杀兜底
            if (IsDfoServerRunning(GetDistDir()))
            {
                var alive = _launcher;
                if (alive != null)
                {
                    try { if (!alive.HasExited) KillProcessTree(alive); } catch { }
                }
            }
        }
        else
        {
            // 找不到 DfoServer / 发送失败 → 直接强杀
            var alive = _launcher;
            if (alive != null)
            {
                try { if (!alive.HasExited) KillProcessTree(alive); } catch { }
            }
        }

        if (_launcher != null)
        {
            try { _launcher.Dispose(); } catch { }
            _launcher = null;
        }

        // 最终兜底清理 (优雅退出已生效时, 此处不会命中)
        CleanOrphans();

        // 主动停服不算"意外退出"，避免界面误报"启动后短时间内退出"
        UnexpectedExitUtc = null;
        _stopping = false;
        LaunchMode = "none";
    }

    /*
     * 优雅停服核心: 向 DfoServer.exe 的控制台输入缓冲区写入 'q' 按键
     *
     * 原理: AttachConsole 附加到 DfoServer 的控制台 → WriteConsoleInput
     *       写入一个 KEY_EVENT('q') → DfoServer 的 Console.ReadKey 收到 'q'
     *       → 自行保存数据库并退出。写完后立即 FreeConsole 脱离, 不影响本进程。
     *
     * 返回: true = 已成功写入 (可等待优雅退出); false = 无 DfoServer 或失败
     */
    static bool SendQuitToDfoServer()
    {
        try
        {
            var distDir = GetDistDir();
            var expected = Path.GetFullPath(Path.Combine(distDir, "DfoServer.exe"));

            foreach (var p in Process.GetProcessesByName("DfoServer"))
            {
                try
                {
                    var exePath = p.MainModule?.FileName;
                    if (exePath == null) continue;
                    if (!string.Equals(exePath, expected, StringComparison.OrdinalIgnoreCase))
                        continue;

                    FreeConsole();   // 先脱离本进程可能持有的控制台 (无则返回 false, 无副作用)
                    if (!AttachConsole((uint)p.Id)) continue;   // 附加失败 → 尝试下一个
                    try
                    {
                        // v2.30: 不能只信 GetStdHandle —— GUI 进程 AttachConsole 之后标准句柄
                        // 常常还是空的（自测里就是它导致 'q' 发不出去，Stop 白等 15 秒后强杀，
                        // 等于优雅停服失效、还会回档）。直接打开附加控制台的输入设备 CONIN$。
                        var hIn = CreateFileW("CONIN$", GENERIC_READ | GENERIC_WRITE,
                            FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero,
                            OPEN_EXISTING, 0, IntPtr.Zero);
                        var ownHandle = hIn != INVALID_HANDLE_VALUE && hIn != IntPtr.Zero;
                        if (!ownHandle) hIn = GetStdHandle(STD_INPUT_HANDLE);
                        if (hIn == IntPtr.Zero || hIn == INVALID_HANDLE_VALUE) continue;

                        // 按下 + 抬起两条记录：只发按下时，某些 ReadKey 实现会一直等"键抬起"
                        var down = new INPUT_RECORD
                        {
                            EventType = KEY_EVENT,
                            KeyEvent = new KEY_EVENT_RECORD
                            {
                                bKeyDown = 1,
                                wRepeatCount = 1,
                                wVirtualKeyCode = 0x51,   // 'Q'
                                wVirtualScanCode = 0x10,
                                UnicodeChar = 'q'
                            }
                        };
                        var up = down;
                        up.KeyEvent.bKeyDown = 0;

                        WriteConsoleInput(hIn, new[] { down, up }, 2, out _);

                        if (ownHandle) { try { CloseHandle(hIn); } catch { } }
                        return true;
                    }
                    finally { FreeConsole(); }
                }
                catch { }
            }
        }
        catch { }
        return false;
    }

    /*
     * 清理 DfoServer 孤儿进程
     * 
     * 孤儿进程定义: bat 已退出但 DfoServer 仍残留的进程
     * 
     * 清理逻辑:
     *   1. 获取本工具 dist\win-x64 目录
     *   2. 找到所有名为 DfoServer 的进程
     *   3. 只 Kill 那些 exe 路径匹配本工具目录的进程（不杀其他同名进程）
     * 
     * 使用场景:
     *   - bat 意外退出时自动调用
     *   - 停止服务端时兜底调用
     *   - UI 检测到异常状态时主动清理
     */
    public static void CleanOrphans()
    {
        try
        {
            var distDir = GetDistDir();
            var expected = Path.GetFullPath(Path.Combine(distDir, "DfoServer.exe"));
            var orphans = Process.GetProcessesByName("DfoServer");

            foreach (var p in orphans)
            {
                try
                {
                    var exePath = p.MainModule?.FileName;
                    // 只杀本工具的 DfoServer，不杀其他同名进程
                    if (exePath != null &&
                        string.Equals(exePath, expected, StringComparison.OrdinalIgnoreCase))
                    {
                        try { p.Kill(); } catch { }
                    }
                }
                catch { }
            }
        }
        catch { }
    }

    /*
     * 获取服务端 dist\win-x64 目录路径
     * 
     * 路径计算逻辑:
     *   如果 EXE 所在目录下有 AUM管理组件 子目录 → _ad = AUM管理组件
     *   否则 → _ad = EXE 所在目录（便携版场景）
     *   然后 → _ad\ServerS4A21-AUM\dist\win-x64
     * 
     * 这是判定服务端位置的唯一入口，修改这里会影响所有路径相关的功能
     */
    public static string GetDistDir()
    {
        var bd = AppDomain.CurrentDomain.BaseDirectory;
        var ad = Directory.Exists(Path.Combine(bd, "AUM管理组件"))
            ? Path.Combine(bd, "AUM管理组件")
            : bd;
        return Path.Combine(ad, "ServerS4A21-AUM", "dist", "win-x64");
    }

    /*
     * 使用 taskkill 命令递归终止整个进程树
     * 
     * taskkill 参数说明:
     *   /F — 强制终止（不等待进程响应）
     *   /T — 递归终止所有子进程（包括子进程的子进程）
     *   /PID — 指定要终止的进程 ID
     * 
     * 为什么用 taskkill 而不是 Process.Kill()?
     *   Process.Kill() 只杀目标进程，不杀子进程
     *   如果只用 Kill()，DfoServer.exe 会变成孤立进程
     * 
     * taskkill 是 Windows 内置命令，无需安装任何依赖
     */
    private static void KillProcessTree(Process p)
    {
        try
        {
            using var killer = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "taskkill",
                    Arguments = $"/F /T /PID {p.Id}",
                    UseShellExecute = false,
                    CreateNoWindow = true  // 不显示 taskkill 的黑窗口
                }
            };
            killer.Start();  // 发射后不管，taskkill 会在后台完成清理
        }
        catch
        {
            // taskkill 失败时用 Process.Kill() 兜底
            // 注意: Kill() 只杀父进程，DfoServer 可能残留
            // 但外层 Stop() 还会调 CleanOrphans() 做最终清理
            try { p.Kill(); } catch { }
        }
    }

    /*
     * 隐藏 bat 进程的控制台窗口
     * 
     * 作用: 启动 10 秒后将 cmd.exe 的黑窗口隐藏
     * 效果: 窗口消失，但 cmd.exe 和 DfoServer.exe 继续在后台运行
     * 不影响: 进程运行状态、任务管理器中的可见性
     * 
     * 调用时机:
     *   点击 [开始游戏] 或 [重启服务端] 10 秒后自动调用
     *   10 秒的延迟让用户有时间看到启动日志
     * 
     * 修改建议:
     *   - 想改成最小化而不是隐藏? 把 0 改成 2 (SW_MINIMIZE)
     *   - 想完全禁用此功能? 删除 Play() 和 btRe 中的相关代码
     */
    public void HideConsoleWindow()
    {
        try
        {
            var p = _launcher;
            if (p != null && !p.HasExited)
                HideConsoleOfProcess(p.Id);
        }
        catch { }
    }

    /// <summary>
    /// 隐藏指定进程的控制台窗口。
    /// 不能依赖 Process.MainWindowHandle：控制台窗口归 conhost 所有，
    /// cmd 的 MainWindowHandle 实测经常是 0（旧实现因此永远隐藏不掉）。
    /// 这里 AttachConsole 到目标进程 → GetConsoleWindow 拿到真实句柄 → ShowWindow(SW_HIDE) → 脱离。
    /// 仅影响窗口显示，进程与输入缓冲区不变（优雅停服的 WriteConsoleInput 仍可用）。
    /// </summary>
    internal static bool HideConsoleOfProcess(int pid)
    {
        return HideConsoleOfProcess(pid, out _);
    }

    /// <summary>同上；found=true 表示目标进程确实有控制台窗口（无论原本是否可见）。</summary>
    internal static bool HideConsoleOfProcess(int pid, out bool found)
    {
        found = false;
        try
        {
            if (!AttachConsole((uint)pid)) return false;
            try
            {
                var hwnd = GetConsoleWindow();
                if (hwnd == IntPtr.Zero) return false;
                found = true;
                return ShowWindow(hwnd, 0);
            }
            finally { FreeConsole(); }
        }
        catch { return false; }
    }

    /*
     * 隐藏 DfoServer.exe 的控制台窗口
     *
     * 作用: 在服务端启动完成后自动隐藏 DfoServer.exe 的窗口，仅保留后台进程
     */
    public static void HideDfoServerWindow()
    {
        try
        {
            var distDir = GetDistDir();
            var expected = Path.GetFullPath(Path.Combine(distDir, "DfoServer.exe"));
            foreach (var p in Process.GetProcessesByName("DfoServer"))
            {
                try
                {
                    var exePath = p.MainModule?.FileName;
                    if (exePath != null && string.Equals(exePath, expected, StringComparison.OrdinalIgnoreCase))
                    {
                        HideConsoleOfProcess(p.Id);
                        break;
                    }
                }
                catch { }
            }
        }
        catch { }
    }

    /*
     * 检查 PVF 资源文件是否存在
     * 
     * PVF (Package Vault File) 是 DNF 的技能/装备/任务数据文件
     * 没有 Script.pvf，服务端无法正常工作
     * 
     * 用于界面显示 "PVF: [O] 已加载" 或 "PVF: [O] 未找到"
     * 
     * 修改建议:
     *   - 想替换 PVF 文件? 直接把新的 Script.pvf 覆盖到 Data\Pvf\ 目录
     *   - 想检查 PVF 完整性? 可以在后面加 MD5/SHA256 校验
     */
    public bool PvfExists(string baseDir)
    {
        return File.Exists(Path.Combine(baseDir,
            "dist", "win-x64", "Data", "Pvf", "Script.pvf"));
    }
}
