using EMS.Services.Connections;
using Xunit;

namespace EMS.Tests
{
    /// <summary>
    /// 交互 Shell 命令捕获器（OSC 133）测试：C/D 标记分段、跨块转义、
    /// 退出码、无结尾换行尾行落账、Windows 回显过滤、SIGINT 噪声
    /// </summary>
    public class ShellCommandCaptureTests
    {
        private const char Esc = '\x1b';
        private const char Bel = '\x07';

        // Linux 会话：注入生效，命令前已见 D;A，执行时发 C，结束发 D;码
        private static ShellCommandCapture LinuxRun(string outputFeed, string code = "0")
        {
            var cap = new ShellCommandCapture(windows: false);
            cap.SetCommand("echo hi");
            // shell 空闲：先有提示符标记（未收集）
            cap.Feed($"{Esc}]133;D;0{Bel}{Esc}]133;A{Bel}[root@host ~]# ");
            // 命令执行：C 标记 → 输出 → 下一个提示符前 D
            cap.Feed($"{Esc}]133;C{Bel}");
            cap.Feed(outputFeed);
            cap.Feed($"{Esc}]133;D;{code}{Bel}{Esc}]133;A{Bel}[root@host ~]# ");
            return cap;
        }

        [Fact]
        public void Linux_按CD分段收集输出与退出码()
        {
            var cap = LinuxRun("hi\r\n");
            Assert.True(cap.Completed);
            Assert.Equal(0, cap.ExitCode);
            Assert.Equal("hi", Assert.Single(cap.Output));
        }

        [Fact]
        public void Linux_命令回显天然在C之前不进输出()
        {
            // 回显行在 C 标记之前到达（readline 回显先于 PS0），天然被 _started 挡住
            var cap = new ShellCommandCapture(windows: false);
            cap.SetCommand("ls");
            cap.Feed($"[root@host ~]# ls\r\n");           // 回显（未 started）
            cap.Feed($"{Esc}]133;C{Bel}");                 // C：开始收集
            cap.Feed("file.txt\r\n");
            cap.Feed($"{Esc}]133;D;0{Bel}");
            Assert.True(cap.Completed);
            Assert.Equal("file.txt", Assert.Single(cap.Output));
        }

        [Fact]
        public void 多行输出顺序保留()
        {
            var cap = LinuxRun("a\r\nb\r\nc\r\n");
            Assert.Equal(["a", "b", "c"], cap.Output);
        }

        [Fact]
        public void 无结尾换行的尾输出在D前落账()
        {
            // 命令输出无结尾换行（如某些程序），挂起行须在 D 标记到达时提交
            var cap = new ShellCommandCapture(windows: false);
            cap.Feed($"{Esc}]133;C{Bel}partial-tail");
            cap.Feed($"{Esc}]133;D;3{Bel}");
            Assert.True(cap.Completed);
            Assert.Equal(3, cap.ExitCode);
            Assert.Equal("partial-tail", Assert.Single(cap.Output));
        }

        [Fact]
        public void C标记跨数据块安全()
        {
            var cap = new ShellCommandCapture(windows: false);
            cap.Feed($"{Esc}]13");          // 半截 OSC
            cap.Feed($"3;C{Bel}out1\r\n");  // 补齐 C
            cap.Feed($"{Esc}]133;D;0{Bel}");
            Assert.True(cap.Completed);
            Assert.Equal("out1", Assert.Single(cap.Output));
        }

        [Fact]
        public void 非133的OSC被忽略()
        {
            // 窗口标题 OSC 0、其他自定义码不得干扰
            var cap = new ShellCommandCapture(windows: false);
            cap.Feed($"{Esc}]0;user@host: ~{Bel}");
            cap.Feed($"{Esc}]633;whatever{Bel}");
            cap.Feed($"{Esc}]133;C{Bel}data\r\n");
            cap.Feed($"{Esc}]133;D;0{Bel}");
            Assert.True(cap.Completed);
            Assert.Equal("data", Assert.Single(cap.Output));
        }

