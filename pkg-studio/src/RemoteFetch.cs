using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;

namespace PkgStudio
{
    /// <summary>
    /// 网盘批量提取的解析与下载引擎（移植自 Trophy Unlocker Pro 的网盘批量提取页签）。
    /// 对 .pkg 直链使用 HTTP Range 只读头部 + 条目表命中条目，不下载整包；
    /// 对 cURL 命令自动拆出 URL 与 Cookie，支持行末 |密码。
    /// </summary>
    internal static class RemoteFetch
    {
        public sealed class CurlLine
        {
            public string Url = "";
            public string Cookie = "";
            public string Password = "";
        }

        public static CurlLine ParseLine(string line)
        {
            CurlLine r = new CurlLine();
            string s = (line ?? "").Trim();
            int pipe = s.LastIndexOf('|');
            if (pipe > 0 && pipe < s.Length - 1)
            {
                r.Password = s.Substring(pipe + 1).Trim();
                s = s.Substring(0, pipe).Trim();
            }
            r.Cookie = ExtractCurlCookie(s);
            r.Url = ExtractCurlUrl(s);
            if (r.Url.Length == 0)
            {
                int cut = s.IndexOfAny(new char[] { '"', ' ' });
                r.Url = (cut > 0 ? s.Substring(0, cut) : s).Trim();
            }
            return r;
        }

        public static string NormalizeUrl(string line)
        {
            return ParseLine(line).Url.Trim();
        }

