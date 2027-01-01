using System;
using System.Collections.Generic;
using System.IO;

namespace PkgStudio
{
    /// <summary>字节区间 [Start, End)，End 不含。</summary>
    internal struct ByteRange
    {
        public long Start;
        public long End;
        public ByteRange(long start, long end) { Start = start; End = end; }
        public long Length { get { return End - Start; } }
    }

    /// <summary>
    /// 稀疏区间缓存：网盘 Range 下载与本地压缩包流式解压都只把需要的字节放进来，
    /// 再以「随机读」的形式交给 PkgNeeded.FillFrom 解密、填 GameItem。
    /// 从不分配完整 PKG 大小的缓冲区。
    /// </summary>
    internal sealed class RangeBuffer
    {
        private sealed class Segment
        {
            public long Offset;
            public byte[] Data;
            public long End { get { return Offset + Data.Length; } }
        }

        private readonly List<Segment> segs = new List<Segment>();

        public void Put(long offset, byte[] data)
        {
            if (data == null || data.Length == 0) return;
            segs.Add(new Segment { Offset = offset, Data = data });
            segs.Sort(delegate (Segment a, Segment b) { return a.Offset.CompareTo(b.Offset); });

            List<Segment> merged = new List<Segment>();
            Segment cur = null;
            foreach (Segment s in segs)
            {
                if (cur == null)
                {
                    cur = s;
                    continue;
                }
                if (s.Offset <= cur.End)
                {
                    long newEnd = Math.Max(cur.End, s.End);
                    byte[] buf = new byte[newEnd - cur.Offset];
                    Buffer.BlockCopy(cur.Data, 0, buf, 0, cur.Data.Length);
                    // s 的前面可能与 cur 重叠：从 s 里跳过 (cur.Offset - s.Offset)，
                    // 再写到 buf 的 (s.Offset - cur.Offset) 处
                    int skipFromS = checked((int)Math.Max(0, cur.Offset - s.Offset));
                    int dstOffset = checked((int)Math.Max(0, s.Offset - cur.Offset));
                    int copyLen = Math.Min(s.Data.Length - skipFromS, buf.Length - dstOffset);
                    if (copyLen > 0)
                        Buffer.BlockCopy(s.Data, skipFromS, buf, dstOffset, copyLen);
                    cur = new Segment { Offset = cur.Offset, Data = buf };
                }
                else
                {
                    merged.Add(cur);
                    cur = s;
                }
            }
            if (cur != null) merged.Add(cur);
            segs.Clear();
            segs.AddRange(merged);
        }

        public bool Has(long offset, int count)
        {
            if (count <= 0) return true;
            long end = offset + count;
            foreach (Segment s in segs)
            {
                if (s.Offset <= offset && s.End >= end) return true;
                if (s.Offset > offset) break;
            }
            return false;
        }

        /// <summary>取精确 count 字节；缺任何一段就抛异常。</summary>
        public byte[] Read(long offset, int count)
        {
            if (count < 0) throw new ArgumentOutOfRangeException("count");
            byte[] result = new byte[count];
            int filled = 0;
            foreach (Segment s in segs)
            {
                if (s.End <= offset) continue;
                if (s.Offset >= offset + count) break;
                long from = Math.Max(offset, s.Offset);
                long to = Math.Min(offset + count, s.End);
                Buffer.BlockCopy(s.Data, (int)(from - s.Offset), result, (int)(from - offset),
                    checked((int)(to - from)));
                filled += (int)(to - from);
            }
            if (filled != count)
                throw new Exception("缺少字节区间 @" + offset + " 长度 " + count + "（已缓存 " + filled + "）");
            return result;
        }

        public void Clear() { segs.Clear(); }
    }

    /// <summary>从 PKG 头部解析条目表，算出「生成解锁包真正需要」的区间。</summary>
    internal sealed class PkgLayout
    {
        public sealed class Entry
        {
            public uint Id;
            public uint Flags1;
            public uint Flags2;
            public uint Offset;
            public uint Size;
            public bool Encrypted { get { return (Flags1 & 0x80000000u) != 0; } }
            public int KeyIndex { get { return (int)((Flags2 & 0xF000u) >> 12); } }
        }