        [Fact]
        public void D无码值按零处理()
        {
            var cap = new ShellCommandCapture(windows: false);
            cap.Feed($"{Esc}]133;C{Bel}x\r\n");
            cap.Feed($"{Esc}]133;D{Bel}");
            Assert.True(cap.Completed);
            Assert.Equal(0, cap.ExitCode);
        }

        [Fact]
        public void 未见到C时D不触发结束()
        {
            // 手工命令/他人命令的 D 标记不得误收尾（Linux 未 started 时忽略 D）
            var cap = new ShellCommandCapture(windows: false);
            cap.Feed($"{Esc}]133;D;0{Bel}");
            Assert.False(cap.Completed);
        }

        [Fact]
        public void 颜色序列剥离后收集可见文本()
        {
            var cap = new ShellCommandCapture(windows: false);
            cap.Feed($"{Esc}]133;C{Bel}");
            cap.Feed($"\x1b[01;34mDesktop\x1b[0m  file.txt\r\n");
            cap.Feed($"{Esc}]133;D;0{Bel}");
            Assert.Equal("Desktop  file.txt", Assert.Single(cap.Output));
        }

        [Fact]
        public void 字符集指定序列吞掉最终字节()
        {
            // ESC ( B / ESC ) 0 等字符集序列共 3 字节：最终字节（B/0/1）不得漏成可见字符
            // （交互式 top 的 ACS 线框序列即此形态）
            var cap = new ShellCommandCapture(windows: false);
            cap.Feed($"{Esc}]133;C{Bel}");
            cap.Feed($"{Esc}(B{Esc})0data\r\n");
            cap.Feed($"{Esc}]133;D;0{Bel}");
            Assert.True(cap.Completed);
            Assert.Equal("data", Assert.Single(cap.Output));
        }

        [Fact]
        public void 进度条CR重画只留最后()
        {
            var cap = new ShellCommandCapture(windows: false);
            cap.Feed($"{Esc}]133;C{Bel}");
            cap.Feed("50%\r100%\r\n");
            cap.Feed($"{Esc}]133;D;0{Bel}");
            Assert.Equal("100%", Assert.Single(cap.Output));
        }

        [Fact]
        public void SIGINT的CaretC回显被忽略()
        {
            // 手工 Ctrl+C：tty 回显 ^C；此后 shell 发 D;130 正常收尾
            var cap = new ShellCommandCapture(windows: false);
            cap.Feed($"{Esc}]133;C{Bel}before\r\n^C\r\n");
            cap.Feed($"{Esc}]133;D;130{Bel}");
            Assert.True(cap.Completed);
            Assert.Equal(130, cap.ExitCode);
            Assert.Equal("before", Assert.Single(cap.Output));
        }

        [Fact]
        public void 粘连在尾行的CaretC被剥离且缩进保留()
        {
            // top 进程表行有前导缩进；中断时 ^C 恰好粘连在无结尾换行的尾行上：
            // 剥离 ^C、保留正文与缩进
            var cap = new ShellCommandCapture(windows: false);
            cap.Feed($"{Esc}]133;C{Bel}header\r\n");
            cap.Feed("  62773 root      20   0       0      0      0 I   0.0   0.0   0:00.00 kworker^C");
            cap.Feed($"{Esc}]133;D;130{Bel}");
            Assert.True(cap.Completed);
            Assert.Equal(130, cap.ExitCode);
            Assert.Equal(2, cap.Output.Count);
            Assert.Equal("  62773 root      20   0       0      0      0 I   0.0   0.0   0:00.00 kworker", cap.Output[1]);
        }

        [Fact]
        public void Abort保留已捕获部分()
        {
            var cap = new ShellCommandCapture(windows: false);
            cap.Feed($"{Esc}]133;C{Bel}line-1\r\n");
            cap.Abort();
            Assert.True(cap.Completed);
            Assert.Null(cap.ExitCode);
            Assert.Equal("line-1", Assert.Single(cap.Output));
        }

