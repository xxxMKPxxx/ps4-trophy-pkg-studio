using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace PkgStudio
{
    /// <summary>
    /// 网盘直链统一入口：.pkg 走按条目 Range；RAR / ZIP 分卷压缩包走「只下开头 N MB → 解出 PKG 元数据前缀」。
    /// 移植自 Trophy Unlocker Pro 的 RemotePkgExtractor 流程（.pkg 本体一行字节都不用碰，
    /// 压缩包也只解到条目表与命中条目为止，不整体下载、不解压整个游戏）。
    /// </summary>
    internal static class RemoteArchive
    {
        private const long MaxBytes = 2000L * 1024 * 1024;

        /// <summary>数据不够时用来触发下载量翻倍重试。</summary>
        private sealed class NeedMoreException : Exception
        {
            public NeedMoreException(string message) : base(message) { }
        }

        public static string DetectFormat(byte[] head)
        {
            if (head == null || head.Length < 4) return "";
            if (head[0] == 0x7F && head[1] == 0x43 && head[2] == 0x4E && head[3] == 0x54) return "pkg";
            if (head.Length >= 6 && head[0] == 0x37 && head[1] == 0x7A && head[2] == 0xBC
                && head[3] == 0xAF && head[4] == 0x27 && head[5] == 0x1C) return "7z";
            if (head[0] == 0x50 && head[1] == 0x4B && head[2] == 0x03 && head[3] == 0x04) return "zip";
            if (head[0] == 0x52 && head[1] == 0x61 && head[2] == 0x72 && head[3] == 0x21) return "rar";
            return "";
        }

        /// <summary>
        /// 统一入口。downloadBytes 是界面上的「下载量(MIB)」，压缩包分卷按它作为首轮下载量。
        /// 返回总共从网络取回的字节数。
        /// </summary>
        public static long Fetch(string url, string cookie, string password, long downloadBytes,
            GameItem item, Action<string> log, Action<long> downloaded, Func<bool> cancelled)
        {
            long total = 0;
            Action<long> add = delegate (long n)
            {
                total += n;
                if (downloaded != null) downloaded(n);
            };

            RemoteFetch.VolumeInfo vol = RemoteFetch.VolumeOf(url);
            if (vol != null && vol.Index > 1)
                throw new Exception("这条直链是分卷序列的第 " + vol.Index
                    + " 卷，同系列只需要第 1 卷（part01 / .001）的直链，请只贴首卷 URL。");

            long probeBytes = Math.Min(downloadBytes, 1024L * 1024);
            if (probeBytes < 0x10000) probeBytes = 0x10000;
            byte[] probe = RemoteFetch.DownloadHead(url, probeBytes, cookie, null, cancelled);
            if (probe.Length < 8) throw new Exception("没有取到数据，直链可能已失效，或者服务器拒绝了请求。");
            add(probe.Length);
            if (cancelled != null && cancelled()) throw new OperationCanceledException();

            string fmt = DetectFormat(probe);
            if (log != null) log("文件格式：" + (fmt.Length > 0 ? fmt.ToUpperInvariant() : "未知"));
            if (fmt == "pkg")
            {
                RemoteFetch.ReadPkgRanges(url, cookie, probe, item, log, add, cancelled);
                return total;
            }
            if (fmt == "7z")
                throw new Exception("这是 7z 压缩包（.7z / .7z.001）。7z 的文件目录写在压缩流末尾、分卷还要全部卷到齐，"
                    + "在线只取片段走不通。请下载到本地后用「本地压缩分块提取」。");
            if (fmt != "rar" && fmt != "zip")
                throw new Exception("直链开头既不是 .pkg 也不是 RAR / ZIP（前 8 字节："
                    + BitConverter.ToString(probe, 0, Math.Min(8, probe.Length)) + "）。直链可能已失效返回了错误页面。");

            long bytes = Math.Min(Math.Max(downloadBytes, 1024L * 1024), MaxBytes);
            for (int attempt = 0; attempt < 6; attempt++)
            {
                string tmp = TempPath(fmt);
                try
                {
                    if (log != null) log("下载前 " + FormatSize(bytes) + " 用于解析（第 " + (attempt + 1) + " 次）");
                    long got = RemoteFetch.DownloadFileHead(url, cookie, bytes, tmp, add, cancelled);
                    if (got < 65536)
                        throw new Exception("只下载到 " + got + " 字节，直链可能已失效或服务器拒绝了请求。");
                    if (cancelled != null && cancelled()) throw new OperationCanceledException();

                    if (fmt == "rar") ProcessRar(tmp, password, item, log, cancelled);
                    else ProcessZip(tmp, password, item, log, cancelled);
                    return total;
                }
                catch (NeedMoreException ex)
                {
                    if (log != null) log("数据不够（" + ex.Message + "），下载量翻倍重试");
                    if (bytes >= MaxBytes)
                        throw new Exception("已经下载到 " + FormatSize(bytes) + " 还是不够：" + ex.Message);
                    bytes = Math.Min(bytes * 2, MaxBytes);
                }
                finally
                {
                    TryDelete(tmp);
                }
            }
            throw new Exception("重试多次仍无法从压缩包里解析出 PKG 元数据");
        }

        // ===== RAR =====

        private static void ProcessRar(string archive, string password, GameItem item,
            Action<string> log, Func<bool> cancelled)
        {
            string tool = LocalArchive.ToolPath("UnRAR.exe");
            List<LocalArchive.EntryInfo> entries = LocalArchive.ListRar(tool, archive, password);
            if (log != null) log("压缩包目录：" + entries.Count + " 个文件");
            LocalArchive.EntryInfo pkg = PickPkg(entries);
            if (pkg == null)
                throw new NeedMoreException("压缩包里没找到 .pkg（列目录 " + entries.Count + " 个文件）");
            if (log != null) log("包内 PKG：" + pkg.Path + "（" + FormatSize(pkg.Size) + "），只解出元数据区");

            using (LocalArchive.StreamProc proc = LocalArchive.StreamProc.Start(tool,
                LocalArchive.BuildExtractArgs(true, archive, pkg.Path, password)))
            {
                Stream src = proc.StandardOutput;
                try
                {
                    FillFromPkgStream(src, "网盘分卷RAR", item, log, cancelled);
                }
                finally
                {
                    proc.Stop();
                }
            }
        }

        // ===== ZIP =====

        private sealed class ZipEntry
        {
            public string Name;
            public long DataOffset;
            public long CompressedSize;
            public long UncompressedSize;
            public int Method;
            public bool Encrypted;
        }

        private static ZipEntry FindZipPkg(string zipPath)
        {
            using (FileStream fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                byte[] h = new byte[30];
                long pos = 0;
                while (pos + 30 <= fs.Length)
                {
                    fs.Position = pos;
                    if (fs.Read(h, 0, 30) < 30) break;
                    if (!(h[0] == 0x50 && h[1] == 0x4B && h[2] == 0x03 && h[3] == 0x04)) break;
                    int flags = BitConverter.ToUInt16(h, 6);
                    int method = BitConverter.ToUInt16(h, 8);
                    uint csize = BitConverter.ToUInt32(h, 18);
                    uint usize = BitConverter.ToUInt32(h, 22);
                    int nameLen = BitConverter.ToUInt16(h, 26);
                    int extraLen = BitConverter.ToUInt16(h, 28);
                    byte[] nameBytes = new byte[nameLen];
                    if (nameLen > 0)
                    {
                        fs.Position = pos + 30;
                        if (fs.Read(nameBytes, 0, nameLen) < nameLen) break;
                    }
                    string name = Encoding.UTF8.GetString(nameBytes);
                    long dataStart = pos + 30 + nameLen + extraLen;
                    if (name.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase))
                    {
                        return new ZipEntry
                        {
                            Name = name,
                            DataOffset = dataStart,
                            CompressedSize = csize,
                            UncompressedSize = usize,
                            Method = method,
                            Encrypted = (flags & 1) != 0
                        };
                    }
                    if (csize == 0 && !(name.EndsWith("/", StringComparison.Ordinal)))
                        break; // 用了数据描述符，后面没法按本地文件头继续跳
                    pos = dataStart + csize;
                }
            }
            return null;
        }

        private static void ProcessZip(string archive, string password, GameItem item,
            Action<string> log, Func<bool> cancelled)
        {
            ZipEntry e = FindZipPkg(archive);
            if (e == null)
                throw new NeedMoreException("ZIP 里没找到 .pkg（可能是分卷数据不够，或包内不是 PKG）");
            if (e.Encrypted)
                throw new Exception("这个 ZIP 带密码，在线只取片段暂不支持；请下载到本地后用「本地压缩分块提取」。");
            if (e.Method != 0 && e.Method != 8)
                throw new Exception("ZIP 压缩方式 " + e.Method + " 不支持（只支持存储 / Deflate）。");
            if (log != null) log("包内 PKG：" + e.Name + "（" + FormatSize(e.UncompressedSize) + "），"
                + (e.Method == 0 ? "存储" : "Deflate") + " 流式解出元数据区");

            using (FileStream fs = new FileStream(archive, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                fs.Position = e.DataOffset;
                if (e.Method == 0)
                {
                    FillFromPkgStream(fs, "网盘分卷ZIP", item, log, cancelled);
                }
                else
                {
                    using (DeflateStream deflate = new DeflateStream(fs, CompressionMode.Decompress, true))
                    {
                        try
                        {
                            FillFromPkgStream(deflate, "网盘分卷ZIP", item, log, cancelled);
                        }
                        catch (InvalidDataException ex)
                        {
                            throw new NeedMoreException("ZIP 数据被截断（" + ex.Message + "）");
                        }
                    }
                }
            }
        }

        // ===== 共用：从 PKG 数据流解出元数据前缀并填充 GameItem =====

        private static void FillFromPkgStream(Stream src, string tag, GameItem item,
            Action<string> log, Func<bool> cancelled)
        {
            using (MemoryStream ms = new MemoryStream())
            {
                PkgLayout lay = null;
                long needEnd = 0;
                long nextTry = 0x10000;
                byte[] chunk = new byte[262144];
                while (true)
                {
                    if (cancelled != null && cancelled()) throw new OperationCanceledException();
                    int want = chunk.Length;
                    if (lay != null)
                    {
                        long remain = needEnd - ms.Length;
                        if (remain <= 0) break;
                        if (remain < want) want = (int)remain;
                    }
                    int n = LocalArchive.ReadSome(src, chunk, 0, want);
                    if (n <= 0) break;
                    ms.Write(chunk, 0, n);
                    if (lay == null && ms.Length >= nextTry)
                    {
                        int tryLen = checked((int)Math.Min(ms.Length, 16L * 1024 * 1024));
                        string err;
                        lay = PkgLayout.Parse(ms.GetBuffer(), tryLen, out err);
                        if (lay != null)
                        {
                            foreach (ByteRange r in lay.NeededRanges())
                                if (r.End > needEnd) needEnd = r.End;
                            if (log != null) log("包内 PKG：" + lay.All.Count + " 条目，命中 "
                                + lay.Targets.Count + " 个，需要前缀 " + FormatSize(needEnd));
                        }
                        else
                        {
                            nextTry += 1024 * 1024;
                        }
                    }
                }
                if (lay == null)
                    throw new NeedMoreException("还读不出 PKG 条目表（已解出 " + FormatSize(ms.Length) + "）");
                if (ms.Length < needEnd)
                    throw new NeedMoreException("只解出 " + FormatSize(ms.Length) + "，需要 " + FormatSize(needEnd));
                byte[] all = ms.ToArray();
                PkgNeeded.FillFrom(delegate (long off, int cnt)
                {
                    if (off < 0 || off + cnt > all.Length)
                        throw new Exception("缺少字节区间 @" + off + " 长度 " + cnt);
                    byte[] b = new byte[cnt];
                    Buffer.BlockCopy(all, checked((int)off), b, 0, cnt);
                    return b;
                }, lay.TotalSize, item, tag);
            }
        }

        private static LocalArchive.EntryInfo PickPkg(List<LocalArchive.EntryInfo> entries)
        {
            LocalArchive.EntryInfo best = null;
            foreach (LocalArchive.EntryInfo e in entries)
            {
                if (!e.Path.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase)) continue;
                if (best == null || e.Size > best.Size) best = e;
            }
            return best;
        }

        private static string TempPath(string fmt)
        {
            string dir = Path.Combine(Path.GetTempPath(), "pkgstudio", "remote");
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            return Path.Combine(dir, "dl_" + Guid.NewGuid().ToString("N") + "." + fmt);
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        private static string FormatSize(long b)
        {
            if (b >= 1024L * 1024 * 1024) return (b / 1024.0 / 1024 / 1024).ToString("F2", CultureInfo.InvariantCulture) + " GB";
            if (b >= 1024L * 1024) return (b / 1024.0 / 1024).ToString("F1", CultureInfo.InvariantCulture) + " MB";
            return (b / 1024.0).ToString("F1", CultureInfo.InvariantCulture) + " KB";
        }
    }
}
