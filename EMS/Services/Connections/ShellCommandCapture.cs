using System.Text;

namespace EMS.Services.Connections
{
    /// <summary>
    /// 交互 Shell 命令捕获器（OSC 133 shell integration 版）：
    /// 远端 shell 经一次性注入的集成脚本，在关键节点发出 OSC 133 语义标记——
    ///   133;C        命令开始输出（bash PS0，回显之后、输出之前）
    ///   133;D;&lt;码&gt;   命令结束并携带退出码（PROMPT_COMMAND / prompt 函数）
    ///   133;A        提示符开始
    /// OSC 序列被终端仿真器消费、不渲染，终端观感与手工输入完全一致（无包装、无哨兵行）。
    /// Linux 从 C 标记起收集（命令回显天然在 C 之前，无需过滤）；
    /// Windows PS 5.1 无 PS0，从挂载时即收集，用回显过滤剔除命令行及其折行碎片。
    /// 集成未就绪时，上层会以内联 133;D 标记包装命令，捕获器按 Windows 退化模式收集。
    /// conpty 重画常以光标移动序列（CSI A/B/H/G/K）替代换行：捕获器将其视作行边界
    /// 或覆盖起点，避免相邻输出粘连；集成未就绪时上层以内联 D 标记保证命令边界可判。
    /// 命令由上层信号量串行化，同一时刻至多一个捕获器活跃。
    /// <para>
    /// Windows 锚点模式（anchored）：Windows OpenSSH 的 conpty 在提交新命令时会把 scrollback
    /// 历史整屏重绘一遍，"挂载即收集"会把这段历史全部吞进本次输出（实测清屏后串扰立即消失，
    /// 即此因）。PowerShell 无 PS0 可用（实测 pwsh 7.7 以脚本块/字符串赋值 PS0 均不触发，
    /// 故无 133;C 标记可依据），改以"本命令的回显行"作锚点：命中即作废此前已收集的行并重新
    /// 起算。历史重绘与真回显挤在同一次突发输出里，且真回显是流中最后一份本命令回显，
    /// 故"最后一次锚点胜出"能锁定真回显位置；重置受次数与时间窗双重限制，回显始终未出现时
    /// 保留原样收集，退化到与关闭锚点等价，不会比现状更差。
    /// </para>
    /// </summary>
    public sealed class ShellCommandCapture
    {
        // 转义状态机：0 可见字符 1 刚收到 ESC 2 CSI 参数中 3 OSC 体中 4 OSC 后收到 ESC
        private int _esc;
        private readonly StringBuilder _osc = new();
        private readonly StringBuilder _csi = new();
        private readonly StringBuilder _line = new();
        private readonly List<string> _output = [];

        // 退化模式（无 133;D 标记）静默收尾依据：最后一段流活动的时间戳 + 两个证据——
        // 命令回显已被过滤（_echoSeen：shell 已接收命令）且回显之后再次出现裸提示符行
        // （_barePromptSeen：shell 已回到提示符）。两者齐备才允许静默判结束，
        // 防止把"命令正在安静运行（如 Start-Sleep 30 无输出）"误判为已结束
        private long _lastActivityMs;
        private bool _echoSeen;
        private bool _barePromptSeen;

        private bool _crPending;
        private bool _started;          // C 标记分段模式：命中 133;C 后开始收集；退化模式挂载即收集
        private bool _startMarkerSeen;  // 本命令确已命中 133;C（与"是否正在收集"区分：退化模式挂载即收集）
        private string? _promptPrefix;  // 退化模式：从命令回显学到的提示符前缀
        private readonly bool _windows; // 退化模式（Windows 或集成未就绪）：无 C 标记，全程收集 + 回显过滤

