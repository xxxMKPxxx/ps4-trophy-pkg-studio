using System;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;

namespace PkgStudio
{
    /// <summary>
    /// 把生成好的 PKG 发送到 PS4 安装（移植自 Loopayeh/pkg-sender 的 PS4 安装路径）。
    ///
    /// 原理与 pkg-sender 一致，全部走局域网 HTTP，不需要 FTP：
    ///   · 电脑端起一个 HTTP 文件服务（默认 9898），PS4 自己从它下载 pkg；
    ///   · 主机开着 Remote Package Installer (RPI，端口 12800)：
    ///       POST http://主机:12800/api/install  {"type":"direct","packages":["http://电脑:9898/pkg"]}；
    ///   · 或 GoldHEN 开了 Payload Server (9090/9021/9020)：
    ///       往 binloader 注入内嵌 ps4_dpi_payload.bin（先把电脑 IP + 回连端口打进 payload 的
    ///       0xB4 标记处），等主机回连，再把 pkg 信息（manifest 地址 / 名称 / 内容 ID / 类型 /
    ///       大小 / 图标）发给它，主机用 BGFT 从电脑下载安装。GoldHEN 路径走的是
    ///       /json/pkg.json 清单 + /pkg/pkg.pN 分片（ndjson 清单里的 pieces）。
    ///
    /// 文件服务发完不会立刻关（PS4 是异步下载的），保持到下一次发送或程序退出。
    /// </summary>
    internal static class Ps4Sender
    {
        public const int DefaultFilePort = 9898;

        private static FileServer current;
        private static readonly object gate = new object();

        // ---------------- 对外入口 ----------------

        /// <summary>测试与发送前判断主机可用方式：返回 "rpi" / "goldhen" / "offline"。</summary>
        public static string Detect(string psIp)
        {
            string api = HttpGetText("http://" + psIp + ":12800/api", 2500);
            if (api != null && api.IndexOf("Unsupported method", StringComparison.OrdinalIgnoreCase) >= 0)
                return "rpi";

            string st = HttpGetText("http://" + psIp + ":9090/status", 2500);
            if (st != null && st.Replace(" ", "").IndexOf("\"status\":\"ready\"", StringComparison.Ordinal) >= 0)
                return "goldhen";

            if (CanConnect(psIp, 9090) || CanConnect(psIp, 9021) || CanConnect(psIp, 9020))
                return "goldhen";

            return "offline";
        }

        /// <summary>
        /// 发送 pkg 到 PS4 安装。返回给用户看的结果文字；失败抛异常（消息可直接展示）。
        /// </summary>
        public static string Send(string psIp, string pkgPath, string title, string titleId,
            string contentId, string category, byte[] iconPng, Action<string> log)
        {
            if (string.IsNullOrEmpty(psIp)) throw new Exception("没填 PS4 的 IP");
            if (!File.Exists(pkgPath)) throw new Exception("找不到要发送的 PKG：" + pkgPath);

            string pcIp = PickLocalIp(psIp);
            if (string.IsNullOrEmpty(pcIp))
                throw new Exception("找不到本机局域网 IP（电脑和 PS4 要接在同一网络）");

            string mode = Detect(psIp);
            if (log != null) log("主机 " + psIp + " 可用方式：" + mode + "；电脑 IP " + pcIp);

            if (mode == "offline")
                throw new Exception("主机上没有可用的安装服务：\r\n"
                    + "· 装并打开 Remote Package Installer（端口 12800），或\r\n"
                    + "· 在 GoldHEN 设置里打开 Payload Server（端口 9090）后再试。");

            FileServer srv = StartServer(pkgPath, pcIp);
            string pkgUrl = "http://" + pcIp + ":" + srv.Port + "/pkg";
            string manifestUrl = "http://" + pcIp + ":" + srv.Port + "/json/pkg.json";

            if (mode == "rpi")
            {
                string enc = Uri.EscapeDataString(Uri.UnescapeDataString(pkgUrl));
                string json = "{\"type\":\"direct\",\"packages\":[\"" + enc + "\"]}";
                string body = HttpPostJson("http://" + psIp + ":12800/api/install", json, 15000);
                if (log != null) log("RPI 回复：" + (body ?? "(无响应)"));
                if (body == null || body.IndexOf("\"success\"", StringComparison.OrdinalIgnoreCase) < 0)
                    throw new Exception("RPI 拒绝了安装请求：" + (body ?? "无响应"));
                return "已提交给 RPI，主机开始下载安装：\r\n" + pkgUrl;
            }

            return PushGoldHen(psIp, pcIp, manifestUrl, srv.Size, title, titleId, contentId, category, iconPng, log);
        }