        [Fact]
        public void 逐行回调实时触发()
        {
            var cap = new ShellCommandCapture(windows: false);
            var seen = new List<string>();
            cap.OnLine = seen.Add;
            cap.Feed($"{Esc}]133;C{Bel}");
            cap.Feed("A\r\nB\r\n");
            cap.Feed($"{Esc}]133;D;0{Bel}");
            Assert.Equal(["A", "B"], seen);
        }

        // ===== Windows 模式：挂载即收集 + 回显过滤 =====

        [Fact]
        public void Windows_命令回显与提示符行被过滤()
        {
            var cap = new ShellCommandCapture(windows: true);
            cap.SetCommand("echo WB1");
            cap.Feed("PS C:\\Users\\Administrator> echo WB1\r\n");  // 命令回显（学前缀）
            cap.Feed("WB1\r\n");                                     // 真实输出
            cap.Feed("PS C:\\Users\\Administrator> \r\n");           // 提示符重画
            cap.Feed($"{Esc}]133;D;0{Bel}");
            Assert.True(cap.Completed);
            Assert.Equal("WB1", Assert.Single(cap.Output));
        }

        [Fact]
        public void Windows_长命令折行碎片全部剔除()
        {
            var longCmd = "1..20 | ForEach-Object { Write-Output \"tick $_\"; Start-Sleep -Milliseconds 1500 }";
            var cap = new ShellCommandCapture(windows: true);
            cap.SetCommand(longCmd);
            cap.Feed($"PS C:\\Users\\Administrator> 1..20 | ForEach-Object {{ Write-Output \"tick $_\";\r\n");
            cap.Feed(" Start-Sleep -Milliseconds 1500 }\r\n");
            cap.Feed(";\r\n>>\r\n");
            cap.Feed("tick 1\r\ntick 2\r\n");
            cap.Feed($"{Esc}]133;D;1{Bel}");
            Assert.True(cap.Completed);
            Assert.Equal(1, cap.ExitCode);
            Assert.Equal(["tick 1", "tick 2"], cap.Output);
        }

        [Fact]
        public void Windows_真实输出含语法字符但非命令子串不误杀()
        {
            // 输出恰含管道符等语法字符，但不是命令的子串 → 保留
            var cap = new ShellCommandCapture(windows: true);
            cap.SetCommand("dir | sort");
            cap.Feed("PS> dir | sort\r\n");
            cap.Feed("a | b | c\r\n");   // 真实输出（含 | 但不是命令子串）
            cap.Feed($"{Esc}]133;D;0{Bel}");
            Assert.Equal("a | b | c", Assert.Single(cap.Output));
        }

        [Fact]
        public void Windows_错误信息引用命令原文的行不误杀()
        {
            // PowerShell 报错会把命令原文回显在 "+ <命令>" 行里（前缀是 + 非提示符），
            // 折行首段探针必须要求前缀呈提示符形态，否则真实错误输出被误杀
            var cap = new ShellCommandCapture(windows: true);
            cap.SetCommand("Get-ChildItem C:\\nonexistent-xyz-very-long-path");
            cap.Feed("PS C:\\> Get-ChildItem C:\\nonexistent-xyz-very-long-path\r\n"); // 命令回显
            cap.Feed("Get-ChildItem : 找不到路径\r\n");                                  // 错误首行
            cap.Feed("+ Get-ChildItem C:\\nonexistent-xyz-very-long-path\r\n");          // 错误引用命令行
            cap.Feed("    + CategoryInfo : ObjectNotFound\r\n");
            cap.Feed($"{Esc}]133;D;1{Bel}");
            // 命令回显行被过滤，其余 3 行错误输出全部保留
            Assert.Equal(3, cap.Output.Count);
            Assert.Contains("+ Get-ChildItem C:\\nonexistent-xyz-very-long-path", cap.Output);
        }