        // 锚点模式（Windows）：本命令回显行到达即作废此前收集，屏蔽 conpty 重绘的 scrollback 历史
        private readonly bool _anchored;
        // 锚点判定中间标志：本行是否命中"本命令的回显"。不复用 _echoSeen 是因为它一旦置位
        // 就不再复位，无法表达"本行是不是回显"
        private bool _anchorHit;
        // 锚点重置次数上限：真实输出中若出现形如回显的行，反复重置会把输出清空，故设上限。
        // 不设时间窗：conpty 重绘会在长命令执行中途随机发生（实测延迟可达十几秒），
        // 而 scrollback 按时间顺序回放，本命令回显必是回放中最后一份，故任何时刻命中都应
        // 重置——重置后重放的正是真实输出的忠实复刻，结果自洽。上限取高值以容纳长命令的
        // 多次重绘，同时仍能兜住"输出行恰好形如回显"导致清空全部输出的异常情形
        private int _anchorResets;
        private const int AnchorResetLimit = 64;

        public int? ExitCode { get; private set; }
        public bool Completed { get; private set; }
        public IReadOnlyList<string> Output => _output;

        /// <summary>逐行回调（长时命令用：输出到达即流入会话）</summary>
        public Action<string>? OnLine { get; set; }

        /// <summary>
        /// 已收集内容作废回调（锚点误命中在 conpty 重绘的历史回显上时触发，
        /// 参数为需丢弃的行数）。逐行回调方据此截断已投递的输出
        /// </summary>
        public Action<int>? OnReset { get; set; }

        /// <summary>
        /// 判完成（D 标记缺席时的兜底，上层轮询调用）：命令已被 shell 接收
        /// （回显已过滤，或已见 C 标记）+ 静默超过阈值 + 命令之后再次出现提示符。
        /// 三者齐备才认结束，安静运行中的长命令（无提示符复现）不会误判。
        /// 证据强度按模式区分：标记分段模式没有回显过滤（_echoSeen 恒为 false），
        /// 以"已见 C"为命令已接收的依据，且只认 A 标记这一硬证据——"挂起行形似提示符"
        /// 缺了前缀学习并不可靠，窄终端折行的普通输出可能被当成提示符；
        /// 退化/Windows 模式沿用"回显 + 裸提示符行/挂起提示符"双证据
        /// </summary>
        public bool IsIdleCompleted(int idleMs = 2000)
        {
            if (_windows)
            {
                if (!_echoSeen) return false;
                if (IdleElapsedMs() < idleMs) return false;
                return _barePromptSeen || PendingIsPromptLike();
            }
            if (!_startMarkerSeen) return false;
            return IdleElapsedMs() >= idleMs && _barePromptSeen;
        }

        /// <summary>
        /// 命令之后是否已出现"shell 回到提示符"的证据（A 标记 / 裸提示符复现）。
        /// 上层据此在标记丢失时兜底收尾，避免捕获器永久占用 pty 槽
        /// </summary>
        public bool PromptReturned => _barePromptSeen;

        /// <summary>
        /// 本命令是否已见 133;C（起始标记）。上层据此判断"钩子只生效一半"
        /// （如 zsh 不执行 PROMPT_COMMAND 却因其他来源出现 A 标记）并回退到退化模式。
        /// 不复用 <c>_started</c>：退化/Windows 模式挂载即置位，它表达的是"正在收集"
        /// </summary>
        public bool SawStartMarker => _startMarkerSeen;

        /// <summary>占槽起始时刻（Environment.TickCount64），供上层诊断"被谁占了多久"</summary>
        public long AttachedAtMs { get; set; }

        /// <summary>
        /// 关联的长时命令会话 ID（短命令为 null）。诊断时据此报出可释放的目标
        /// </summary>
        public string? SessionId { get; set; }

        /// <summary>本捕获器登记的命令原文（占槽诊断用）</summary>
        public string? Command => _command;

        /// <summary>
        /// 提示符行判定：短行、非 ">>" 续行、以 &gt; # $ % 收束，且不是命令回显本身。
        /// 已学到提示符前缀时要求"前缀后无正文"；前缀失效（cd 换目录）时退而要求
        /// 行短且不含 '&lt;'（排除 HTML/标签类以 '&gt;' 结尾的真实输出）
        /// </summary>
        private bool IsBarePromptLine(string trimmed)
        {
            if (trimmed.Length == 0 || trimmed.Length > 80) return false;
            if (trimmed.StartsWith(">>", StringComparison.Ordinal)) return false;
            if (trimmed[^1] is not ('>' or '#' or '$' or '%')) return false;
            if (_command != null && trimmed.EndsWith(_command, StringComparison.Ordinal)) return false;
            if (_promptPrefix != null)
            {
                if (trimmed.StartsWith(_promptPrefix, StringComparison.Ordinal))
                    return trimmed.Length <= _promptPrefix.Length + 1;
            }
            return trimmed.Length <= 30 && trimmed.IndexOf('<') < 0;
        }

