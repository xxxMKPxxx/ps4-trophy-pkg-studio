using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;

namespace PkgStudio
{
    /// <summary>
    /// 主机端 tu_payload.elf 的控制通道（协议来自参考工具 Trophy Unlocker Pro，v7+ 带 TMOUNT/GET/PUT）：
    ///   电脑端通过 GoldHEN BinLoader(9090) 推入 ELF，payload 启动后监听 9911 起的端口，
    ///   连接后先回一行 "READY TU-PAYLOAD"，之后每连接处理一行文本命令（TMOUNT/GET/PUT/TUMOUNT/VER…）。
    ///   挂载点在 payload 进程视图里，GoldHEN FTP 看不到，所以文件进出走「普通路径暂存 + payload GET/PUT 搬运」。
    /// </summary>
    internal static class Ps4Remote
    {
        public const int BinLoaderPort = 9090;
        public const int BaseControlPort = 9911;
        private const string ProtocolTag = "TU-PAYLOAD";
        private const int MinPayloadVersion = 7;
        private const string PayloadResource = "tu_payload.elf";

        public static string Execute(string ip, int port, string command, int timeoutMs)
        {
            using (TcpClient client = Connect(ip, port, Math.Max(timeoutMs, 3000)))
            using (NetworkStream ns = client.GetStream())
            {
                ns.WriteTimeout = timeoutMs;
                ReadBanner(ns);

                byte[] cmd = Encoding.ASCII.GetBytes(command + "\n");
                ns.Write(cmd, 0, cmd.Length);

                StringBuilder sb = new StringBuilder();
                byte[] buf = new byte[4096];
                DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
                ns.ReadTimeout = 600;
                while (DateTime.UtcNow < deadline)
                {
                    int n;
                    try
                    {
                        n = ns.Read(buf, 0, buf.Length);
                    }
                    catch (IOException)
                    {
                        // 600ms 没有新数据，认为本次回包已收完
                        break;
                    }
                    if (n <= 0) break;
                    sb.Append(Encoding.UTF8.GetString(buf, 0, n));
                }
                return sb.ToString();
            }
        }

        public static string OneLine(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            return text.Replace("\r", " ").Replace("\n", " ").Trim();
        }

        private static byte[] LoadEmbeddedPayload()
        {
            Assembly asm = Assembly.GetExecutingAssembly();
            using (Stream s = asm.GetManifestResourceStream(PayloadResource))
            {
                if (s == null) throw new InvalidOperationException("程序内未找到内置 payload（tu_payload.elf），重新编译一次试试");
                using (MemoryStream ms = new MemoryStream())
                {
                    s.CopyTo(ms);
                    return ms.ToArray();
                }
            }
        }

        private static void Inject(string ip, byte[] elf, int timeoutMs)
        {
            using (TcpClient client = Connect(ip, BinLoaderPort, timeoutMs))
            using (NetworkStream ns = client.GetStream())
            {
                ns.WriteTimeout = timeoutMs;
                ns.Write(elf, 0, elf.Length);
                ns.Flush();
                System.Threading.Thread.Sleep(800);
            }
        }

        private static int DetectPort(string ip, int timeoutMs, bool fullScan)
        {
            int maxP = fullScan ? BaseControlPort + 120 : BaseControlPort + 32;
            int found = 0;
            object gate = new object();
            List<Task> tasks = new List<Task>();
            for (int p = BaseControlPort; p < maxP; p++)
            {
                int port = p;
                tasks.Add(Task.Run(() =>
                {
                    if (System.Threading.Volatile.Read(ref found) != 0) return;
                    int ver;
                    if (TryProbePort(ip, port, Math.Min(400, timeoutMs), out ver) && ver >= MinPayloadVersion)
                    {
                        lock (gate)
                        {
                            if (found == 0 || port < found) found = port;
                        }
                    }
                }));
            }
            try { Task.WaitAll(tasks.ToArray(), Math.Max(1500, timeoutMs + 800)); } catch { }
            return found;
        }

        private static bool TryProbePort(string ip, int port, int timeoutMs, out int version)
        {
            version = 0;
            try
            {
                using (TcpClient client = new TcpClient())
                {
                    client.NoDelay = true;
                    IAsyncResult ar = client.BeginConnect(ip, port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) { client.Close(); return false; }
                    client.EndConnect(ar);

                    using (NetworkStream ns = client.GetStream())
                    {
                        ns.ReadTimeout = timeoutMs;
                        byte[] buf = new byte[128];
                        int n;
                        try { n = ns.Read(buf, 0, buf.Length); }
                        catch (IOException) { return false; }
                        if (n <= 0) return false;
                        if (Encoding.ASCII.GetString(buf, 0, n).IndexOf(ProtocolTag, StringComparison.Ordinal) < 0) return false;

                        byte[] cmd = Encoding.ASCII.GetBytes("VER\n");
                        ns.Write(cmd, 0, cmd.Length);
                        byte[] reply = new byte[256];
                        int m;
                        try { m = ns.Read(reply, 0, reply.Length); }
                        catch (IOException) { return false; }
                        if (m <= 0) return false;
                        string text = Encoding.ASCII.GetString(reply, 0, m);
                        int at = text.IndexOf(ProtocolTag, StringComparison.Ordinal);
                        if (at < 0) return false;
                        at += ProtocolTag.Length;
                        while (at < text.Length && (text[at] == ' ' || text[at] == ':')) at++;
                        int digits = 0, value = 0;
                        while (at < text.Length && text[at] >= '0' && text[at] <= '9')
                        {
                            value = value * 10 + (text[at] - '0');
                            at++; digits++;
                        }
                        version = digits > 0 ? value : 0;
                        return true;
                    }
                }
            }
            catch
            {
                return false;
            }
        }

        /// <summary>确保主机上有可用的 TU payload：已在跑直接复用，否则经 9090 注入内置 ELF。</summary>
        public static int EnsureReady(string ip, Action<string> log)
        {
            int running = DetectPort(ip, 1500, false);
            if (running == 0) running = DetectPort(ip, 1500, true);
            if (running > 0)
            {
                log("复用主机上已在运行的 payload，端口 " + running);
                return running;
            }

            log("未发现运行中的 payload，通过 GoldHEN BinLoader(9090) 注入内置 payload…");
            try
            {
                Inject(ip, LoadEmbeddedPayload(), 5000);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    "无法通过 9090 注入 payload：" + ex.Message + "\n" +
                    "请到 PS4 的 GoldHEN 设置里把「Payload Server」打开（若已开，关掉再开一次）后重试。", ex);
            }

            for (int i = 0; i < 24; i++)
            {
                System.Threading.Thread.Sleep(500);
                int port = DetectPort(ip, 1200, i == 11 || i == 23);
                if (port > 0)
                {
                    log("payload 已就绪，控制端口 " + port);
                    return port;
                }
            }
            throw new InvalidOperationException("payload 注入后端口未应答。请重启 PS4 或重开 GoldHEN Payload Server 后再试。");
        }

        private static TcpClient Connect(string ip, int port, int timeoutMs)
        {
            TcpClient client = new TcpClient();
            client.NoDelay = true;
            try
            {
                IAsyncResult ar = client.BeginConnect(ip, port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(timeoutMs))
                {
                    client.Close();
                    throw new TimeoutException("连接超时 " + ip + ":" + port);
                }
                client.EndConnect(ar);
                return client;
            }
            catch
            {
                client.Close();
                throw;
            }
        }

        private static void ReadBanner(NetworkStream ns)
        {
            ns.ReadTimeout = 1000;
            try { ns.Read(new byte[128], 0, 128); }
            catch (IOException) { }
        }
    }
}