        [Fact]
        public void Windows_PS退出码False映射为1()
        {
            // PS prompt 里 $? 布尔转码：False → D;1
            var cap = new ShellCommandCapture(windows: true);
            cap.Feed("out\r\n");
            cap.Feed($"{Esc}]133;D;1{Bel}");
            Assert.Equal(1, cap.ExitCode);
        }

        // ===== conpty 重绘：CSI 光标序列行边界 + 回显碎片 =====

        [Fact]
        public void CSI光标上移序列视作行边界不粘连()
        {
            // conpty 重画用 ESC[1;1H / ESC[A 移动光标而非换行：相邻输出须各自成行，
            // 否则 whoami 结果与下一行表头粘成一行（实测 administratorPath 粘连形态）
            var cap = new ShellCommandCapture(windows: true);
            cap.SetCommand("whoami");
            cap.Feed("PS> whoami\r\n");
            cap.Feed("host\\admin");
            cap.Feed($"{Esc}[1;1H");   // 光标回左上角：上句须先落账
            cap.Feed("NextLine\r\n");
            cap.Feed($"{Esc}]133;D;0{Bel}");
            Assert.Equal(["host\\admin", "NextLine"], cap.Output);
        }

        [Fact]
        public void CSI清行序列等同回到行首覆盖()
        {
            // ESC[2K 清整行后重写：进度条形态，只留最后内容
            var cap = new ShellCommandCapture(windows: true);
            cap.SetCommand("x");
            cap.Feed($"{Esc}[2K50%{Esc}[1G{Esc}[2K100%\r\n");
            cap.Feed($"{Esc}]133;D;0{Bel}");
            Assert.Equal("100%", Assert.Single(cap.Output));
        }

        [Fact]
        public void 回显重绘碎片行被过滤()
        {
            // conpty 把半截回显与完整回显合并成一行（实测形态）：
            // `echo "PROBE_OK"; who` + `echo "PROBE_OK"; whoami; pwd` 拼成一行，
            // 前缀尾段确系命令子串 → 判回显碎片；真实输出行不受影响
            var cmd = "echo \"A\"; whoami; pwd";
            var cap = new ShellCommandCapture(windows: true);
            cap.SetCommand(cmd);
            cap.Feed($"PS> {cmd}\r\n");
            cap.Feed($"echo \"A\"; who{cmd}\r\n");   // 半截回显 + 完整回显的重绘合并行
            cap.Feed("A\r\n");
            cap.Feed($"{Esc}]133;D;0{Bel}");
            Assert.Equal("A", Assert.Single(cap.Output));
        }

        [Fact]
        public void 清行重绘的无提示符半截回显被过滤()
        {
            // 实测形态：conpty 清行重绘把提示符擦掉，半截回显独占一行且恰为命令严格前缀
            // （`echo INTEGRATION_CH` ⊂ `echo INTEGRATION_CHECK`）→ 判回显碎片；
            // 真实输出 `INTEGRATION_CHECK` 不是命令前缀，不受影响
            var cmd = "echo INTEGRATION_CHECK";
            var cap = new ShellCommandCapture(windows: true);
            cap.SetCommand(cmd);
            cap.Feed($"PS C:\\> {cmd}\r\n");          // 完整回显（学习提示符）
            cap.Feed("echo INTEGRATION_CH\r\n");      // 清行重绘的半截回显碎片
            cap.Feed("INTEGRATION_CHECK\r\n");        // 真实输出
            cap.Feed($"{Esc}]133;D;0{Bel}");
            Assert.Equal("INTEGRATION_CHECK", Assert.Single(cap.Output));
        }

        // ===== Windows 锚点模式：屏蔽 conpty 重绘的 scrollback 历史 =====

