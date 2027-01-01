using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading.Tasks;

namespace PkgStudio
{
    /// <summary>
    /// 从 PS4 的 FTP（GoldHEN 内置，端口 2121）扫已安装游戏。
    ///
    /// 速度上的三个关键点：
    ///  1. appmeta 下的目录名本身就是 Title ID，先用 CUS 前缀过滤，
    ///     不去下载那一堆 NPXS 系统应用的 param.sfo；
    ///  2. param.sfo 并发下载（原来一个个来，几百个游戏要等很久）；
    ///  3. 超时 20s→12s、重试 3→2 次，小文件失败通常是真的没有。
    /// </summary>
    internal static class FtpSource
    {
        private static readonly string[] Dirs = new string[]
        {
            // 只有 system_data/priv/appmeta 下是平铺的 param.sfo/nptitle/npbind；
            // user/appmeta 放的是 icon0/pic1 等展示素材，取不到 SFO 会记跳过日志。
            "system_data/priv/appmeta/",
            // 外置盘游戏的元数据挂在内置盘的 external 子目录下（实测 178 个条目，
            // 里面同样有 param.sfo）。external 这个名字不以 CUS/XDPX 开头，
            // 必须单独作为一个根来 LIST，否则整批外置盘游戏都会被漏掉。
            "system_data/priv/appmeta/external/",
            "user/appmeta/",
            // 实测 mnt/ext0/user/appmeta/ 为空且没有 SFO，已移除。
            "mnt/ext1/user/appmeta/",
            "mnt/usb0/user/appmeta/",
            "mnt/usb1/user/appmeta/"
        };

        private const int Parallelism = 8;
        private const int TimeoutMs = 12000;

        public static List<GameItem> Scan(string host, Action<string> log, int port = 2121)
        {
            ServicePointManager.DefaultConnectionLimit = 32;

            string root = "ftp://" + host + ":" + port + "/";
            List<GameItem> list = new List<GameItem>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            object gate = new object();

            System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();

            foreach (string d in Dirs)
            {
                string url = root + d;
                List<string> names;
                try
                {
                    names = ListDirs(url);
                }
                catch (Exception ex)
                {
                    log("目录不可用 " + d + " : " + ex.Message);
                    continue;
                }

                // 目录名就是 Title ID。CUS 开头 = 游戏本体；
                // XDPX 开头 = 之前生成的解锁器 —— 它的 appmeta 里 param.sfo/nptitle/npbind
                // 齐全，npbind 的 NPWR 就指向原游戏的奖杯集，TRP 也能从 conf/<NPWR>/ 取到，
                // 所以旧解锁器可以直接当「提取源」再出新包（原游戏 PKG 删了也不影响）。
                List<string> targets = new List<string>();
                foreach (string n in names)
                {
                    if (n.Length < 4)
                        continue;
                    bool cand = n.StartsWith("CUS", StringComparison.OrdinalIgnoreCase)
                             || n.StartsWith("XDPX", StringComparison.OrdinalIgnoreCase);
                    if (!cand)
                        continue;
                    targets.Add(n);
                }

                log("目录 " + d + " 条目 " + names.Count + "，CUS/XDPX 开头 " + targets.Count);

                Parallel.ForEach(targets,
                    new ParallelOptions { MaxDegreeOfParallelism = Parallelism },
                    n =>
                    {
                        try
                        {
                            byte[] param = Download(url + n + "/param.sfo");
                            if (param == null || param.Length == 0)
                                throw new Exception("param.sfo 取不到");

                            GameItem it = new GameItem();
                            it.Source = "FTP";
                            it.Origin = url + n;
                            it.RootUrl = root;
                            it.Param = param;
                            it.Title = Sfo.Get(param, "TITLE");
                            it.TitleId = Sfo.Get(param, "TITLE_ID");
                            it.ContentId = Sfo.Get(param, "CONTENT_ID");
                            it.Category = Sfo.Get(param, "CATEGORY");
                            it.AppVer = Sfo.Get(param, "APP_VER");
                            it.Kind = GameItem.KindOf(it.Category);

                            if (string.IsNullOrEmpty(it.TitleId))
                                throw new Exception("没有 TITLE_ID");

                            // appmeta/<TID>/param.sfo 会被已安装的补丁覆盖成 CATEGORY=gp
                            // （APP_VER 变成补丁版本、CONTENT_ID 变 HP9000 前缀），但目录仍是
                            // 游戏本体，nptitle/npbind 依旧指向原游戏的奖杯集。
                            // 这里当成「已打补丁的本体」放行；PkgBuilder 会把 CATEGORY
                            // 等长改回 gd，避免解锁器被系统当成补丁包。
                            string cat = (it.Category ?? "").Trim();
                            if (it.Kind == GameKind.Update
                                && string.Equals(cat, "gp", StringComparison.OrdinalIgnoreCase))
                            {
                                it.Kind = GameKind.Game;
                                Log.Write("放行已打补丁的本体 " + n + " (" + it.TitleId
                                    + ", CATEGORY=gp, APP_VER=" + it.AppVer + ")");
                            }
                            else if (it.Kind != GameKind.Game)
                            {
                                // DLC / gpn / 无法识别的类别：照旧进列表（标红不可打包），
                                // 但补一条日志，不再无声无息
                                Log.Write("标记不可打包 " + n + " : CATEGORY="
                                    + (it.Category ?? "?") + "（" + it.KindText + "）");
                            }

                            lock (gate)
                            {
                                if (seen.Add(it.TitleId))
                                    list.Add(it);
                            }
                        }
                        catch (Exception ex)
                        {
                            lock (gate) { }
                            log("跳过 " + n + " : " + ex.Message);
                        }
                    });
            }

            watch.Stop();
            Log.Write("FTP 扫描完成: " + list.Count + " 个，用时 " + watch.ElapsedMilliseconds + " ms");
            log("扫描完成：" + list.Count + " 个，用时 " + (watch.ElapsedMilliseconds / 1000.0).ToString("0.0") + " 秒");
            return list;
        }

