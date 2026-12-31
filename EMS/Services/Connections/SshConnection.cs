using EMS.Common;
using EMS.Models;
using Renci.SshNet;
using System.Text;
using System.Windows;

namespace EMS.Services.Connections
{
    /// <summary>
    /// SSH 连接：持有 SshClient/SftpClient/ShellStream 三种通道。
    /// 全链路异步（不再有 .Wait() 阻塞），事件在后台线程触发、由订阅方编组。
    /// </summary>
    public class SshConnection : ISshConnection
    {
        private SshClient? _sshClient;
        private SftpClient? _sftpClient;
        private ShellStream? _shellStream;
        private UIElement? _cachedView;

        // 输出解码：UTF-8 优先、非法序列自动回退 GBK（Windows cmd 场景）
        private readonly RemoteTextDecoder _decoder = new();
        private readonly object _outputLock = new();

        // shell integration（OSC 133）就绪状态：连接后注入钩子脚本，
        // 观测到真实 ESC]133;A/C 字节即确认生效（命令回显里的字面量不含 ESC 字节，不会误判）
        private TaskCompletionSource<bool> _integrationTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool _integrationReady;
        // 注入彻底失败（重试机会用尽）：置位后命令不再逐条等待探测，
        // 直接走退化模式（回显过滤 + 静默收尾兜底），避免每条命令白等 6 秒
        private volatile bool _integrationGaveUp;
        // 注入并发保护与重试节奏：失败不再一次定终身（退化模式在长主机名下判不出裸提示符，
        // 会表现为"输出正常却每条命令等满超时"），按退避窗口补注入，超上限才置终态
        private int _injecting;
        private int _integrationAttempts;
        private DateTime _integrationRetryAfterUtc = DateTime.MinValue;
        private const int IntegrationAttemptLimit = 3;
        private static readonly TimeSpan IntegrationRetryBackoff = TimeSpan.FromSeconds(20);
        private readonly StringBuilder _integrationTail = new();

        // pwsh 更新通知崩溃自愈：崩溃特征滚动尾窗 + 命中时刻（通道紧随其后关闭才认定为崩溃退出）。
        // 每个连接只自愈一次，避免修复无效时反复重连
        private readonly StringBuilder _crashTail = new();
        private long _crashDetectedTicks;
        private int _crashHealAttempted;
        // 自愈时修复命令的失败详情（若成功则为 null）：自愈后再次崩溃时并入提示
        private string? _crashFixDetail;

        // 交互通道开通参数与时刻：自愈重开时复用像素尺寸，"提示符未出现"以开通道时刻为基准。
        // 时刻用 Interlocked 读写（开通道在调用线程、判定在 SSH 后台线程）
        private int _shellPixelWidth = 1024;
        private int _shellPixelHeight = 768;
        private long _shellOpenedTicks;

        // 自愈过的会话：注入脚本顺带关掉 pwsh 更新检查（当前会话的环境块在登录时已定型，
        // 注册表改动只惠及后续会话，故本会话内派生的 pwsh 子进程需靠脚本抑制）
        private volatile bool _suppressUpdateCheck;

        // 交互 shell 意外退出（如 MCP 命令里执行了 exit）后的自动重建：同一 TCP 连接上
        // 换新 shell 并重新注入集成。连续失败限次（成功后复位）+ 连接期总量封顶，
        // 后者防止"存活略超检测窗口即退出"的循环把通道反复重开
        private int _shellReviveAttempts;
        private const int ShellReviveLimit = 3;
        private int _shellReviveTotal;
        private const int ShellReviveTotalLimit = 10;
        private int _shellReviving;

        // SFTP 保活与按需重连：SFTP 是独立 TCP 连接且没有持续报文，云服务器中间的
        // NAT/安全组会回收空闲连接；SSH.NET 的 IsConnected 变 false 不触发任何事件，
        // 表现为"服务器仍已连接、文件却不可传输"（Linux 实测复现）
        private static readonly TimeSpan SftpKeepAlive = TimeSpan.FromSeconds(15);
        // 重连失败后的退避窗口，避免服务端不可用时每次调用都卡满连接超时
        private static readonly TimeSpan SftpRetryBackoff = TimeSpan.FromSeconds(30);
        private DateTime _sftpNextReconnectUtc = DateTime.MinValue;
        private readonly SemaphoreSlim _sftpReconnectLock = new(1, 1);


        // 交互 Shell 网格尺寸（CreateShellStream 时确定，仿真器需与之一致）
        public int ShellCols { get; private set; } = 80;
        public int ShellRows { get; private set; } = 24;

        // 长时命令会话表（后台执行、增量读取）
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, LongCommandSession> _longSessions = new();
        private long _longSessionCounter;

        private Enums.ServerStatus _status = Enums.ServerStatus.未连接;
        private string? _errorMessage;

        public string Name { get; }
        public string IP { get; }
        public Enums.ConnectionType ConnectionType => Enums.ConnectionType.SSH;

        // 远端是否为 Windows（由 SSH 服务端标识串探测，决定 shell 命令方言）
        public bool IsWindowsServer { get; private set; }

        public Enums.ServerStatus Status
        {
            get => _status;
            private set
            {
                if (_status == value) return;
                _status = value;
                StatusChanged?.Invoke(value);
            }
        }

        public string? ErrorMessage
        {
            get => _errorMessage;
            private set => _errorMessage = value;
        }

        public event Action<Enums.ServerStatus>? StatusChanged;

        // 终端输出缓冲（backlog）：Linux 服务器登录后秒出 MOTD+提示符，而终端视图要等
        // Status=已连接 触发绑定后才创建并订阅，首屏输出会在"无订阅者"时广播而被丢弃。
        // 因此无订阅者时先暂存，首个订阅者挂上时按序回放（Windows OpenSSH 首包慢故此前未暴露）
        private readonly object _backlogLock = new();
        private readonly LinkedList<string> _outputBacklog = new();
        private int _outputBacklogChars;
        private const int OutputBacklogLimit = 200_000;
        private Action<string>? _outputReceived;

        public event Action<string>? OutputReceived
        {
            add
            {
                List<string>? pending = null;
                lock (_backlogLock)
                {
                    _outputReceived += value;
                    if (_outputBacklog.Count > 0)
                    {
                        // 新订阅者补收暂存输出（仅一次，避免重复回放）
                        pending = [.. _outputBacklog];
                        ClearBacklog();
                    }
                }
                if (pending != null)
                {
                    foreach (var chunk in pending) value!.Invoke(chunk);
                }
            }
            remove
            {
                lock (_backlogLock)
                {
                    _outputReceived -= value;
                }
            }
        }

        /// <summary>
        /// 发布一段终端输出：有订阅者直接广播，无订阅者则暂存待回放
        /// </summary>
        private void PublishOutput(string text)
        {
            if (string.IsNullOrEmpty(text)) return;

            Action<string>? handler;
            lock (_backlogLock)
            {
                handler = _outputReceived;
                if (handler == null)
                {
                    _outputBacklog.AddLast(text);
                    _outputBacklogChars += text.Length;
                    while (_outputBacklogChars > OutputBacklogLimit && _outputBacklog.Count > 1)
                    {
                        _outputBacklogChars -= _outputBacklog.First!.Value.Length;
                        _outputBacklog.RemoveFirst();
                    }
                    return;
                }
            }
            handler?.Invoke(text);
        }

        private void ClearBacklog()
        {
            _outputBacklog.Clear();
            _outputBacklogChars = 0;
        }

