using EMS.Common;
using Xunit;

namespace EMS.Tests
{
    /// <summary>
    /// 会话终止命令拦截测试：裸 exit/quit 会结束交互 Shell（连接降级、文件传输失效），
    /// 必须拦下；子进程退出形态与字符串内分隔符不得误判
    /// </summary>
    public class ShellExitGuardTests
    {
        [Theory]
        [InlineData("exit")]
        [InlineData("exit 42")]
        [InlineData("  Exit 1  ")]
        [InlineData("quit")]
        [InlineData("logout")]
        [InlineData("Get-Process; exit")]
        [InlineData("whoami | exit")]
        [InlineData("exit\r\n")]
        public void 裸退出命令被拦截(string command)
            => Assert.True(ShellExitGuard.TerminatesShell(command), command);

        [Theory]
        [InlineData("cmd /c exit 42")]
        [InlineData("pwsh -c \"exit 1\"")]
        [InlineData("bash -c 'a; exit'")]
        [InlineData("git commit -m 'please exit'")]
        [InlineData("Write-Output 'exit the building'")]
        [InlineData("echo quit")]
        [InlineData(".\\exit.bat")]
        [InlineData("$env:ComSpec")]
        [InlineData("Get-Process | Where-Object Name -eq 'quit'")]
        [InlineData("")]
        public void 子进程退出与其他用法不误判(string command)
            => Assert.False(ShellExitGuard.TerminatesShell(command), command);

        [Fact]
        public void 引号内的分号不参与切分()
        {
            // "exit" 出现在引号内 → 整段首词是 Write-Host，不应命中
            Assert.False(ShellExitGuard.TerminatesShell("Write-Host \"exit; quit\""));
            // 引号外的 exit 仍命中
            Assert.True(ShellExitGuard.TerminatesShell("Write-Host \"a\"; exit"));
        }

        [Fact]
        public void 提示语按平台给出可用的替代写法()
        {
            // Linux 交互 shell 是 bash，给 cmd /c 会让调用方照抄后报 command not found
            var win = ShellExitGuard.Hint(isWindows: true);
            Assert.Contains("cmd /c exit 42", win);
            Assert.DoesNotContain("bash -c", win);

            var linux = ShellExitGuard.Hint(isWindows: false);
            Assert.Contains("bash -c", linux);
            Assert.Contains("$?", linux);
            Assert.DoesNotContain("cmd /c", linux);
        }
    }
}
