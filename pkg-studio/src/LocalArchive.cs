using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace PkgStudio
{
    /// <summary>
    /// 本地压缩分块包按需读取：支持 .pkg.001 等分块 PKG，以及 7z / zip / rar 分卷压缩包。
    /// 不把压缩包整体解压、也不落地完整 PKG：
    ///   1) 分块 PKG：ConcatStream 虚拟拼接，直接随机读条目表与目标条目；
    ///   2) 压缩包：列目录定位里面的 .pkg（或直接的 sfo/nptitle/npbind/trp），
    ///      再用 7za/UnRAR 的 stdout 流式输出，只消费「头部 + 条目表 + 命中条目」区间，
    ///      读齐立刻终止解压进程，跳过游戏本体。
    /// </summary>
    internal static class LocalArchive
    {
        public sealed class EntryInfo
        {
            public string Path;
            public long Size;
        }

        private static readonly Regex ReNumeric = new Regex(@"^(.*)\.(\d{3})$", RegexOptions.IgnoreCase);
        private static readonly Regex ReZ = new Regex(@"^(.*)\.z(\d{2})$", RegexOptions.IgnoreCase);
        private static readonly Regex ReR = new Regex(@"^(.*)\.r(\d{2})$", RegexOptions.IgnoreCase);
        private static readonly Regex RePart = new Regex(@"^(.*)\.part(\d+)(\.[^.]+)?$", RegexOptions.IgnoreCase);

        public static string ToolPath(string exeName)
        {
            string local = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "native", exeName);
            if (File.Exists(local)) return local;
            string beside = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, exeName);
            if (File.Exists(beside)) return beside;
            return exeName; // 试着走 PATH
        }

        /// <summary>从用户选中的首卷，自动找出同系列的全部分卷并按顺序排列。</summary>
        public static List<string> FindVolumes(string first)
        {
            List<string> res = new List<string>();
            if (string.IsNullOrEmpty(first) || !File.Exists(first)) return res;
            string dir = Path.GetDirectoryName(first);
            string name = Path.GetFileName(first);
            string stem = null;     // 分卷前缀（不含扩展名）
            string finalArchive = null; // .z01/.r00 系列的最后一卷 .zip/.rar
            string volExt = "";     // 分卷扩展名里数字前的固定部分（".part" / ".z" / ".r"）
            int start = 0;
            string suffix = "";
            string padFmt = "D3";
            int mode = 0; // 0=单文件 1=.001 2=.partN.ext 3=.zNN/.rNN

            Match m = ReNumeric.Match(name);
            if (m.Success)
            {
                mode = 1; stem = m.Groups[1].Value; start = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            }
            else
            {
                m = RePart.Match(name);
                if (m.Success)
                {
                    mode = 2; stem = m.Groups[1].Value;
                    start = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                    suffix = m.Groups[3].Value; volExt = ".part"; padFmt = "D1";
                }
                else
                {
                    m = ReZ.Match(name);
                    if (m.Success)
                    {
                        mode = 3; stem = m.Groups[1].Value;
                        start = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                        volExt = ".z"; padFmt = "D2"; finalArchive = stem + ".zip";
                    }
                    else
                    {
                        m = ReR.Match(name);
                        if (m.Success)
                        {
                            mode = 3; stem = m.Groups[1].Value;
                            start = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                            volExt = ".r"; padFmt = "D2"; finalArchive = stem + ".rar";
                        }
                    }
                }
            }

            if (stem == null) { res.Add(first); return res; }

            // 从首卷编号往后连续收集（允许从 0 或 2 起）
            int no = start;
            for (int k = 0; k < 10000; k++)
            {
                string tail = mode == 1 ? "." + no.ToString(padFmt, CultureInfo.InvariantCulture)
                    : mode == 2 ? volExt + no.ToString(CultureInfo.InvariantCulture) + suffix
                    : volExt + no.ToString(padFmt, CultureInfo.InvariantCulture);
                string p = Path.Combine(dir, stem + tail);
                if (!File.Exists(p)) break;
                res.Add(p);
                no++;
            }

            if (finalArchive != null)
            {
                string baseArchive = Path.Combine(dir, finalArchive);
                if (File.Exists(baseArchive) && !res.Contains(baseArchive)) res.Add(baseArchive);
            }
            if (res.Count == 0) res.Add(first);
            return res;
        }

        public static string DetectFormat(List<string> volumes)
        {
            if (volumes == null || volumes.Count == 0) return "";
            using (FileStream fs = new FileStream(volumes[0], FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                byte[] h = new byte[8];
                int n = fs.Read(h, 0, 8);
                if (n >= 4 && h[0] == 0x7F && h[1] == 0x43 && h[2] == 0x4E && h[3] == 0x54) return "pkg";
                if (n >= 6 && h[0] == 0x37 && h[1] == 0x7A && h[2] == 0xBC && h[3] == 0xAF && h[4] == 0x27 && h[5] == 0x1C) return "7z";
                if (n >= 4 && h[0] == 0x50 && h[1] == 0x4B && h[2] == 0x03 && h[3] == 0x04) return "zip";
                if (n >= 4 && h[0] == 0x52 && h[1] == 0x61 && h[2] == 0x72 && h[3] == 0x21) return "rar";
            }
            return "";
        }

        /// <summary>主入口：把本地分块 PKG 或压缩分卷里的游戏元数据填入 GameItem。</summary>
        public static void Fill(string firstVolume, string password, GameItem item,
            Action<string> log, Action<long> consumed, Func<bool> cancelled)
        {
            List<string> volumes = FindVolumes(firstVolume);
            if (volumes.Count == 0) throw new Exception("找不到分卷文件: " + firstVolume);
            string fmt = DetectFormat(volumes);
            if (fmt.Length == 0) throw new Exception("不认识的文件格式，前 8 字节不是 PKG / 7z / ZIP / RAR");
            if (log != null) log("识别为 " + fmt.ToUpperInvariant() + "，" + volumes.Count + " 个分卷，总大小 "
                + FormatSize(TotalSize(volumes)));

            if (fmt == "pkg")
            {
                using (ConcatStream cs = ConcatStream.FromFiles(volumes))
                {
                    byte[] head = ReadExact(cs, 0, checked((int)Math.Min(1024L * 1024, cs.Length)));
                    string err;
                    PkgLayout lay = PkgLayout.Parse(head, out err);
                    if (lay == null)
                        throw new Exception("分块 PKG 头部解析失败：" + err + "（前 " + head.Length + " 字节）");
                    List<ByteRange> ranges = PkgLayout.Merge(AddRange(new List<ByteRange>(), new ByteRange(0, head.Length), lay.NeededRanges()));
                    RangeBuffer buf = new RangeBuffer();
                    buf.Put(0, head);
                    if (consumed != null) consumed(head.Length);
                    // 虚拟流可随机 Seek，逐个区间读取即可，不需要消耗其他部分
                    foreach (ByteRange r in lay.NeededRanges())
                    {
                        if (cancelled != null && cancelled()) throw new OperationCanceledException();
                        if (buf.Has(r.Start, checked((int)r.Length))) continue;
                        buf.Put(r.Start, ReadExact(cs, r.Start, checked((int)r.Length)));
                        if (consumed != null) consumed(r.Length);
                    }
                    PkgNeeded.FillFrom(delegate(long off, int cnt) { return buf.Read(off, cnt); },
                        lay.TotalSize, item, "本地分块PKG");
                }
                return;
            }

            // ===== 压缩包分卷：用 7za / UnRAR 流式按需提取 =====
            bool isRar = fmt == "rar";
            string tool = ToolPath(isRar ? "UnRAR.exe" : "7za.exe");
            string archive = volumes[0];
            List<EntryInfo> entries = isRar
                ? ListRar(tool, archive, password)
                : List7z(tool, archive, password);
            if (log != null) log("压缩包目录：" + entries.Count + " 个文件");

            // 优先找包内的 .pkg；找不到就直接找四件套/奖杯文件
            EntryInfo pkg = null;
            foreach (EntryInfo e in entries)
                if (e.Path.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase)
                    && (pkg == null || e.Size > pkg.Size)) pkg = e;

            if (pkg != null)
            {
                if (log != null) log("流式提取包内 PKG：" + pkg.Path + "（" + FormatSize(pkg.Size) + "），不整体解压");
                ExtractPkgFromStream(tool, archive, pkg.Path, password, item, log, consumed, cancelled);
                return;
            }

            ExtractLooseFiles(tool, archive, entries, password, item, log, consumed, cancelled);
        }

        private static List<ByteRange> AddRange(List<ByteRange> a, ByteRange r, List<ByteRange> b)
        {
            a.Add(r);
            a.AddRange(b);
            return PkgLayout.Merge(a);
        }

        /// <summary>
        /// 从 7za/UnRAR 的 stdout 流里按 PKG 条目表筛选目标区间，读齐即杀进程。
        /// </summary>
        private static void ExtractPkgFromStream(string tool, string archive, string entryPath, string password,
            GameItem item, Action<string> log, Action<long> consumed, Func<bool> cancelled)
        {
            using (StreamProc proc = StreamProc.Start(tool, BuildExtractArgs(IsUnrar(tool), archive, entryPath, password)))
            {
                Stream src = proc.StandardOutput;
                RangeBuffer buf = new RangeBuffer();
                long pos = 0;
                byte[] buf1m = new byte[1024 * 1024];
                PkgLayout lay = null;
                string err = null;

                // 先顺序读最多 16MB 找到完整条目表（一般 1MB 内就够了）
                for (int attempt = 0; attempt < 16 && lay == null; attempt++)
                {
                    int n = ReadSome(src, buf1m, 0, buf1m.Length);
                    if (n <= 0) break;
                    byte[] slice = new byte[n];
                    Buffer.BlockCopy(buf1m, 0, slice, 0, n);
                    buf.Put(pos, slice);
                    pos += n;
                    if (consumed != null) consumed(n);
                    lay = PkgLayout.Parse(buf.Read(0, checked((int)Math.Min(pos, 0x1000000))), out err);
                    if (lay == null && !err.Contains("条目表超出")) break;
                }
                if (lay == null) throw new Exception("包内 PKG 头部解析失败：" + err);
                if (log != null) log("包内 PKG：" + lay.All.Count + " 条目，命中 " + lay.Targets.Count + " 个目标条目");

                // buf 已有 [0, pos)，从流当前位置 pos 续读剩余命中区间即可
                List<ByteRange> ranges = lay.NeededRanges();
                SequentialPrefetch.ReadRanges(src, pos, ranges, buf, consumed, cancelled);
                proc.Stop(); // 立即终止，不再解压后面的游戏本体
                if (cancelled != null && cancelled()) throw new OperationCanceledException();
                PkgNeeded.FillFrom(delegate(long off, int cnt) { return buf.Read(off, cnt); },
                    lay.TotalSize, item, "分块流式");
            }
        }

        private static void ExtractLooseFiles(string tool, string archive, List<EntryInfo> entries, string password,
            GameItem item, Action<string> log, Action<long> consumed, Func<bool> cancelled)
        {
            foreach (EntryInfo e in entries)
            {
                if (cancelled != null && cancelled()) throw new OperationCanceledException();
                string low = e.Path.Replace('\\', '/');
                string name = low.Substring(low.LastIndexOf('/') + 1);
                byte[] data = null;
                if (name == "param.sfo" || name == "nptitle.dat" || name == "npbind.dat"
                    || name == "icon0.png" || (name.StartsWith("trophy", StringComparison.OrdinalIgnoreCase)
                        && name.EndsWith(".trp", StringComparison.OrdinalIgnoreCase)))
                {
                    data = ExtractBytes(tool, archive, e.Path, password);
                    if (consumed != null) consumed(data.Length);
                    if (log != null) log("提取 " + name + " " + data.Length + " B");
                }
                if (data == null) continue;
                if (name == "param.sfo") item.Param = data;
                else if (name == "nptitle.dat") item.Nptitle = data;
                else if (name == "npbind.dat") item.Npbind = data;
                else if (name == "icon0.png") item.Icon0 = data;
                else
                {
                    if (item.Trophies == null) item.Trophies = new List<byte[]>();
                    item.Trophies.Add(data);
                }
            }
            if (item.Trophies != null && item.Trophies.Count > 0) item.Trophy = item.Trophies[0];
            if (item.Param != null)
            {
                item.Title = Sfo.Get(item.Param, "TITLE");
                item.TitleId = Sfo.Get(item.Param, "TITLE_ID");
                item.ContentId = Sfo.Get(item.Param, "CONTENT_ID");
                item.Category = Sfo.Get(item.Param, "CATEGORY");
                item.AppVer = Sfo.Get(item.Param, "APP_VER");
                item.Kind = GameItem.KindOf(item.Category);
            }
            if (item.Param == null || item.Nptitle == null || item.Npbind == null)
                throw new Exception("压缩包里未找到 param.sfo / nptitle.dat / npbind.dat 四件套，无法生成解锁包");
        }

        internal static bool IsUnrar(string tool)
        {
            return Path.GetFileName(tool).StartsWith("unrar", StringComparison.OrdinalIgnoreCase);
        }

        internal static string BuildExtractArgs(bool unrar, string archive, string entryPath, string password)
        {
            if (unrar)
                return "p -inul " + PwdArg(true, password) + Quote(archive) + " " + Quote(entryPath);
            return "e -so " + PwdArg(false, password) + Quote(archive) + " " + Quote(entryPath);
        }

        private static string PwdArg(bool unrar, string password)
        {
            if (string.IsNullOrEmpty(password)) return unrar ? "-p- " : "";
            return "-p" + Quote(password) + " ";
        }

        private static List<EntryInfo> List7z(string tool, string archive, string password)
        {
            List<EntryInfo> list = new List<EntryInfo>();
            string output = RunText(tool, "l -slt " + PwdArg(false, password) + Quote(archive));
            string curPath = null;
            foreach (string raw in output.Replace("\r\n", "\n").Split('\n'))
            {
                string line = raw.Trim();
                if (line.StartsWith("Path = ", StringComparison.Ordinal)) curPath = line.Substring(7).Trim();
                else if (line.StartsWith("Size = ", StringComparison.Ordinal) && curPath != null)
                {
                    long sz;
                    if (long.TryParse(line.Substring(7).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out sz))
                        list.Add(new EntryInfo { Path = curPath, Size = sz });
                    curPath = null;
                }
                else if (line.Length == 0) curPath = null;
            }
            return list;
        }

        private static readonly Regex ReRarList = new Regex(
            @"^\s*[dD\.\-a-zA-Z]+\s+(\d+)\s+\d{4}-\d{2}-\d{2}\s+\d{2}:\d{2}\s+(.+)$",
            RegexOptions.Compiled);

        internal static List<EntryInfo> ListRar(string tool, string archive, string password)
        {
            List<EntryInfo> list = new List<EntryInfo>();
            // UnRAR 的 l -v 输出同时给大小和真实路径（本地 ANSI 代码页，RunText 已按工具选编码）
            string output = RunText(tool, "l -v " + PwdArg(true, password) + Quote(archive));
            foreach (string raw in output.Replace("\r\n", "\n").Split('\n'))
            {
                Match m = ReRarList.Match(raw);
                if (!m.Success) continue;
                string path = m.Groups[2].Value.Trim();
                if (path.Length == 0 || path.EndsWith("\\", StringComparison.Ordinal)) continue;
                long sz;
                if (long.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out sz))
                    list.Add(new EntryInfo { Path = path, Size = sz });
            }
            if (list.Count > 0) return list;

            // 兜底：老版本 UnRAR 或本地化格式变化时只取路径
            string lb = RunText(tool, "lb " + PwdArg(true, password) + Quote(archive));
            foreach (string raw in lb.Replace("\r\n", "\n").Split('\n'))
            {
                string s = raw.Trim();
                if (s.Length > 0 && !s.StartsWith("UnRAR", StringComparison.OrdinalIgnoreCase)
                    && !s.StartsWith("RAR ", StringComparison.OrdinalIgnoreCase))
                    list.Add(new EntryInfo { Path = s, Size = 0 });
            }
            return list;
        }

        private static byte[] ExtractBytes(string tool, string archive, string entryPath, string password)
        {
            using (StreamProc proc = StreamProc.Start(tool, BuildExtractArgs(IsUnrar(tool), archive, entryPath, password)))
            using (MemoryStream ms = new MemoryStream())
            {
                byte[] buf = new byte[131072];
                int n;
                while ((n = proc.StandardOutput.Read(buf, 0, buf.Length)) > 0)
                {
                    if (ms.Length + n > 64 * 1024 * 1024) throw new Exception("解出的文件超过 64MB，已中止");
                    ms.Write(buf, 0, n);
                }
                proc.Wait(15000);
                return ms.ToArray();
            }
        }

        private static string RunText(string tool, string args)
        {
            ProcessStartInfo psi = new ProcessStartInfo(tool, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                // 7za 输出 UTF-8；UnRAR 输出 Windows 本地 ANSI（中文系统为 GBK/CP936），
                // 用 Encoding.Default 解码，否则含中文目录的 RAR 路径会变成乱码导致提取失败。
                StandardOutputEncoding = IsUnrar(tool) ? Encoding.Default : Encoding.UTF8,
                StandardErrorEncoding = IsUnrar(tool) ? Encoding.Default : Encoding.UTF8
            };
            using (Process p = Process.Start(psi))
            {
                string outp = p.StandardOutput.ReadToEnd();
                string errp = p.StandardError.ReadToEnd();
                p.WaitForExit(120000);
                if (p.ExitCode != 0 && string.IsNullOrEmpty(outp))
                    throw new Exception("读取压缩包目录失败（exit " + p.ExitCode + "）：" + errp.Trim());
                return outp;
            }
        }

        private static byte[] ReadExact(Stream s, long offset, int count)
        {
            byte[] b = new byte[count];
            if (s.Position != offset) s.Seek(offset, SeekOrigin.Begin);
            int got = 0;
            while (got < count)
            {
                int n = s.Read(b, got, count - got);
                if (n <= 0) throw new Exception("分块数据不完整 @" + offset + " 需要 " + count + " 实际 " + got);
                got += n;
            }
            return b;
        }

        internal static int ReadSome(Stream s, byte[] buf, int off, int count)
        {
            int got = 0;
            while (got < count)
            {
                int n = s.Read(buf, off + got, count - got);
                if (n <= 0) break;
                got += n;
            }
            return got;
        }

        private static long TotalSize(List<string> paths)
        {
            long total = 0;
            foreach (string p in paths) total += new FileInfo(p).Length;
            return total;
        }

        private static string Quote(string s) { return "\"" + s + "\""; }

        private static string FormatSize(long b)
        {
            if (b >= 1024L * 1024 * 1024) return (b / 1024.0 / 1024 / 1024).ToString("F2") + " GB";
            if (b >= 1024L * 1024) return (b / 1024.0 / 1024).ToString("F1") + " MB";
            return (b / 1024.0).ToString("F1") + " KB";
        }

        /// <summary>7za/UnRAR 子进程，stdout 以二进制流按需消费，跑完或读齐后立刻结束。</summary>
        internal sealed class StreamProc : IDisposable
        {
            private readonly Process p;
            public Stream StandardOutput { get { return p.StandardOutput.BaseStream; } }

            private StreamProc(Process p) { this.p = p; }

            public static StreamProc Start(string tool, string args)
            {
                ProcessStartInfo psi = new ProcessStartInfo(tool, args)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                Process p = Process.Start(psi);
                p.ErrorDataReceived += delegate { }; // 排空 stderr，避免缓冲区满卡住
                p.BeginErrorReadLine();
                return new StreamProc(p);
            }

            public void Wait(int ms) { try { p.WaitForExit(ms); } catch { } }

            public void Stop()
            {
                try
                {
                    p.StandardOutput.Close();
                    if (!p.WaitForExit(1500))
                    {
                        try { p.Kill(); } catch { }
                        p.WaitForExit(3000);
                    }
                }
                catch { }
            }

            public void Dispose()
            {
                Stop();
                try { p.Dispose(); } catch { }
            }
        }
    }
}