        public SftpClient? Sftp => _sftpClient;

        /// <summary>
        /// 确保 SFTP 通道可用，必要时在**同一实例**上重连（原实例重连是硬要求：
        /// UI 缓存了持有该客户端的 SftpBrowserService/TransferQueueService，换新实例会让
        /// 文件面板指向死客户端）。
        /// <para>
        /// 为什么需要它：SFTP 是独立 TCP 连接且没有持续报文，云服务器中间的 NAT/安全组会
        /// 回收空闲连接；SSH.NET 的 IsConnected 变 false 不触发任何事件，表现为
        /// "服务器仍已连接、文件却不可传输"（Linux 实测复现）。已加 KeepAlive 兜住绝大多数
        /// 场景，这里再提供按需自愈，覆盖保活报文本身失败的极端情形。
        /// </para>
        /// </summary>
        /// <returns>true=通道可用；false=已断开且重连失败（含退避窗口内）</returns>
        public async Task<bool> EnsureSftpConnectedAsync()
        {
            var client = _sftpClient;
            if (client is null) return false;

            // IsConnected 的 getter 会 CheckDisposed()：Cleanup() 可能在另一线程刚 Dispose
            // 掉我们抓到的引用，故首次判定也要防护，不能只靠锁内的 catch
            try
            {
                if (client.IsConnected) return true;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }

            // 退避：服务端不可用时避免每次调用都卡满连接超时
            if (DateTime.UtcNow < _sftpNextReconnectUtc) return false;

            await _sftpReconnectLock.WaitAsync();
            try
            {
                // 双重检查：等锁期间可能已被其他调用方修好，或刚失败并进入退避窗口。
                // 退避必须在锁内复查——否则排队者会绕过窗口各自再卡满一次连接超时
                if (client.IsConnected) return true;
                if (DateTime.UtcNow < _sftpNextReconnectUtc) return false;

                // Connect() 会丢弃失效 session 重建新 TCP 会话并重启保活定时器，
                // 凭据由 ConnectionInfo 持有，无需外部再传
                await Task.Run(client.Connect);
                _sftpNextReconnectUtc = DateTime.MinValue;
                return true;
            }
            catch (Exception ex)
            {
                _sftpNextReconnectUtc = DateTime.UtcNow + SftpRetryBackoff;
                System.Diagnostics.Debug.WriteLine($"SFTP 重连失败: {ex.Message}");
                return false;
            }
            finally
            {
                _sftpReconnectLock.Release();
            }
        }

        public SshConnection(string name, string ip)
        {
            Name = name;
            IP = ip;
        }

        // 交互通道崩溃（pwsh 更新通知 FailFast）由 TryHealPwshCrashAsync 自愈重开，
        // 除此之外不做自动重连：TCP/SFTP 断开即回到未连接/异常，由用户决定是否重新连接

                public async Task ConnectAsync(string userName, string password, int port, int width, int height)
                {
                    try
                    {
                        Status = Enums.ServerStatus.连接中;
                        ErrorMessage = null;
                        // 用户主动连接视为新的机会窗口，复位 shell 重建计数
                        Interlocked.Exchange(ref _shellReviveAttempts, 0);
                        Interlocked.Exchange(ref _shellReviveTotal, 0);

                        // SSH 通道按 Latin1 传输（字节↔字符 1:1 无损），输出经 RemoteText
                // 二次解码（UTF-8 优先、GBK 回退），解决 cmd 服务器中文乱码
                var sshInfo = new ConnectionInfo(IP, port, userName,
                    new PasswordAuthenticationMethod(userName, password ?? ""))
                {
                    Timeout = TimeSpan.FromSeconds(30),
                    Encoding = Encoding.Latin1,
                };

                _sshClient = new SshClient(sshInfo)
                {
                    KeepAliveInterval = TimeSpan.FromSeconds(3),
                };
                await Task.Run(() => _sshClient.Connect());

                // 服务端标识串探测 OS（OpenSSH for Windows banner 含 "Windows"），
                // 决定文件管理粘贴走 PowerShell 还是 POSIX 命令
                IsWindowsServer = sshInfo.ServerVersion?.Contains("Windows", StringComparison.OrdinalIgnoreCase) == true;

                // SFTP 文件名按协议为 UTF-8，独立连接信息保持 UTF-8
                var sftpInfo = new ConnectionInfo(IP, port, userName,
                    new PasswordAuthenticationMethod(userName, password ?? ""))
                {
                    Timeout = TimeSpan.FromSeconds(30),
                    Encoding = Encoding.UTF8,
                };
                _sftpClient = new SftpClient(sftpInfo);
                // 必须保活：云服务器中间的 NAT/安全组会回收空闲 TCP，而 SFTP 通道不像交互
                // Shell 那样持续有报文。一旦被静默丢弃，SSH.NET 的 IsConnected 变 false 却不
                // 触发任何事件，表现为"服务器仍已连接、文件却不可传输"（Linux 实测复现）。
                // 15s 远小于常见 NAT 空闲阈值（≥30s），报文开销可忽略
                _sftpClient.KeepAliveInterval = SftpKeepAlive;
                await Task.Run(() => _sftpClient.Connect());

                // 交互式 Shell（列/行按 8x16 像素估算终端字符尺寸）
                _shellPixelWidth = width;
                _shellPixelHeight = height;
                await Task.Run(() => OpenShellStream(width, height,
                    Math.Max(20, width / 8), Math.Max(8, height / 16)));

                // 初始输出（登录 MOTD 等）由 DataReceived 事件送达并经 backlog 回放给视图；
                // 不可再 Read() 缓冲区——事件不消费内部缓冲，重复读取会二次投递（Last login 显示两遍）

                Status = Enums.ServerStatus.已连接;

                // shell integration：注入 OSC 133 标记钩子（仅当前会话内存生效，不写配置文件）。
                // 后台执行不阻塞连接完成；注入结果经 _integrationOk 反馈给交互命令路径
                _ = Task.Run(() => InjectShellIntegrationAsync());
            }
            catch (Exception ex)
            {
                ErrorMessage = $"连接失败: {ex.Message}";
                Status = Enums.ServerStatus.异常;
                Cleanup();
            }
        }

        /// <summary>
        /// 建立（或重建）交互 Shell 通道：列/行按 8x16 像素估算终端字符尺寸，
        /// 事件订阅与崩溃尾窗一并复位，供自愈后重开复用
        /// </summary>
        private void OpenShellStream(int width, int height, int cols, int rows)
        {
            if (_sshClient == null) throw new InvalidOperationException("SSH 未连接");

            ShellCols = cols;
            ShellRows = rows;

            // 崩溃时刻判定基准先于通道建立就位；尾窗同时清空（自愈后的新通道重新计）
            Interlocked.Exchange(ref _shellOpenedTicks, DateTime.UtcNow.Ticks);
            lock (_outputLock)
            {
                _crashTail.Clear();
                Interlocked.Exchange(ref _crashDetectedTicks, 0);
            }

            _shellStream = _sshClient.CreateShellStream(
                "xterm-256color",
                (uint)ShellCols,
                (uint)ShellRows,
                (uint)width,
                (uint)height,
                1024 * 1024);

            _shellStream.DataReceived += ShellStream_DataReceived;
            _shellStream.ErrorOccurred += ShellStream_ErrorOccurred;
            _shellStream.Closed += ShellStream_Closed;
        }