        [Fact]
        public void 锚点模式丢弃重绘历史只留真回显之后的输出()
        {
            // 实测形态：conpty 在提交新命令前把 scrollback 整屏重绘一遍，
            // 历史里的输出行既非当前命令回显也无已学提示符，"挂载即收集"会全部吞下。
            // 锚点模式在命中本命令回显时作废此前收集 → 只留真回显之后的输出
            var cap = new ShellCommandCapture(windows: true, anchored: true);
            cap.SetCommand("echo NEW");
            cap.Feed("PS C:\\> echo OLD\r\n");   // 历史回显
            cap.Feed("OLD-OUTPUT\r\n");          // 历史输出（串扰元凶）
            cap.Feed("PS C:\\> echo NEW\r\n");   // 本次回显：锚点命中 → 作废上面两行
            cap.Feed("NEW\r\n");
            cap.Feed($"{Esc}]133;D;0{Bel}");
            Assert.Equal("NEW", Assert.Single(cap.Output));
        }

        [Fact]
        public void 锚点模式重复执行同一命令时最后一次锚点胜出()
        {
            // 历史里含同一命令的旧回显（用户刚跑过）：逐次重置，真回显是流中最后一份，
            // 故最终只保留真回显之后的输出
            var cap = new ShellCommandCapture(windows: true, anchored: true);
            cap.SetCommand("echo SAME");
            cap.Feed("PS C:\\> echo SAME\r\n");  // 历史里的同名回显
            cap.Feed("STALE-1\r\n");
            cap.Feed("PS C:\\> echo SAME\r\n");  // 又一份历史回显
            cap.Feed("STALE-2\r\n");
            cap.Feed("PS C:\\> echo SAME\r\n");  // 真回显
            cap.Feed("FRESH\r\n");
            cap.Feed($"{Esc}]133;D;0{Bel}");
            Assert.Equal("FRESH", Assert.Single(cap.Output));
        }

        [Fact]
        public void 锚点重置同步通知逐行回调方截断()
        {
            // 长时命令逐行流入会话，锚点命中时须回调告知丢弃行数，否则历史已进会话无法回退
            var cap = new ShellCommandCapture(windows: true, anchored: true);
            var seen = new List<string>();
            var rolled = 0;
            cap.OnLine = seen.Add;
            cap.OnReset = n => { rolled += n; for (var i = 0; i < n; i++) seen.RemoveAt(seen.Count - 1); };
            cap.SetCommand("dir");
            cap.Feed("PS C:\\> dir\r\n");
            cap.Feed("stale.txt\r\n");
            cap.Feed("PS C:\\> dir\r\n");
            cap.Feed("fresh.txt\r\n");
            cap.Feed($"{Esc}]133;D;0{Bel}");
            Assert.Equal(1, rolled);
            Assert.Equal("fresh.txt", Assert.Single(seen));
        }

        [Fact]
        public void 折行长命令以首段回显为锚点()
        {
            // 长命令被 conpty 折行，首段行 = 提示符 + 命令前缀（整命令 EndsWith 不命中），
            // 锚点须同样命中，否则历史无法剔除
            var longCmd = "Get-ChildItem -Recurse C:\\Users\\Administrator\\source\\repos\\some\\deep\\path | Measure-Object";
            var cap = new ShellCommandCapture(windows: true, anchored: true);
            cap.SetCommand(longCmd);
            cap.Feed("PS C:\\> Get-Process\r\n");     // 历史回显（不同命令）
            cap.Feed("history-noise\r\n");            // 历史输出
            cap.Feed($"PS C:\\> {longCmd[..40]}\r\n"); // 本次回显折行首段 → 锚点
            cap.Feed("Count : 12\r\n");
            cap.Feed($"{Esc}]133;D;0{Bel}");
            Assert.Equal("Count : 12", Assert.Single(cap.Output));
        }

        [Fact]
        public void 回显始终未出现时保留输出不比关闭锚点更差()
        {
            // 回显被 conpty 吞掉（锚点永不命中）：退回原行为，真实输出不得丢失
            var cap = new ShellCommandCapture(windows: true, anchored: true);
            cap.SetCommand("silent-cmd");
            cap.Feed("real-output\r\n");
            cap.Feed($"{Esc}]133;D;0{Bel}");
            Assert.Equal("real-output", Assert.Single(cap.Output));
        }

