using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace PkgStudio
{
    /// <summary>
    /// trophy.img 内 TRPTITLE.DAT（显示）与 TRPTRANS.DAT（同步数据源）的时间改写。
    /// 格式与参考工具 Trophy Unlocker Pro 的 TrpDat.cs 一致，并用本机真实文件逐字节核对过：
    ///
    ///   文件头 0x30，索引表每项 0x20：type(4) / size(4) / 1(4) / count(4) / offset(8) / 0(8)
    ///   记录 = 0x10 记录头（type、size、0、0）+ size 数据区（下文 rec 指记录头起点，dataStart = rec + 0x10）
    ///
    /// TRPTITLE.DAT：
    ///   Type 0x800 每杯一条：dataStart+0x00 id、+0x04 unlocked(1=解锁)、+0x10/+0x18 时间对
    ///   Type 0x600：dataStart+0x30/+0x38 本套最后解锁时间（+0x40/+0x48 是最后同步时刻，不动）
    ///   Type 0x700 第一条：dataStart+0x10/+0x18 最后解锁时间副本（与 0x600 同值）
    ///
    /// TRPTRANS.DAT：
    ///   Type 0x200 固定 144 槽：dataStart+0x00 插入序号（0 是原版建档记录，跳过）
    ///   dataStart+0x04 类型（1=原版 ID，2=解锁包 ID），+0x20 title(16B)，+0x30 trophyid（不是 id-1！）
    ///   时间对位置不固定（多数在 +0x40/+0x48），按「连续两个合理时间值、差 ≤2 秒」扫描定位。
    ///
    /// 时间编码：大端 u64，单位微秒，基准 0001-01-01 = (unix 秒 + 62135596800) * 1e6。
    /// 只改时间，绝不改 unlocked 标志，也不碰 Type 0x100 签名块 / 0x500 配置块。
    /// </summary>
    internal static class TrpDat
    {
        public const long UnixEpochOffsetSeconds = 62135596800L;

        private static readonly DateTime UnixEpoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        // 合理时间窗（约 1965～2219 年），用来把时间值与普通整数/散列区分开
        private const long MinPlausibleMicro = 62000000000000000L;
        private const long MaxPlausibleMicro = 70000000000000000L;

        public static readonly byte[] MagicTitle = { 0x8d, 0x1f, 0x8d, 0x08 };
        public static readonly byte[] MagicTrans = { 0x2a, 0x21, 0x81, 0xd0 };

        /// <summary>本机时间（DateTimeKind.Local 或未指定）→ TRP 微秒值；fraction 为百分秒 0~99。</summary>
        public static long ToMicro(DateTime local, int fraction)
        {
            DateTime utc = DateTime.SpecifyKind(local, DateTimeKind.Local).ToUniversalTime();
            long seconds = (long)Math.Floor((utc - UnixEpoch).TotalSeconds);
            return (seconds + UnixEpochOffsetSeconds) * 1000000L + (long)fraction * 10000L;
        }

        public static long WholeSecond(long micro)
        {
            return micro - micro % 1000000L;
        }

        public static DateTime? FromMicro(long value)
        {
            if (value < MinPlausibleMicro || value > MaxPlausibleMicro) return null;
            try
            {
                long seconds = value / 1000000L - UnixEpochOffsetSeconds;
                long micro = value % 1000000L;
                return UnixEpoch.AddSeconds(seconds).AddTicks(micro * 10);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>DB 写法：yyyy-MM-ddTHH:mm:ss.ffZ（两位小数 = 百分秒）</summary>
        public static string ToDbText(long micro)
        {
            DateTime? utc = FromMicro(WholeSecond(micro));
            if (!utc.HasValue) return null;
            int fraction = (int)((micro % 1000000L) / 10000L);
            return utc.Value.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture)
                + "." + fraction.ToString("00", CultureInfo.InvariantCulture) + "Z";
        }

        private class Entry
        {
            public uint Type;
            public uint Size;
            public uint Count;
            public int Offset;
        }

        private static uint U32(byte[] b, int o)
        {
            return (uint)((b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3]);
        }

        private static ulong U64(byte[] b, int o)
        {
            ulong v = 0;
            for (int i = 0; i < 8; i++) v = (v << 8) | b[o + i];
            return v;
        }

        private static void W64(byte[] b, int o, ulong v)
        {
            for (int i = 7; i >= 0; i--)
            {
                b[o + i] = (byte)(v & 0xff);
                v >>= 8;
            }
        }

        private static List<Entry> ReadIndex(byte[] b, byte[] magic, out string error)
        {
            error = null;
            List<Entry> list = new List<Entry>();
            if (b == null || b.Length < 0x30)
            {
                error = "文件太短";
                return list;
            }
            for (int i = 0; i < 4; i++)
            {
                if (b[i] != magic[i])
                {
                    error = "魔数不对（" + BitConverter.ToString(b, 0, 4) + "）";
                    return list;
                }
            }
            int n = (int)U32(b, 8);
            if (n <= 0 || n > 40)
            {
                error = "索引项数异常 " + n;
                return list;
            }
            for (int i = 0; i < n; i++)
            {
                int o = 0x30 + i * 0x20;
                if (o + 0x20 > b.Length)
                {
                    error = "索引表越界";
                    return list;
                }
                Entry e = new Entry
                {
                    Type = U32(b, o),
                    Size = U32(b, o + 4),
                    Count = U32(b, o + 0xC),
                    Offset = (int)U64(b, o + 0x10)
                };
                if (e.Size > 0x400 || e.Count > 0x400 || e.Size == 0)
                {
                    error = "记录长度异常 type=0x" + e.Type.ToString("x") + " size=" + e.Size + " count=" + e.Count;
                    return list;
                }
                long end = (long)e.Offset + (long)e.Count * (0x10 + e.Size);
                if (e.Offset < 0x30 || end > b.Length)
                {
                    error = "记录区越界 type=0x" + e.Type.ToString("x");
                    return list;
                }
                list.Add(e);
            }
            return list;
        }

        private static Entry Find(List<Entry> list, uint type)
        {
            foreach (Entry e in list) if (e.Type == type) return e;
            return null;
        }

        private static bool Plausible(byte[] b, int o)
        {
            long v = (long)U64(b, o);
            return v >= MinPlausibleMicro && v <= MaxPlausibleMicro;
        }

        /// <summary>在数据区找时间对：优先 dataStart+0x40，否则从 +0x10 起按 8 字节对齐扫，容差 2 秒。</summary>
        private static bool FindTimePair(byte[] b, int dataStart, int size, out int relative)
        {
            relative = -1;
            const long Tolerance = 2000000L;
            if (size >= 0x50 && Plausible(b, dataStart + 0x40) && Plausible(b, dataStart + 0x48))
            {
                long a = (long)U64(b, dataStart + 0x40);
                long c = (long)U64(b, dataStart + 0x48);
                if (Math.Abs(c - a) <= Tolerance)
                {
                    relative = 0x40;
                    return true;
                }
            }
            for (int o = 0x10; o + 16 <= size; o += 8)
            {
                if (!Plausible(b, dataStart + o) || !Plausible(b, dataStart + o + 8)) continue;
                long a = (long)U64(b, dataStart + o);
                long c = (long)U64(b, dataStart + o + 8);
                if (Math.Abs(c - a) <= Tolerance)
                {
                    relative = o;
                    return true;
                }
            }
            return false;
        }

        public sealed class PatchResult
        {
            public int Changed;
            public int Derived;
            public long MaxWhole;
            public string Detail = "";
            /// <summary>实际在 img 里 unlocked==1 且改写成功的 trophyid 列表（DB 只跟着改这些杯）。</summary>
            public List<int> ChangedIds = new List<int>();
            /// <summary>因为 img 里未解锁而跳过的目标 trophyid。</summary>
            public List<int> SkippedLockedIds = new List<int>();
        }

        public static int TrophyCount(byte[] title, out string error)
        {
            List<Entry> idx = ReadIndex(title, MagicTitle, out error);
            if (error != null) return 0;
            Entry e = Find(idx, 0x800);
            return e == null ? 0 : (int)e.Count;
        }

        /// <summary>改写 TRPTITLE 的每杯时间与最后解锁派生字段。只处理 img 内 unlocked==1 的杯。</summary>
        public static PatchResult PatchTitle(byte[] data, IDictionary<int, long> micros)
        {
            PatchResult result = new PatchResult();
            string error;
            List<Entry> idx = ReadIndex(data, MagicTitle, out error);
            if (error != null)
            {
                result.Detail = "TRPTITLE 解析失败：" + error;
                return result;
            }
            Entry e800 = Find(idx, 0x800);
            if (e800 == null)
            {
                result.Detail = "TRPTITLE 里没有 0x800 时间块";
                return result;
            }

            HashSet<int> seen = new HashSet<int>();
            long maxWhole = 0;
            int stride = 0x10 + (int)e800.Size;
            for (int i = 0; i < e800.Count; i++)
            {
                int rec = e800.Offset + i * stride;
                int id = (int)U32(data, rec + 0x10);
                int unlocked = (int)U32(data, rec + 0x14);
                seen.Add(id);
                long whole = WholeSecond((long)U64(data, rec + 0x20));
                long wanted;
                if (micros.TryGetValue(id, out wanted))
                {
                    if (unlocked != 1)
                    {
                        result.SkippedLockedIds.Add(id);
                    }
                    else
                    {
                        whole = WholeSecond(wanted);
                        W64(data, rec + 0x20, (ulong)whole);
                        W64(data, rec + 0x28, (ulong)whole);
                        result.Changed++;
                        result.ChangedIds.Add(id);
                    }
                }
                // 派生的「最后解锁时间」必须不小于原本就已解锁杯的最大时间
                if (whole > maxWhole && whole >= MinPlausibleMicro) maxWhole = whole;
            }

            result.MaxWhole = maxWhole;
            if (result.Changed > 0 && maxWhole > 0)
            {
                Entry e600 = Find(idx, 0x600);
                if (e600 != null && e600.Size >= 0x40)
                {
                    int s600 = 0x10 + (int)e600.Size;
                    for (int i = 0; i < e600.Count; i++)
                    {
                        int dataStart = e600.Offset + i * s600 + 0x10;
                        W64(data, dataStart + 0x30, (ulong)maxWhole);
                        W64(data, dataStart + 0x38, (ulong)maxWhole);
                        result.Derived++;
                    }
                }
                Entry e700 = Find(idx, 0x700);
                if (e700 != null && e700.Size >= 0x20 && e700.Count > 0)
                {
                    int dataStart = e700.Offset + 0x10;
                    W64(data, dataStart + 0x10, (ulong)maxWhole);
                    W64(data, dataStart + 0x18, (ulong)maxWhole);
                    result.Derived++;
                }
            }

            DateTime? maxUtc = FromMicro(maxWhole);
            result.Detail = "TRPTITLE 改了 " + result.Changed + " 杯（派生最后时间 " + result.Derived + " 处"
                + (maxUtc.HasValue ? "，最后时间 " + maxUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") : "")
                + "）";
            if (result.SkippedLockedIds.Count > 0)
                result.Detail += "；img 内未解锁跳过 " + result.SkippedLockedIds.Count + " 杯";
            return result;
        }

        /// <summary>改写 TRPTRANS 的同步记录时间（micros 应只包含 TRPTITLE 实际改成功的杯）。</summary>
        public static PatchResult PatchTrans(byte[] data, IDictionary<int, long> micros)
        {
            PatchResult result = new PatchResult();
            string error;
            List<Entry> idx = ReadIndex(data, MagicTrans, out error);
            if (error != null)
            {
                result.Detail = "TRPTRANS 解析失败：" + error;
                return result;
            }
            Entry e200 = Find(idx, 0x200);
            if (e200 == null)
            {
                result.Detail = "TRPTRANS 里没有 0x200 记录区";
                return result;
            }

            int stride = 0x10 + (int)e200.Size;
            int size = (int)e200.Size;
            int noPair = 0;
            for (int i = 0; i < e200.Count; i++)
            {
                int dataStart = e200.Offset + i * stride + 0x10;
                int seq = (int)U32(data, dataStart);
                int kind = (int)U32(data, dataStart + 4);
                if (kind == 0 || seq <= 0) continue;   // 空槽位 / 原版建档记录

                int trophyId = (int)U32(data, dataStart + 0x30);
                if (trophyId < 0 || trophyId > 0xFFFF) continue;

                long wanted;
                if (!micros.TryGetValue(trophyId, out wanted)) continue;
                int relative;
                if (!FindTimePair(data, dataStart, size, out relative))
                {
                    noPair++;
                    continue;
                }
                W64(data, dataStart + relative, (ulong)WholeSecond(wanted));
                W64(data, dataStart + relative + 8, (ulong)wanted);
                result.Changed++;
            }

            result.Detail = "TRPTRANS 改了 " + result.Changed + " 条同步记录"
                + (noPair > 0 ? "（" + noPair + " 条找不到时间对）" : "");
            return result;
        }
    }
}
