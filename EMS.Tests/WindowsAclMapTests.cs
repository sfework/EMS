using EMS.Services.Connections;
using Xunit;

namespace EMS.Tests
{
    /// <summary>
    /// POSIX 八进制权限 → Windows ACL(icacls) 映射测试。
    /// 主体用 well-known SID：owner→OWNER RIGHTS、group→BUILTIN\Users、other→Everyone；
    /// 目录须带 (OI)(CI)；位为 0 的主体转 /remove
    /// </summary>
    public class WindowsAclMapTests
    {
        private static (string[] Grant, string[] Remove) Build(string octal, bool dir = false)
            => WindowsAclMap.Build(octal, dir)!.Value;

        [Fact]
        public void 七五四_三组分别映射()
        {
            var (grant, remove) = Build("755");
            Assert.Contains("*S-1-3-4:(RX,WD,AD,WA)", grant);
            Assert.Contains("*S-1-5-32-545:(RX)", grant);
            Assert.Contains("*S-1-1-0:(RX)", grant);
            Assert.Empty(remove);
        }

        [Fact]
        public void 六四四_不给执行权()
        {
            var (grant, _) = Build("644");
            Assert.Contains("*S-1-3-4:(RD,RA,WD,AD,WA)", grant);
            Assert.Contains("*S-1-5-32-545:(RD,RA)", grant);
            Assert.Contains("*S-1-1-0:(RD,RA)", grant);
        }

        [Fact]
        public void 零位主体转remove()
        {
            var (grant, remove) = Build("700");
            Assert.Contains("*S-1-5-32-545", remove);
            Assert.Contains("*S-1-1-0", remove);
            Assert.DoesNotContain("*S-1-5-32-545", grant);
            Assert.DoesNotContain("*S-1-1-0", grant);
        }

        [Fact]
        public void 目录权限带继承标记()
        {
            var (grant, _) = Build("755", dir: true);
            Assert.Contains("*S-1-3-4:(OI)(CI)(RX,WD,AD,WA)", grant);
            Assert.Contains("*S-1-1-0:(OI)(CI)(RX)", grant);
        }

        [Fact]
        public void 纯执行位也给RX_因icacls无仅执行位()
        {
            var (grant, _) = Build("100");
            Assert.Contains("*S-1-3-4:(RX)", grant);
        }

        [Fact]
        public void owner为0时兜底读权限防自锁()
        {
            // owner 位全 0 会让属主失去改 ACL 的能力，实测需 takeown 才能恢复，故兜底给读
            var (grant, remove) = Build("044");
            Assert.Contains("*S-1-3-4:(RD,RA)", grant);
            Assert.DoesNotContain("*S-1-3-4", remove);
        }

        [Theory]
        [InlineData("0644")] // 4 位：首位 setuid/sticky 忽略
        [InlineData("7555")] // 4 位
        public void 四位权限取后三位(string octal)
        {
            var (grant, _) = Build(octal);
            Assert.Equal(3, grant.Length);
        }

        [Theory]
        [InlineData("")]
        [InlineData("75")]
        [InlineData("888")]
        [InlineData("abc")]
        [InlineData("75x")]
        public void 非法权限返回null(string octal)
            => Assert.Null(WindowsAclMap.Build(octal, false));

        [Fact]
        public void 不产生清除继承参数_避免文件自锁()
        {
            // 实测 /inheritance:r 配合不含 Write DAC 的授权会让文件自锁（icacls 全部拒绝访问）
            var (grant, remove) = Build("700");
            Assert.DoesNotContain("/inheritance:r", string.Join(" ", grant));
            Assert.DoesNotContain("/inheritance:r", string.Join(" ", remove));
        }
    }
}