        /// <summary>打包前补齐 nptitle / npbind / trophy。</summary>
        public static void EnsureFiles(GameItem it, Action<string> log)
        {
            string url = it.Origin.EndsWith("/") ? it.Origin : it.Origin + "/";

            // 游戏图标（做解锁器图标的底图）。只在打包时下载，扫描阶段不下线图，
            // 免得几百个游戏各多一次 FTP 请求。
            // 注意：icon0.png 不在 appmeta（那里只有 npbind/nptitle），而是在
            // user/appmeta/<TID>/ 或外置盘的 user/appmeta/external/<TID>/ 下。
            if (it.Icon0 == null || it.Icon0.Length == 0)
                it.Icon0 = DownloadIcon(it, url);

            // 注意：不能只凭 nptitle/npbind 已下载就早退。以前 TROPHY.TRP 取不到时
            // 会抛异常但 nptitle/npbind 已经留在 GameItem 上，FilesLoaded 变成 true，
            // 再次点击生成 PKG 就会直接早退跳过奖杯校验，PkgBuilder 走「无 TRP」
            // 静默打出残缺包，装回主机后报错。必须确认有效 TROPHY.TRP 才算补齐。
            if (it.FilesLoaded && IsValidTrp(it.Trophy))
            {
                it.TrophyError = null;
                TrophyCheck.Analyze(it);
                return;
            }

            it.Nptitle = Download(url + "nptitle.dat");
            // 已经通过右键「修复 npbind」换过正确的 npbind 时不要再被远端的（可能是全 0 的）覆盖
            if (!it.NpbindRepaired)
                it.Npbind = Download(url + "npbind.dat");

            Log.Write("补齐 " + it.TitleId + ": nptitle=" + (it.Nptitle == null ? "无" : it.Nptitle.Length + "B")
                + " npbind=" + (it.Npbind == null ? "无" : it.Npbind.Length + "B"));

            if (it.Npbind == null || it.Npbind.Length == 0)
                throw new Exception("远端 " + url + " 下没有 npbind.dat（这个游戏可能没装奖杯数据）");
            if (it.Nptitle == null || it.Nptitle.Length == 0)
                throw new Exception("远端 " + url + " 下没有 nptitle.dat");

            List<string> ids = FindNpwrIds(it.Npbind, it.Nptitle);
            if (ids.Count == 0)
            {
                // npbind 被清空（改版 / 整合包常见）：不再抛异常打断打包，
                // 打包循环里的「修复 npbind」引导（主机 appmeta 取原版 / 右键选文件）会接手
                if (!TrophyCheck.IsClearedNpbind(it.Npbind))
                    throw new Exception("npbind.dat / nptitle.dat 里找不到 NPWRxxxxx");
                Log.Write("npbind 被清空，跳过奖杯文件补齐，等待修复");
                TrophyCheck.Analyze(it);
                return;
            }

            string root = it.RootUrl;
            if (string.IsNullOrEmpty(root))
                throw new Exception("缺少 FTP 根路径（请重新扫描一次）");

            // 奖杯在根目录的 /user/trophy/conf/<NPWR>/TROPHY.TRP，不在 appmeta 下面。
            // 合集可能有多个 NPCOMMID，逐个尝试直到找到第一份有效的 TRP。
            byte[] found = null;
            string foundId = null;
            foreach (string id in ids)
            {
                byte[] t = Download(root + "user/trophy/conf/" + id + "/TROPHY.TRP", 1);
                if (IsValidTrp(t))
                {
                    found = t;
                    foundId = id;
                    break;
                }
                if (t != null && t.Length > 0)
                    Log.Write("跳过无效的 TROPHY.TRP: " + id + " (" + t.Length + "B，magic 不符)");
            }

            if (found == null)
            {
                it.Trophy = null;
                it.TrophyError = "缺少 TROPHY.TRP";
                string tried = string.Join("、", ids.ToArray());
                string msg = "远端主机缺少该游戏的奖杯文件 TROPHY.TRP（" + tried + "）。\r\n"
                    + "已查找：" + root + "user/trophy/conf/<NPWR>/TROPHY.TRP\r\n"
                    + "为防止打出残缺解锁包，本次已拒绝生成 PKG。\r\n"
                    + "处理：先在 PS4 上启动一次该游戏（或装一次官方奖杯数据），让系统生成奖杯定义后再重新打包。";
                Log.Write("拒绝打包 " + it.TitleId + "：" + msg.Replace("\r\n", " "));
                throw new Exception(msg);
            }

            it.Trophy = found;
            it.TrophyError = null;
            Log.Write("奖杯文件取自 " + foundId + " (" + found.Length + "B)");
            log("已补齐 " + it.TitleId + " 的奖杯文件 (" + foundId + ")");

            // 合集可能有多个 NPCOMMID：构建会走「无 TRP」，每个奖杯集都依赖主机
            // /user/trophy/conf/<NPWR>/ 里的定义。FTP 能直接看到主机，顺手把缺的定义查出来，
            // 在源头就提醒用户哪个作品还没在主机上启动过。
            CheckHostTrophyDefs(it, root, foundId);
            TrophyCheck.Analyze(it);
            foreach (string w in it.RegWarnings)
            {
                Log.Write("奖杯注册提醒(FTP): " + w);
                if (log != null && it.RegRisk >= 2) log("⚠ 奖杯注册提醒：" + w);
            }
        }