        [Fact]
        public void 执行中途重绘历史时锚点仍生效并自洽去重()
        {
            // 实测形态（长命令回归暴露）：conpty 重绘不一定在提交瞬间，可能在命令执行
            // 十几秒后才整屏回放。回放按时间顺序 = 历史块 + 本命令回显 + 本命令已产生的输出，
            // 故命中回显后重置，重放的输出正好补回，结果自洽无重复
            var cmd = "for($i=1;$i -le 4;$i++){ \"STAGE-$i\"; Start-Sleep 2 }; DONE";
            var cap = new ShellCommandCapture(windows: true, anchored: true);
            cap.SetCommand(cmd);
            cap.Feed("PS C:\\> echo OLD\r\n");
            cap.Feed("OLD-OUT\r\n");
            cap.Feed($"PS C:\\> {cmd[..20]}\r\n");   // 提交时回显（折行首段）→ 锚点
            cap.Feed("STAGE-1\r\nSTAGE-2\r\n");
            // 执行中途整屏重绘：历史块 + 本命令回显 + 已产生输出
            cap.Feed("STALE-HIST-1\r\nSTALE-HIST-2\r\n");
            cap.Feed($"PS C:\\> {cmd[..20]}\r\n");   // 回放中的本命令回显 → 再次锚点
            cap.Feed("STAGE-1\r\nSTAGE-2\r\n");
            cap.Feed("STAGE-3\r\nSTAGE-4\r\nDONE\r\n");
            cap.Feed($"{Esc}]133;D;0{Bel}");
            Assert.Equal(["STAGE-1", "STAGE-2", "STAGE-3", "STAGE-4", "DONE"], cap.Output);
        }

        [Fact]
        public void 锚点重置次数受限防止输出被反复清空()
        {
            // 真实输出里出现形如回显的行时，重置次数用尽后不再作废，保住已收集内容
            var cap = new ShellCommandCapture(windows: true, anchored: true);
            cap.SetCommand("x");
            cap.Feed("PS C:\\> x\r\n");
            cap.Feed("kept-1\r\n");
            for (var i = 0; i < 70; i++) cap.Feed("PS C:\\> x\r\n");  // 远超上限地反复命中
            cap.Feed("kept-2\r\n");
            cap.Feed($"{Esc}]133;D;0{Bel}");
            Assert.Contains("kept-2", cap.Output);
        }

        [Fact]
        public void 非Windows模式忽略锚点参数()
        {
            // Linux 有 133;C 标记按段收集，锚点不参与（否则历史回显会干扰起点判定）
            var cap = new ShellCommandCapture(windows: false, anchored: true);
            cap.SetCommand("echo hi");
            cap.Feed($"{Esc}]133;C{Bel}hi\r\n");
            cap.Feed($"{Esc}]133;D;0{Bel}");
            Assert.True(cap.Completed);
            Assert.Equal("hi", Assert.Single(cap.Output));
        }

        // ===== 退化模式静默收尾（无 D 标记兜底） =====

        [Fact]
        public void 静默收尾需回显加提示符复现双证据()
        {
            var cap = new ShellCommandCapture(windows: true);
            cap.SetCommand("Start-Sleep 30");
            // 仅有回显、命令安静运行中：不得判完成（防误杀 sleep/编译等无输出命令）
            cap.Feed("PS C:\\> Start-Sleep 30\r\n");
            Assert.False(cap.IsIdleCompleted(0));
            // 输出 + 裸提示符复现：双证据齐备，静默即判完成
            cap.Feed("done-stuff\r\n");
            cap.Feed("PS C:\\> \r\n");
            Assert.True(cap.IsIdleCompleted(0));
        }

