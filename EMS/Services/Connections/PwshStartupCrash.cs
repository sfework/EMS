using System.Text;

namespace EMS.Services.Connections
{
    /// <summary>
    /// 远端 PowerShell 7.6.6/7.6.7 启动崩溃的识别与自愈（上游 bug，7.6.8 起该特性已整体移除）。
    /// <para>
    /// 崩溃点 <c>UpdatesNotification.ShowUpdateNotification</c>：它用本地化横幅模板自身的行长度算对齐空格
    /// （<c>line3Padding.PadRight(line1Length - line3Length + 3)</c>）。zh-Hans 等语言下首行比未翻译的
    /// URL 行短 → PadRight 收到负数（zh-Hans 恒为 -17、ko-KR -23、zh-Hant -13）→ <c>Environment.FailFast</c>
    /// 终止进程。崩溃在打印横幅阶段（profile 之前），shell 秒退，终端只剩一段堆栈。
    /// 与终端宽高无关——异常里的 totalWidth 是模板行长之差，不是窗口宽度。
    /// </para>
    /// <para>
    /// 触发需同时满足：默认 shell 是 pwsh 7.6.6/7.6.7、UI 语言非 en-US、该用户的 pwsh 更新缓存目录
    /// 已存在且里面有发布满 7 天的新版本标记文件（<c>%LOCALAPPDATA%\Microsoft\PowerShell\&lt;ver&gt;\update*_v*</c>）。
    /// 故只有"最近联网跑过 pwsh 的那部分 Windows 服务器"会崩。
    /// </para>
    /// 本类只做纯逻辑（特征识别、命令与文案），不碰通道；修复命令经非交互 exec 通道下发
    /// （交互 pty 已随 shell 进程一起退出，只能走独立命令通道）。
    /// </summary>
    public static class PwshStartupCrash
    {
        /// <summary>跨块匹配用的滚动尾窗上限：崩溃文本一次突发送达，4KB 足够覆盖</summary>
        public const int TailLimit = 4096;

        /// <summary>
        /// 判定文本是否为该崩溃。主特征取堆栈帧名（最精确）；
        /// 备胎取 FailFast 首行 + 参数名 + 负值措辞，防上游改动帧名后漏判
        /// </summary>
        public static bool Matches(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;

            return text.Contains("UpdatesNotification.ShowUpdateNotification", StringComparison.Ordinal)
                || (text.Contains("Process terminated.", StringComparison.Ordinal)
                    && text.Contains("totalWidth", StringComparison.Ordinal)
                    && text.Contains("non-negative value", StringComparison.Ordinal));
        }

        /// <summary>
        /// 把新到的一段文本追加进滚动尾窗并按上限裁剪头部（跨块拆分的序列仍能在窗内拼合命中）
        /// </summary>
        public static void AppendTail(StringBuilder tail, string text, int limit = TailLimit)
        {
            tail.Append(text);
            if (tail.Length > limit)
            {
                tail.Remove(0, tail.Length - limit);
            }
        }

        /// <summary>
        /// <summary>
        /// 修复命令（cmd 单行，走 exec 通道）。两步各司其职，用 <c>&amp;</c> 串联（前一步失败也要走后一步）：
        /// <list type="number">
        /// <item>写 <c>HKCU\Environment\POWERSHELL_UPDATECHECK=Off</c> 治本：pwsh 静态构造据此把
        /// CanNotifyUpdates 置 false，通知渲染与后台检查任务都不再执行。sshd 按用户令牌现取环境块，
        /// 故后续新建的 SSH 会话即刻带上该变量，无需重启 sshd，也不需要管理员权限。</item>
        /// <item>删除已缓存的新版本标记文件——<c>ShowUpdateNotification</c> 读不到标记就直接返回，
        /// 因此同一连接内重建 shell 也能正常启动（当前会话的环境块在登录时已定型，改注册表对它无效，
        /// 必须靠这一步）。</item>
        /// </list>
        /// reg add 必须排在 for 之前：cmd 里 <c>for ... do A &amp; B</c> 的 <c>&amp; B</c> 属于循环体，
        /// 放在循环后会让 reg add 只在"目录存在"时执行（实测）。版本目录用通配覆盖 7.6.6/7.6.7，
        /// 且只匹配 update 标记、不碰同目录的 sentinel/.done 文件；无匹配时 for/del 空转、退出码仍为 0。
        /// 末尾用 reg query 复核变量已落地，作为"修复是否生效"的退出码判据。
        /// </summary>
        public const string WindowsFixCommand =
            "reg add \"HKCU\\Environment\" /v POWERSHELL_UPDATECHECK /t REG_SZ /d Off /f >nul " +
            "& for /d %d in (\"%LOCALAPPDATA%\\Microsoft\\PowerShell\\7.*\") do @del /q \"%d\\update*_v*\" " +
            "& reg query \"HKCU\\Environment\" /v POWERSHELL_UPDATECHECK >nul";

        /// <summary>自愈成功后追加到终端的说明（崩溃原文保留在上方，便于用户知晓发生了什么）</summary>
        public const string RecoveredNotice =
            "\r\n[EMS] 检测到远端 PowerShell 7.6.6/7.6.7 更新通知崩溃（上游 bug，7.6.8 已移除该特性），" +
            "已自动关闭其更新检查并重建会话，可直接继续操作。建议尽快升级该服务器上的 PowerShell。\r\n";

        /// <summary>自愈机会已用尽（修复命令或会话重建失败）时的错误文案，附可手工执行的处置</summary>
        public static string ManualFixMessage(string? detail)
            => "远端 PowerShell 7.6.6/7.6.7 更新通知崩溃（上游 bug，7.6.8 已修复），自动修复未成功：" +
               $"{(string.IsNullOrWhiteSpace(detail) ? "命令通道不可用" : detail.Trim())}。" +
               "请在该服务器上任一 cmd 会话执行：" +
               "del /q \"%LOCALAPPDATA%\\Microsoft\\PowerShell\\7.*\\update*_v*\" " +
               "& reg add \"HKCU\\Environment\" /v POWERSHELL_UPDATECHECK /t REG_SZ /d Off /f " +
               "（或升级 PowerShell 至 7.6.8+），然后重新连接";

        /// <summary>非 Windows 服务器命中同类崩溃时的提示（自愈命令是 cmd 方言，故只给处置指引）</summary>
        public const string NonWindowsFixHint =
            "远端 PowerShell 更新通知崩溃（上游 bug，7.6.8 已修复）。自动修复仅支持 Windows 服务器，" +
            "请在该服务器执行 rm -f \"$HOME/.cache/powershell/7.*/update*_v*\" 并升级 PowerShell，" +
            "或设置环境变量 POWERSHELL_UPDATECHECK=Off 后重连";
    }
}
