using EMS.Common;
using Xunit;

namespace EMS.Tests
{
    /// <summary>
    /// 注入脚本的形态约束：方言覆盖（bash/zsh）、钩子幂等，
    /// 以及 pty 里 source 命令必须短到窄终端不折行（折行会破坏回显/锚点判定）
    /// </summary>
    public class ShellIntegrationScriptTests
    {
        [Fact]
        public void POSIX脚本行尾为LF()
        {
            // 脚本原样经 SFTP 落盘：残留 CR 会让 zsh 把 `then\r` 当成非关键字，
            // 报 "parse error near `elif'"（实测），整个注入失效
            Assert.DoesNotContain('\r', ShellIntegrationScript.PosixScript);
            Assert.Contains("\nelif", ShellIntegrationScript.PosixScript);
        }


        [Fact]
        public void POSIX脚本按方言分支并去重钩子()
        {
            Assert.Contains("$ZSH_VERSION", ShellIntegrationScript.PosixScript);
            Assert.Contains("preexec_functions", ShellIntegrationScript.PosixScript);
            Assert.Contains("precmd_functions", ShellIntegrationScript.PosixScript);
            // 去重形态：重复 source 不累积钩子（实测 zsh 上曾累积成 __ems_d;__ems_d;__ems_d）
            Assert.Contains("${precmd_functions:#__ems_d}", ShellIntegrationScript.PosixScript);
            Assert.Contains("${preexec_functions:#__ems_c}", ShellIntegrationScript.PosixScript);
            // bash 分支同样判重
            Assert.Contains("*__ems_d*)", ShellIntegrationScript.PosixScript);
            Assert.Contains("$BASH_VERSION", ShellIntegrationScript.PosixScript);
        }

        [Fact]
        public void POSIX脚本source时自身不发标记()
        {
            // 标记只能由 shell 的执行机制产生：脚本自己 printf 既证明不了钩子已挂上执行路径
            // （就绪判定认的就是 C），还会在被捕获的命令内 source 时用那对标记把当前命令提前收尾。
            // 脚本里出现的 printf '\033]133;…' 必须都在函数体内，不能有顶层直发
            var topLevel = ShellIntegrationScript.PosixScript
                .Split('\n')
                .Select(l => l.Trim())
                .Where(l => l.StartsWith("printf", StringComparison.Ordinal));
            Assert.All(topLevel, l => Assert.DoesNotContain("133;", l, StringComparison.Ordinal));
        }

        [Fact]
        public void 就绪探测命令短到不折行且自带擦除()
        {
            // 注入后补发一条真实命令触发 PS0/preexec，POSIX 才可能在确认窗口内发出 C；
            // 命令体自身擦除回显，终端里看不到自动输入痕迹
            Assert.True(ShellIntegrationScript.PosixProbeCommand.Length <= 30,
                $"探测命令 {ShellIntegrationScript.PosixProbeCommand.Length} 字符，窄终端会折行");
            Assert.Contains(@"\e[1A\e[2K\e[J", ShellIntegrationScript.PosixProbeCommand, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData(ShellIntegrationScript.PosixSourceCommand)]
        [InlineData(ShellIntegrationScript.PowerShellSourceCommand)]
        public void 加载命令短到窄终端不折行(string sourceCmd)
        {
            // 实测约 58 列的窄终端：含提示符在内留足余量，取 30 字符为上限
            Assert.True(sourceCmd.Length <= 30, $"{sourceCmd} 长度 {sourceCmd.Length} 超过 30，窄终端会折行");
        }

        [Fact]
        public void PowerShell脚本按自愈状态附加抑制项()
        {
            Assert.StartsWith("$env:POWERSHELL_UPDATECHECK",
                ShellIntegrationScript.PowerShellScript(suppressUpdateCheck: true));
            Assert.DoesNotContain("POWERSHELL_UPDATECHECK",
                ShellIntegrationScript.PowerShellScript(suppressUpdateCheck: false));
            Assert.Contains("]133;D;", ShellIntegrationScript.PowerShellScript(false));
            Assert.Contains("]133;A", ShellIntegrationScript.PowerShellScript(false));
        }

        // ===== 就绪判定：必须与"命令结束所依赖的标记"同源 =====

        [Fact]
        public void POSIX只认C标记为就绪()
        {
            // zsh 场景实测：只发 A（提示符钩子在跑）却从不发 D。若据此判就绪，
            // 后续每条命令都死等 D，槽位被占满，表现为"终端正常但 MCP 报 Shell 被占用"
            Assert.False(ShellIntegrationScript.SeesReadyMarker(false, "\x1b]133;A\x07"));
            Assert.True(ShellIntegrationScript.SeesReadyMarker(false, "root@host:~# \x1b]133;C\x07"));
        }

        [Fact]
        public void PowerShell认A标记为就绪()
        {
            // prompt 函数只发 D + A，永无 C（实测 5.1/pwsh 的 PS0 不触发）
            Assert.True(ShellIntegrationScript.SeesReadyMarker(true, "PS C:\\> \x1b]133;A\x07"));
            Assert.False(ShellIntegrationScript.SeesReadyMarker(true, "PS C:\\> "));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void D标记不足以判定就绪(bool windows)
        {
            // 退化模式的内联兜底也发 D，认 D 会把"仅有兜底"误判为钩子已生效
            Assert.False(ShellIntegrationScript.SeesReadyMarker(windows, "\x1b]133;D;0\x07"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void 回显里的字面量不触发就绪(bool windows)
        {
            // source 命令回显含 "133;C" 文本但没有 ESC 字节，不能算数
            Assert.False(ShellIntegrationScript.SeesReadyMarker(windows, "printf ']133;C\\007'"));
            Assert.False(ShellIntegrationScript.SeesReadyMarker(windows, "printf ']133;A\\007'"));
        }
    }
}