        [Fact]
        public void 静默收尾认挂起未换行的提示符()
        {
            // 提示符打印后无换行（等待输入态，留在挂起行）：同样算提示符复现
            var cap = new ShellCommandCapture(windows: true);
            cap.SetCommand("dir");
            cap.Feed("PS C:\\> dir\r\n");
            cap.Feed("a.txt\r\n");
            cap.Feed("PS C:\\> ");
            Assert.True(cap.IsIdleCompleted(0));
        }

        [Fact]
        public void 无回显时静默不判完成()
        {
            // 命令尚未被 shell 接收（无回显）：即便静默也不得判完成
            var cap = new ShellCommandCapture(windows: true);
            cap.SetCommand("dir");
            Assert.False(cap.IsIdleCompleted(0));
        }

        [Fact]
        public void 提示符形态行不误判为完成证据()
        {
            // >> 续行提示不是提示符复现证据；输出行以 > 收束（重定向回显类）不算裸提示符
            var cap = new ShellCommandCapture(windows: true);
            cap.SetCommand("cmd");
            cap.Feed("PS> cmd\r\n");
            cap.Feed(">>\r\n");
            Assert.False(cap.IsIdleCompleted(0));
        }

        // ===== 标记分段模式（Linux，集成已就绪）的 D 缺席兜底 =====
        // 钩子只生效一半（如 zsh 不执行 PROMPT_COMMAND）时，C 到得、D 到不了：
        // 若无兜底，捕获器会永久占用 pty 槽，表现为"终端正常、MCP 全报 Shell 被占用"

        [Fact]
        public void 标记分段模式见A标记后静默可判完成()
        {
            var cap = new ShellCommandCapture(windows: false);
            cap.SetCommand("ls");
            cap.Feed($"{Esc}]133;C{Bel}file.txt\r\n");
            // 只回到提示符（A），没有 D：静默即判完成
            cap.Feed($"{Esc}]133;A{Bel}[root@host ~]# ");
            Assert.True(cap.PromptReturned);
            Assert.True(cap.IsIdleCompleted(0));
            Assert.False(cap.Completed); // 判完成由上层收尾，捕获器自身不结束
        }

        [Fact]
        public void 标记分段模式无A标记时静默不判完成()
        {
            // 命令仍在安静运行（已见 C、无提示符复现）：不得误判结束
            var cap = new ShellCommandCapture(windows: false);
            cap.SetCommand("sleep 60");
            cap.Feed($"{Esc}]133;C{Bel}");
            Assert.False(cap.PromptReturned);
            Assert.False(cap.IsIdleCompleted(0));
        }

        [Fact]
        public void 本命令之前的A标记不算提示符证据()
        {
            // 上一条命令的收尾 A 先于本命令 C 到达：不能作为本命令已回提示符的依据
            var cap = new ShellCommandCapture(windows: false);
            cap.SetCommand("ls");
            cap.Feed($"{Esc}]133;A{Bel}[root@host ~]# ");
            Assert.False(cap.PromptReturned);
            Assert.False(cap.IsIdleCompleted(0));
        }

        [Fact]
        public void 标记分段模式形似提示符的输出行不算证据()
        {
            // 无回显过滤也就没学到提示符前缀：以 > 收束的普通输出行不得当成提示符复现
            var cap = new ShellCommandCapture(windows: false);
            cap.SetCommand("cat a.txt");
            cap.Feed($"{Esc}]133;C{Bel}some->\r\n");
            Assert.False(cap.PromptReturned);
            Assert.False(cap.IsIdleCompleted(0));
        }

        [Fact]
        public void 未见C时SawStartMarker为false()
        {
            // 上层据此识别"钩子只生效一半"并降级；退化/Windows 模式挂载即收集，不算见过 C
            var linux = new ShellCommandCapture(windows: false);
            linux.Feed($"{Esc}]133;A{Bel}");
            Assert.False(linux.SawStartMarker);

            var win = new ShellCommandCapture(windows: true);
            Assert.False(win.SawStartMarker);
            win.Feed($"{Esc}]133;C{Bel}");
            Assert.True(win.SawStartMarker);
        }
    }
}