        /// <summary>
        /// pwsh 更新通知崩溃自愈：崩溃特征是"横幅阶段即 FailFast 退出"，提示符永远出不来。
        /// 修复走 exec 通道（cmd），成功则在同一 TCP 连接上重开 shell 并重新注入集成，
        /// 失败才落回"异常"状态并给出手工处置指引。
        /// 仅在 Windows 服务器、首条提示符未出现、且崩溃发生在开通道 15 秒内时触发，
        /// 避免把"用户 cat 了含同样堆栈的日志后正常 exit"当成崩溃
        /// </summary>
        private async Task TryHealPwshCrashAsync()
        {
            // 每个连接只自愈一次（Interlocked 保证并发下也只有一个进入），避免修复无效时反复重连
            if (Interlocked.Exchange(ref _crashHealAttempted, 1) != 0) return;
            if (!IsWindowsServer || _integrationReady) return;

            try
            {
                // 等崩溃文本刷到视图（50ms 刷新节拍 + 通道关闭事件），再动通道
                await Task.Delay(800);
                if (_sshClient is not { IsConnected: true }) throw new InvalidOperationException("SSH 连接已断开");

                // 通道即将重建：终止占用中的捕获，避免 MCP 命令死等到超时
                _activeCapture?.Abort();

                PublishOutput("\r\n[EMS] 检测到远端 PowerShell 更新通知崩溃，正在自动修复并重建会话\r\n");

                // 修复命令失败不直接放弃：清标记步骤可能已成（足以让新通道起来），
                // 失败详情留给"再次崩溃"时的提示
                var fix = await RunCommandAsync(PwshStartupCrash.WindowsFixCommand, 20);
                if (fix.ExitStatus != 0)
                {
                    _crashFixDetail = $"修复命令退出码 {fix.ExitStatus} " +
                        $"{RemoteText.Fix(fix.Error)}{RemoteText.Fix(fix.Output)}".Trim();
                }

                // 重开交互通道（旧通道随崩溃进程一起废掉）
                await RebuildShellAsync();

                // 崩溃原文留在上方作证据，追加成功说明后继续可用
                PublishOutput(PwshStartupCrash.RecoveredNotice);

                // 本会话环境块登录时已定型，注册表改动对它无效：注入脚本里补一条会话内变量，
                // 让交互 shell 中派生的 pwsh 子进程也不再触发崩溃
                _suppressUpdateCheck = true;
                _ = Task.Run(() => InjectShellIntegrationAsync());
            }
            catch (Exception ex)
            {
                // 修复或重建失败：交回用户处置
                ErrorMessage = PwshStartupCrash.ManualFixMessage(ex.Message);
                Status = Enums.ServerStatus.异常;
                Cleanup();
            }
        }

        /// <summary>
        /// 重建交互 Shell 通道（同一 TCP 连接上换新 shell）：摘事件、释放旧流、复位
        /// shell integration 探测状态、按原尺寸重开通道。不注入集成脚本——由调用方决定时序
        /// （崩溃自愈需先置 _suppressUpdateCheck 再注入，故注入留在调用方）
        /// </summary>
        private async Task RebuildShellAsync()
        {
            // 通道即将重建：终止占用中的捕获，避免 MCP 命令死等到超时
            _activeCapture?.Abort();
            lock (_captureGate)
            {
                _activeCapture = null;
            }

            var old = _shellStream;
            if (old != null)
            {
                old.DataReceived -= ShellStream_DataReceived;
                old.ErrorOccurred -= ShellStream_ErrorOccurred;
                old.Closed -= ShellStream_Closed;
                try { old.Dispose(); } catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
                _shellStream = null;
            }

            ResetIntegrationState();

            // 等旧通道的事件回调彻底离场，避免向已释放通道写入
            await Task.Delay(200);

            OpenShellStream(_shellPixelWidth, _shellPixelHeight, ShellCols, ShellRows);
        }

        public void Disconnect()
                {
                    Cleanup();
                    Status = Enums.ServerStatus.未连接;
                    ErrorMessage = null;
                }

        public UIElement CreateView()
        {
            // 终端视图与连接一一绑定，创建一次后缓存
            _cachedView ??= new SSHTerminalControl(this);
            return _cachedView;
        }

        /// <summary>终端专用模式：视图隐藏文件管理页签（须在首次 CreateView 前设置）</summary>
        public bool TerminalOnly { get; set; }

        /// <summary>
                /// 调整交互 Shell 网格：通知远端 pty（SIGWINCH），top/vim 等前台程序立即按新宽度重排
                /// </summary>
                public void ResizeShell(int cols, int rows)
                {
                    if (_shellStream is not { CanWrite: true }) return;
                    if (cols == ShellCols && rows == ShellRows) return;

                    ShellCols = cols;
                    ShellRows = rows;

                    try
                    {
                        // 像素尺寸按 8x16 字符估算（仅窗口消息提示用，ptx 以 cols/rows 为准）
                        _shellStream.ChangeWindowSize((uint)cols, (uint)rows, (uint)(cols * 8), (uint)(rows * 16));
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"Shell resize 失败: {ex.Message}");
                    }
                }

        public void SendRaw(string text)
        {
            if (_shellStream is not { CanWrite: true }) return;

            try
            {
                // 原样写入（不追加换行）：终端直输场景逐字符/控制序列透传，
                // 回显由远端 pty 完成
                var data = Encoding.UTF8.GetBytes(text);
                _shellStream.Write(data, 0, data.Length);
                _shellStream.Flush();
            }
            catch (Exception ex)
            {
                ErrorMessage = $"发送命令失败: {ex.Message}";
            }
        }

        public async Task<SshCommandResult> RunCommandAsync(string command, int timeoutSeconds = 30, CancellationToken cancellationToken = default)
        {
            if (_sshClient == null)
                throw new InvalidOperationException("SSH 未连接");

            // 命令按 UTF-8 字节传输（Latin1 载体无损），中文路径不再变 '?'
            using var cmd = _sshClient.CreateCommand(RemoteText.EncodeForTransfer(command));
            cmd.CommandTimeout = TimeSpan.FromSeconds(timeoutSeconds);
            try
            {
                var output = await Task.Run(() => cmd.Execute(), cancellationToken);
                // 非交互通道同样经 UTF-8→GBK 回退解码（Latin1 无损传输）
                return new SshCommandResult(cmd.ExitStatus ?? -1, RemoteText.Fix(output ?? ""), RemoteText.Fix(cmd.Error));
            }
            catch (Exception ex)
            {
                return new SshCommandResult(-1, "", ex.Message);
            }
        }

        // 活跃交互捕获（OSC 133 集成后按 C/D 标记分段）。pty 物理上串行，
        // 同一时刻仅一个捕获占槽；长时命令占槽直到结束，期间短命令排队等待
        private readonly object _captureGate = new();
        private volatile ShellCommandCapture? _activeCapture;

        private bool TryAttachCapture(ShellCommandCapture capture)
        {
            lock (_captureGate)
            {
                if (_activeCapture != null) return false;
                capture.AttachedAtMs = Environment.TickCount64;
                _activeCapture = capture;
                return true;
            }
        }

        private void DetachCapture(ShellCommandCapture capture)
        {
            lock (_captureGate)
            {
                if (ReferenceEquals(_activeCapture, capture)) _activeCapture = null;
            }
        }

        /// <summary>等待捕获槽释放（长时命令/前台程序占用期间轮询，超时放弃）</summary>
        private async Task<bool> WaitCaptureSlotAsync(ShellCommandCapture capture, TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (true)
            {
                if (TryAttachCapture(capture)) return true;
                if (DateTime.UtcNow >= deadline) return false;
                await Task.Delay(200);
            }
        }