        /// <summary>
        /// 检查主机 /user/trophy/conf/<NPWR>/TROPHY.TRP 是否齐全。
        /// 只对 ftp 上已有的 commid 做 SIZE 探测，不下载文件本体。
        /// </summary>
        public static void CheckHostTrophyDefs(GameItem it, string root, string foundId)
        {
            it.HostMissingTrophyDefs = new List<string>();
            it.HostTrophyDefsChecked = false;
            if (string.IsNullOrEmpty(root)) return;

            int declared, malformed;
            bool weird;
            List<TrophyCheck.SetInfo> sets = TrophyCheck.ParseNpBind(it.Npbind, out declared,
                out malformed, out weird);
            List<string> ids = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (TrophyCheck.SetInfo s in sets)
            {
                string id = s.CommId ?? "";
                if (id.Length == 0) continue;
                if (!id.EndsWith("_00", StringComparison.OrdinalIgnoreCase)) id += "_00";
                if (seen.Add(id)) ids.Add(id);
            }
            if (ids.Count == 0) return;

            bool unknown = false;
            foreach (string id in ids)
            {
                if (string.Equals(id, foundId, StringComparison.OrdinalIgnoreCase)) continue;
                bool? exists = FtpFileExists(root + "user/trophy/conf/" + id + "/TROPHY.TRP");
                if (exists == false) it.HostMissingTrophyDefs.Add(id);
                else if (!exists.HasValue) unknown = true;
            }
            it.HostTrophyDefsChecked = !unknown && it.HostMissingTrophyDefs.Count == 0;
            if (it.HostMissingTrophyDefs.Count > 0)
                Log.Write("主机缺少奖杯定义: " + string.Join("、", it.HostMissingTrophyDefs.ToArray()));
        }