        /// <summary>
        /// 读生成出来的 PKG 自带的 CONTENT_ID（文件头 0x40 起 36 字节 ASCII，
        /// 例如 EP3678-XDPX06913_00-ADPOFE0000000001）。
        ///
        /// 必须把这个发给主机，不能用原游戏的 CONTENT_ID：BGFT 按 CONTENT_ID 的
        /// 第二段（CUSA13910 之类）认应用。发原游戏的 ID 时，只要原游戏已安装，
        /// 主机直接回 SCE_BGFT_ERROR_SAME_APPLICATION_ALREADY_INSTALLED
        /// （klog: [BGFT] ERROR: [2289] ...），界面看起来就是「发送失败」。
        /// </summary>
        public static string ReadPkgContentId(string pkgPath)
        {
            try
            {
                using (FileStream fs = new FileStream(pkgPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (fs.Length < 0x64) return null;
                    fs.Position = 0x40;
                    byte[] b = new byte[0x24];
                    if (fs.Read(b, 0, b.Length) != b.Length) return null;
                    int n = 0;
                    while (n < b.Length && b[n] != 0) n++;
                    string s = Encoding.ASCII.GetString(b, 0, n).Trim();
                    if (s.Length < 16 || s.IndexOf('-') < 0) return null;
                    return s;
                }
            }
            catch
            {
                return null;
            }
        }

        /// <summary>程序退出时调用：关掉还在后台的文件服务。</summary>
        public static void StopServer()
        {
            lock (gate)
            {
                if (current != null)
                {
                    try { current.Dispose(); } catch { }
                    current = null;
                }
            }
        }

        private static FileServer StartServer(string pkgPath, string pcIp)
        {
            lock (gate)
            {
                if (current != null)
                {
                    try { current.Dispose(); } catch { }
                    current = null;
                }
                current = new FileServer(pkgPath, DefaultFilePort, pcIp);
                return current;
            }
        }

        // ---------------- 本机 IP ----------------

        private static string PickLocalIp(string psIp)
        {
            try
            {
                IPAddress target = IPAddress.Parse(psIp);
                byte[] tb = target.GetAddressBytes();
                string fallback = null;
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    foreach (UnicastIPAddressInformation ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        byte[] ab = ua.Address.GetAddressBytes();
                        if (ab[0] == 169 && ab[1] == 254) continue;   // APIPA 169.254.x.x 不算
                        if (ab[0] == tb[0] && ab[1] == tb[1] && ab[2] == tb[2])
                            return ua.Address.ToString();            // 同 /24，最可能是对的那块网卡
                        if (fallback == null) fallback = ua.Address.ToString();
                    }
                }
                return fallback;
            }
            catch
            {
                return null;
            }
        }

        // ---------------- GoldHEN 路径 ----------------

        private static string PushGoldHen(string psIp, string pcIp, string manifestUrl,
            long pkgSize, string title, string titleId, string contentId, string category,
            byte[] icon, Action<string> log)
        {
            byte[] payload = LoadPayload();
            if (payload == null || payload.Length == 0)
                throw new Exception("程序缺少内嵌的 ps4_dpi_payload.bin（构建问题）");
            int marker = IndexOf(payload, new byte[] { 0xB4, 0xB4, 0xB4, 0xB4, 0xB4, 0xB4 });
            if (marker < 0)
                throw new Exception("ps4_dpi_payload.bin 里找不到回连地址标记");

            Socket listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                listener.Bind(new IPEndPoint(IPAddress.Any, 0));
                listener.Listen(1);
            }
            catch (Exception ex)
            {
                try { listener.Close(); } catch { }
                throw new Exception("电脑端回连端口监听失败：" + ex.Message);
            }
            int cbPort = ((IPEndPoint)listener.LocalEndPoint).Port;