        /// <summary>
        /// 崩溃特征跟踪：pwsh FailFast 堆栈可能跨块送达，滚动尾窗命中即记录时刻。
        /// 命中时刻用于校验"崩溃即导致本通道退出"，排除用户 cat 崩溃日志后正常退出的情形。
        /// 只在"集成未就绪 + 通道刚开通 15 秒内 + 尚未命中"时扫描（崩溃是启动即死），
        /// 健康会话稳定后不再产生任何扫描开销；尾窗与 _decoder 同用 _outputLock 保护
        /// </summary>
        private void TrackCrashSignature(string text)
        {
            var opened = Interlocked.Read(ref _shellOpenedTicks);
            if (opened == 0 || _integrationReady || Interlocked.Read(ref _crashDetectedTicks) != 0) return;
            if ((DateTime.UtcNow - new DateTime(opened, DateTimeKind.Utc)).TotalSeconds >= 15) return;

            lock (_outputLock)
            {
                if (_crashDetectedTicks != 0) return;

                PwshStartupCrash.AppendTail(_crashTail, text);
                if (PwshStartupCrash.Matches(_crashTail.ToString()))
                {
                    Interlocked.Exchange(ref _crashDetectedTicks, DateTime.UtcNow.Ticks);
                }
            }
        }

        /// <summary>
        /// shell integration 生效探测：在输出流里找真实 ESC]133; 字节（回显里的字面量不含 ESC 字节，
        /// 不会误判），跨块可能拆分，用滚动尾窗匹配。就绪判定标记按方言区分，见方法内注释。
        /// 一旦命中永久置位，后续不再扫描（标记丢失由命令收尾处降级自愈）
        /// </summary>
        private void DetectIntegration(string text)
        {
            if (_integrationReady) return;

            string tail;
            lock (_outputLock)
            {
                _integrationTail.Append(text);
                // 保留足够覆盖 "ESC]133;A" 被拆分的尾部
                const int keep = 16;
                if (_integrationTail.Length > keep + text.Length)
                {
                    _integrationTail.Remove(0, _integrationTail.Length - keep);
                }
                tail = _integrationTail.ToString();
            }

            // 就绪标记按方言判定（POSIX 认 C、PowerShell 认 A），必须与"命令结束所依赖的标记"
            // 同源，否则会出现"就绪判定通过、收尾判定永远等不到标记"的死等（实测 zsh 即此症状）
            if (ShellIntegrationScript.SeesReadyMarker(IsWindowsServer, tail))
            {
                _integrationReady = true;
                _integrationTcs.TrySetResult(true);
            }
        }

        /// <summary>
        /// 注入 shell integration 钩子（仅当前会话，不写配置文件）：
        /// bash 用 PROMPT_COMMAND 发 133;D;码 + 133;A，PS0 发 133;C；
        /// PowerShell 重写 prompt 函数发 133;D;码 + 133;A（5.1 无 PS0，C 缺失由回显过滤兜底）。
        /// 脚本本体经 SFTP 通道写入远端用户主目录（方言无关、可靠；exec 通道在 Windows
        /// OpenSSH 上跑的是 cmd，PowerShell 写文件命令会静默失败），交互 pty 只发一条短 source 命令。
        /// <para>
        /// 两处容错（均为实测缺陷的修复）：
        /// 1) 上传失败不再放弃注入——脚本在首次连接时已落盘，重建 shell 后只需重新 source，
        ///    故 SFTP 不可用时仍发 source；否则一次 SFTP 抖动就让连接永久停在退化模式。
        /// 2) 失败按退避窗口重试而非置终态：退化模式在长主机名场景判不出裸提示符
        ///    （IsBarePromptLine 限 30 字符，`root@iZbp1djh8qx3g9nj500ni3Z:~#` 已超限），
        ///    会表现为"命令输出正常却每条都等满超时"。
        /// </para>
        /// </summary>
        private async Task InjectShellIntegrationAsync(bool skipWarmup = false)
        {
            // 同一时刻只允许一个注入在跑（连接、重建、按需自愈可能并发触发）
            if (Interlocked.Exchange(ref _injecting, 1) != 0) return;

            try
            {
                // 注入必须占住 pty 槽：source 文本要写进 pty，若此刻有 MCP 命令在跑，
                // 这段文本会被它的 stdin 吃掉；而 source 自身产生的 C/D 标记也会被
                // 那个命令的捕获器误认为"我的命令开始了/结束了"，导致输出被截空。
                // 用一次性捕获器占槽并吸收这些标记，拿不到槽就放弃（退避窗口内稍后重试）
                var gate = new ShellCommandCapture(IsWindowsServer, anchored: true);
                if (!await WaitCaptureSlotAsync(gate, TimeSpan.FromSeconds(5)))
                {
                    // 槽被前台命令占用属暂时情况：记一次重试机会，否则 attempts 停在 0，
                    // RetryIntegrationDue 永不为真，连接会再没有机会脱离退化模式
                    ScheduleIntegrationRetry();
                    return;
                }

                try
                {
                    await InjectShellIntegrationCoreAsync(skipWarmup);
                }
                finally
                {
                    DetachCapture(gate);
                }
            }
            finally
            {
                Interlocked.Exchange(ref _injecting, 0);
            }
        }

        private async Task InjectShellIntegrationCoreAsync(bool skipWarmup)
        {
            // 等待连接稳定（登录 MOTD 期间不注入，避免被吞）；
            // 命令前的补注入走此路径时连接早已稳定，无需再等
            if (!skipWarmup)
                await Task.Delay(1200);
            if (_shellStream is not { CanWrite: true }) return;

            // 脚本按方言自适应（bash 用 PS0 + PROMPT_COMMAND，zsh 用 preexec/precmd 函数数组）
            // 且幂等；本体经 SFTP 落盘到用户主目录，pty 里只发一条 ≤30 字符的 source 命令
            // （窄终端实测约 58 列，长了会折行）。注入后由 PosixProbeCommand 触发一次真实
            // 命令执行来确认钩子已生效（脚本自身不发标记，否则会把当前被捕获的命令提前收尾）
            var script = IsWindowsServer
                ? ShellIntegrationScript.PowerShellScript(_suppressUpdateCheck)
                : ShellIntegrationScript.PosixScript;
            var remoteName = IsWindowsServer
                ? ShellIntegrationScript.PowerShellRemoteName
                : ShellIntegrationScript.PosixRemoteName;
            var sourceCmd = IsWindowsServer
                ? ShellIntegrationScript.PowerShellSourceCommand
                : ShellIntegrationScript.PosixSourceCommand;

            try
            {
                // 脚本经 SFTP 落盘（相对路径即服务端登录主目录）。此处只判"已连接"，
                // 不在槽内等重连：SFTP 握手最长可拖到 ConnectionInfo.Timeout，会把 pty 槽
                // 占死让所有 MCP 命令排队。断了就后台自愈，本次跳过上传
                var sftp = _sftpClient;
                if (sftp is { IsConnected: true })
                {
                    using var ms = new System.IO.MemoryStream(Encoding.UTF8.GetBytes(script));
                    await Task.Run(() => sftp.UploadFile(ms, remoteName, true));
                }
                else
                {
                    _ = EnsureSftpConnectedAsync();
                }

                // 上传不可用时也照发 source：脚本通常在首次连接时已落盘，重建 shell 后
                // 只需重新加载；跳过它会让连接停在退化模式（长主机名下每条命令都等满超时）
                SendRaw(sourceCmd + "\r");

                // POSIX 就绪确认要再发一条空命令：PS0/preexec 只在"命令被读入执行"时发 C，
                // 而 source 自身的 C 早于钩子安装（precmd 的 D/A 虽在其后，但就绪判定只认 C）。
                // 没有这条探测，注入后 5 秒窗口内多半等不到 C，连接会白停在退化模式
                if (!IsWindowsServer) SendRaw(ShellIntegrationScript.PosixProbeCommand + "\r");

                // 确认钩子真的产出标记（source 报错/被吞则不认账），失败按退避重试
                if (!await WaitForIntegrationAsync(TimeSpan.FromSeconds(5)))
                {
                    ScheduleIntegrationRetry();
                }
            }
            catch
            {
                // 注入失败不影响连接：命令暂走退化模式，稍后按退避窗口补注入
                ScheduleIntegrationRetry();
            }
        }

