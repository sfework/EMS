namespace EMS.Common
{
    /// <summary>
    /// 会话终止命令识别：MCP 的 run_command/start_long_command 走的是用户正在使用的
    /// 交互式 Shell，命令里出现裸 exit/quit 会直接结束该 shell，连带把连接打成
    /// 「仅查看/异常」，文件传输能力同时失效。此处只拦"整段就是退出命令"的形态，
    /// 子进程退出（cmd /c exit 42、pwsh -c "exit 1"）不受影响。
    /// </summary>
    public static class ShellExitGuard
    {
        // 会终止交互 shell 的命令名。不含 "q"（PowerShell 里 q 通常报"不是 cmdlet"，
        // 且极易与 git/quarto 等工具的参数形态误判）
        private static readonly HashSet<string> ExitVerbs = new(StringComparer.OrdinalIgnoreCase)
        {
            "exit", "quit", "logout", "logoff", "exit-pssession",
        };

        /// <summary>
        /// 命令是否会导致交互 Shell 退出。按 shell 分隔符切段，任一段是裸退出动词即命中；
        /// 引号内的分隔符不参与切分，避免误判 `bash -c "a; exit"` 之类的子进程命令
        /// （该形态首段是 bash，不会被拦）
        /// </summary>
        public static bool TerminatesShell(string command)
        {
            if (string.IsNullOrWhiteSpace(command)) return false;

            foreach (var segment in SplitSegments(command))
            {
                var body = segment.Trim();
                if (body.Length == 0) continue;

                // 带管道/重定向的（exit 2>&1）仍会退出，取首词判定
                var first = SplitFirstToken(body);
                if (first == null) continue;

                // 变量/路径形式的可执行（.\exit、$env:ComSpec）不算
                if (first.IndexOfAny(['\\', '/', '$']) >= 0) continue;
                if (!ExitVerbs.Contains(first)) continue;

                // 退出动词带参数（exit 42）同样终止；唯一放行的是明确作用于子进程的形态
                return true;
            }
            return false;
        }

        /// <summary>
        /// 给调用方的处置指引。替代写法按平台分流：Windows 交互 shell 是 PowerShell
        /// （cmd /c 可直接用），Linux 是 bash（cmd /c 不存在，须用 bash -c）
        /// </summary>
        public static string Hint(bool isWindows)
            => "该命令会结束正在使用的交互式 Shell（导致命令通道中断、需等待自动重建）。" +
               $"若只是想看退出码，请改用 {(isWindows ? "`cmd /c exit 42`" : "`bash -c 'exit 42'`")} 或 " +
               $"{(isWindows ? "`$LASTEXITCODE`" : "`$?`")}；" +
               "若确实要退出登录 shell，请在 EMS 界面的终端里手工执行。";

        /// <summary>按未加引号的 shell 分隔符（; | & 换行）切段</summary>
        private static IEnumerable<string> SplitSegments(string command)
        {
            var sb = new System.Text.StringBuilder(command.Length);
            char quote = '\0';
            for (var i = 0; i < command.Length; i++)
            {
                var c = command[i];

                if (quote != '\0')
                {
                    // 引号内原样保留；反引号/' 转义按 PowerShell 与 POSIX 习惯各认一种
                    if (c == quote) quote = '\0';
                    else if (c == '\\' && i + 1 < command.Length) sb.Append(command[++i]);
                    else sb.Append(c);
                    continue;
                }

                if (c is '\'' or '"') { quote = c; sb.Append(c); continue; }
                if (c is ';' or '|' or '&' or '\r' or '\n')
                {
                    yield return sb.ToString();
                    sb.Clear();
                    continue;
                }
                sb.Append(c);
            }
            yield return sb.ToString();
        }

        private static string? SplitFirstToken(string segment)
        {
            var at = segment.IndexOfAny([' ', '\t']);
            return at < 0 ? segment : segment[..at];
        }
    }
}
