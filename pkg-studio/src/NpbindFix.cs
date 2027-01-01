using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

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
    }
}