        /// <summary>
        /// 注入未就绪时安排重试：未超上限则仅记退避时刻（保持 _integrationGaveUp=false，
        /// 让后续命令有机会触发补注入），超上限才置终态彻底转退化模式。
        /// 退化模式在长主机名场景判不出裸提示符，会表现为"输出正常却每条命令等满超时"，
        /// 故必须给出自愈机会而非一次失败定终身
        /// </summary>
        private void ScheduleIntegrationRetry()
        {
            if (_integrationReady) return;
            Interlocked.Increment(ref _integrationAttempts);
            if (_integrationAttempts >= IntegrationAttemptLimit) _integrationGaveUp = true;
            else _integrationRetryAfterUtc = DateTime.UtcNow + IntegrationRetryBackoff;
        }

        /// <summary>
        /// 是否到了补注入时机：曾失败、未就绪、未彻底放弃，且已过退避窗口
        /// </summary>
        private bool RetryIntegrationDue()
            => !_integrationReady && !_integrationGaveUp &&
               Volatile.Read(ref _integrationAttempts) > 0 &&
               DateTime.UtcNow >= _integrationRetryAfterUtc;

        /// <summary>
        /// 等待 shell integration 就绪（带超时）。就绪则命令可精确按 C/D 分段；
        /// 超时返回 false，命令仍可执行但退化为"从挂载即收集"（可能含少量回显噪声）
        /// </summary>
        private async Task<bool> WaitForIntegrationAsync(TimeSpan timeout)
        {
            if (_integrationReady) return true;
            var finished = await Task.WhenAny(_integrationTcs.Task, Task.Delay(timeout)) == _integrationTcs.Task;
            return _integrationReady;
        }

        /// <summary>占槽诊断文本：报出占用者、已占用时长与命令片段，便于定位卡死的会话</summary>
        private string DescribeOccupation()
        {
            ShellCommandCapture? holder;
            long sinceMs;
            lock (_captureGate)
            {
                holder = _activeCapture;
                sinceMs = holder == null ? 0 : (Environment.TickCount64 - holder.AttachedAtMs);
            }
            if (holder == null) return "Shell 槽位竞争（占用者已退出，请重试）";

            var cmd = holder.Command ?? "";
            if (cmd.Length > 60) cmd = cmd.Substring(0, 60) + "…";
            var who = holder.SessionId != null ? $"长时命令会话 {holder.SessionId}" : "另一条 MCP 命令";
            return $"Shell 被{who}占用（已 {Math.Max(0, sinceMs) / 1000}s，命令: {cmd}）：" +
                   "等待其结束，或用 send_interrupt 中断；长时命令可用 abort_long_command 强制释放槽位";
        }

        /// <summary>
        /// 通过交互 Shell 执行命令并捕获输出（MCP 用）：命令原文直发 pty，
        /// 起止与退出码由 shell integration 注入的 OSC 133 不可见标记界定——
        /// 终端观感与手工输入完全一致（无包装、无哨兵行、无折行碎片）。
        /// 集成未就绪（注入失败或首条命令撞窗口）时退化为"回显过滤 + 静默收尾"：
        /// 以 IsIdleCompleted 轮询判结束，不再死等到超时。
        /// <para>
        /// 就绪模式同样带静默兜底：钩子可能在会话中途失效（用户重设 PROMPT_COMMAND、
        /// 起了子 shell、注入只生效一半），此时 D 标记永不到来。若就绪模式只等 D，
        /// 该命令会等满超时并全程占槽，后续每条命令都报"Shell 被占用"——而用户终端看着完全正常。
        /// 靠静默兜底收尾时顺带把就绪状态降级并排一次补注入，让通道自愈而非停摆。
        /// </para>
        /// </summary>
        public async Task<SshCommandResult> RunInteractiveAsync(string command, int timeoutSeconds = 30)
        {
            if (_shellStream is not { CanWrite: true })
                throw new InvalidOperationException("交互 Shell 未就绪");

            // 首条命令可能撞上注入未完成窗口：只在确有注入在飞时才等，
            // 注入已失败（无人在跑）则不白等 6 秒，直接走下面的补注入/退化路径
            if (!_integrationGaveUp && Volatile.Read(ref _injecting) == 1)
                await WaitForIntegrationAsync(TimeSpan.FromSeconds(6));

            // 曾失败且已过退避窗口：在创建本次捕获器之前补注入。顺序不可颠倒——注入自己
            // 要占 pty 槽，若先挂上本次捕获器，注入既拿不到槽，其 source 产生的 C/D 标记
            // 还会被本次捕获器误认成本命令的边界而截空输出
            if (RetryIntegrationDue())
                await InjectShellIntegrationAsync(skipWarmup: true);

            // 集成未就绪时无法靠 C/D 分段，退化为全程收集（含回显噪声，Windows 同款过滤）
            var degraded = !_integrationReady;
            var capture = new ShellCommandCapture(IsWindowsServer || degraded, anchored: true);
            capture.SetCommand(command);
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            capture.CompletedEvent += _ => done.TrySetResult(true);

            if (!await WaitCaptureSlotAsync(capture, TimeSpan.FromSeconds(timeoutSeconds)))
            {
                return new SshCommandResult(-1, "", DescribeOccupation());
            }

            try
            {
                // 补注入必须在占槽之后：注入要向 pty 写 source 文本，若此刻有其他 MCP 命令
                // 在跑（含前台长命令），这段文本会被它的 stdin 吃掉并污染其输出。
                // 本次命令仍按已创建的退化捕获器走完（D 标记到达即快速收尾），下一条起受益
                if (RetryIntegrationDue())
                    await InjectShellIntegrationAsync(skipWarmup: true);

                SendRaw(command.TrimEnd('\r', '\n') + "\r");

                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(timeoutSeconds);
                bool finished = false;
                bool byIdle = false;
                // 就绪模式：D 标记到即收尾；但钩子可能只生效一半或中途失效，故仍轮询静默兜底。
                // 兜底阈值取宽（4s）并要求已见 A 标记（shell 确已回到提示符），
                // 避免把"安静运行中的长命令"（sleep/编译无输出）提前判结束。
                // 退化模式：命令结束本就没有 D 标记，沿用"回显已见 + 输出静默 + 提示符复现"轮询
                var idleMs = degraded ? 2000 : 4000;
                while (!finished && DateTime.UtcNow < deadline)
                {
                    // 200ms 节拍：D 标记到达即返回（就绪模式不再"一次等满"，才腾出兜底的机会），
                    // 同时保证正常命令的额外延迟不超过一个节拍
                    var slice = (int)Math.Min(200, Math.Max(0, (deadline - DateTime.UtcNow).TotalMilliseconds));
                    if (await Task.WhenAny(done.Task, Task.Delay(slice)) == done.Task) { finished = true; break; }

                    if (capture.IsIdleCompleted(idleMs) &&
                        await Task.WhenAny(done.Task, Task.Delay(300)) != done.Task)
                    {
                        // 静默窗口成立且宽限期内 D 标记仍未到：按静默收尾（退出码不可知，记 -1）
                        capture.Abort();
                        finished = true;
                        byIdle = true;
                        break;
                    }
                }

                if (!finished)
                {
                    var promptBack = capture.PromptReturned;
                    var sawStart = capture.SawStartMarker;
                    capture.Abort();
                    try { SendRaw("\x03"); } catch { /* 尽力解锁，失败忽略 */ }
                    // 就绪模式却等满超时，且命中"钩子失效"特征之一才降级（后续命令改走带兜底的
                    // 退化路径）：shell 已回到提示符（A 已到）却始终缺 D（钩子只生效一半）；
                    // 或 POSIX 下连 C 都没到（钩子被重设、命令落进了子 shell/REPL）。
                    // PowerShell 钩子本就不发 C，只看前者；命令确实在跑（无 A 证据）时不降级
                    if (!degraded && (promptBack || (!IsWindowsServer && !sawStart)))
                        DemoteIntegration();
                }

                // 就绪模式却要靠静默兜底收尾 = 钩子没在发 D：降级并排补注入，
                // 让下一条命令起用上兜底/重新注入，而不是每条都等满这轮超时
                if (byIdle && !degraded) DemoteIntegration();

                var output = string.Join("\n", capture.Output);
                var note = finished
                    ? (byIdle ? "（按输出静默+提示符判完成，退出码不可靠）" : "")
                    : "命令执行超时";
                return new SshCommandResult(capture.ExitCode ?? -1, output, note);
            }
            finally
            {
                DetachCapture(capture);
            }
        }

