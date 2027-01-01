using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace PkgStudio
{
    /// <summary>
    /// 修复坏 npbind.dat。
    ///
    /// 有些改版 / 整合包会把 sce_sys/npbind.dat 清成全 0（典型如 CUSA28183 审判之逝），
    /// 解锁器读不到 NPCOMMID 与 service label，只能盲猜，最后注册出 CUSAxxxxx_00
    /// 这类非法奖杯集并导致无法注册奖杯。
    ///
    /// 这里提供：判断 npbind 是否全 0、校验一份外部 npbind 是否可用（解析得出
    /// NPWRxxxxx_yy、label 是数字、结构无异常）、替换并重跑注册风险自检。
    /// 替换后的 it.Npbind 会被 PkgBuilder 原样写进输出 PKG（games.csv 与 sce_sys/）。
    /// </summary>
    internal static class NpbindFix
    {
        public static bool IsAllZero(byte[] d)
        {
            return TrophyCheck.IsAllZero(d);
        }

        /// <summary>
        /// 校验一份 npbind 能否当修复数据。
        /// 成功时 desc 形如 "NPWR20023_00（label 0）"；失败时 error 说明原因。
        /// </summary>
        public static bool Validate(byte[] data, out string desc, out string error)
        {
            desc = "";
            error = null;
            if (data == null || data.Length < 148)
            {
                error = "npbind 太短（" + (data == null ? 0 : data.Length) + " 字节），标准 npbind.dat 为 532 字节";
                return false;
            }

            int declared, malformed;
            bool weird;
            List<TrophyCheck.SetInfo> sets = TrophyCheck.ParseNpBind(data, out declared, out malformed, out weird);
            if (sets.Count == 0)
            {
                error = "这不是有效的 npbind.dat：解析不出 NPWRxxxxx_yy 奖杯集"
                    + (TrophyCheck.IsClearedNpbind(data)
                        ? "（文件被清空，只有 " + TrophyCheck.CountNonZero(data) + " 个非零字节）"
                        : "");
                return false;
            }

            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < sets.Count && i < 6; i++)
            {
                if (sb.Length > 0) sb.Append("、");
                sb.Append(sets[i].CommId).Append("（label ").Append(sets[i].Label).Append("）");
            }
            if (sets.Count > 6) sb.Append(" 等 " + sets.Count + " 个");
            desc = sb.ToString();

            if (weird)
            {
                error = "npbind 里的 service label 不是数字字符（" + desc + "），仍会导致注册失败，不能用它修复";
                return false;
            }
            if (malformed > 0)
            {
                error = "npbind 结构有 " + malformed + " 处异常（声明 " + declared + " 块，实际解析 "
                    + sets.Count + " 块），不能用它修复（" + desc + "）";
                return false;
            }
            return true;
        }

        /// <summary>
        /// 用 data 替换 it.Npbind，并重跑 TrophyCheck.Analyze。
        /// 失败（数据无效）时返回 false 且不改动 it。
        /// </summary>
        public static bool Apply(GameItem it, byte[] data, string sourceName, out string error)
        {
            string desc;
            if (!Validate(data, out desc, out error))
                return false;

            it.Npbind = (byte[])data.Clone();
            it.NpbindRepaired = true;
            it.NpbindRepairSource = sourceName ?? "";
            TrophyCheck.Analyze(it);
            Log.Write("npbind 修复(" + it.TitleId + "): 来自 " + it.NpbindRepairSource + " → " + desc
                + "；修复后风险=" + it.RegRisk + " " + it.RegShort);
            return true;
        }

        /// <summary>
        /// 在几个常见目录里找候选 npbind（文件名含 npbind 的 .dat / .bin），只返回能通过校验的。
        /// 顺序：源文件同目录（分卷首卷 / pkg 所在目录）→ 程序 exe 目录 → 输出目录。
        /// </summary>
        public static List<string> FindCandidates(GameItem it, string extraDir)
        {
            List<string> dirs = new List<string>();
            try
            {
                if (!string.IsNullOrEmpty(it.Origin) && File.Exists(it.Origin))
                {
                    string d = Path.GetDirectoryName(Path.GetFullPath(it.Origin));
                    if (!string.IsNullOrEmpty(d) && Directory.Exists(d)) dirs.Add(d);
                }
            }
            catch { }
            try
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                if (!string.IsNullOrEmpty(baseDir) && Directory.Exists(baseDir)) dirs.Add(baseDir);
            }
            catch { }
            try
            {
                if (!string.IsNullOrEmpty(extraDir) && Directory.Exists(extraDir)) dirs.Add(extraDir);
            }
            catch { }

            string[] patterns = new string[] { "*npbind*.dat", "*npbind*.bin" };
            List<string> result = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string dir in dirs)
            {
                foreach (string pat in patterns)
                {
                    string[] files;
                    try { files = Directory.GetFiles(dir, pat, SearchOption.TopDirectoryOnly); }
                    catch { continue; }
                    Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                    foreach (string f in files)
                    {
                        string full;
                        try { full = Path.GetFullPath(f); } catch { continue; }
                        if (!seen.Add(full)) continue;
                        if (LooksUsable(full)) result.Add(full);
                    }
                }
            }
            return result;
        }

        private static bool LooksUsable(string file)
        {
            try
            {
                FileInfo fi = new FileInfo(file);
                if (fi.Length < 148 || fi.Length > 8192) return false;
                string desc, err;
                return Validate(File.ReadAllBytes(file), out desc, out err);
            }
            catch
            {
                return false;
            }
        }

        // ---------------- 内置模板生成 ----------------
        //
        // npbind 结构（532 字节单记录，均为实测核对）：
        //   0x00  128 字节文件头：魔数 D2 94 A0 18；0x0C 总长；0x14 记录长 0x180；0x1C 记录数（大端）
        //   0x80  记录区，每条 384 字节 TLV：
        //         +0x00 00 10 00 0C "NPWRxxxxx_yy"；+0x10 00 11 00 0C 组号 ASCII；
        //         +0x20 00 12 00 B0 176B 不透明数据；+0x154 00 13 00 10 16B 不透明数据
        //   末尾  20 字节 SHA-1(前面全部内容) —— 必须重算，否则装上启动报 NP-34940-0
        // 0012/0013 两段不透明数据无法凭空生成，沿用内嵌模板的字节；
        // 模板取自合法游戏的 npbind.dat（assets/npbind_template.dat）。

        private const int NpbindHeaderSize = 0x80;
        private const int NpbindHashSize = 0x14;

        /// <summary>读取内嵌的 npbind 模板。缺失/损坏时返回 null。</summary>
        public static byte[] LoadTemplate()
        {
            try
            {
                using (Stream s = System.Reflection.Assembly.GetExecutingAssembly()
                    .GetManifestResourceStream("npbind_template.dat"))
                {
                    if (s == null) return null;
                    using (MemoryStream ms = new MemoryStream())
                    {
                        s.CopyTo(ms);
                        return ms.ToArray();
                    }
                }
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// 把用户输入归一成 NPWRxxxxx_yy：接受 "20023" / "NPWR20023" / "NPWR20023_00"。
        /// 成功返回完整 12 字节编号，失败 error 说明原因。
        /// </summary>
        public static bool NormalizeNpwr(string input, out string npwr, out string error)
        {
            npwr = null;
            error = null;
            string s = (input ?? "").Trim().ToUpperInvariant();
            if (s.Length == 0)
            {
                error = "编号不能为空";
                return false;
            }
            Match m = Regex.Match(s, @"NPWR(\d{5})_(\d{2})");
            if (m.Success)
            {
                npwr = "NPWR" + m.Groups[1].Value + "_" + m.Groups[2].Value;
                return true;
            }
            m = Regex.Match(s, @"^(\d{5})$");
            if (m.Success)
            {
                npwr = "NPWR" + m.Groups[1].Value + "_00";
                return true;
            }
            error = "编号格式不对：请输入 NPWRxxxxx_00 中间的 5 位数字（如 20023），或完整 NPWRxxxxx_00";
            return false;
        }

        /// <summary>
        /// 用内嵌模板生成一份单记录 npbind.dat：换上目标 NPWR 与组号，并重算 SHA-1。
        /// 只适用于单奖杯集游戏（合集需要原版多记录 npbind，不能这么生成）。
        /// </summary>
        public static bool BuildFromTemplate(string npwrInput, int label, out byte[] data,
            out string desc, out string error)
        {
            data = null;
            desc = null;
            error = null;

            string npwr;
            if (!NormalizeNpwr(npwrInput, out npwr, out error))
                return false;
            if (label < 0 || label > 9)
            {
                error = "组号 label 应为 0~9（单奖杯集游戏固定 0）";
                return false;
            }

            byte[] tpl = LoadTemplate();
            if (tpl == null || tpl.Length < NpbindHeaderSize + NpbindHashSize)
            {
                error = "内置 npbind 模板缺失或损坏（这是程序本身的问题，请反馈）";
                return false;
            }

            int recSize = ReadInt32BigEndian(tpl, 0x14);
            int count = ReadInt32BigEndian(tpl, 0x1C);
            if (recSize <= 0 || count <= 0
                || NpbindHeaderSize + count * recSize + NpbindHashSize != tpl.Length)
            {
                error = "内置 npbind 模板结构异常（" + tpl.Length + " 字节），拒绝生成";
                return false;
            }

            byte[] header = new byte[NpbindHeaderSize];
            Array.Copy(tpl, header, NpbindHeaderSize);
            byte[] rec = new byte[recSize];
            Array.Copy(tpl, NpbindHeaderSize, rec, 0, recSize);

            // 记录 +0x04 起 12 字节 ASCII：NPWRxxxxx_yy；+0x14 起 12 字节：组号 + 0 填充
            if (rec[0] != 0x00 || rec[1] != 0x10 || rec[4] != (byte)'N' || rec[5] != (byte)'P'
                || rec[6] != (byte)'W' || rec[7] != (byte)'R')
            {
                error = "内置 npbind 模板缺少 NPWR 记录块，拒绝生成";
                return false;
            }
            byte[] idBytes = Encoding.ASCII.GetBytes(npwr);
            Array.Copy(idBytes, 0, rec, 4, idBytes.Length);
            byte[] labelBytes = Encoding.ASCII.GetBytes(label.ToString());
            Array.Copy(labelBytes, 0, rec, 0x14, labelBytes.Length);

            WriteInt32BigEndian(header, 0x0C, NpbindHeaderSize + recSize + NpbindHashSize);
            WriteInt32BigEndian(header, 0x1C, 1);

            byte[] body = new byte[NpbindHeaderSize + recSize];
            Array.Copy(header, body, NpbindHeaderSize);
            Array.Copy(rec, 0, body, NpbindHeaderSize, recSize);

            data = new byte[body.Length + NpbindHashSize];
            Array.Copy(body, data, body.Length);
            using (System.Security.Cryptography.SHA1 sha = System.Security.Cryptography.SHA1.Create())
            {
                byte[] hash = sha.ComputeHash(body);
                Array.Copy(hash, 0, data, body.Length, hash.Length);
            }

            string vdesc, verr;
            if (!Validate(data, out vdesc, out verr))
            {
                error = "生成的 npbind 未通过自检：" + verr;
                data = null;
                return false;
            }
            desc = npwr + "（label " + label + "）";
            return true;
        }

        private static int ReadInt32BigEndian(byte[] d, int off)
        {
            return (d[off] << 24) | (d[off + 1] << 16) | (d[off + 2] << 8) | d[off + 3];
        }

        private static void WriteInt32BigEndian(byte[] d, int off, int v)
        {
            d[off] = (byte)(v >> 24);
            d[off + 1] = (byte)(v >> 16);
            d[off + 2] = (byte)(v >> 8);
            d[off + 3] = (byte)v;
        }
    }
}
