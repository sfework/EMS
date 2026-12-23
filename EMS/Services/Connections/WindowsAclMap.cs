namespace EMS.Services.Connections
{
    /// <summary>
    /// POSIX 八进制权限 → Windows ACL（icacls 参数）的近似映射。
    /// <para>
    /// 三组主体用 well-known SID 表达，避免依赖用户名与本地化名称：
    ///   owner  → *S-1-3-4  OWNER RIGHTS（作用于文件当前属主，不改属主）
    ///   group  → *S-1-5-32-545  BUILTIN\Users
    ///   other  → *S-1-1-0  Everyone
    /// </para>
    /// <para>
    /// 刻意不清除继承（不用 /inheritance:r）：一旦移除 SYSTEM/Administrators 的继承完全
    /// 控制，owner 侧又只给了不含 Write DAC 的权限位时文件会自锁，后续 icacls 全部报
    /// 「拒绝访问」（实测需 takeown + /reset 才能恢复）。因此保留继承 ACE，
    /// 映射结果是"追加/替换显式 ACE"，只能近似收紧、不能真正隔绝继承授予的访问。
    /// </para>
    /// </summary>
    public static class WindowsAclMap
    {
        private const string OwnerSid = "*S-1-3-4";        // OWNER RIGHTS
        private const string GroupSid = "*S-1-5-32-545";   // BUILTIN\Users
        private const string OtherSid = "*S-1-1-0";        // Everyone

        private const int ReadMask = 4;
        private const int WriteMask = 2;
        private const int ExecMask = 1;

        /// <summary>
        /// 生成 icacls 的授权/移除参数序列。位为 0 的主体用 /remove 撤销显式 ACE；
        /// 目录额外带 (OI)(CI) 使显式 ACE 对子项生效。权限位全为 0 时仍保留 owner 的
        /// 读权限，否则连属主自己都无法再改回 ACL（自锁）。
        /// </summary>
        /// <returns>grant 参数与 remove 参数；permission 非法时返回 null</returns>
        public static (string[] Grant, string[] Remove)? Build(string octal, bool isDirectory)
        {
            if (octal == null || octal.Length is not (3 or 4)) return null;
            foreach (var c in octal)
                if (c < '0' || c > '7') return null;

            // 4 位时首位是 setuid/setgid/sticky，Windows 无对应语义，忽略
            var digits = octal.Length == 4 ? octal[1..] : octal;
            int owner = digits[0] - '0', group = digits[1] - '0', other = digits[2] - '0';

            var flags = isDirectory ? "(OI)(CI)" : string.Empty;
            var grant = new List<string>(3);
            var remove = new List<string>(3);

            // owner 位为 0 时兜底给读权限，保证可再次修改（防自锁）
            Append(grant, remove, OwnerSid, owner == 0 ? ReadMask : owner, flags);
            Append(grant, remove, GroupSid, group, flags);
            Append(grant, remove, OtherSid, other, flags);

            return (grant.ToArray(), remove.ToArray());
        }

        private static void Append(List<string> grant, List<string> remove, string sid, int bits, string flags)
        {
            if (bits == 0)
            {
                remove.Add(sid);
                return;
            }

            var read = (bits & ReadMask) != 0;
            var write = (bits & WriteMask) != 0;
            var exec = (bits & ExecMask) != 0;

            var perms = new List<string>(2);
            // 读或执行任一成立即授予 RX 之外的读语义：icacls 无"仅执行"位（RX 含读），
            // 故纯 x 也只能给 RX；纯 r 不给执行权，用 RD,RA（读数据+读属性）
            if (read || exec) perms.Add(read && !exec ? "RD,RA" : "RX");
            // 写：写入数据 + 创建文件/目录 + 写属性（不含删除子项与改 ACL，避免过度授权）
            if (write) perms.Add("WD,AD,WA");

            grant.Add($"{sid}:{flags}({string.Join(",", perms)})");
        }
    }
}