        /// <summary>
        /// 把 shell integration 从"已就绪"降回未就绪：D 标记不再到达说明钩子已失效
        /// （用户重设 PROMPT_COMMAND/precmd、起了子 shell、或注入只生效一半）。
        /// 降级后命令改走退化模式（有静默兜底，不会占死槽位），并按退避窗口补注入。
        /// 彻底放弃过一次（_integrationGaveUp）时重置计数，给新一轮注入机会
        /// </summary>
        private void DemoteIntegration()
        {
            lock (_outputLock)
            {
                if (!_integrationReady) return;
                _integrationReady = false;
            }
            if (_integrationGaveUp)
            {
                _integrationGaveUp = false;
                Interlocked.Exchange(ref _integrationAttempts, 0);
            }
            // RetryIntegrationDue 要求"曾失败过"（attempts>0）才补注入，而降级这一刻
            // 从未失败记录：补一次计数，否则通道会永久停在退化模式
            if (Volatile.Read(ref _integrationAttempts) == 0) Interlocked.Increment(ref _integrationAttempts);
            _integrationRetryAfterUtc = DateTime.UtcNow;
        }

        public LongCommandSession StartLongCommand(string command)
        {
            if (_shellStream is not { CanWrite: true })
                throw new InvalidOperationException("交互 Shell 未就绪");

            // 集成未就绪时无法靠 C 标记界定起点，退化为全程收集（含回显，Windows 同款过滤）
            var ready = _integrationReady;
            var capture = new ShellCommandCapture(IsWindowsServer || !ready, anchored: true);
            capture.SetCommand(command);
            if (!TryAttachCapture(capture))
            {
                throw new InvalidOperationException(DescribeOccupation());
            }

            var session = new LongCommandSession($"{Name}-{Interlocked.Increment(ref _longSessionCounter)}");
            capture.SessionId = session.Id;
            _longSessions[session.Id] = session;

            // 输出逐行流入会话（无超时，直到 133;D 命中或中断）；
            // 锚点重置时同步回退会话尾部，使 conpty 重绘的历史不会留在会话里
            capture.OnLine = session.AppendStdout;
            capture.OnReset = session.RollbackStdout;
            capture.CompletedEvent += c =>
            {
                session.Complete(c.ExitCode ?? -1);
                DetachCapture(c);
            };

            // 静默看门狗：命令结束却没有 D 标记到达时（退化模式本就没有；就绪模式可能钩子
            // 只生效一半或中途失效），捕获器会永久占槽，此后每条 MCP 命令都报"Shell 被占用"。
            // 就绪模式下 IsIdleCompleted 只认 A 标记（提示符钩子发出，等价于"shell 已回到提示符"），
            // 故安静运行中的长命令（sleep/编译无输出）不会被误杀；退化模式沿用双证据判定
            _ = WatchIdleCompletionAsync(capture, ready);

            SendRaw(command.TrimEnd('\r', '\n') + "\r");
            return session;
        }

        /// <summary>
        /// 长时命令的静默看门狗：捕获器判静默收尾后终止捕获（触发 CompletedEvent
        /// 完成会话并释放槽位）；捕获器因 D 标记/中断先结束则自然退出。
        /// 就绪模式靠 A 标记这一硬证据，阈值可短；退化模式靠启发式判提示符，阈值放宽防误杀
        /// </summary>
        private async Task WatchIdleCompletionAsync(ShellCommandCapture capture, bool readyMode)
        {
            var idleMs = readyMode ? 3000 : 5000;
            while (!capture.Completed)
            {
                await Task.Delay(1000);
                if (capture.Completed) return;
                if (capture.IsIdleCompleted(idleMs))
                {
                    // 就绪模式却要静默收尾：说明 D 标记不再到达，降级让后续命令走兜底路径
                    if (readyMode) DemoteIntegration();
                    capture.Abort();
                    return;
                }
            }
        }

        public LongCommandSession? GetLongCommand(string sessionId)
            => _longSessions.TryGetValue(sessionId, out var session) ? session : null;

        public void EndLongCommand(string sessionId)
        {
            _longSessions.TryRemove(sessionId, out _);
        }

        /// <summary>
        /// 强制释放被长时命令占住的捕获槽：终止活跃捕获（会话随之结束、槽位释放），
        /// 可选连带向 pty 发 Ctrl+C 让远端前台进程真正退出。
        /// <paramref name="sessionId"/> 为空时释放当前占槽者；不匹配时不动并返回 false
        /// </summary>
        public bool AbortLongCommand(string? sessionId, bool sendInterrupt)
        {
            ShellCommandCapture? holder;
            lock (_captureGate)
            {
                holder = _activeCapture;
            }
            if (holder == null)
            {
                // 槽已空：指定会话时仍据 ID 回收记录，避免调用方拿不到反馈
                if (!string.IsNullOrEmpty(sessionId)) EndLongCommand(sessionId);
                return false;
            }
            if (!string.IsNullOrEmpty(sessionId) && holder.SessionId != sessionId) return false;

            holder.Abort();
            if (!string.IsNullOrEmpty(sessionId)) EndLongCommand(sessionId);
            if (sendInterrupt)
            {
                try { SendRaw("\x03"); } catch { /* 尽力解锁，失败忽略 */ }
            }
            return true;
        }

