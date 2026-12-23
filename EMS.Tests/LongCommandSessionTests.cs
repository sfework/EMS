using EMS.Services.Connections;
using Xunit;

namespace EMS.Tests
{
    /// <summary>
    /// 长时命令会话的回溯裁剪测试：捕获器锚点命中时需丢弃已流入会话的历史行，
    /// 且已推进的增量游标不能越界
    /// </summary>
    public class LongCommandSessionTests
    {
        [Fact]
        public void 回退整行后全量输出不含被弃行()
        {
            var s = new LongCommandSession("t");
            s.AppendStdout("keep");
            s.AppendStdout("stale-2");
            s.AppendStdout("stale-3");

            // 丢弃末尾两行，保留最早一行
            s.RollbackStdout(2);

            var snap = s.Snapshot(incremental: false);
            Assert.Equal("keep\n", snap.Stdout);
        }

        [Fact]
        public void 回退一行只去掉末尾行()
        {
            var s = new LongCommandSession("t");
            s.AppendStdout("a");
            s.AppendStdout("b");
            s.AppendStdout("c");

            s.RollbackStdout(1);
            Assert.Equal("a\nb\n", s.Snapshot(incremental: false).Stdout);
        }

        [Fact]
        public void 回退全部行得到空输出()
        {
            var s = new LongCommandSession("t");
            s.AppendStdout("a");
            s.AppendStdout("b");

            s.RollbackStdout(2);
            Assert.Equal("", s.Snapshot(incremental: false).Stdout);
        }

        [Fact]
        public void 回退行数超过已有行数时清空且不越界()
        {
            var s = new LongCommandSession("t");
            s.AppendStdout("a");
            s.RollbackStdout(9);
            Assert.Equal("", s.Snapshot(incremental: false).Stdout);
        }

        [Fact]
        public void 增量游标随回退复位_后续增量不重复不丢行()
        {
            var s = new LongCommandSession("t");
            s.AppendStdout("stale");
            // 读一次把游标推到末尾
            Assert.Equal("stale\n", s.Snapshot(incremental: true).Stdout);

            // 锚点命中：作废 stale，重新流入真实输出
            s.RollbackStdout(1);
            s.AppendStdout("fresh");

            var snap = s.Snapshot(incremental: true);
            Assert.Equal("fresh\n", snap.Stdout);
        }

        [Fact]
        public void 未产生输出时回退无副作用()
        {
            var s = new LongCommandSession("t");
            s.RollbackStdout(3);
            Assert.Equal("", s.Snapshot(incremental: true).Stdout);
        }
    }
}