        private bool PendingIsPromptLike()
        {
            if (_line.Length == 0) return false;
            return IsBarePromptLine(_line.ToString().TrimEnd());
        }

        /// <summary>距最后一段流活动的毫秒数（挂载即计时）</summary>
        public int IdleElapsedMs() => (int)Math.Max(0, Environment.TickCount64 - _lastActivityMs);

        /// <summary>完成事件（命中 133;D 或 Abort）</summary>
        public event Action<ShellCommandCapture>? CompletedEvent;

        /// <param name="windows">true=Windows PowerShell（无 C 标记，启用回显过滤）</param>
        /// <param name="anchored">
        /// true=Windows 锚点模式：本命令回显行到达时作废此前已收集的行并重新起算，
        /// 以此屏蔽 conpty 在提交新命令前重绘的 scrollback 历史（实测 pwsh 无 PS0 可用，
        /// 无 133;C 标记可依据）。仅对 Windows 有意义，非 Windows 传入时忽略
        /// （Linux 有 133;C，天然按段收集）。回显始终未出现时保留原样收集，不比关闭更差。
        /// </param>
        public ShellCommandCapture(bool windows, bool anchored = false)
        {
            _windows = windows;
            _anchored = windows && anchored;
            _started = windows;
            _lastActivityMs = Environment.TickCount64;
        }

        /// <summary>登记命令文本（回显过滤需要）</summary>
        public void SetCommand(string command) => _command = command.Trim();
        private string? _command;

        /// <summary>喂入一段已解码的共享流文本（可能含任意转义序列，可跨块）</summary>
        public void Feed(string decoded)
        {
            if (Completed) return;
            if (decoded.Length > 0) _lastActivityMs = Environment.TickCount64;
            foreach (var c in decoded)
            {
                // ESC 入口：正常态收到 ESC 进入转义状态
                if (_esc == 0 && c == '\x1b')
                {
                    _esc = 1;
                    continue;
                }

                switch (_esc)
                {
                    case 1: // ESC 之后
                        if (c == '[') { _esc = 2; continue; }
                        if (c == ']') { _osc.Clear(); _esc = 3; continue; }
                        // 字符集指定（ESC ( B / ESC ) 0 等）：还须吞掉一个最终字节，
                        // 否则 B/0/1 漏成可见字符（交互式 top 的 ACS 序列即此形态）
                        if (c is '(' or ')' or '*' or '+' or '#') { _esc = 5; continue; }
                        _esc = 0; // 单字符转义（含 ESC \ 即 ST、ESC 7/8 等）
                        continue;
                    case 5: // 字符集指定的最终字节
                        _esc = 0;
                        continue;
                    case 2: // CSI：累积参数直到最终字节 @-~
                        if (c >= '@' && c <= '~')
                        {
                            HandleCsi(_csi.ToString(), c);
                            _csi.Clear();
                            _esc = 0;
                        }
                        else _csi.Append(c);
                        continue;
                    case 3: // OSC：直到 BEL；ESC 转 ST；非法裸换行终止序列
                        if (c == '\x07') { FlushOsc(); _esc = 0; continue; }
                        if (c == '\x1b') { _esc = 4; continue; }
                        if (c is '\r' or '\n') { FlushOsc(); _esc = 0; break; } // 换行照常处理
                        _osc.Append(c);
                        continue;
                    case 4: // OSC 内 ESC（等 ST 的 '\'，任何字符都结束转义）
                        FlushOsc();
                        _esc = 0;
                        if (c is '\r' or '\n') break;
                        continue;
                }

                if (c == '\r')
                {
                    // 终端语义：回行首、后续可见字符覆盖当前行（不提交，shell 重画不产生幻影行）
                    _crPending = true;
                    continue;
                }
                if (c == '\n')
                {
                    CommitLine();
                    _crPending = false;
                    continue;
                }

                if (c == '\b')
                {
                    if (_crPending)
                    {
                        _line.Clear();
                        _crPending = false;
                    }
                    if (_line.Length > 0) _line.Length--;
                    continue;
                }
                if (c >= ' ')
                {
                    if (_crPending)
                    {
                        _line.Clear(); // \r 后首个可见字符：从行首覆盖
                        _crPending = false;
                    }
                    _line.Append(c);
                }
            }
        }