            // 把电脑 IP 与回连端口打进 payload（标记处 4B IP + 2B 大端端口）
            byte[] patched = (byte[])payload.Clone();
            IPAddress.Parse(pcIp).GetAddressBytes().CopyTo(patched, marker);
            byte[] portBytes = BitConverter.GetBytes((ushort)cbPort);
            if (BitConverter.IsLittleEndian) Array.Reverse(portBytes);
            portBytes.CopyTo(patched, marker + 4);

            // 1) 注入 payload（binloader 常掉连接，发送可重试；字节真发出去后只等一次回连）
            string lastErr = "";
            bool injected = false;
            for (int attempt = 1; attempt <= 3 && !injected; attempt++)
            {
                Socket ps = ConnectPayloadPorts(psIp);
                if (ps == null)
                {
                    lastErr = "GoldHEN 的 9090/9021/9020 端口都连不上（Payload Server 没开？）";
                }
                else
                {
                    try
                    {
                        int sent = 0;
                        while (sent < patched.Length)
                            sent += ps.Send(patched, sent, patched.Length - sent, SocketFlags.None);
                        injected = sent == patched.Length;
                        if (!injected) lastErr = "payload 只发出去一半";
                    }
                    catch (Exception ex)
                    {
                        lastErr = "payload 发送失败：" + ex.Message;
                    }
                    finally
                    {
                        try { ps.Close(); } catch { }
                    }
                }
                if (!injected && attempt < 3) Thread.Sleep(2000 * attempt);
            }
            if (!injected)
            {
                try { listener.Close(); } catch { }
                throw new Exception(lastErr);
            }
            if (log != null) log("payload 已注入，等待主机回连…");

            // 2) 等主机回连（15 秒），然后把它要的 pkg 信息发过去
            Socket cb;
            try
            {
                IAsyncResult ar = listener.BeginAccept(null, null);
                if (!ar.AsyncWaitHandle.WaitOne(15000))
                {
                    try { listener.Close(); } catch { }
                    throw new Exception("payload 已注入，但主机 15 秒内没回连：电脑 IP 可能不是 " + pcIp
                        + "，或 Windows 防火墙拦了这个回连端口。请把电脑 IP 填对并在防火墙放行后重试。");
                }
                cb = listener.EndAccept(ar);
            }
            catch (Exception ex)
            {
                try { listener.Close(); } catch { }
                if (ex is TimeoutException) throw new Exception("payload 已注入，但主机没回连（电脑 IP/防火墙问题）");
                throw ex;
            }
            try { listener.Close(); } catch { }

            try
            {
                using (Socket s = cb)
                {
                    s.NoDelay = true;
                    byte[] buf = BuildGoldHenInfo(manifestUrl, title, titleId, contentId, category, pkgSize, icon);
                    int sent = 0;
                    while (sent < buf.Length)
                        sent += s.Send(buf, sent, buf.Length - sent, SocketFlags.None);
                }
            }
            catch (Exception ex)
            {
                throw new Exception("回连后发送安装信息失败：" + ex.Message);
            }
            if (log != null) log("GoldHEN 已收到安装信息（manifest " + manifestUrl + "）");
            return "已通过 GoldHEN 提交安装，主机开始从电脑下载：\r\n" + manifestUrl;
        }

        private static byte[] BuildGoldHenInfo(string manifestUrl, string title, string titleId,
            string contentId, string category, long pkgSize, byte[] icon)
        {
            MemoryStream ms = new MemoryStream();
            Action<uint> u32 = delegate (uint v) { byte[] b = BitConverter.GetBytes(v); ms.Write(b, 0, 4); };
            Action<byte[]> blob = delegate (byte[] b) { u32((uint)b.Length); ms.Write(b, 0, b.Length); };

            u32(1);   // 1 = 新装包
            blob(Encoding.UTF8.GetBytes(manifestUrl));
            blob(Encoding.UTF8.GetBytes(string.IsNullOrEmpty(title) ? (titleId ?? "") : title));
            blob(Encoding.UTF8.GetBytes(contentId ?? ""));
            string cat = (category ?? "").Trim().ToUpperInvariant();
            if (!cat.StartsWith("PS4")) cat = cat.Length == 0 ? "PS4GD" : "PS4" + cat;
            blob(Encoding.UTF8.GetBytes(cat));
            byte[] sizeB = BitConverter.GetBytes(pkgSize);
            ms.Write(sizeB, 0, sizeB.Length);
            if (icon == null || icon.Length == 0) u32(0);
            else blob(icon);
            return ms.ToArray();
        }

