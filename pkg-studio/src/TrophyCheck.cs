using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace PkgStudio
{
    /// <summary>
    /// 打包前的「奖杯注册」风险自检。
    ///
    /// 解锁器依赖两样东西注册奖杯集：
    ///   1) 包内 npbind.dat 里的 NPCOMMID / NP Service Label（解锁器用它选服务标签）；
    ///   2) 奖杯定义：单 commid 单组游戏会把 TRP 打进包；合集 / 多 DLC 组 / 源包无 TRP
    ///      时构建会自动不打包 TRP，改靠主机 /user/trophy/conf/&lt;NPWR&gt;/ 里已有的定义。
    ///
    /// 第 2 种情况如果主机从未启动过该游戏（或合集里的某一作），奖杯定义不存在，
    /// RegisterContext 就会失败（0x80551626 等）。这个自检在导入/读取源头就把
    /// 这类游戏标出来，让用户在打包前就知道要先在 PS4 上启动一次游戏。
    /// </summary>
    internal static class TrophyCheck
    {
        internal sealed class SetInfo
        {
            public string CommId;
            public int Label;
            public int LabelAscii;
            public bool LabelIsDigit;
            public int BlockIndex;
        }

        /// <summary>npbind.dat 里一块：132B 头 + N*384B 块 + 16B 尾，块 +0 为 NPCOMMID，+16 为 label ASCII。</summary>
        internal static List<SetInfo> ParseNpBind(byte[] d, out int declaredBlocks,
            out int malformedBlocks, out bool weirdLabel)
        {
            List<SetInfo> list = new List<SetInfo>();
            declaredBlocks = 0;
            malformedBlocks = 0;
            weirdLabel = false;
            if (d == null || d.Length < 148)
                return list;

            int blocks = (d[28] << 24) | (d[29] << 16) | (d[30] << 8) | d[31];
            declaredBlocks = blocks;
            if (blocks < 1 || blocks > 8)
            {
                malformedBlocks++;
                blocks = (blocks < 1) ? 1 : 8;
            }

            for (int i = 0; i < blocks; i++)
            {
                int off = 132 + i * 384;
                if (off + 17 > d.Length)
                {
                    malformedBlocks++;
                    break;
                }
                if (d[off] != (byte)'N' || d[off + 1] != (byte)'P'
                    || d[off + 2] != (byte)'W' || d[off + 3] != (byte)'R')
                {
                    malformedBlocks++;
                    continue;
                }

                string commid = Encoding.ASCII.GetString(d, off, 12).TrimEnd('\0', ' ');
                if (!Regex.IsMatch(commid, @"^NPWR\d{5}_\d{2}$"))
                    malformedBlocks++;

                byte c = d[off + 16];
                bool digit = c >= (byte)'0' && c <= (byte)'9';
                if (!digit) weirdLabel = true;

                list.Add(new SetInfo
                {
                    CommId = commid,
                    Label = digit ? c - (byte)'0' : i,
                    LabelAscii = (int)c,
                    LabelIsDigit = digit,
                    BlockIndex = i
                });
            }
            return list;
        }

        internal static bool IsAllZero(byte[] d)
        {
            if (d == null) return false;
            if (d.Length == 0) return false;
            for (int i = 0; i < d.Length; i++)
                if (d[i] != 0) return false;
            return true;
        }

        /// <summary>
        /// npbind 是否被清空：全 0，或只剩头部/尾部的零星校验字节（典型如 CUSA28183：
        /// 532 字节里 528 个 0，仅末尾 4 字节非零）。这种 npbind 里没有任何 NPWR 奖杯集，
        /// 解锁器会注册出 CUSAxxxxx_00 这类非法奖杯集。
        /// </summary>
        internal static bool IsClearedNpbind(byte[] d)
        {
            if (d == null || d.Length == 0) return true;
            int nz = 0;
            for (int i = 0; i < d.Length; i++)
            {
                if (d[i] == 0) continue;
                if (++nz > 16) return false;
            }
            return true;
        }

        internal static int CountNonZero(byte[] d)
        {
            if (d == null) return 0;
            int nz = 0;
            for (int i = 0; i < d.Length; i++)
                if (d[i] != 0) nz++;
            return nz;
        }

        internal static bool IsValidTrp(byte[] t)
        {
            return t != null && t.Length >= 0xA0
                && t[0] == 0xDC && t[1] == 0xA2 && t[2] == 0x4D && t[3] == 0x00;
        }

        /// <summary>汇总当前 GameItem 的注册风险：0 正常 / 1 注意 / 2 高风险。</summary>
        internal static void Analyze(GameItem it)
        {
            it.RegRisk = 0;
            it.RegShort = "";
            it.RegDetail = "";
            it.RegWarnings = new List<string>();
            if (it == null || !it.Usable)
                return;

            List<string> notes = new List<string>();
            int risk = 0;
            string shortText = "";

            int declared, malformed;
            bool weirdLabel;
            List<SetInfo> sets = ParseNpBind(it.Npbind, out declared, out malformed, out weirdLabel);
            int nSet = sets.Count;
            bool validTrp = IsValidTrp(it.Trophy);
            int groups = validTrp ? PkgBuilder.CountTrophyGroupIcons(it.Trophy) : -1;
            int trpCount = (it.Trophies != null && it.Trophies.Count > 0)
                ? it.Trophies.Count : (it.Trophy != null ? 1 : 0);
            bool noTrp = !validTrp;
            bool multiSet = nSet > 1;
            bool multiGroup = groups > 0;

            if (nSet == 0)
            {
                risk = Math.Max(risk, 2);
                if (IsClearedNpbind(it.Npbind))
                {
                    int nz = CountNonZero(it.Npbind);
                    notes.Add("npbind.dat 被清空：共 " + it.Npbind.Length + " 字节，只有 " + nz
                        + " 个非零字节（改版 / 整合包常见，头与 NPWR 块全是 0）。里面没有 NPCOMMID 与 service label，"
                        + "解锁器会注册出 CUSAxxxxx_00 这类非法奖杯集并导致无法注册奖杯。"
                        + "解决：主列表右键该游戏 →「修复 npbind…」，换上一份含 NPWRxxxxx_yy 的正确 npbind.dat 再打包。");
                    shortText = "npbind被清空，需修复";
                }
                else
                {
                    notes.Add("npbind.dat 里解析不出任何 NPCOMMID（共 " + (it.Npbind == null ? 0 : it.Npbind.Length)
                        + " 字节）。解锁器只能盲目尝试 service label，很可能 RegisterContext 失败、无法注册奖杯。"
                        + "解决：主列表右键该游戏 →「修复 npbind…」，换上一份含 NPWRxxxxx_yy 的正确 npbind.dat 再打包。");
                    shortText = "npbind异常，可能注册失败";
                }
            }
            else
            {
                if (weirdLabel)
                {
                    risk = Math.Max(risk, 2);
                    notes.Add("npbind.dat 的 service label 不是数字字符（共 " + nSet
                        + " 块）。解锁器会按块序号猜标签，部分机器会注册失败；请确认这是完整的游戏本体元数据。");
                    shortText = "label异常，可能注册失败";
                }
                if (malformed > 0)
                {
                    risk = Math.Max(risk, 1);
                    notes.Add("npbind.dat 结构有 " + malformed + " 处异常（声明 " + declared
                        + " 块 / 实际解析 " + nSet + " 块），解锁器可能认不全奖杯集。");
                    if (shortText.Length == 0) shortText = "npbind结构异常";
                }

                // 重复 label：同一个 NP Service Label 只能对应一个奖杯集
                Dictionary<int, string> seenLabel = new Dictionary<int, string>();
                foreach (SetInfo s in sets)
                {
                    string prev;
                    if (seenLabel.TryGetValue(s.Label, out prev))
                    {
                        risk = Math.Max(risk, 2);
                        notes.Add("npbind.dat 里多个奖杯集共用了 label=" + s.Label + "（" + prev + " / "
                            + s.CommId + "），解锁器无法区分，最多只能注册其中一个。");
                        shortText = "label重复，只能注册其一";
                        break;
                    }
                    seenLabel[s.Label] = s.CommId;
                }
            }

            if (multiSet)
            {
                string list = "";
                for (int i = 0; i < sets.Count && i < 6; i++)
                {
                    if (list.Length > 0) list += "、";
                    list += sets[i].CommId + "(label " + sets[i].Label + ")";
                }
                if (sets.Count > 6) list += " 等 " + sets.Count + " 个";
                notes.Add("合集/多奖杯集：npbind 含 " + sets.Count + " 个奖杯集（" + list
                    + "）。构建会自动不打包 TRP，解锁器靠主机已有奖杯定义注册；"
                    + "需在 PS4 上分别启动过这些作品（或装过其奖杯数据），否则未启动的那一作切过去会注册失败。");
                if (it.HostTrophyDefsChecked && it.HostMissingTrophyDefs != null
                    && it.HostMissingTrophyDefs.Count == 0)
                {
                    risk = Math.Max(risk, 1);
                    notes.Add("已通过 FTP 检查：主机 trophy/conf 下这些奖杯集的定义都齐全。");
                    if (shortText.Length == 0) shortText = "合集，主机定义已齐";
                }
                else
                {
                    risk = Math.Max(risk, 2);
                    if (shortText.Length == 0) shortText = "合集，需各作已启动";
                }
            }
            else if (multiGroup)
            {
                bool hostMissing = it.HostMissingTrophyDefs != null
                    && it.HostMissingTrophyDefs.Count > 0;
                bool hostAllPresent = it.HostTrophyDefsChecked && it.HostMissingTrophyDefs != null
                    && it.HostMissingTrophyDefs.Count == 0;
                if (nSet == 1 && (hostMissing || it.NpbindRepaired))
                {
                    // 单奖杯集 + 主机缺定义（或 npbind 刚修复/生成）：构建会打包 TRP，
                    // 安装解锁包时由系统生成奖杯定义，注册不再依赖主机先启动过游戏。
                    risk = Math.Max(risk, 1);
                    notes.Add("多 DLC 奖杯组（TRP 含 " + groups + " 个 GRxxx.PNG 图标），主机上没有该奖杯集的定义"
                        + (hostMissing ? "（FTP 确认缺 " + it.HostMissingTrophyDefs[0] + "）" : "（npbind 为修复/生成值，主机上多半没有定义）")
                        + "：构建将打包 trophy00.trp，安装解锁包时自动生成奖杯定义，无需先启动游戏。"
                        + "注意：npbind 里的编号必须与该游戏奖杯集一致，输错可能导致注册中断留下空记录（NP-32339-0）。");
                    if (shortText.Length == 0) shortText = "多DLC组，将打包TRP";
                }
                else if (hostAllPresent)
                {
                    risk = Math.Max(risk, 1);
                    notes.Add("多 DLC 奖杯组（TRP 含 " + groups + " 个 GRxxx.PNG 图标）：构建不打包 trophy00.trp，"
                        + "已通过 FTP 检查主机上该奖杯集的定义齐全，可直接注册。");
                    if (shortText.Length == 0) shortText = "多DLC组，主机定义已齐";
                }
                else
                {
                    risk = Math.Max(risk, 2);
                    notes.Add("多 DLC 奖杯组（TRP 含 " + groups + " 个 GRxxx.PNG 图标）：为避免主机奖杯库出现空记录，"
                        + "构建会自动不打包 trophy00.trp；需主机已存在该游戏的奖杯定义（先在 PS4 启动一次该游戏），"
                        + "否则解锁器无法注册奖杯（0x80551626）。");
                    if (shortText.Length == 0) shortText = "多DLC组，需先启动游戏";
                }
            }
            else if (noTrp)
            {
                risk = Math.Max(risk, 2);
                notes.Add(it.Trophy == null
                    ? "源包内没有 trophyNN.trp：构建会走无 TRP 模式，需主机已有该游戏的奖杯定义（先在 PS4 启动一次该游戏），否则无法注册奖杯。"
                    : "源包内的 trophyNN.trp 文件头不是有效 TRP（magic 应为 DCA24D00）：构建会走无 TRP 模式，需主机已有该游戏的奖杯定义，否则无法注册奖杯。");
                if (shortText.Length == 0) shortText = "无TRP，需先启动游戏";
            }

            if (trpCount > 1)
            {
                risk = Math.Max(risk, 1);
                notes.Add("源包内有 " + trpCount + " 个 trophyNN.trp，构建只会把编号最小的一个当作 trophy00.trp 打进包；"
                    + "其余奖杯集同样要依赖主机已有定义，未启动过的作品可能注册失败。");
                if (shortText.Length == 0) shortText = "多TRP，只打首个";
            }

            if (it.HostMissingTrophyDefs != null && it.HostMissingTrophyDefs.Count > 0)
            {
                risk = Math.Max(risk, 2);
                string miss = "";
                for (int i = 0; i < it.HostMissingTrophyDefs.Count && i < 6; i++)
                {
                    if (miss.Length > 0) miss += "、";
                    miss += it.HostMissingTrophyDefs[i];
                }
                if (it.HostMissingTrophyDefs.Count > 6)
                    miss += " 等 " + it.HostMissingTrophyDefs.Count + " 个";
                notes.Add("FTP 检查：主机 /user/trophy/conf/ 下缺少这些奖杯定义：" + miss
                    + "。对应作品从未在主机上启动过，打出的解锁包无法注册这些奖杯集；"
                    + "请先在 PS4 上启动这些作品一次再重新打包。");
                shortText = "主机缺定义：" + it.HostMissingTrophyDefs[0];
            }

            if (it.NpbindRepaired && sets.Count > 0)
            {
                notes.Add("已手工修复 npbind：换用「"
                    + (string.IsNullOrEmpty(it.NpbindRepairSource) ? "外部文件" : it.NpbindRepairSource)
                    + "」里的 " + sets[0].CommId + "（label " + sets[0].Label + "）；原 npbind 的问题已解决，"
                    + "打包时会写入替换后的 npbind。");
            }

            it.RegRisk = risk;
            it.RegShort = shortText;
            it.RegWarnings = notes;
            if (notes.Count > 0)
            {
                StringBuilder sb = new StringBuilder();
                foreach (string n in notes)
                {
                    if (sb.Length > 0) sb.AppendLine();
                    sb.Append("· ").Append(n);
                }
                it.RegDetail = sb.ToString();
            }
        }
    }
}