        /// <summary>
        /// CSI 最终字节处理：conpty 重画常用光标移动序列替代换行，须据此断行，
        /// 否则相邻输出粘连（如 whoami 结果与 pwd 表头拼成一行）。
        ///   A/B/d/H/f  跨行移动 → 提交当前挂起行（行边界）
        ///   G / 省参    列绝对（目标列 1）→ 等同 CR 覆盖
        ///   2K          清整行 → 清空挂起行并从行首覆盖
        ///   J           清屏区（整屏重画前）→ 提交当前行
        /// 其余（SGR m、光标保存/恢复等）不影响可见文本，忽略
        /// </summary>
        private void HandleCsi(string ps, char fin)
        {
            switch (fin)
            {
                case 'A': // 光标上移
                case 'B': // 光标下移
                case 'd': // 行绝对定位
                case 'H': // 光标定位（row;col）
                case 'f': // 光标定位（同 H）
                    CommitLine();
                    _crPending = false;
                    return;
                case 'G': // 列绝对：目标列 1（或省参）等同回到行首覆盖
                    if (ps.Length == 0 || ps == "1") _crPending = true;
                    return;
                case 'K': // 行内清除：2=整行 → 清空并从行首覆盖
                    if (ps == "2" || ps == "?2")
                    {
                        _line.Clear();
                        _crPending = true;
                    }
                    return;
                case 'J': // 屏幕区清除：整屏重画边界，先落账当前行
                    CommitLine();
                    _crPending = false;
                    return;
            }
        }

        /// <summary>处理一条完整 OSC 序列体：识别 133 语义标记，其余（窗口标题等）丢弃</summary>
        private void FlushOsc()
        {
            var body = _osc.ToString();
            _osc.Clear();
            if (Completed || body.Length == 0) return;

            if (body.StartsWith("133;", StringComparison.Ordinal))
            {
                var payload = body.Substring(4);

                if (payload == "C")
                {
                    // 命令开始输出：Linux 从此收集（此前的回显行天然被跳过）。
                    // 清空挂起行：C 之前残留的是提示符片段，不能混入首行输出
                    _line.Clear();
                    _started = true;
                    _startMarkerSeen = true;
                    return;
                }
                if (payload.StartsWith("D", StringComparison.Ordinal))
                {
                    // 仅当已见到 C（Linux）或本就处于收集态（Windows）才认账；
                    // 否则是并发窗口里他人/手工命令的 D，忽略
                    if (!_started) return;

                    // 命令输出无结尾换行时，挂起行是最后一行输出，先落账
                    if (payload.Length > 2 && payload[1] == ';' &&
                        int.TryParse(payload.Substring(2), out var n))
                    {
                        ExitCode = n;
                    }
                    else
                    {
                        ExitCode = 0;
                    }
                    CommitPendingLine();
                    Finish();
                }
                // 133;A：提示符边界。正常路径由 D 收尾无需处理；D 缺席时（钩子只生效一半、
                // 或标记被折行拆断）它是"shell 已回到提示符"的唯一硬证据，供上层静默兜底收尾。
                // 须是本命令之后的提示符才算数：退化/Windows 模式以"本命令回显已见"为界，
                // 标记分段模式以"本命令 C 已见"为界（Windows 捕获器挂载即 _started，
                // 若只认 _started 会把上一条命令的收尾 A 误当成本命令的提示符证据）
                if (payload == "A" && (_echoSeen || (!_windows && _started))) _barePromptSeen = true;
            }
        }