        private const uint ID_ENTRY_KEYS = 0x0010;
        private const uint ID_NPTITLE = 0x0402;
        private const uint ID_NPBIND = 0x0403;
        private const uint ID_PARAM_SFO = 0x1000;
        private const uint ID_ICON0 = 0x1200;
        private const uint ID_TROPHY00 = 0x1400;
        private const uint ID_TROPHY99 = 0x1499;

        public List<Entry> All = new List<Entry>();
        public List<Entry> Targets = new List<Entry>();
        public long TotalSize;

        public static PkgLayout Parse(byte[] head, out string error)
        {
            return Parse(head, head == null ? 0 : head.Length, out error);
        }

        public static PkgLayout Parse(byte[] head, int length, out string error)
        {
            error = null;
            PkgLayout lay = new PkgLayout();
            if (head == null || length > head.Length) length = head == null ? 0 : head.Length;
            if (head == null || length < 0x40
                || head[0] != 0x7F || head[1] != 0x43 || head[2] != 0x4E || head[3] != 0x54)
            {
                error = "不是 PS4 PKG（magic 不对）";
                return null;
            }
            uint count = BE32(head, 0x10);
            uint table = BE32(head, 0x18);
            if (count == 0 || count > 8192 || table == 0
                || (long)table + (long)count * 32L > length)
            {
                error = "条目表超出已读取的头部（count=" + count + " table=" + table + "）";
                return null;
            }

            for (int i = 0; i < count; i++)
            {
                int p = checked((int)(table + i * 32L));
                Entry e = new Entry
                {
                    Id = BE32(head, p),
                    Flags1 = BE32(head, p + 8),
                    Flags2 = BE32(head, p + 12),
                    Offset = BE32(head, p + 16),
                    Size = BE32(head, p + 20)
                };
                lay.All.Add(e);
                if ((long)e.Offset + e.Size > lay.TotalSize)
                    lay.TotalSize = (long)e.Offset + e.Size;

                if (e.Id == ID_PARAM_SFO || e.Id == ID_NPTITLE || e.Id == ID_NPBIND
                    || e.Id == ID_ICON0 || (e.Id >= ID_TROPHY00 && e.Id <= ID_TROPHY99))
                    lay.Targets.Add(e);
            }
            return lay;
        }

        /// <summary>按 offset 排序合并后的必读区间（含解密所需的 passcode / ENTRY_KEYS）。</summary>
        public List<ByteRange> NeededRanges()
        {
            List<ByteRange> rs = new List<ByteRange>();
            bool needCrypto = false;
            foreach (Entry e in Targets)
                if (e.Encrypted) needCrypto = true;

            if (needCrypto)
            {
                rs.Add(new ByteRange(0x2400, 0x2500)); // passcode 解密数据
                foreach (Entry e in All)
                    if (e.Id == ID_ENTRY_KEYS && e.Size >= 2048)
                        rs.Add(new ByteRange(e.Offset, e.Offset + 2048));
            }
            foreach (Entry e in Targets)
            {
                if (e.Size <= 0) continue;
                if (e.Size > 64 * 1024 * 1024)
                    throw new Exception("目标条目异常巨大: 0x" + e.Id.ToString("X4") + " / " + e.Size + "B");
                rs.Add(new ByteRange(e.Offset, (long)e.Offset + e.Size));
            }
            return Merge(rs);
        }

        public static List<ByteRange> Merge(List<ByteRange> input)
        {
            List<ByteRange> list = new List<ByteRange>(input);
            list.Sort(delegate (ByteRange a, ByteRange b) { return a.Start.CompareTo(b.Start); });
            List<ByteRange> outp = new List<ByteRange>();
            foreach (ByteRange r in list)
            {
                if (r.End <= r.Start) continue;
                if (outp.Count == 0 || r.Start > outp[outp.Count - 1].End)
                    outp.Add(r);
                else if (r.End > outp[outp.Count - 1].End)
                    outp[outp.Count - 1] = new ByteRange(outp[outp.Count - 1].Start, r.End);
            }
            return outp;
        }

        private static uint BE32(byte[] b, int o)
        {
            return ((uint)b[o] << 24) | ((uint)b[o + 1] << 16) | ((uint)b[o + 2] << 8) | b[o + 3];
        }
    }

    /// <summary>
    /// 把多个分卷文件当成一条连续只读流，不合并落盘。
    /// 支持 .7z.001 / .zip.001 / .z01 / .part1.rar / .r00 / .pkg.001 / .part1 / .001 等。
    /// </summary>
    internal sealed class ConcatStream : Stream
    {
        private readonly List<string> parts;
        private readonly List<long> sizes = new List<long>();
        private readonly List<long> starts = new List<long>();
        private readonly long length;
        private long pos;
        private int curIndex = -1;
        private FileStream cur;

