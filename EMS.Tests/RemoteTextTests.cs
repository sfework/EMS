using System.Text;
using EMS.Services.Connections;

namespace EMS.Tests
{
    /// <summary>
    /// 命令传输编码测试：非 ASCII 路径必须以 UTF-8 字节到达远端
    /// （此前按 Latin1 直传，中文变 '?' 导致 cp/Remove-Item 对中文目录失败）
    /// </summary>
    public class RemoteTextTests
    {
        [Fact]
        public void ASCII命令保持不变()
        {
            const string cmd = "cp -a -- '/home/a.txt' '/home/b.txt'";
            Assert.Equal(cmd, RemoteText.EncodeForTransfer(cmd));
        }

        [Fact]
        public void 中文路径编码为UTF8字节载体()
        {
            var encoded = RemoteText.EncodeForTransfer("Remove-Item '壁纸'");

            // Latin1 载体还原出的字节必须是合法 UTF-8 且能解回原文
            var bytes = Encoding.Latin1.GetBytes(encoded);
            Assert.Equal("Remove-Item '壁纸'", Encoding.UTF8.GetString(bytes));
        }

        [Fact]
        public void 空与null安全()
        {
            Assert.Equal("", RemoteText.EncodeForTransfer(""));
            Assert.Null(RemoteText.EncodeForTransfer(null!));
        }

        // ===== ANSI 转义码剥离（错误信息回给 MCP 前须净化） =====

        [Fact]
        public void 剥离SGR着色码()
        {
            // PowerShell 非交互报错实测形态：着色码包裹命令名
            const string raw = "\x1b[31;1mchmod: \x1b[31;1mThe term 'chmod' is not recognized.\x1b[0m";
            Assert.Equal("chmod: The term 'chmod' is not recognized.", RemoteText.StripAnsi(raw));
        }

        [Fact]
        public void 剥离OSC序列含133标记()
        {
            // BEL 收尾与 ESC \ 收尾两种 OSC 终止形态都要覆盖。
            // 注意 C# 的 \x 会贪婪吞 4 个十六进制位，故转义序列必须与后续文本分开拼接
            const string raw = "before" + "\x1b]133;D;0\x07" + "after" + "\x1b]0;title\x1b\\" + "end";
            Assert.Equal("beforeafterend", RemoteText.StripAnsi(raw));
        }

        [Fact]
        public void 剥离光标移动序列()
        {
            const string raw = "line1\x1b[1;1Hline2\x1b[2K\x1b[1Gdone";
            Assert.Equal("line1line2done", RemoteText.StripAnsi(raw));
        }

        [Fact]
        public void 无转义序列时原样返回()
        {
            const string plain = "普通中文与 C:\\路径 保持原样";
            Assert.Equal(plain, RemoteText.StripAnsi(plain));
        }

        [Fact]
        public void 空与null安全剥离()
        {
            Assert.Equal("", RemoteText.StripAnsi(""));
            Assert.Null(RemoteText.StripAnsi(null!));
        }
    }
}
