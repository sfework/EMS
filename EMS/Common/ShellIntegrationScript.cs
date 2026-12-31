namespace EMS.Common
{
    /// <summary>
    /// Shell integration（OSC 133）注入脚本与就绪判定。
    /// <para>
    /// 注入脚本在交互 Shell 的关键节点发出语义标记——
    ///   133;C      命令开始执行（bash PS0 / zsh preexec）
    ///   133;D;&lt;码&gt; 命令结束并携带退出码（bash PROMPT_COMMAND / zsh precmd）
    ///   133;A      提示符开始
    /// 标记被终端仿真器消费、不渲染，终端观感与手工输入一致。
    /// </para>
    /// <para>
    /// 就绪判定（<see cref="SeesReadyMarker"/>）必须与"命令结束所依赖的标记"同源，否则会误判就绪后死等：
    /// POSIX 收尾靠 D，而 D 与 C 由脚本同一分支安装，故认 C；PowerShell 的钩子由 prompt 函数发 D + A、
    /// 永无 C（实测 5.1/pwsh 的 PS0 不触发），故该方言认 A。曾按"见到 A 或 C 即就绪"判定，撞上
    /// zsh 只发 A 不发 D 的会话，表现为"用户终端完全正常，MCP 每条命令都报 Shell 被占用"。
    /// </para>
    /// <para>
    /// 脚本另有两条硬约束：1) 方言自适应——zsh 不执行 PROMPT_COMMAND（实测被当成普通变量），
    /// 也没有 PS0（赋值成功但永不输出），只按 bash 写则三个标记全不发；
    /// 2) 幂等——注入会因 SFTP 抖动、shell 重建、标记丢失自愈而多次执行，钩子不能累积
    /// （实测曾累积成 <c>__ems_d;__ems_d;__ems_d</c>）。
    /// </para>
    /// 脚本本体经 SFTP 落盘到远端用户主目录（方言无关、可靠；exec 通道在 Windows OpenSSH 上跑的是
    /// cmd，PowerShell 写文件命令会静默失败），交互 pty 里只发一条短 source 命令。
    /// </summary>
    public static class ShellIntegrationScript
    {
        /// <summary>POSIX shell（bash/zsh）脚本落盘名（相对登录主目录）</summary>
        public const string PosixRemoteName = ".ems-integ.sh";

        /// <summary>PowerShell 脚本落盘名（相对登录主目录）</summary>
        public const string PowerShellRemoteName = "ems-integ.ps1";

        /// <summary>pty 里发送的加载命令（POSIX）：21 字符，窄终端不折行</summary>
        public const string PosixSourceCommand = ". $HOME/.ems-integ.sh";

        /// <summary>
        /// pty 里发送的加载命令（PowerShell）：24 字符，窄终端不折行。
        /// 不能用点源 <c>. $HOME\...</c>——ExecutionPolicy=Restricted 会拦截 .ps1 文件执行
        /// （实测报 UnauthorizedAccess）；iex 执行读入的字符串不受策略约束
        /// </summary>
        public const string PowerShellSourceCommand = "iex(gc $HOME\\ems-integ.ps1)";

        /// <summary>
        /// bash/zsh 自适应脚本：zsh 用 preexec/precmd 函数数组（追加前按名剔除旧钩子），
        /// bash 用 PS0 + PROMPT_COMMAND（子串判重后再前置）。两方言共用同名钩子函数，
        /// 重复 source 只覆盖函数定义、数组去重后各挂一份，标记不会翻倍。
        /// <para>
        /// 脚本本身不发标记：起始标记 C 由 shell 的执行机制（PS0/preexec）产生，只有注入侧
        /// 另外发一条空命令探测（见 <see cref="PosixProbeCommand"/>）才算真正验证了钩子已挂上
        /// 执行路径——脚本自己 printf 只能证明"脚本跑过"，且会在被捕获的命令内 source 时
        /// 用那对标记把当前命令提前收尾（实测 `. ~/.ems-integ.sh` 后 echo 的输出丢失）。
        /// </para>
        /// 末尾输出"上移一行+清行+清屏下"擦除 source 命令自身的回显行，新提示符恰好打印在擦除处
        /// ——连接后终端看不到任何"自动输入"痕迹
        /// </summary>
        /// <remarks>
        /// 行尾必须规范化（见 <see cref="PosixScript"/>）：源文件在 Windows 工作区是 CRLF，
        /// raw string 会把源文件行尾原样带进字符串，而本脚本按行解析——带 CR 的
        /// <c>then\r</c> 不被 zsh 认作关键字，报 "parse error near `elif'"（实测），注入彻底失效
        /// </remarks>
        private const string PosixScriptRaw = """
            __ems_c() { printf '\033]133;C\007'; }
            __ems_d() { local __e=$?; printf '\033]133;D;%s\007\033]133;A\007' "$__e"; }
            if [ -n "$ZSH_VERSION" ]; then
              precmd_functions=(${precmd_functions:#__ems_d} __ems_d)
              preexec_functions=(${preexec_functions:#__ems_c} __ems_c)
            elif [ -n "$BASH_VERSION" ]; then
              case "${PROMPT_COMMAND-}" in
                *__ems_d*) ;;
                *) PROMPT_COMMAND="__ems_d${PROMPT_COMMAND:+;$PROMPT_COMMAND}" ;;
              esac
              PS0=$'\e]133;C\a'
            fi
            printf '\e[1A\e[2K\e[J'
            """;

        /// <summary>
        /// POSIX 脚本（行尾统一为 LF）。源文件在 Windows 工作区是 CRLF，C# raw string
        /// 会把源文件的行尾原样带进字符串；脚本经 SFTP 落盘后 zsh 会把带 CR 的
        /// <c>then\r</c>/<c>in\r</c> 当成非关键字，报 "parse error near `elif'"（实测），
        /// 注入彻底失效——故必须规范化行尾，不能依赖 checkout 时的换行转换设置
        /// </summary>
        public static string PosixScript { get; } = PosixScriptRaw.Replace("\r\n", "\n");

        /// <summary>
        /// 注入后的就绪探测命令（POSIX）：真实执行一条命令，让 shell 的执行机制自己发出
        /// C（PS0 / preexec）与 D+A（PROMPT_COMMAND / precmd）。脚本内 printf 不算数——
        /// 它只证明脚本跑过，证明不了钩子已挂上执行路径，还会把当前被捕获的命令提前收尾。
        /// 命令体是"上移+清行+清屏下"：擦掉自己的回显行，新提示符正好打印在擦除处，
        /// 因此终端里看不到自动输入的痕迹（与 source 命令用同一手法）。23 字符，窄终端不折行
        /// </summary>
        public const string PosixProbeCommand = @"printf '\e[1A\e[2K\e[J'";

        // PowerShell：重写全局 prompt 函数发 D;码 + A（无可用 PS0，起始标记缺失由回显/锚点取证兜底）。
        // 赋值覆盖同名函数，天然幂等
        private const string PsScript =
            "function global:prompt { $e = if ($?) { 0 } else { 1 }; " +
            "[Console]::Write([char]27 + \"]133;D;$e\" + [char]7 + [char]27 + \"]133;A\" + [char]7); " +
            "\"PS $($PWD.Path)> \" }; " +
            "[Console]::Write([char]27 + \"[1A\" + [char]27 + \"[2K\" + [char]27 + \"[J\")";

        // 会话内抑制 pwsh 更新通知（仅自愈过的连接才加，赋值无输出、不影响擦除序列与标记探测）
        private const string PsUpdateCheckOff = "$env:POWERSHELL_UPDATECHECK = 'Off'; ";

        /// <summary>
        /// PowerShell 脚本。<paramref name="suppressUpdateCheck"/>：本连接曾按 pwsh 更新通知崩溃自愈过
        /// ——注册表改动只惠及后续登录会话，当前会话的环境块在登录时已定型，故需在会话内补一条赋值，
        /// 让交互 shell 中派生的 pwsh 子进程也不再触发崩溃
        /// </summary>
        public static string PowerShellScript(bool suppressUpdateCheck)
            => (suppressUpdateCheck ? PsUpdateCheckOff : string.Empty) + PsScript;

        /// <summary>
        /// 输出流尾窗中是否出现"该方言的起始标记"（即集成已就绪）。只认真实 ESC 字节——命令回显里的
        /// 字面量不含 ESC，不会误判。POSIX 认 C（与收尾用的 D 同源），PowerShell 认 A（钩子不发 C）；
        /// 两者都不认 D——退化模式的内联标记也发 D，认 D 会把"仅有兜底"误判为钩子已生效
        /// </summary>
        public static bool SeesReadyMarker(bool windows, string tail)
            => windows
                ? tail.Contains("\x1b]133;A", System.StringComparison.Ordinal)
                : tail.Contains("\x1b]133;C", System.StringComparison.Ordinal);
    }
}
