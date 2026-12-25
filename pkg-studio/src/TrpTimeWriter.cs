using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace PkgStudio
{
    public sealed class TrophyTimeWriteResult
    {
        public bool Ok;
        public string Message = "";
        public string LocalBackupDir;
        public string HostDbBackup;
        public string VerifyDbPath;
        public int TitleChanged;
        public int TransChanged;
        public int DbChanged;
        public int ImgLockedSkipped;
        public int DbUnlockedSkipped;
    }

    /// <summary>
    /// 修改解锁时间的完整写入链路（参考 Trophy Unlocker Pro 的 TrpWriter）：
    ///   1. payload 挂载 trophy.img（sealedkey 由内核解封），取出 TRPTITLE.DAT / TRPTRANS.DAT
    ///   2. 本地改时间（只改 img 里 unlocked==1 的杯）→ 写回挂载点并 SHA256 回读校验 → 卸载（ret 必须 0）
    ///   3. 重新下载最新 trophy_local.db，只改这些杯的 time_unlocked / time_unlocked_uc，
    ///      以及标题行 time_last_unlocked；绝不动 revision / unlocked / progress / sync_* 字段。
    /// 三份数据（TRPTITLE、TRPTRANS、DB）时间一致，进游戏不会被 img 打回，未同步的杯同步 PSN 时用新时间上传。
    /// 边界：PSN 服务端只增不改，已经同步到 PSN 的杯，服务器上的时间不会被覆盖。
    /// </summary>
    internal static class TrpTimeWriter
    {
        private const string MountPoint = "/data/pkts_mnt_ts";
        private const string StagingTitle = "/data/pkts_ts_title.dat";
        private const string StagingTrans = "/data/pkts_ts_trans.dat";
        private const string StagingVerify = "/data/pkts_ts_verify.dat";
        private const string HostBackupDir = "/data/trophy_bak";

        /// <summary>本次写入/还原使用的 GoldHEN FTP 端口（默认 2121，可由界面指定）。</summary>
        private static int CurrentFtpPort = 2121;

        private static string LocalBackupRoot()
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PkgStudio", "trophy_time_backup");
        }

        public static List<string> ListLocalBackups(string npwr)
        {
            List<string> list = new List<string>();
            if (string.IsNullOrEmpty(npwr)) return list;
            try
            {
                string root = LocalBackupRoot();
                if (!Directory.Exists(root)) return list;
                foreach (string dir in Directory.GetDirectories(root, npwr + "_*"))
                {
                    if (File.Exists(Path.Combine(dir, "TRPTITLE.DAT"))
                        && File.Exists(Path.Combine(dir, "TRPTRANS.DAT"))
                        && File.Exists(Path.Combine(dir, "trophy_local.db")))
                        list.Add(dir);
                }
                list.Sort(StringComparer.OrdinalIgnoreCase);
                list.Reverse();
            }
            catch { }
            return list;
        }

        public static TrophyTimeWriteResult Write(string ip, string uid, string npwr,
            IDictionary<int, long> micros, Action<string> log, int ftpPort = 2121, bool makeBackup = false)
        {
            CurrentFtpPort = ftpPort;
            TrophyTimeWriteResult result = new TrophyTimeWriteResult();
            if (micros == null || micros.Count == 0)
            {
                result.Message = "没有要写入的时间改动";
                return result;
            }

            string baseDir = "/user/home/" + uid + "/trophy/data/" + npwr;
            string imgPath = baseDir + "/trophy.img";
            string keyPath = baseDir + "/sealedkey";
            string dbPath = "/user/home/" + uid + "/trophy/db/trophy_local.db";

            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            // 勾选备份才落到长期备份目录；否则只用系统临时目录做中转，不在 /data/trophy_bak 或本地留下备份
            string backupDir = makeBackup
                ? Path.Combine(LocalBackupRoot(), npwr + "_" + stamp)
                : Path.Combine(Path.GetTempPath(), "PkgStudio", "trophy_time_work");
            Directory.CreateDirectory(backupDir);
            if (makeBackup) result.LocalBackupDir = backupDir;

            if (FtpSize(ip, imgPath) <= 0)
            {
                result.Message = "主机上没有 " + imgPath + "，请先启动一次游戏让系统生成奖杯数据卷。";
                return result;
            }
            if (FtpSize(ip, keyPath) != 96)
            {
                result.Message = "主机上 sealedkey 不是 96 字节，无法解封挂载。";
                return result;
            }

            // 1) 确保 payload 在线（在挂载前检查，避免挂载后才发现控制通道断了）
            int payloadPort = Ps4Remote.EnsureReady(ip, log);

            bool mounted = false;
            long maxWhole = 0;
            Dictionary<int, long> appliedMicros = new Dictionary<int, long>();
            try
            {
                log("挂载 " + npwr + " 的 trophy.img…");
                try { Ps4Remote.Execute(ip, payloadPort, "TUMOUNT " + MountPoint, 8000); } catch { }

                string reply = Ps4Remote.Execute(ip, payloadPort,
                    "TMOUNT " + imgPath + " " + keyPath + " " + MountPoint, 30000);
                if (reply.IndexOf("OK TMOUNT", StringComparison.Ordinal) < 0)
                {
                    result.Message = "挂载 trophy.img 失败：" + Ps4Remote.OneLine(reply)
                        + (reply.IndexOf("0x80020060", StringComparison.OrdinalIgnoreCase) >= 0
                            ? "\n（该奖杯镜像正被占用：请先退出正在运行的游戏回到 XMB，再重试）" : "");
                    return result;
                }
                mounted = true;

                byte[] titleOrig = Fetch(ip, payloadPort, MountPoint + "/TRPTITLE.DAT", StagingTitle);
                byte[] transOrig = Fetch(ip, payloadPort, MountPoint + "/TRPTRANS.DAT", StagingTrans);
                if (makeBackup)
                {
                    File.WriteAllBytes(Path.Combine(backupDir, "TRPTITLE.DAT"), titleOrig);
                    File.WriteAllBytes(Path.Combine(backupDir, "TRPTRANS.DAT"), transOrig);
                    log("  两份 DAT 已取出并备份到电脑（" + titleOrig.Length + " / " + transOrig.Length + " 字节）");
                }
                else
                    log("  两份 DAT 已取出（" + titleOrig.Length + " / " + transOrig.Length + " 字节）");

                string err;
                int cups = TrpDat.TrophyCount(titleOrig, out err);
                if (err != null)
                {
                    result.Message = "TRPTITLE 解析失败：" + err;
                    return result;
                }
                foreach (KeyValuePair<int, long> kv in micros)
                {
                    if (kv.Key < 0 || kv.Key >= cups)
                    {
                        result.Message = "奖杯 ID " + kv.Key + " 超出这套范围（0.." + (cups - 1) + "）";
                        return result;
                    }
                }

                byte[] titleNew = (byte[])titleOrig.Clone();
                byte[] transNew = (byte[])transOrig.Clone();
                TrpDat.PatchResult pr = TrpDat.PatchTitle(titleNew, micros);
                log("  " + pr.Detail);
                result.TitleChanged = pr.Changed;
                result.ImgLockedSkipped = pr.SkippedLockedIds.Count;

                // 只让「img 里确实已解锁并改成功」的杯进入 TRPTRANS 和 DB
                Dictionary<int, long> actual = new Dictionary<int, long>();
                foreach (int id in pr.ChangedIds) actual[id] = micros[id];
                appliedMicros = actual;

                if (actual.Count == 0)
                {
                    result.Message = "选中的奖杯在 trophy.img 里全部是未解锁状态，没有可改时间的杯。\n" +
                                     "（trophy_local.db 里单独写的解锁不算数）";
                    return result;
                }

                TrpDat.PatchResult tr = TrpDat.PatchTrans(transNew, actual);
                log("  " + tr.Detail);
                result.TransChanged = tr.Changed;
                if (tr.Changed == 0)
                    log("  注意：这些杯在 TRPTRANS 里没有增量记录（可能已同步过），本地显示时间会改，PSN 上传时间不会变。");
                else if (tr.Changed < actual.Count)
                    log("  提示：TRPTRANS 是增量记录表，本次只覆盖到其中 " + tr.Changed + "/" + actual.Count +
                        " 个杯；其余 " + (actual.Count - tr.Changed) + " 个杯本地显示时间会改，若同步时 PSN 不变即因其不在增量记录中。");

                PutBack(ip, payloadPort, titleNew, StagingTitle, MountPoint + "/TRPTITLE.DAT");
                PutBack(ip, payloadPort, transNew, StagingTrans, MountPoint + "/TRPTRANS.DAT");
                log("  TRPTITLE / TRPTRANS 已写回并 SHA256 校验通过");
                // 记录 maxWhole 供后面 DB time_last_unlocked 使用（与 img 0x600 保持一致）
                maxWhole = pr.MaxWhole;
            }
            finally
            {
                if (mounted)
                {
                    string un = Ps4Remote.Execute(ip, payloadPort, "TUMOUNT " + MountPoint, 20000);
                    log("  卸载：" + Ps4Remote.OneLine(un));
                    if (!IsZeroRet(un))
                        throw new InvalidOperationException("卸载 trophy.img 返回异常（数据可能未完全落盘）：" + Ps4Remote.OneLine(un));
                }
                CleanupStaging(ip, payloadPort, log);
            }

            // 2) 卸载成功后再改 DB（重新下载主机最新文件，避免覆盖并发变化）
            byte[] dbOrig = FtpDownload(ip, dbPath);
            if (dbOrig == null || dbOrig.Length == 0)
            {
                result.Message = "DAT 已改好，但重新下载 trophy_local.db 失败；请立即重开窗口再写一次以同步 DB。";
                return result;
            }
            if (makeBackup)
            {
                File.WriteAllBytes(Path.Combine(backupDir, "trophy_local.db"), dbOrig);

                // 主机 /data/trophy_bak 再留一份 DB 备份，方便用户在主机上集中清理
                try
                {
                    FtpMkdir(ip, HostBackupDir);
                    string hostBak = HostBackupDir + "/trophy_local_" + npwr + "_"
                        + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".db";
                    FtpUpload(ip, hostBak, dbOrig);
                    result.HostDbBackup = hostBak;
                    log("  DB 已备份到主机 " + hostBak);
                }
                catch (Exception ex)
                {
                    log("  （主机 /data/trophy_bak 备份失败，不影响写入，电脑本地已有完整备份：" + ex.Message + "）");
                }
            }

            string work = Path.Combine(backupDir, "trophy_local.new.db");
            File.WriteAllBytes(work, dbOrig);
            PatchDb(work, npwr, appliedMicros, maxWhole, log, result);

            using (Sqlite3 db = new Sqlite3(work, true))
            {
                string ic = db.Scalar("PRAGMA integrity_check");
                if (ic != "ok")
                {
                    result.Message = "DB 修改后完整性校验失败（" + ic + "），未上传 DB；"
                        + (makeBackup ? "DAT 可从本地备份还原。" : "DAT 已写回 trophy.img，请重开窗口同步 DB 或从备份还原。");
                    return result;
                }
            }

            FtpUpload(ip, dbPath, File.ReadAllBytes(work));

            byte[] dbBack = FtpDownload(ip, dbPath);
            string verifyPath = Path.Combine(backupDir, "trophy_local.verify.db");
            File.WriteAllBytes(verifyPath, dbBack);
            result.VerifyDbPath = verifyPath;
            result.DbUnlockedSkipped = VerifyDb(verifyPath, npwr, appliedMicros, result);

            result.Ok = true;
            string msg = "写入完成：TRPTITLE " + result.TitleChanged + " 杯、TRPTRANS " + result.TransChanged
                + " 条、DB " + result.DbChanged + " 行";
            if (result.ImgLockedSkipped > 0) msg += "；img 未解锁跳过 " + result.ImgLockedSkipped + " 杯";
            if (result.DbUnlockedSkipped > 0) msg += "（含回读不一致 " + result.DbUnlockedSkipped + " 行）";
            result.Message = msg;
            log("✅ " + result.Message);
            return result;
        }

        public static TrophyTimeWriteResult Restore(string ip, string uid, string npwr,
            string backupDir, Action<string> log, int ftpPort = 2121)
        {
            CurrentFtpPort = ftpPort;
            TrophyTimeWriteResult result = new TrophyTimeWriteResult();
            string localTitle = Path.Combine(backupDir, "TRPTITLE.DAT");
            string localTrans = Path.Combine(backupDir, "TRPTRANS.DAT");
            string localDb = Path.Combine(backupDir, "trophy_local.db");
            if (!File.Exists(localTitle) || !File.Exists(localTrans) || !File.Exists(localDb))
            {
                result.Message = "备份目录不完整（需要 TRPTITLE.DAT / TRPTRANS.DAT / trophy_local.db 三份）：\n" + backupDir;
                return result;
            }

            string baseDir = "/user/home/" + uid + "/trophy/data/" + npwr;
            string imgPath = baseDir + "/trophy.img";
            string keyPath = baseDir + "/sealedkey";
            string dbPath = "/user/home/" + uid + "/trophy/db/trophy_local.db";

            int payloadPort = Ps4Remote.EnsureReady(ip, log);
            bool mounted = false;
            try
            {
                try { Ps4Remote.Execute(ip, payloadPort, "TUMOUNT " + MountPoint, 8000); } catch { }
                string reply = Ps4Remote.Execute(ip, payloadPort,
                    "TMOUNT " + imgPath + " " + keyPath + " " + MountPoint, 30000);
                if (reply.IndexOf("OK TMOUNT", StringComparison.Ordinal) < 0)
                {
                    result.Message = "挂载失败：" + Ps4Remote.OneLine(reply)
                        + (reply.IndexOf("0x80020060", StringComparison.OrdinalIgnoreCase) >= 0
                            ? "\n（该奖杯镜像正被占用：请先退出正在运行的游戏回到 XMB，再重试）" : "");
                    return result;
                }
                mounted = true;

                PutBack(ip, payloadPort, File.ReadAllBytes(localTitle), StagingTitle, MountPoint + "/TRPTITLE.DAT");
                PutBack(ip, payloadPort, File.ReadAllBytes(localTrans), StagingTrans, MountPoint + "/TRPTRANS.DAT");
                log("  两份 DAT 已还原并 SHA256 校验通过");
            }
            finally
            {
                if (mounted)
                {
                    string un = Ps4Remote.Execute(ip, payloadPort, "TUMOUNT " + MountPoint, 20000);
                    log("  卸载：" + Ps4Remote.OneLine(un));
                    if (!IsZeroRet(un)) throw new InvalidOperationException("卸载失败：" + Ps4Remote.OneLine(un));
                }
                CleanupStaging(ip, payloadPort, log);
            }

            byte[] dbBytes = File.ReadAllBytes(localDb);
            FtpUpload(ip, dbPath, dbBytes);
            byte[] back = FtpDownload(ip, dbPath);
            if (!string.Equals(Sha256(back), Sha256(dbBytes), StringComparison.Ordinal))
            {
                result.Message = "DAT 已还原，但 DB 回读校验不一致。";
                return result;
            }
            string verifyPath = Path.Combine(backupDir, "trophy_local.restored.db");
            File.WriteAllBytes(verifyPath, back);
            result.VerifyDbPath = verifyPath;
            result.Ok = true;
            result.Message = "已还原到备份状态：" + Path.GetFileName(backupDir);
            result.LocalBackupDir = backupDir;
            return result;
        }

        // ---------------- 内部单步 ----------------

        private static bool IsZeroRet(string reply)
        {
            int i = reply.IndexOf("ret=0x", StringComparison.OrdinalIgnoreCase);
            if (i < 0) return false;
            string tail = reply.Substring(i + 6).Trim();
            int end = 0;
            while (end < tail.Length && Uri.IsHexDigit(tail[end])) end++;
            long v;
            return end > 0 && long.TryParse(tail.Substring(0, end), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out v) && v == 0;
        }

        private static byte[] Fetch(string ip, int payloadPort, string src, string staging)
        {
            string reply = Ps4Remote.Execute(ip, payloadPort, "GET " + src + " " + staging, 15000);
            if (reply.IndexOf("OK GET", StringComparison.Ordinal) < 0)
                throw new InvalidOperationException("读取 " + src + " 失败：" + Ps4Remote.OneLine(reply));
            byte[] data = FtpDownload(ip, staging);
            FtpDelete(ip, staging);
            if (data == null || data.Length == 0) throw new InvalidOperationException("下载 " + src + " 得到空文件");
            return data;
        }

        private static void PutBack(string ip, int payloadPort, byte[] data, string staging, string dst)
        {
            FtpUpload(ip, staging, data);
            string reply = Ps4Remote.Execute(ip, payloadPort, "PUT " + staging + " " + dst, 20000);
            FtpDelete(ip, staging);
            if (reply.IndexOf("OK PUT", StringComparison.Ordinal) < 0)
                throw new InvalidOperationException("写回 " + dst + " 失败：" + Ps4Remote.OneLine(reply));

            string read = Ps4Remote.Execute(ip, payloadPort, "GET " + dst + " " + StagingVerify, 15000);
            if (read.IndexOf("OK GET", StringComparison.Ordinal) < 0)
                throw new InvalidOperationException("回读 " + dst + " 失败：" + Ps4Remote.OneLine(read));
            byte[] back = FtpDownload(ip, StagingVerify);
            FtpDelete(ip, StagingVerify);
            if (!string.Equals(Sha256(back), Sha256(data), StringComparison.Ordinal))
                throw new InvalidOperationException("写回后 SHA256 校验不一致：" + dst);
        }

        private static void CleanupStaging(string ip, int payloadPort, Action<string> log)
        {
            foreach (string p in new[] { StagingTitle, StagingTrans, StagingVerify }) FtpDelete(ip, p);
        }

        private static HashSet<string> Columns(string dbPath, string table)
        {
            HashSet<string> set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (Sqlite3 db = new Sqlite3(dbPath, true))
            {
                foreach (string[] row in db.Query("PRAGMA table_info(" + table + ")"))
                {
                    if (row.Length > 1 && !string.IsNullOrEmpty(row[1])) set.Add(row[1]);
                }
            }
            return set;
        }

        private static void PatchDb(string dbPath, string npwr, IDictionary<int, long> micros,
            long maxWhole, Action<string> log, TrophyTimeWriteResult result)
        {
            HashSet<string> flagCols = Columns(dbPath, "tbl_trophy_flag");
            HashSet<string> titleCols = Columns(dbPath, "tbl_trophy_title");
            bool hasUc = flagCols.Contains("time_unlocked_uc");
            string wherePrefix = " WHERE trophy_title_id='" + Esc(npwr) + "' AND trophyid=";

            int changed = 0, skipped = 0;
            using (Sqlite3 db = new Sqlite3(dbPath))
            {
                foreach (KeyValuePair<int, long> kv in micros)
                {
                    string unl = db.Scalar("SELECT unlocked FROM tbl_trophy_flag" + wherePrefix + kv.Key);
                    if (unl != "1") { skipped++; continue; }

                    string whole = TrpDat.ToDbText(TrpDat.WholeSecond(kv.Value));
                    string uc = TrpDat.ToDbText(kv.Value);
                    if (whole == null || uc == null) { skipped++; continue; }

                    StringBuilder sql = new StringBuilder("UPDATE tbl_trophy_flag SET time_unlocked='").Append(whole).Append("'");
                    if (hasUc) sql.Append(", time_unlocked_uc='").Append(uc).Append("'");
                    // 绝不清空 revision：实测空 revision 会让 ShellUI 奖杯界面报 NP-35645-3（只读打开不修）；
                    // 保留原 40 位 revision 反而正常，改时间后 PS4 会自行在同步/写入时重算。
                    sql.Append(wherePrefix).Append(kv.Key);
                    db.Exec(sql.ToString());
                    changed++;
                }

                string lastTime = maxWhole > 0 ? TrpDat.ToDbText(TrpDat.WholeSecond(maxWhole)) : null;
                StringBuilder tail = new StringBuilder("UPDATE tbl_trophy_title SET ");
                if (lastTime != null)
                    tail.Append("time_last_unlocked='").Append(lastTime).Append("'");
                else
                    tail.Append("time_last_unlocked=(SELECT MAX(time_unlocked) FROM tbl_trophy_flag WHERE trophy_title_id='")
                        .Append(Esc(npwr)).Append("' AND unlocked=1)");
                tail.Append(" WHERE trophy_title_id='").Append(Esc(npwr)).Append("'");
                db.Exec(tail.ToString());
            }
            result.DbChanged = changed;
            result.DbUnlockedSkipped = skipped;
            log("  DB 时间已更新 " + changed + " 行" + (skipped > 0 ? "（DB 中未解锁/无效跳过 " + skipped + " 行）" : ""));
        }

        private static int VerifyDb(string dbPath, string npwr, IDictionary<int, long> micros, TrophyTimeWriteResult result)
        {
            int bad = result.DbUnlockedSkipped;
            using (Sqlite3 db = new Sqlite3(dbPath, true))
            {
                if (db.Scalar("PRAGMA integrity_check") != "ok")
                    throw new InvalidOperationException("上传后 DB 完整性校验失败");
                foreach (KeyValuePair<int, long> kv in micros)
                {
                    string want = TrpDat.ToDbText(TrpDat.WholeSecond(kv.Value));
                    string got = db.Scalar("SELECT time_unlocked FROM tbl_trophy_flag WHERE trophy_title_id='"
                        + Esc(npwr) + "' AND trophyid=" + kv.Key);
                    if (got == want) continue;
                    // 若因 DB 未解锁被跳过，不计入回读不一致
                    string unl = db.Scalar("SELECT unlocked FROM tbl_trophy_flag WHERE trophy_title_id='"
                        + Esc(npwr) + "' AND trophyid=" + kv.Key);
                    if (unl != "1") continue;
                    bad++;
                }
            }
            return bad;
        }

        private static string Esc(string s) { return (s ?? "").Replace("'", "''"); }

        private static string Sha256(byte[] data)
        {
            if (data == null) return "";
            using (SHA256 sha = SHA256.Create())
            {
                byte[] h = sha.ComputeHash(data);
                StringBuilder sb = new StringBuilder(h.Length * 2);
                foreach (byte b in h) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                return sb.ToString();
            }
        }

        // ---------------- 最小 FTP 字节读写 ----------------

        private static FtpWebRequest Req(string ip, string path, string method)
        {
            string url = "ftp://" + ip + ":" + CurrentFtpPort + "/" + path.TrimStart('/');
            url = url.Replace(" ", "%20");
            FtpWebRequest r = (FtpWebRequest)WebRequest.Create(url);
            r.Method = method;
            r.Credentials = new NetworkCredential("anonymous", "anonymous");
            r.UsePassive = true;
            r.UseBinary = true;
            r.KeepAlive = false;
            r.Timeout = 60000;
            r.ReadWriteTimeout = 60000;
            return r;
        }

        private static byte[] FtpDownload(string ip, string path)
        {
            using (FtpWebResponse resp = (FtpWebResponse)Req(ip, path, WebRequestMethods.Ftp.DownloadFile).GetResponse())
            using (Stream s = resp.GetResponseStream())
            using (MemoryStream ms = new MemoryStream())
            {
                s.CopyTo(ms);
                return ms.ToArray();
            }
        }

        private static void FtpUpload(string ip, string path, byte[] data)
        {
            FtpWebRequest r = Req(ip, path, WebRequestMethods.Ftp.UploadFile);
            using (Stream s = r.GetRequestStream()) { s.Write(data, 0, data.Length); s.Flush(); }
            using (FtpWebResponse resp = (FtpWebResponse)r.GetResponse()) { }
        }

        private static void FtpMkdir(string ip, string path)
        {
            try
            {
                using (FtpWebResponse resp = (FtpWebResponse)Req(ip, path, WebRequestMethods.Ftp.MakeDirectory).GetResponse()) { }
            }
            catch { }
        }

        private static void FtpDelete(string ip, string path)
        {
            try
            {
                using (FtpWebResponse resp = (FtpWebResponse)Req(ip, path, WebRequestMethods.Ftp.DeleteFile).GetResponse()) { }
            }
            catch { }
        }

        private static long FtpSize(string ip, string path)
        {
            try
            {
                using (FtpWebResponse resp = (FtpWebResponse)Req(ip, path, WebRequestMethods.Ftp.GetFileSize).GetResponse())
                    return resp.ContentLength;
            }
            catch { return -1; }
        }
    }
}