        /// <summary>
        /// 行落账（提交行与挂起行共用）：噪声过滤、锚点重置、原行缩进保留
        /// </summary>
        private void EmitLine(string raw)
        {
            if (Completed) return;
            if (!TryCleanLine(raw.Trim(), out var key)) return;

            if (_windows)
            {
                // IsEchoNoise 顺带置 _anchorHit：本行是否形如"本命令的回显"
                var noise = IsEchoNoise(key);

                // 锚点命中：此前收到的都是 conpty 重绘的历史（含历史回显与历史输出），
                // 整体作废并从本次回显重新起算。conpty 在提交新命令时一次性重放历史，
                // 真回显紧随其后且是流中最后一份本命令回显，故"最后一次锚点胜出"能锁定真回显；
                // 时间与次数双窗防止后续输出被误判回显而清空
                if (_anchored && _anchorHit && AnchorResetAllowed()) ResetCollected();

                if (noise) return;
            }
            else if (!_started) return;

            // 原行尾粘连 ^C 时仅剥尾（保留行首缩进）
            var final = raw.EndsWith("^C", StringComparison.Ordinal) && raw.Trim() != "^C"
                ? raw.Substring(0, raw.Length - 2).TrimEnd()
                : raw;
            _output.Add(final);
            OnLine?.Invoke(final);
        }

        /// <summary>
        /// 作废已收集内容并从本次回显重新起算。可重复触发（"最后一次锚点胜出"）：
        /// <summary>
        /// 作废已收集内容并从本次回显重新起算。可重复触发（"最后一次锚点胜出"）：
        /// conpty 重绘按时间顺序回放 scrollback，本命令回显必是回放中最后一份，
        /// 回放其后紧跟的正是本命令已产生的输出，故重置后重新收集即得到正确内容（自洽去重）。
        /// 误重置的代价是丢一段输出，漏重置的代价是整段历史混入，故取前者；次数设限
        /// 兜住"输出行恰好形如回显"导致反复清空的异常情形
        /// </summary>
        private void ResetCollected()
        {
            _anchorResets++;
            if (_output.Count > 0) OnReset?.Invoke(_output.Count);
            _output.Clear();
            _barePromptSeen = false;
            _line.Clear();
        }

        /// <summary>锚点是否仍可生效（仅次数设限，见 <see cref="ResetCollected"/>）</summary>
        private bool AnchorResetAllowed() => _anchorResets < AnchorResetLimit;

        private void CommitLine()
        {
            var text = _line.ToString();
            _line.Clear();
            if (Completed) return;
            EmitLine(text);
        }

        /// <summary>提交挂起行（Windows/Linux 通用，D 收尾前落账无结尾换行的尾输出）</summary>
        private void CommitPendingLine()
        {
            if (_line.Length == 0) return;
            var raw = _line.ToString();
            _line.Clear();
            EmitLine(raw);
        }

        /// <summary>
        /// 行清洗（判定层）：tty 对 SIGINT 回显的 "^C"——独立 ^C 行整行丢弃（返回 false）；
        /// 粘连在尾行的（"...wq^C"）剥离后返回正文供噪声判定，原文缩进由调用方另行处理
        /// </summary>
        private static bool TryCleanLine(string trimmed, out string clean)
        {
            clean = string.Empty;
            if (trimmed.Length == 0) return false;
            if (trimmed == "^C") return false;
            if (trimmed.EndsWith("^C", StringComparison.Ordinal))
            {
                clean = trimmed.Substring(0, trimmed.Length - 2);
                return clean.Trim().Length > 0;
            }
            clean = trimmed;
            return true;
        }