        /// <summary>从一段粘贴文本里抽地址行：跳过空行和注释、按 URL 去重。</summary>
        public static List<string> ExtractUrlLines(string text)
        {
            List<string> list = new List<string>();
            List<string> seen = new List<string>();
            string[] lines = (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            foreach (string raw in lines)
            {
                string t = raw.Trim();
                if (t.Length == 0 || t.StartsWith("#") || t.StartsWith("//")) continue;
                int idx = t.IndexOf("http", StringComparison.OrdinalIgnoreCase);
                if (idx < 0) continue;
                string tail = t.Substring(idx);
                int cut = tail.IndexOfAny(new char[] { ' ', '\t', '，', '。', '；', '、' });
                // cURL 命令里URL后面还有 -H/-b 参数，不能按空格截断；只有非 cURL 行才截
                if (cut > 0 && t.IndexOf("curl", StringComparison.OrdinalIgnoreCase) < 0)
                    tail = tail.Substring(0, cut);
                tail = tail.Trim().TrimEnd('"', '\'', ',', ';');
                string url = NormalizeUrl(tail);
                if (url.Length == 0) continue;
                bool dup = false;
                foreach (string have in seen)
                    if (string.Equals(have, url, StringComparison.OrdinalIgnoreCase)) { dup = true; break; }
                if (dup) continue;
                seen.Add(url);
                list.Add(t);
            }
            return list;
        }

        public static string ExtractCurlUrl(string text)
        {
            int start = text.IndexOf("http", StringComparison.OrdinalIgnoreCase);
            if (start < 0) return "";
            int end = start;
            while (end < text.Length && text[end] != '"' && text[end] != '\''
                && text[end] != ' ' && text[end] != '\r' && text[end] != '\n') end++;
            return text.Substring(start, end - start);
        }

        /// <summary>从 cURL 命令里取 -b / --cookie 后面整段 Cookie（百度 BDUSS、夸克等各不相同）。</summary>
        public static string ExtractCurlCookie(string text)
        {
            int i = FindCurlOption(text, "-b");
            if (i < 0) i = FindCurlOption(text, "--cookie");
            if (i < 0) return "";
            int p = i + (text[i + 1] == '-' ? 8 : 2);
            while (p < text.Length && text[p] == ' ') p++;
            if (p >= text.Length) return "";
            if (text[p] == '"' || text[p] == '\'')
            {
                char q = text[p];
                p++;
                int end = text.IndexOf(q, p);
                if (end < 0) end = text.Length;
                return text.Substring(p, end - p).Trim();
            }
            int e = p;
            while (e < text.Length && text[e] != ' ') e++;
            return text.Substring(p, e - p).Trim();
        }

        private static int FindCurlOption(string text, string opt)
        {
            int i = 0;
            while ((i = text.IndexOf(opt, i, StringComparison.Ordinal)) >= 0)
            {
                bool beforeOk = i == 0 || text[i - 1] == ' ';
                int after = i + opt.Length;
                bool afterOk = after >= text.Length || text[after] == ' ';
                if (beforeOk && afterOk) return i;
                i += opt.Length;
            }
            return -1;
        }

        private static HttpWebRequest MakeRequest(string url, string cookie, long start, long end)
        {
            ServicePointManager.DefaultConnectionLimit = 100;
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            bool hasCookie = !string.IsNullOrEmpty(cookie);
            bool isBaidu = url.IndexOf("baidu.com", StringComparison.OrdinalIgnoreCase) >= 0
                        || (hasCookie && cookie.IndexOf("BDUSS", StringComparison.OrdinalIgnoreCase) >= 0);
            req.UserAgent = isBaidu ? "pan.baidu.com"
                : "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";
            if (hasCookie)
            {
                string c = cookie.Trim();
                if (isBaidu && !c.Contains("=") && !c.Contains(";")) c = "BDUSS=" + c;
                req.Headers.Add("Cookie", c);
            }
            req.AllowAutoRedirect = true;
            req.Timeout = 45000;
            req.ReadWriteTimeout = 120000;
            if (end >= start) req.AddRange(start, end);
            return req;
        }

        /// <summary>只读取远端文件开头 bytes 字节，读够就断开。</summary>
        public static byte[] DownloadHead(string url, long bytes, string cookie,
            Action<long, long> progress, Func<bool> cancelled)
        {
            using (MemoryStream ms = new MemoryStream())
            {
                HttpWebRequest req = MakeRequest(url, cookie, 0, bytes - 1);
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (Stream rs = resp.GetResponseStream())
                {
                    byte[] buf = new byte[131072];
                    long total = 0;
                    while (total < bytes)
                    {
                        if (cancelled != null && cancelled()) break;
                        int want = (int)Math.Min(buf.Length, bytes - total);
                        int n = rs.Read(buf, 0, want);
                        if (n <= 0) break;
                        ms.Write(buf, 0, n);
                        total += n;
                        if (progress != null) progress(total, bytes);
                    }
                }
                return ms.ToArray();
            }
        }

        /// <summary>
        /// 严格区间下载：只接受 206 Partial Content，服务器回 200 就直接报错，
        /// 避免把整个文件从头写进条目位置造成错位。
        /// </summary>
        public static byte[] DownloadRangeStrict(string url, long start, long end, string cookie,
            Func<bool> cancelled)
        {
            long expected = end - start + 1;
            HttpWebRequest req = MakeRequest(url, cookie, start, end);
            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            {
                if (resp.StatusCode != HttpStatusCode.PartialContent)
                    throw new Exception("直链不支持分段下载（返回 HTTP " + (int)resp.StatusCode
                        + "），无法按需提取。请下载到本地后用「本地压缩分块提取」。");
                using (Stream rs = resp.GetResponseStream())
                using (MemoryStream ms = new MemoryStream(checked((int)expected)))
                {
                    byte[] buf = new byte[131072];
                    long total = 0;
                    while (total < expected)
                    {
                        if (cancelled != null && cancelled()) break;
                        int want = (int)Math.Min(buf.Length, expected - total);
                        int n = rs.Read(buf, 0, want);
                        if (n <= 0) break;
                        ms.Write(buf, 0, n);
                        total += n;
                    }
                    if (total != expected)
                        throw new Exception("区间没下完：" + total + " / " + expected + " 字节");
                    return ms.ToArray();
                }
            }
        }

        /// <summary>
        /// 网盘 .pkg 直链按需提取：先取 1MB 判格式并读条目表，再按命中条目 Range 补齐，
        /// 复用 PkgNeeded 解密并生成 GameItem。返回下载字节数供统计。
        /// </summary>
        public static long ExtractRemotePkg(string url, string cookie, long headBytes, GameItem item,
            Action<string> log, Action<long> downloaded, Func<bool> cancelled)
        {
            long probe = Math.Min(headBytes, 1024L * 1024);
            if (probe < 0x10000) probe = 0x10000;
            byte[] head = DownloadHead(url, probe, cookie, null, cancelled);
            if (head.Length < 8) throw new Exception("没有取到数据，直链可能已失效");
            if (downloaded != null) downloaded(head.Length);
            if (cancelled != null && cancelled()) throw new OperationCanceledException();

            // 不是 pkg：压缩包要连续数据，交给「本地压缩分块提取」流程更合适
            if (!(head[0] == 0x7F && head[1] == 0x43 && head[2] == 0x4E && head[3] == 0x54))
            {
                string sig = BitConverter.ToString(head, 0, Math.Min(8, head.Length));
                throw new Exception("直链开头不是 .pkg（" + sig + "）。若是 7z / zip / rar 分卷压缩包，"
                    + "请下载到本地后用「本地压缩分块提取」，无需整体解压。");
            }

            string err;
            PkgLayout lay = PkgLayout.Parse(head, out err);
            if (lay == null) throw new Exception(err);
            if (log != null) log("读到条目表：" + lay.All.Count + " 条，命中目标 " + lay.Targets.Count + " 条");

            RangeBuffer buf = new RangeBuffer();
            buf.Put(0, head);
            List<ByteRange> ranges = lay.NeededRanges();
            long dl = head.Length;
            foreach (ByteRange r in ranges)
            {
                if (cancelled != null && cancelled()) throw new OperationCanceledException();
                if (buf.Has(r.Start, checked((int)r.Length))) continue;
                byte[] data = DownloadRangeStrict(url, r.Start, r.End - 1, cookie, cancelled);
                buf.Put(r.Start, data);
                dl += data.Length;
                if (downloaded != null) downloaded(data.Length);
                if (log != null) log("按需补齐 @" + r.Start.ToString("X", CultureInfo.InvariantCulture)
                    + "  " + data.Length + " B");
            }

            PkgNeeded.FillFrom(delegate(long off, int cnt) { return buf.Read(off, cnt); },
                lay.TotalSize, item, "网盘直取");
            return dl;
        }
    }
}
