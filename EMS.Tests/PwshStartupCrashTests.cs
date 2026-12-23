using System.Text;
using EMS.Services.Connections;

namespace EMS.Tests
{
    /// <summary>
    /// pwsh 7.6.6/7.6.7 更新通知崩溃的特征识别单元测试（真实崩溃文本 + 误判防护）
    /// </summary>
    public class PwshStartupCrashTests
    {
        // 用户实测日志原文（zh-Hans，totalWidth = -17）
        private const string RealCrash = """
            PowerShell 7.6.6
            Process terminated.
            totalWidth ('-17') must be a non-negative value. (Parameter 'totalWidth')
            Actual value was -17.
               at System.Environment.FailFast(System.Runtime.CompilerServices.StackCrawlMarkHandle, System.String, System.Runtime.CompilerServices.ObjectHandleOnStack, System.String)
               at Microsoft.PowerShell.UnmanagedPSEntry.Start(System.String[], Int32)
            System.ArgumentOutOfRangeException: totalWidth ('-17') must be a non-negative value. (Parameter 'totalWidth')
               at System.String.PadRight(Int32 totalWidth, Char paddingChar)
               at Microsoft.PowerShell.UpdatesNotification.ShowUpdateNotification(PSHostUserInterface hostUI)
               at Microsoft.PowerShell.ConsoleHost.Start(String bannerText, String helpText, Boolean issProvidedExternally)
            """;

        [Fact]
        public void Matches_真实崩溃文本_命中()
            => Assert.True(PwshStartupCrash.Matches(RealCrash));

        [Theory]
        // 帧名单独出现即可判定
        [InlineData("... at Microsoft.PowerShell.UpdatesNotification.ShowUpdateNotification(PSHostUserInterface hostUI)")]
        // 无帧名时靠 FailFast 首行三要素
        [InlineData("Process terminated.\r\ntotalWidth ('-23') must be a non-negative value. (Parameter 'totalWidth')")]
        public void Matches_关键片段_命中(string text)
            => Assert.True(PwshStartupCrash.Matches(text));

        [Theory]
        [InlineData("")]
        [InlineData("PS C:\\> dir\r\n")]
        [InlineData("totalWidth must be a non-negative value")]          // 缺 "Process terminated." 且无帧名
        [InlineData("Process terminated. OutOfMemoryException")]          // 其他终止原因
        [InlineData("Get-ChildItem : 找不到路径 'update1_v7.7.0_2026-11-10'")] // 普通错误输出
        public void Matches_无关文本_不命中(string text)
            => Assert.False(PwshStartupCrash.Matches(text));

        [Fact]
        public void Matches_跨块拆分的序列_尾窗拼合后命中()
        {
            var tail = new StringBuilder();

            // 关键标识被拆成两块送达：单块都不命中，拼合后命中
            PwshStartupCrash.AppendTail(tail, "Process terminated.\r\ntot");
            Assert.False(PwshStartupCrash.Matches(tail.ToString()));

            PwshStartupCrash.AppendTail(tail, "alWidth ('-13') must be a non-negative value.");
            Assert.True(PwshStartupCrash.Matches(tail.ToString()));
        }

        [Fact]
        public void AppendTail_超上限_裁剪头部保留尾部()
        {
            var tail = new StringBuilder();
            const int limit = 64;

            PwshStartupCrash.AppendTail(tail, new string('a', 100), limit);
            Assert.Equal(limit, tail.Length);

            // 保留的是最新内容（尾部），旧头部被裁掉
            PwshStartupCrash.AppendTail(tail, "MARK", limit);
            Assert.EndsWith("MARK", tail.ToString());
            Assert.Equal(limit, tail.Length);
        }

        [Fact]
        public void WindowsFixCommand_单行且包含两项处置()
        {
            Assert.DoesNotContain('\n', PwshStartupCrash.WindowsFixCommand);
            // 清触发标记（当前会话立即生效）
            Assert.Contains("update*_v*", PwshStartupCrash.WindowsFixCommand, StringComparison.Ordinal);
            // 写 HKCU 关闭更新检查（后续会话治本）
            Assert.Contains("POWERSHELL_UPDATECHECK", PwshStartupCrash.WindowsFixCommand, StringComparison.Ordinal);
            Assert.Contains("HKCU\\Environment", PwshStartupCrash.WindowsFixCommand, StringComparison.Ordinal);
            // 版本目录通配，覆盖 7.6.6 与 7.6.7
            Assert.Contains("PowerShell\\7.*", PwshStartupCrash.WindowsFixCommand, StringComparison.Ordinal);
            // reg add 必须排在 for 之前（cmd 中 for 体后的 & 属循环体，会让 reg add 只在目录存在时执行）；
            // 末尾 reg query 复核变量落地，作为退出码判据
            Assert.True(PwshStartupCrash.WindowsFixCommand.IndexOf("reg add", StringComparison.Ordinal)
                      < PwshStartupCrash.WindowsFixCommand.IndexOf("for /d", StringComparison.Ordinal));
            Assert.EndsWith("reg query \"HKCU\\Environment\" /v POWERSHELL_UPDATECHECK >nul",
                            PwshStartupCrash.WindowsFixCommand, StringComparison.Ordinal);
        }

        [Fact]
        public void ManualFixMessage_附带失败原因与处置命令()
        {
            var msg = PwshStartupCrash.ManualFixMessage("修复命令退出码 5");

            Assert.Contains("修复命令退出码 5", msg, StringComparison.Ordinal);
            Assert.Contains("POWERSHELL_UPDATECHECK", msg, StringComparison.Ordinal);

            // 无细节时给出兜底说明，不留空洞
            Assert.Contains("命令通道不可用", PwshStartupCrash.ManualFixMessage(null), StringComparison.Ordinal);
        }
    }
}