        /// <summary>
        /// Windows 回显噪声判定：命令回显行（EndsWith 命令，借机学提示符前缀）、
        /// 提示符开头行（裸提示符/重画）、命令折行碎片（≥8 字符且为命令子串并含 shell 语法字符）、
        /// ">>" 续行提示、纯分号碎片
        /// </summary>
        private bool IsEchoNoise(string trimmed)
        {
            _anchorHit = false;

            // 命令回显行 = 提示符 + 完整命令（EndsWith 命中）。要求前缀呈提示符形态
            // （> # $ % 收束）、为空（重画行），或前缀尾部确系命令自身片段
            // （conpty 重绘会把"半截回显+完整回显"合并成一行，如 `echo "A"; weecho "A"; whoami`）
            // ——否则 PowerShell 错误信息里 "+ <命令原文>" 的引用行同样以命令结尾，会被误杀
            if (_command != null && trimmed.EndsWith(_command, StringComparison.Ordinal))
            {
                var p = trimmed.Substring(0, trimmed.Length - _command.Length).TrimEnd();
                if (p.Length == 0 || p[^1] is '>' or '#' or '$' or '%')
                {
                    if (p.Length > 0) _promptPrefix = p;
                    _echoSeen = true; // shell 已接收并回显命令（静默收尾的先决证据）
                    _anchorHit = true;
                    return true;
                }
                // 前缀尾部（≤16 字符，且不少于 4）是命令子串 → 判为回显重绘碎片
                if (p.Length >= 4)
                {
                    var tail = p.Substring(Math.Max(0, p.Length - 16));
                    if (_command.Contains(tail, StringComparison.Ordinal))
                    {
                        _echoSeen = true;
                        _anchorHit = true;
                        return true;
                    }
                }
            }

            // 折行首段：命令超长被折断，首行 = 提示符 + 命令前缀片段（EndsWith 整命令不命中）。
            // 命中命令起始探针（≥12 字符）且探针前确系提示符形态（> # $ % 收束）才判为回显——
            // 否则 PowerShell 错误信息里引用命令原文的行（"+ Get-ChildItem C:\xyz"）会被误杀
            if (_command != null && _command.Length >= 12)
            {
                var probe = _command.Substring(0, Math.Min(16, _command.Length));
                var at = trimmed.IndexOf(probe, StringComparison.Ordinal);
                if (at > 0)
                {
                    var p = trimmed.Substring(0, at).TrimEnd();
                    if (p.Length > 0 && p[^1] is '>' or '#' or '$' or '%')
                    {
                        _promptPrefix = p;
                        _echoSeen = true;
                        _anchorHit = true; // 折行长命令的锚点是这个首段行
                        return true;
                    }
                }
            }

            if (_promptPrefix != null && trimmed.StartsWith(_promptPrefix, StringComparison.Ordinal))
            {
                // 回显之后再次出现"裸提示符"（前缀后无其他内容）= shell 已回到提示符，
                // 是静默收尾的第二证据；折行续行虽以提示符开头但不算
                if (_echoSeen &&
                    trimmed.Length <= _promptPrefix.Length + 1 &&
                    trimmed[_promptPrefix.Length..].Trim().Length == 0)
                    _barePromptSeen = true;
                return true;
            }
            if (trimmed.StartsWith(">>", StringComparison.Ordinal)) return true;
            if (trimmed.Length > 0 && trimmed.All(c => c is ';' or ' ')) return true;

            if (_command != null)
            {
                var body = trimmed;
                if (_promptPrefix != null && body.StartsWith(_promptPrefix, StringComparison.Ordinal))
                {
                    body = body.Substring(_promptPrefix.Length).Trim();
                }
                // conpty 清行重绘的半截回显：提示符被擦除后整行恰为命令的严格前缀
                // （实测 `echo INTEGRATION_CH` ⊂ `echo INTEGRATION_CHECK`）。
                // 正常输出恰好等于所输命令的前缀片段几乎不可能，误杀风险可忽略
                if (body.Length >= 4 && body.Length < _command.Length &&
                    _command.StartsWith(body, StringComparison.Ordinal))
                {
                    _echoSeen = true;
                    return true;
                }
                if (body.Length >= 8 &&
                    body.IndexOfAny(['|', '{', '}', ';', '$', '\'', '"', '\\']) >= 0 &&
                    _command.Contains(body, StringComparison.Ordinal)) return true;
            }
            return false;
        }

        /// <summary>超时/断线等外部终止（保留已捕获部分）</summary>
        public void Abort()
        {
            if (!Completed) Finish();
        }

        private void Finish()
        {
            Completed = true;
            CompletedEvent?.Invoke(this);
        }
    }
}