        /// <summary>
        /// 修改远端文件权限（复用主连接的非交互命令通道）。
        /// Windows 无 chmod，走 icacls 做八进制→ACL 近似映射（见 <see cref="WindowsAclMap"/>）；
        /// 失败时按输出特征区分「路径不存在 / 拒绝访问 / 命令不可用」，并剥掉 PowerShell
        /// 报错里的 ANSI 着色码，避免把转义序列原样抛给 MCP 调用方
        /// </summary>
        public async Task ChangePermissionAsync(string remotePath, string permission)
        {
            if (IsWindowsServer)
            {
                await ChangeWindowsPermissionAsync(remotePath, permission);
                return;
            }

            var result = await RunCommandAsync($"chmod {permission} \"{remotePath.Replace("\"", "\\\"")}\"");
            if (result.ExitStatus != 0)
            {
                var detail = RemoteText.StripAnsi(result.Error);
                if (string.IsNullOrWhiteSpace(detail)) detail = RemoteText.StripAnsi(result.Output);
                throw new InvalidOperationException($"修改权限失败: {ClassifyPermissionError(detail)}");
            }
        }

        /// <summary>
        /// Windows 侧权限设置：先经 SFTP 判定目标类型（目录需 (OI)(CI) 才能对子项生效），
        /// 再按映射结果分别执行 /grant:r 与 /remove。
        /// 用 /grant:r 而非 /grant：同名主体的旧显式 ACE 被替换而非叠加，重复设置同一权限结果稳定
        /// </summary>
        private async Task ChangeWindowsPermissionAsync(string remotePath, string permission)
        {
            // icacls 走 shell 要原生路径；SFTP 判定类型要统一路径（/C:/x），
            // 传盘符形式会被服务端当相对路径拼到主目录后
            var native = RemoteFileCommands.ToNativePath(remotePath, isWindows: true);
            var quoted = native.Replace("\"", "\\\"");
            var sftpPath = RemotePathFormat.ToRemotePath(remotePath);

            bool isDirectory;
            try
            {
                // 判定目标类型要读远端属性，同样先按需自愈 SFTP 通道
                if (!await EnsureSftpConnectedAsync())
                    throw new InvalidOperationException("SFTP 通道不可用，无法判定目标类型");
                isDirectory = _sftpClient!.Get(sftpPath).IsDirectory;
            }
            catch (InvalidOperationException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"路径不存在或不可访问: {remotePath}（{ex.Message}）");
            }

            var map = WindowsAclMap.Build(permission, isDirectory);
            if (map == null)
                throw new InvalidOperationException($"权限格式无效: {permission}（应为 3-4 位八进制）");

            var (grant, remove) = map.Value;
            var errors = new List<string>();

            if (grant.Length > 0)
            {
                var args = string.Join(" ", grant.Select(g => $"\"{g}\""));
                var r = await RunCommandAsync($"icacls \"{quoted}\" /grant:r {args}");
                if (r.ExitStatus != 0) errors.Add(DescribeIcaclsFailure(r, remotePath));
            }

            if (remove.Length > 0)
            {
                var args = string.Join(" ", remove.Select(s => $"\"{s}\""));
                var r = await RunCommandAsync($"icacls \"{quoted}\" /remove {args}");
                // 主体本就没有显式 ACE 时 /remove 仍返回 0，故非零即真失败
                if (r.ExitStatus != 0) errors.Add(DescribeIcaclsFailure(r, remotePath));
            }

            if (errors.Count > 0)
                throw new InvalidOperationException(string.Join("；", errors.Distinct()));
        }

        /// <summary>icacls 失败详情的分类与净化</summary>
        private static string DescribeIcaclsFailure(SshCommandResult result, string remotePath)
        {
            var text = RemoteText.StripAnsi(result.Error);
            if (string.IsNullOrWhiteSpace(text)) text = RemoteText.StripAnsi(result.Output);
            return $"设置权限失败（{remotePath}）: {ClassifyPermissionError(text)}";
        }

        /// <summary>
        /// 权限操作失败归类：命令不存在（平台/PATH 异常）、路径不存在、拒绝访问
        /// （含此前被 /inheritance:r 自锁的场景）三类加前缀说明，其余原文返回
        /// </summary>
        private static string ClassifyPermissionError(string text)
        {
            text = CollapseWhitespace(text);
            if (text.Length == 0) return "未知错误";

            if (text.Contains("not recognized", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("无法识别", StringComparison.Ordinal) ||
                text.Contains("不是内部或外部命令", StringComparison.Ordinal))
                return "远端缺少权限命令（icacls/chmod 不可用）。" + text;

            if (text.Contains("找不到", StringComparison.Ordinal) ||
                text.Contains("cannot find", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("no such file", StringComparison.OrdinalIgnoreCase))
                return "路径不存在。" + text;

            if (text.Contains("拒绝访问", StringComparison.Ordinal) ||
                text.Contains("access is denied", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("access denied", StringComparison.OrdinalIgnoreCase))
                return "拒绝访问（当前账号无权修改该 ACL；若此前清除过继承，需先 takeown 再重试）。" + text;

            return text;
        }

        private static string CollapseWhitespace(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            var sb = new StringBuilder(text.Length);
            bool prevSpace = false;
            foreach (var ch in text)
            {
                bool space = char.IsWhiteSpace(ch);
                if (space && prevSpace) continue;
                sb.Append(space ? ' ' : ch);
                prevSpace = space;
            }
            return sb.ToString().Trim();
        }

        private void ShellStream_DataReceived(object? sender, Renci.SshNet.Common.ShellDataEventArgs e)
        {
            try
            {
                // 自适应解码（UTF-8/GBK，增量处理跨块字符），
                // 转义序列原样透传，由 UI 端 XTerm.NET 仿真器解释
                string text;
                lock (_outputLock)
                {
                    text = _decoder.Decode(e.Data, 0, e.Data.Length);
                }
                if (!string.IsNullOrEmpty(text))
                {
                    // shell integration 生效探测：观测到真实 ESC]133; 字节（回显里的字面量
                    // 不含 ESC 字节，不会误判）。跨块可能拆分，用滚动尾窗匹配
                    DetectIntegration(text);

                    // pwsh 更新通知崩溃特征：同样用滚动尾窗（崩溃文本可能被拆块），命中即记时刻
                    TrackCrashSignature(text);

                    // 交互命令捕获：解码后的共享流喂给活跃捕获器（OSC 133 标记分段，串行单槽）
                    _activeCapture?.Feed(text);
                    PublishOutput(text);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"终端输出解析失败: {ex.Message}");
            }
        }

        private void ShellStream_ErrorOccurred(object? sender, Renci.SshNet.Common.ExceptionEventArgs e)
                {
                    // 不做自动重连：通道异常即置异常状态，由用户决定是否重新连接
                    ErrorMessage = $"SSH 错误: {e.Exception.Message}";
                    if (Status == Enums.ServerStatus.已连接) Status = Enums.ServerStatus.异常;
                }

        private void ShellStream_Closed(object? sender, EventArgs e)
        {
            // 主动断开/清理时事件已退订且状态归"未连接"，据此区分意外退出；
            // 崩溃判定与状态短路同级：shell 退出常伴随 ErrorOccurred 抢先置"异常"，
            // 若只认"已连接"会漏掉自愈与自动重建
            var crashed = IsPwshCrashExit();
            if (Status == Enums.ServerStatus.未连接 && !crashed) return;

            // pwsh 更新通知崩溃：shell 在横幅阶段 FailFast 退出，提示符从未出现且崩溃文本紧随
            // 通道关闭之前。Windows 且未自愈过 → 走自愈；自愈机会已用尽（再次崩溃）或非 Windows
            // → 直接给出手工处置指引，不让界面停在"已连接但无提示符"的假死状态
            if (crashed)
            {
                if (IsWindowsServer && Volatile.Read(ref _crashHealAttempted) == 0)
                {
                    _ = Task.Run(TryHealPwshCrashAsync);
                    return;
                }

                ErrorMessage = IsWindowsServer
                    ? PwshStartupCrash.ManualFixMessage(_crashFixDetail)
                    : PwshStartupCrash.NonWindowsFixHint;
                Status = Enums.ServerStatus.异常;
                _activeCapture?.Abort();
                return;
            }

            // shell 进程结束（如 MCP 命令里执行了 exit）：TCP 与 SFTP 通常仍在，
            // 同一连接上重开 shell 即可恢复，不必让用户手工重连。
            // "连接中"不触发：此时 ConnectAsync 尚未收尾，重建会与首次开通道抢同一通道。
            // 机会判断留在 TryReviveShellAsync 内（含耗尽时的捕获终止），此处只负责触发
            if (Status is Enums.ServerStatus.已连接 or Enums.ServerStatus.异常)
                _ = Task.Run(TryReviveShellAsync);
        }

        /// <summary>
        /// 交互 Shell 退出后的自动重建：在同一 TCP 连接上换新 shell 并重新注入集成。
        /// 重建期间状态保持"已连接"（SFTP 通道始终在线，文件传输不受影响；命令通道
        /// 自行报"交互 Shell 未就绪"），不降级为"异常"，否则服务器会被 MCP 判定为不可协助。
        /// 连续失败限次（成功后复位）并叠加连接期总量封顶，防止"起即退"反复重开通道
        /// </summary>
        private async Task TryReviveShellAsync()
        {
            // 重建期间状态仍是"已连接"，ErrorOccurred/Closed 可能连发：同一时刻只允许一个重建
            if (Interlocked.Exchange(ref _shellReviving, 1) != 0) return;

            try
            {
                await ReviveShellCoreAsync();
            }
            finally
            {
                Interlocked.Exchange(ref _shellReviving, 0);
            }
        }

        private async Task ReviveShellCoreAsync()
        {
            if (_shellReviveAttempts >= ShellReviveLimit || _shellReviveTotal >= ShellReviveTotalLimit)
            {
                // 机会用尽：终止活跃捕获让命令立即返回，不再降级为"异常"
                // （SFTP 通道仍在，文件传输能力应保持可用）
                ErrorMessage = "交互 Shell 已退出（远端 shell 进程结束），自动重建机会已用尽，请重新连接";
                _activeCapture?.Abort();
                lock (_captureGate)
                {
                    _activeCapture = null;
                }
                return;
            }

            Interlocked.Increment(ref _shellReviveAttempts);
            Interlocked.Increment(ref _shellReviveTotal);

            // 终止旧捕获：RunInteractive 立即返回已截获部分，不再死等到超时
            _activeCapture?.Abort();

            try
            {
                ErrorMessage = "交互 Shell 已退出，正在自动重建会话…";
                PublishOutput("\r\n[EMS] 交互 Shell 已退出，正在自动重建会话\r\n");

                // 只重建交互通道：exit 仅结束 shell 进程，TCP 与 SFTP 通道仍在，
                // 故文件传输能力随之恢复。TCP 断开仍按既有设计交回用户手工重连
                if (_sshClient is not { IsConnected: true })
                    throw new InvalidOperationException("SSH 连接已断开，需重新登录");

                await RebuildShellAsync();
                _ = Task.Run(() => InjectShellIntegrationAsync());

                // 等新通道真正可用（起即退的场景在此暴露，不复位计数以便尽快收手）
                await Task.Delay(3000);
                if (_shellStream is not { CanWrite: true })
                    throw new InvalidOperationException("重建的 Shell 通道未能保持");

                Interlocked.Exchange(ref _shellReviveAttempts, 0);
                ErrorMessage = null;
                Status = Enums.ServerStatus.已连接;
                PublishOutput("\r\n[EMS] 交互 Shell 已自动重建，可继续执行命令\r\n");
            }
            catch (Exception ex)
            {
                ErrorMessage = $"交互 Shell 自动重建失败: {ex.Message}（请在 EMS 界面重新连接）";
                Status = Enums.ServerStatus.异常;
                _activeCapture?.Abort();
            }
        }

        /// <summary>
        /// 本通道的关闭是否由 pwsh 更新通知崩溃导致：命中崩溃特征、特征出现在开通道后 15 秒内
        /// （崩溃是启动即死）、且 shell integration 从未就绪（提示符没出现过）
        /// </summary>
        private bool IsPwshCrashExit()
        {
            var opened = Interlocked.Read(ref _shellOpenedTicks);
            var detected = Interlocked.Read(ref _crashDetectedTicks);
            return detected != 0
                && opened != 0
                && (new DateTime(detected, DateTimeKind.Utc) - new DateTime(opened, DateTimeKind.Utc)).TotalSeconds < 15
                && !_integrationReady;
        }

        private void Cleanup()
        {
            if (_shellStream != null)
            {
                _shellStream.DataReceived -= ShellStream_DataReceived;
                _shellStream.ErrorOccurred -= ShellStream_ErrorOccurred;
                _shellStream.Closed -= ShellStream_Closed;
            }

            try { _shellStream?.Dispose(); } catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
            try { _sftpClient?.Disconnect(); } catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
            try { _sftpClient?.Dispose(); } catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
            try { _sshClient?.Disconnect(); } catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
            try { _sshClient?.Dispose(); } catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }

            _shellStream = null;
            _sftpClient = null;
            _sshClient = null;

            // 复位解码状态，重连后按新会话重新探测编码
            lock (_outputLock)
            {
                _decoder.Reset();
            }

            // 丢弃未回放的暂存输出，避免重连时回放旧会话内容
            lock (_backlogLock)
            {
                ClearBacklog();
            }

            // 通知所有未完成的长时会话：连接已关闭
            foreach (var session in _longSessions.Values)
            {
                session.MarkConnectionClosed();
            }
            _longSessions.Clear();

            // 终止活跃捕获：RunInteractive 立即返回已截获部分（同时释放超时 Delay）
            _activeCapture?.Abort();
            lock (_captureGate)
            {
                _activeCapture = null;
            }

            ResetIntegrationState();

            // 崩溃跟踪复位：自愈失败后用户手工重连时仍有一次修复机会
            lock (_outputLock)
            {
                _crashTail.Clear();
                Interlocked.Exchange(ref _crashDetectedTicks, 0);
                Interlocked.Exchange(ref _shellOpenedTicks, 0);
                _crashHealAttempted = 0;
            }
        }

        /// <summary>
        /// 复位 shell integration 探测状态：重建通道后按新 shell 重新注入并探测。
        /// 崩溃自愈计数不在此复位——它按"每个连接一次"计，重建通道（含自愈路径本身）
        /// 若复位会造成崩溃→自愈→复位→再自愈的循环
        /// </summary>
        private void ResetIntegrationState()
        {
            lock (_outputLock)
            {
                _integrationReady = false;
                _integrationGaveUp = false;
                _integrationTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _integrationTail.Clear();
            }

            // 新 shell 是全新进程，钩子不残留：重试机会与退避一并复位
            Interlocked.Exchange(ref _integrationAttempts, 0);
            _integrationRetryAfterUtc = DateTime.MinValue;
        }

        public void Dispose()
        {
            Disconnect();
        }
    }
}
