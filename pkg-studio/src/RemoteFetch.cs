using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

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

        public sealed class VolumeInfo
        {
            public string Series = "";
            public int Index;
        }

        /// <summary>
        /// 识别 URL 指向的是不是压缩包/分块序列的第几卷：
        /// part01.rar / part1.rar、.rar.001 / .pkg.001 / .7z.001 / .zip.001、旧式 .r00 / .z01。
        /// 不是分卷返回 null。
        /// </summary>
        public static VolumeInfo VolumeOf(string url)
        {
            if (string.IsNullOrEmpty(url)) return null;
            try
            {
                string name = "";
                int qi = url.IndexOf('?');
                string query = qi >= 0 ? url.Substring(qi + 1) : "";
                foreach (string kv in query.Split('&'))
                {
                    int eq = kv.IndexOf('=');
                    if (eq > 0 && kv.Substring(0, eq).Equals("filename", StringComparison.OrdinalIgnoreCase))
                    {
                        name = Uri.UnescapeDataString(kv.Substring(eq + 1).Replace('+', ' '));
                        break;
                    }
                }
                if (name.Length == 0)
                {
                    string path = qi >= 0 ? url.Substring(0, qi) : url;
                    int slash = path.LastIndexOf('/');
                    name = Uri.UnescapeDataString(slash >= 0 ? path.Substring(slash + 1) : path);
                }
                Match m = Regex.Match(name, @"^(.*)\.part(\d+)\.([A-Za-z0-9]+)$", RegexOptions.IgnoreCase);
                if (m.Success)
                    return new VolumeInfo
                    {
                        Series = m.Groups[1].Value.ToLowerInvariant() + "." + m.Groups[3].Value.ToLowerInvariant(),
                        Index = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture)
                    };
                m = Regex.Match(name, @"^(.*)\.(\d{3})$", RegexOptions.IgnoreCase);
                if (m.Success)
                    return new VolumeInfo
                    {
                        Series = m.Groups[1].Value.ToLowerInvariant(),
                        Index = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture)
                    };
                m = Regex.Match(name, @"^(.*)\.([rz])(\d{2})$", RegexOptions.IgnoreCase);
                if (m.Success)
                {
                    int n = int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
                    bool isR = m.Groups[2].Value.Equals("r", StringComparison.OrdinalIgnoreCase);
                    return new VolumeInfo
                    {
                        Series = m.Groups[1].Value.ToLowerInvariant() + "." + (isR ? "r" : "z"),
                        Index = isR ? n : n + 1
                    };
                }
            }
            catch { }
            return null;
        }

        public static CurlLine ParseLine(string line)
        {
            CurlLine r = new CurlLine();
            string s = UnescapeCmd((line ?? "").Trim());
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
            r.Url = r.Url.Trim().Trim('"', '\'').Trim();
            return r;
        }

        /// <summary>cmd.exe 里复制出来的 cURL 会把 &amp; ? = | 等转义成 ^&amp; ^? ^= ^|，不还原会把 URL 截坏。</summary>
        public static string UnescapeCmd(string s)
        {
            if (string.IsNullOrEmpty(s) || s.IndexOf('^') < 0) return s ?? "";
            const string specials = "&?=|\"'<>()^!,;% ";
            StringBuilder sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '^' && i + 1 < s.Length && specials.IndexOf(s[i + 1]) >= 0)
                {
                    sb.Append(s[i + 1]);
                    i++;
                    continue;
                }
                sb.Append(c);
            }
            return sb.ToString();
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

            // 先把多行 cURL 拼回一行：浏览器「Copy as cURL (bash)」用反斜杠续行，
            // cmd 风格用 ^ 续行；不拼的话 Cookie（-H / -b 在后续行）会被整行丢掉。
            List<string> lines = new List<string>();
            string[] rawLines = (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            StringBuilder joined = new StringBuilder();
            foreach (string raw in rawLines)
            {
                string t = raw.Trim();
                bool cont = t.EndsWith("\\", StringComparison.Ordinal) || t.EndsWith("^", StringComparison.Ordinal);
                if (cont) t = t.Substring(0, t.Length - 1).TrimEnd();
                if (joined.Length > 0) joined.Append(' ');
                joined.Append(t);
                if (cont) continue;
                lines.Add(joined.ToString());
                joined.Length = 0;
            }
            if (joined.Length > 0) lines.Add(joined.ToString());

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

        /// <summary>
        /// 从 cURL 命令里取 Cookie：支持 -b / --cookie，也支持浏览器「复制为 cURL」的 -H 'Cookie: ...'。
        /// 百度是 BDUSS，夸克是 b-user-id / ctoken / __puus 等，不同网盘名字不一样。
        /// </summary>
        public static string ExtractCurlCookie(string text)
        {
            int i = FindCurlOption(text, "-b");
            if (i < 0) i = FindCurlOption(text, "--cookie");
            if (i >= 0)
            {
                int p = i + (text[i + 1] == '-' ? 8 : 2);
                string v = ReadCurlValue(text, p);
                if (v.Length > 0) return v;
            }
            // -H 'Cookie: a=1; b=2' / --header "cookie: ..."
            foreach (string opt in new string[] { "-H", "--header" })
            {
                int pos = 0;
                while (true)
                {
                    int h = FindCurlOption(text, opt, pos);
                    if (h < 0) break;
                    string val = ReadCurlValue(text, h + opt.Length);
                    int colon = val.IndexOf(':');
                    if (colon > 0 && val.Substring(0, colon).Trim()
                        .Equals("cookie", StringComparison.OrdinalIgnoreCase))
                        return val.Substring(colon + 1).Trim();
                    pos = h + opt.Length;
                }
            }
            return "";
        }

        /// <summary>取 cURL 选项后面的值，支持单/双引号和裸值。</summary>
        private static string ReadCurlValue(string text, int p)
        {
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
            return FindCurlOption(text, opt, 0);
        }

        private static int FindCurlOption(string text, string opt, int start)
        {
            int i = Math.Max(0, start);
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

        private static HttpWebResponse Send(HttpWebRequest req)
        {
            try
            {
                return (HttpWebResponse)req.GetResponse();
            }
            catch (WebException ex)
            {
                HttpWebResponse wr = ex.Response as HttpWebResponse;
                if (wr == null) throw new Exception("请求失败：" + ex.Message);
                int code = (int)wr.StatusCode;
                if (code == 412)
                    throw new Exception("服务器返回 412 Precondition Failed：这条直链要 Cookie 鉴权"
                        + "（夸克等网盘通常必带）。请把包含 Cookie 的完整 cURL 粘进来（-b '...' 或 "
                        + "-H 'Cookie: ...'）；已经带了 Cookie 还 412，多半是直链过期了，回网盘重新生成。");
                if (code == 416)
                    throw new Exception("服务器返回 416（请求的区间超出文件大小）。");
                throw new Exception("服务器返回 HTTP " + code + "（" + wr.StatusDescription
                    + "）：直链可能已过期或被拒绝。");
            }
        }

        /// <summary>只读取远端文件开头 bytes 字节，读够就断开。</summary>
        public static byte[] DownloadHead(string url, long bytes, string cookie,
            Action<long, long> progress, Func<bool> cancelled)
        {
            using (MemoryStream ms = new MemoryStream())
            {
                HttpWebRequest req = MakeRequest(url, cookie, 0, bytes - 1);
                using (HttpWebResponse resp = Send(req))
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
        /// 下载开头 bytes 字节到本地文件（压缩包分卷直取用）。
        /// 服务器 Range 只能给到文件尾时（首卷比请求的小）就拿多少算多少。
        /// </summary>
        public static long DownloadFileHead(string url, string cookie, long bytes, string destPath,
            Action<long> onChunk, Func<bool> cancelled)
        {
            string dir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            long written = 0;
            try
            {
                HttpWebRequest req = MakeRequest(url, cookie, 0, bytes - 1);
                using (HttpWebResponse resp = Send(req))
                using (Stream rs = resp.GetResponseStream())
                using (FileStream fs = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.Read))
                {
                    byte[] buf = new byte[262144];
                    while (written < bytes)
                    {
                        if (cancelled != null && cancelled()) break;
                        int want = (int)Math.Min(buf.Length, bytes - written);
                        int n = rs.Read(buf, 0, want);
                        if (n <= 0) break;
                        fs.Write(buf, 0, n);
                        written += n;
                        if (onChunk != null) onChunk(n);
                    }
                }
                return written;
            }
            catch (Exception ex)
            {
                // Range 超出文件大小时退回整段 GET（文件本身比请求的 bytes 小）
                if (written == 0 && ex.Message.IndexOf("416", StringComparison.Ordinal) >= 0)
                {
                    HttpWebRequest req = MakeRequest(url, cookie, -1, -2);
                    using (HttpWebResponse resp = Send(req))
                    using (Stream rs = resp.GetResponseStream())
                    using (FileStream fs = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.Read))
                    {
                        byte[] buf = new byte[262144];
                        while (written < bytes)
                        {
                            if (cancelled != null && cancelled()) break;
                            int n = rs.Read(buf, 0, buf.Length);
                            if (n <= 0) break;
                            fs.Write(buf, 0, n);
                            written += n;
                            if (onChunk != null) onChunk(n);
                        }
                    }
                    return written;
                }
                throw;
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
            using (HttpWebResponse resp = Send(req))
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
            return ReadPkgRanges(url, cookie, head, item, log, downloaded, cancelled) + head.Length;
        }

        /// <summary>
        /// 已经拿到（或由外层探测出）PKG 前缀 head（从偏移 0 开始），只补齐生成解锁包需要的条目。
        /// 返回额外下载的字节数（不含 head）。
        /// </summary>
        public static long ReadPkgRanges(string url, string cookie, byte[] head, GameItem item,
            Action<string> log, Action<long> downloaded, Func<bool> cancelled)
        {
            // 不是 pkg：压缩包要连续数据，交给「本地压缩分块提取」或远端压缩包流程
            if (!(head[0] == 0x7F && head[1] == 0x43 && head[2] == 0x4E && head[3] == 0x54))
            {
                string sig = BitConverter.ToString(head, 0, Math.Min(8, head.Length));
                throw new Exception("直链开头不是 .pkg（" + sig + "）。若是压缩包，请下载到本地后用"
                    + "「本地压缩分块提取」，无需整体解压。");
            }

            string err;
            PkgLayout lay = PkgLayout.Parse(head, out err);
            if (lay == null) throw new Exception(err);
            if (log != null) log("读到条目表：" + lay.All.Count + " 条，命中目标 " + lay.Targets.Count + " 条");

            RangeBuffer buf = new RangeBuffer();
            buf.Put(0, head);
            List<ByteRange> ranges = lay.NeededRanges();
            long added = 0;
            foreach (ByteRange r in ranges)
            {
                if (cancelled != null && cancelled()) throw new OperationCanceledException();
                if (r.Start >= 0 && r.End <= head.Length) continue; // 已经在前缀里了
                byte[] data = DownloadRangeStrict(url, r.Start, r.End - 1, cookie, cancelled);
                buf.Put(r.Start, data);
                added += data.Length;
                if (downloaded != null) downloaded(data.Length);
                if (log != null) log("按需补齐 @" + r.Start.ToString("X", CultureInfo.InvariantCulture)
                    + "  " + data.Length + " B");
            }

            PkgNeeded.FillFrom(delegate(long off, int cnt) { return buf.Read(off, cnt); },
                lay.TotalSize, item, "网盘直取");
            return added;
        }
    }
}