        /// <summary>用 SIZE 判断 FTP 文件是否存在：true 存在；false 明确不存在(550)；null 无法判断。</summary>
        private static bool? FtpFileExists(string url)
        {
            try
            {
                FtpWebRequest req = (FtpWebRequest)WebRequest.Create(url);
                req.Credentials = new NetworkCredential("anonymous", "anonymous@");
                req.Method = WebRequestMethods.Ftp.GetFileSize;
                req.UsePassive = true;
                req.UseBinary = true;
                req.KeepAlive = false;
                req.Timeout = 8000;
                req.ReadWriteTimeout = 8000;
                using (FtpWebResponse resp = (FtpWebResponse)req.GetResponse())
                    return resp.ContentLength > 0;
            }
            catch (WebException ex)
            {
                FtpWebResponse r = ex.Response as FtpWebResponse;
                string msg = (ex.Message ?? "") + " " + (r != null ? r.StatusDescription : "");
                if (msg.IndexOf("550") >= 0
                    || (r != null && r.StatusCode == FtpStatusCode.ActionNotTakenFileUnavailable))
                    return false;
                return null;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// 按 PS4 的实际存放规则找游戏封面：
        ///   内置盘：/user/appmeta/&lt;TID&gt;/icon0.png
        ///   扩展盘：/mnt/ext0|ext1|usbN/user/appmeta/[external/]&lt;TID&gt;/icon0.png
        /// appmeta 目录本身没有图标，所以要先试 these 几个位置；
        /// 全都没有（光盘版、或从没启动过、已删本体）就返回 null，由模板图标兜底。
        /// </summary>
        private static byte[] DownloadIcon(GameItem it, string appmetaUrl)
        {
            string tid = it.TitleId;
            if (string.IsNullOrEmpty(tid))
                return null;

            List<string> cand = new List<string>();
            cand.Add(appmetaUrl + "icon0.png");

            string root = it.RootUrl;
            if (!string.IsNullOrEmpty(root))
            {
                string[] vols = new string[] { "", "mnt/ext0/", "mnt/ext1/", "mnt/usb0/", "mnt/usb1/" };
                foreach (string v in vols)
                {
                    cand.Add(root + v + "user/appmeta/" + tid + "/icon0.png");
                    cand.Add(root + v + "user/appmeta/external/" + tid + "/icon0.png");
                }
            }

            foreach (string u in cand)
            {
                // 只试一次：这些路径大多不存在，重试纯属浪费时间
                byte[] b = Download(u, 1);
                if (b != null && b.Length > 512)
                {
                    Log.Write("图标取自 " + u + " (" + b.Length + "B)");
                    return b;
                }
            }

            Log.Write("没找到 " + tid + " 的 icon0.png，图标将用模板兜底");
            return null;
        }

        /// <summary>TRP 文件头 magic = DCA24D00，且条目表至少要有 0xA0 字节。</summary>
        private static bool IsValidTrp(byte[] data)
        {
            return data != null && data.Length >= 0xA0
                && data[0] == 0xDC && data[1] == 0xA2 && data[2] == 0x4D && data[3] == 0x00;
        }

        /// <summary>
        /// 从 npbind / nptitle 里提取所有 NPWRxxxxx（含 _00 后缀），去重并保持出现顺序。
        /// 合集类游戏 npbind 会挂多个 NPCOMMID，逐个试 conf 目录才不会漏掉奖杯文件。
        /// </summary>
        private static List<string> FindNpwrIds(params byte[][] sources)
        {
            List<string> ids = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (byte[] data in sources)
            {
                if (data == null) continue;
                string text = Encoding.ASCII.GetString(data);
                foreach (System.Text.RegularExpressions.Match m in
                         System.Text.RegularExpressions.Regex.Matches(text, @"NPWR[0-9]{5}(?:_[0-9]{2})?"))
                {
                    string id = m.Value;
                    string[] cand = id.Length == 9 ? new string[] { id, id + "_00" } : new string[] { id };
                    foreach (string c in cand)
                    {
                        if (seen.Add(c)) ids.Add(c);
                    }
                }
            }
            return ids;
        }

        /// <summary>把 PS4 上的文件下载到本地；失败返回 false。</summary>
        public static bool TryDownload(string host, string remotePath, string localFile, int port = 2121)
        {
            try
            {
                string url = "ftp://" + host + ":" + port + remotePath;
                byte[] d = Download(url);
                if (d == null || d.Length == 0)
                    return false;

                File.WriteAllBytes(localFile, d);
                return true;
            }
            catch (Exception ex)
            {
                Log.Write("下载失败 " + remotePath + " : " + ex.Message);
                return false;
            }
        }

        /// <summary>把本地文件上传到 PS4（GoldHEN FTP 的 STOR）。</summary>
        public static bool Upload(string host, string remotePath, string localFile, int port = 2121)
        {
            try
            {
                string url = "ftp://" + host + ":" + port + remotePath;
                byte[] data = File.ReadAllBytes(localFile);

                FtpWebRequest req = (FtpWebRequest)WebRequest.Create(url);
                req.Credentials = new NetworkCredential("anonymous", "anonymous@");
                req.Method = WebRequestMethods.Ftp.UploadFile;
                req.UsePassive = true;
                req.UseBinary = true;
                req.KeepAlive = false;
                req.Timeout = 15000;
                req.ReadWriteTimeout = 15000;

                using (Stream s = req.GetRequestStream())
                    s.Write(data, 0, data.Length);
                using (FtpWebResponse resp = (FtpWebResponse)req.GetResponse())
                {
                    Log.Write("已上传 " + remotePath + "（" + data.Length + "B）：" + resp.StatusDescription.Trim());
                }
                return true;
            }
            catch (Exception ex)
            {
                Log.Write("上传失败 " + remotePath + " : " + ex.Message);
                return false;
            }
        }

        private static List<string> ListDirs(string url)
        {
            List<string> names = new List<string>();

            FtpWebRequest req = (FtpWebRequest)WebRequest.Create(url);
            req.Credentials = new NetworkCredential("anonymous", "anonymous@");
            req.Method = WebRequestMethods.Ftp.ListDirectoryDetails;
            req.UsePassive = true;
            req.UseBinary = true;
            req.KeepAlive = false;
            req.Timeout = TimeoutMs;
            req.ReadWriteTimeout = TimeoutMs;

            using (FtpWebResponse resp = (FtpWebResponse)req.GetResponse())
            using (StreamReader sr = new StreamReader(resp.GetResponseStream()))
            {
                string line;
                while ((line = sr.ReadLine()) != null)
                {
                    if (line.Length == 0)
                        continue;

                    bool isDir = line[0] == 'd' ||
                                 line.StartsWith("type=dir", StringComparison.OrdinalIgnoreCase);
                    if (!isDir)
                        continue;

                    string[] parts = line.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length == 0)
                        continue;

                    names.Add(parts[parts.Length - 1]);
                }
            }
            return names;
        }

        /// <summary>
        /// 直接从主机 appmeta 取某 Title ID 的 npbind.dat（内置盘 + 外置盘两个位置）。
        /// 用于「包内 npbind 被清空、但主机上还装着这个游戏」时的自动修复。
        /// 取不到或出错都返回 null，不抛异常。
        /// </summary>
        public static byte[] FetchHostNpbind(string host, int port, string tid)
        {
            if (string.IsNullOrEmpty(host) || string.IsNullOrEmpty(tid)) return null;
            string baseRoot = "ftp://" + host + ":" + port + "/";
            string[] paths = new string[]
            {
                "system_data/priv/appmeta/" + tid + "/npbind.dat",
                "system_data/priv/appmeta/external/" + tid + "/npbind.dat",
            };
            foreach (string p in paths)
            {
                byte[] d = null;
                try { d = Download(baseRoot + p, 1); } catch { }
                if (d != null && d.Length > 0)
                {
                    Log.Write("从主机 appmeta 取到 npbind: " + p + " (" + d.Length + "B)");
                    return d;
                }
            }
            return null;
        }

        /// <summary>
        /// 确保主机上有该游戏（单奖杯集）的奖杯定义：
        /// /user/trophy/conf/&lt;NPWR&gt;/TROPHY.TRP 缺失时，把包内 TRP + TRPPARAM.INI 上传生成。
        /// 返回 null = 无需处理或已就绪；"uploaded: NPWRxxxxx_00" = 刚上传成功；
        /// 其他字符串 = 错误说明。FTP 不可达时不做任何事。
        /// </summary>
        public static string EnsureHostTrophyDef(GameItem it, string host, int port)
        {
            if (it == null || string.IsNullOrEmpty(host)) return null;
            if (it.Npbind == null || TrophyCheck.IsClearedNpbind(it.Npbind)) return null;
            if (!TrophyCheck.IsValidTrp(it.Trophy)) return null;

            int declared, malformed;
            bool weird;
            List<TrophyCheck.SetInfo> sets = TrophyCheck.ParseNpBind(it.Npbind, out declared,
                out malformed, out weird);
            if (sets.Count != 1) return null;   // 合集不自动生成，各作需各自定义
            string commid = sets[0].CommId ?? "";
            if (!commid.StartsWith("NPWR", StringComparison.Ordinal) || commid.Length != 12) return null;
            if (!commid.EndsWith("_00", StringComparison.Ordinal)) commid = commid.Substring(0, 9) + "_00";

            string root = "ftp://" + host + ":" + port + "/";
            bool? exists = FtpFileExists(root + "user/trophy/conf/" + commid + "/TROPHY.TRP");
            if (exists == true || exists == null) return null;   // 已有定义 / FTP 不可判断

            string err = UploadHostTrophyDef(host, port, commid, it.Trophy);
            return err == null ? "uploaded:" + commid : "ERROR: " + err;
        }

        /// <summary>
        /// 上传 TRP + 自动生成的 TRPPARAM.INI 到主机 /user/trophy/conf/&lt;NPWR&gt;/。
        /// 成功返回 null，失败返回错误信息。
        /// </summary>
        public static string UploadHostTrophyDef(string host, int port, string commid, byte[] trp)
        {
            if (string.IsNullOrEmpty(host) || string.IsNullOrEmpty(commid) || trp == null || trp.Length == 0)
                return "参数不完整";
            string root = "ftp://" + host + ":" + port + "/";
            string conf = root + "user/trophy/conf/" + commid;
            try
            {
                FtpWebRequest mkd = (FtpWebRequest)WebRequest.Create(conf);
                mkd.Credentials = new NetworkCredential("anonymous", "anonymous@");
                mkd.Method = WebRequestMethods.Ftp.MakeDirectory;
                mkd.UsePassive = true;
                mkd.Timeout = TimeoutMs;
                try { using (mkd.GetResponse()) { } }
                catch { /* 目录已存在 */ }

                StoreBytes(conf + "/TROPHY.TRP", trp);
                byte[] ini = Encoding.UTF8.GetBytes(
                    "TROPSYSVER=1.0\r\nTROPTITLEID=" + commid + "\r\nNPCOMMID=" + commid
                    + "\r\nTROPAPPVER=1.0\r\n");
                StoreBytes(conf + "/TRPPARAM.INI", ini);

                bool? ok = FtpFileExists(conf + "/TROPHY.TRP");
                if (ok != true) return "上传后校验失败（TROPHY.TRP 不可见）";
                Log.Write("已上传主机奖杯定义: " + conf + "/（TRP " + trp.Length + "B）");
                return null;
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        }

        private static void StoreBytes(string url, byte[] data)
        {
            FtpWebRequest req = (FtpWebRequest)WebRequest.Create(url);
            req.Credentials = new NetworkCredential("anonymous", "anonymous@");
            req.Method = WebRequestMethods.Ftp.UploadFile;
            req.UsePassive = true;
            req.UseBinary = true;
            req.KeepAlive = false;
            req.Timeout = TimeoutMs;
            req.ReadWriteTimeout = TimeoutMs;
            req.ContentLength = data.Length;
            using (Stream s = req.GetRequestStream())
            {
                s.Write(data, 0, data.Length);
            }
            using (FtpWebResponse resp = (FtpWebResponse)req.GetResponse())
            {
                Log.Write("STOR " + url.Substring(url.LastIndexOf('/') + 1) + " -> " + resp.StatusDescription.Trim());
            }
        }

        private static byte[] Download(string url)
        {
            return Download(url, 2);
        }

        /// <summary>
        /// attempts = 1 用于「试探一堆可能不存在的位置」（如找图标），
        /// 避免每个 404 都要重试 + sleep，批量打包时白白多等几分钟。
        /// </summary>
        private static byte[] Download(string url, int attempts)
        {
            for (int attempt = 0; attempt < attempts; attempt++)
            {
                try
                {
                    FtpWebRequest req = (FtpWebRequest)WebRequest.Create(url);
                    req.Credentials = new NetworkCredential("anonymous", "anonymous@");
                    req.Method = WebRequestMethods.Ftp.DownloadFile;
                    req.UsePassive = true;
                    req.UseBinary = true;
                    req.KeepAlive = false;
                    req.Timeout = TimeoutMs;
                    req.ReadWriteTimeout = TimeoutMs;

                    using (FtpWebResponse resp = (FtpWebResponse)req.GetResponse())
                    using (Stream s = resp.GetResponseStream())
                    using (MemoryStream ms = new MemoryStream())
                    {
                        byte[] buf = new byte[8192];
                        int n;
                        while ((n = s.Read(buf, 0, buf.Length)) > 0)
                            ms.Write(buf, 0, n);
                        return ms.ToArray();
                    }
                }
                catch
                {
                    if (attempt + 1 < attempts)
                        System.Threading.Thread.Sleep(150);
                }
            }
            return null;
        }
    }
}