        private static Socket ConnectPayloadPorts(string ip)
        {
            int[] ports = new int[] { 9090, 9021, 9020 };
            foreach (int port in ports)
            {
                Socket s = null;
                try
                {
                    s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                    s.NoDelay = true;
                    s.SendTimeout = 3000;
                    s.ReceiveTimeout = 3000;
                    IAsyncResult ar = s.BeginConnect(ip, port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(2000))
                    {
                        try { s.Close(); } catch { }
                        continue;
                    }
                    s.EndConnect(ar);
                    return s;
                }
                catch
                {
                    try { if (s != null) s.Close(); } catch { }
                }
            }
            return null;
        }

        private static bool CanConnect(string ip, int port)
        {
            Socket s = null;
            try
            {
                s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                IAsyncResult ar = s.BeginConnect(ip, port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(800)) return false;
                s.EndConnect(ar);
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                try { if (s != null) s.Close(); } catch { }
            }
        }

        private static byte[] LoadPayload()
        {
            try
            {
                using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("ps4_dpi_payload.bin"))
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

        private static int IndexOf(byte[] hay, byte[] needle)
        {
            for (int i = 0; i + needle.Length <= hay.Length; i++)
            {
                bool ok = true;
                for (int j = 0; j < needle.Length; j++)
                {
                    if (hay[i + j] != needle[j]) { ok = false; break; }
                }
                if (ok) return i;
            }
            return -1;
        }

        // ---------------- 简单 HTTP 客户端（GET / POST JSON） ----------------

        private static string HttpGetText(string url, int timeoutMs)
        {
            try
            {
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Proxy = null;
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    return sr.ReadToEnd();
            }
            catch
            {
                return null;
            }
        }

        private static string HttpPostJson(string url, string json, int timeoutMs)
        {
            try
            {
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Proxy = null;
                req.Method = "POST";
                req.ContentType = "application/json; charset=utf-8";
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                byte[] body = Encoding.UTF8.GetBytes(json);
                req.ContentLength = body.Length;
                using (Stream rs = req.GetRequestStream()) rs.Write(body, 0, body.Length);
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    return sr.ReadToEnd();
            }
            catch (WebException wex)
            {
                try
                {
                    if (wex.Response != null)
                    {
                        using (StreamReader sr = new StreamReader(wex.Response.GetResponseStream(), Encoding.UTF8))
                            return sr.ReadToEnd();
                    }
                }
                catch { }
                return null;
            }
            catch
            {
                return null;
            }
        }

        // ---------------- 本地 HTTP 文件服务（/pkg、/pkg/{id}、/pkg/pkg.pN、/json/pkg.json） ----------------

        private sealed class FileServer : IDisposable
        {
            private readonly TcpListener listener;
            private readonly Thread thread;
            private readonly string path;
            private readonly long size;
            private readonly int pieces;
            private readonly byte[] manifest;
            private volatile bool stop;

            public int Port { get; private set; }
            public long Size { get { return size; } }

            public FileServer(string path, int port, string pcIp)
            {
                this.path = path;
                this.size = new FileInfo(path).Length;
                this.pieces = SplitCount(size);

                TcpListener l = null;
                for (int p = port; p < port + 12 && l == null; p++)
                {
                    try
                    {
                        TcpListener cand = new TcpListener(IPAddress.Any, p);
                        cand.Start();
                        l = cand;
                        Port = p;
                    }
                    catch { l = null; }
                }
                if (l == null)
                    throw new Exception("文件服务端口 " + port + "~" + (port + 11) + " 都被占用，无法发送");

                listener = l;
                manifest = Encoding.UTF8.GetBytes(BuildManifestJson(pcIp, Port, path, size, pieces));
                thread = new Thread(AcceptLoop);
                thread.IsBackground = true;
                thread.Start();
            }

            private const int PieceHashLen = 40;   // 40 个 '0'，pkg-sender 原样

            private static string BuildManifestJson(string pcIp, int port, string path, long size, int pieces)
            {
                string digest = ReadDigest(path);
                StringBuilder sb = new StringBuilder();
                sb.Append("{\"originalFileSize\":").Append(size);
                sb.Append(",\"packageDigest\":\"").Append(digest).Append("\"");
                sb.Append(",\"numberOfSplitFiles\":").Append(pieces);
                sb.Append(",\"pieces\":[");
                for (int i = 0; i < pieces; i++)
                {
                    long off = size * i / pieces;
                    long len = size * (i + 1) / pieces - off;
                    if (i > 0) sb.Append(',');
                    sb.Append("{\"url\":\"http://").Append(pcIp).Append(':').Append(port)
                      .Append("/pkg/pkg.p").Append(i).Append("\"");
                    sb.Append(",\"fileOffset\":").Append(off);
                    sb.Append(",\"fileSize\":").Append(len);
                    sb.Append(",\"hashValue\":\"").Append(new string('0', PieceHashLen)).Append("\"}");
                }
                sb.Append("]}");
                return sb.ToString();
            }

            private static int SplitCount(long size)
            {
                if (size >= (1L << 30)) return 4;
                if (size >= (256L << 20)) return 2;
                return 1;
            }

            /// <summary>PKG 头摘要：文件 0xFE0 起 32 字节，大写十六进制（pkg-sender: CNT+0xFE0）。</summary>
            private static string ReadDigest(string path)
            {
                try
                {
                    using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        if (fs.Length < 0xFE0 + 32) return "";
                        fs.Position = 0xFE0;
                        byte[] d = new byte[32];
                        if (fs.Read(d, 0, 32) != 32) return "";
                        StringBuilder sb = new StringBuilder(64);
                        for (int i = 0; i < 32; i++) sb.Append(d[i].ToString("X2"));
                        return sb.ToString();
                    }
                }
                catch
                {
                    return "";
                }
            }

            private void AcceptLoop()
            {
                while (!stop)
                {
                    TcpClient c = null;
                    try
                    {
                        c = listener.AcceptTcpClient();
                    }
                    catch
                    {
                        if (stop) return;
                        continue;
                    }
                    TcpClient cc = c;
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        try { Handle(cc); }
                        catch { }
                        finally { try { cc.Close(); } catch { } }
                    });
                }
            }

            private void Handle(TcpClient client)
            {
                client.NoDelay = true;
                client.ReceiveTimeout = 8000;
                client.SendTimeout = 15000;
                using (NetworkStream ns = client.GetStream())
                {
                    string head = ReadHeaders(ns);
                    if (head == null) return;
                    string[] lines = head.Split(new string[] { "\r\n" }, StringSplitOptions.None);
                    if (lines.Length == 0) return;
                    string[] first = lines[0].Split(' ');
                    if (first.Length < 2) return;
                    string method = first[0].ToUpperInvariant();
                    string target = first[1];
                    bool isHead = method == "HEAD";
                    if (method != "GET" && method != "HEAD")
                    {
                        WriteSimple(ns, "405 Method Not Allowed", "text/plain", Encoding.ASCII.GetBytes("method"));
                        return;
                    }

                    string q = target;
                    int qi = q.IndexOf('?');
                    if (qi >= 0) q = q.Substring(0, qi);
                    q = Uri.UnescapeDataString(q);

                    // /json/pkg.json —— GoldHEN 路径的 pkg 清单
                    if (q.StartsWith("/json/", StringComparison.OrdinalIgnoreCase) && q.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    {
                        WriteSimple(ns, "200 OK", "application/json", isHead ? null : manifest, manifest.Length);
                        return;
                    }

                    // /pkg 或 /pkg/{id}（含 /pkg/pkg.pN 分片）
                    if (!(q.Equals("/pkg", StringComparison.OrdinalIgnoreCase)
                          || q.StartsWith("/pkg/", StringComparison.OrdinalIgnoreCase)))
                    {
                        WriteSimple(ns, "404 Not Found", "text/plain", Encoding.ASCII.GetBytes("not found"));
                        return;
                    }

                    string id = q.Length > 5 ? q.Substring(5) : "pkg";
                    if (id.Length == 0) id = "pkg";

                    long baseOff = 0, total = size;
                    int dot = id.LastIndexOf(".p", StringComparison.Ordinal);
                    if (dot > 0)
                    {
                        int idx;
                        if (int.TryParse(id.Substring(dot + 2), out idx) && idx >= 0 && idx < pieces)
                        {
                            baseOff = size * idx / pieces;
                            total = size * (idx + 1) / pieces - baseOff;
                        }
                    }
                    if (total <= 0)
                    {
                        WriteSimple(ns, "404 Not Found", "text/plain", Encoding.ASCII.GetBytes("not found"));
                        return;
                    }

                    // Range（只支持单段 bytes=）
                    long start = 0, end = total - 1;
                    bool partial = false;
                    foreach (string line in lines)
                    {
                        if (!line.StartsWith("Range:", StringComparison.OrdinalIgnoreCase)) continue;
                        string spec = line.Substring(6).Trim();
                        if (!spec.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) continue;
                        string r = spec.Substring(6).Trim();
                        int comma = r.IndexOf(',');
                        if (comma >= 0) r = r.Substring(0, comma);
                        int dash = r.IndexOf('-');
                        if (dash < 0) continue;
                        string a = r.Substring(0, dash).Trim();
                        string b = r.Substring(dash + 1).Trim();
                        if (a.Length == 0)
                        {
                            long tail;
                            if (!long.TryParse(b, out tail)) continue;
                            start = Math.Max(0, total - tail);
                            end = total - 1;
                        }
                        else
                        {
                            if (!long.TryParse(a, out start)) continue;
                            if (b.Length == 0) end = total - 1;
                            else if (!long.TryParse(b, out end)) continue;
                            if (end >= total) end = total - 1;
                        }
                        if (start < 0) start = 0;
                        if (start > end) start = end;
                        partial = true;
                        break;
                    }

                    long len = end - start + 1;
                    StringBuilder hdr = new StringBuilder();
                    if (partial)
                    {
                        hdr.Append("HTTP/1.1 206 Partial Content\r\n");
                        hdr.Append("Content-Range: bytes ").Append(start).Append('-').Append(end).Append('/').Append(total).Append("\r\n");
                    }
                    else
                    {
                        hdr.Append("HTTP/1.1 200 OK\r\n");
                    }
                    hdr.Append("Content-Type: application/octet-stream\r\n");
                    hdr.Append("Accept-Ranges: bytes\r\n");
                    hdr.Append("Content-Length: ").Append(len).Append("\r\n");
                    hdr.Append("Connection: close\r\n\r\n");
                    byte[] hb = Encoding.ASCII.GetBytes(hdr.ToString());
                    ns.Write(hb, 0, hb.Length);
                    if (isHead) return;

                    using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        fs.Position = baseOff + start;
                        byte[] buf = new byte[64 * 1024];
                        long remain = len;
                        while (remain > 0)
                        {
                            int want = (int)Math.Min(buf.Length, remain);
                            int got = fs.Read(buf, 0, want);
                            if (got <= 0) break;
                            ns.Write(buf, 0, got);
                            remain -= got;
                        }
                    }
                    try { ns.Flush(); } catch { }
                }
            }

            private static string ReadHeaders(NetworkStream ns)
            {
                MemoryStream ms = new MemoryStream();
                byte[] one = new byte[1];
                int state = 0;
                while (ms.Length < 16384)
                {
                    int n = ns.Read(one, 0, 1);
                    if (n <= 0) break;
                    ms.WriteByte(one[0]);
                    byte b = one[0];
                    if (state == 0 && b == '\r') state = 1;
                    else if (state == 1 && b == '\n') state = 2;
                    else if (state == 2 && b == '\r') state = 3;
                    else if (state == 3 && b == '\n') return Encoding.ASCII.GetString(ms.ToArray());
                    else state = 0;
                }
                return null;
            }

            private static void WriteSimple(NetworkStream ns, string status, string contentType, byte[] body, long? lenOverride = null)
            {
                long len = lenOverride.HasValue ? lenOverride.Value : (body == null ? 0 : body.Length);
                string hdr = "HTTP/1.1 " + status + "\r\nContent-Type: " + contentType
                    + "\r\nContent-Length: " + len + "\r\nConnection: close\r\n\r\n";
                byte[] hb = Encoding.ASCII.GetBytes(hdr);
                try
                {
                    ns.Write(hb, 0, hb.Length);
                    if (body != null) ns.Write(body, 0, body.Length);
                }
                catch { }
            }

            public void Dispose()
            {
                stop = true;
                try { listener.Stop(); } catch { }
            }
        }
    }
}