        public ConcatStream(List<string> partPaths)
        {
            parts = new List<string>(partPaths);
            long acc = 0;
            foreach (string p in parts)
            {
                long sz = new FileInfo(p).Length;
                starts.Add(acc);
                sizes.Add(sz);
                acc += sz;
            }
            length = acc;
        }

        public static ConcatStream FromFiles(List<string> partPaths) { return new ConcatStream(partPaths); }

        public override bool CanRead { get { return true; } }
        public override bool CanSeek { get { return true; } }
        public override bool CanWrite { get { return false; } }
        public override long Length { get { return length; } }
        public override long Position
        {
            get { return pos; }
            set { if (value < 0 || value > length) throw new ArgumentOutOfRangeException("value"); pos = value; }
        }

        private void OpenFor(long offset)
        {
            int idx = -1;
            for (int i = 0; i < starts.Count; i++)
            {
                if (offset < starts[i] + sizes[i]) { idx = i; break; }
            }
            if (idx == curIndex && cur != null)
            {
                // 同一个分卷内再次随机读：必须真正 seek 到新偏移。
                // 以前这里直接 return，cur.Position 还停在上次读完的位置，
                // 单文件 .pkg / 同一分卷内多次读取会读到错误字节（解密后花屏）。
                long wantPos = offset - starts[idx];
                if (cur.Position != wantPos) cur.Position = wantPos;
                return;
            }
            if (cur != null) { cur.Dispose(); cur = null; }
            curIndex = idx;
            if (idx >= 0)
            {
                cur = new FileStream(parts[idx], FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                    65536, FileOptions.RandomAccess);
                cur.Position = offset - starts[idx];
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (count == 0 || pos >= length) return 0;
            OpenFor(pos);
            if (cur == null) return 0;
            int want = (int)Math.Min(count, starts[curIndex] + sizes[curIndex] - pos);
            int n = cur.Read(buffer, offset, want);
            pos += n;
            return n;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            long target = origin == SeekOrigin.Begin ? offset :
                          origin == SeekOrigin.Current ? pos + offset : length + offset;
            if (target < 0 || target > length) throw new ArgumentOutOfRangeException("offset");
            pos = target;
            return pos;
        }

        public override void Flush() { }
        public override void SetLength(long value) { throw new NotSupportedException(); }
        public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
        protected override void Dispose(bool disposing)
        {
            if (cur != null) { cur.Dispose(); cur = null; }
            base.Dispose(disposing);
        }
    }

        /// <summary>
        /// 顺序消费一条不可 Seek 的流（例如 7z -so 的 stdout），只把指定区间读进 RangeBuffer。
        /// startOffset 是流当前位置对应的原始文件偏移；遇到最后一个所需区间末尾立刻停止。
        /// </summary>
        internal static class SequentialPrefetch
        {
            public static void ReadRanges(Stream src, long startOffset, List<ByteRange> ranges,
                RangeBuffer buf, Action<long> onDelta, Func<bool> cancelled)
            {
                List<ByteRange> rs = PkgLayout.Merge(ranges);
                if (rs.Count == 0) return;
                long maxEnd = rs[rs.Count - 1].End;
                long pos = startOffset;
                byte[] chunk = new byte[262144];
                int ri = 0;
                while (pos < maxEnd)
                {
                    if (cancelled != null && cancelled()) return;
                    int want = (int)Math.Min(chunk.Length, maxEnd - pos);
                    int n = src.Read(chunk, 0, want);
                    if (n <= 0) break;
                    long segStart = pos;
                    long segEnd = pos + n;
                    while (ri < rs.Count && rs[ri].End <= segStart) ri++;
                    for (int k = ri; k < rs.Count && rs[k].Start < segEnd; k++)
                    {
                        long from = Math.Max(segStart, rs[k].Start);
                        long to = Math.Min(segEnd, rs[k].End);
                        byte[] part = new byte[to - from];
                        Buffer.BlockCopy(chunk, (int)(from - segStart), part, 0, part.Length);
                        buf.Put(from, part);
                    }
                    pos = segEnd;
                    if (onDelta != null) onDelta(n);
                }
            }
        }
}
