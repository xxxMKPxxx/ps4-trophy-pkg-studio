using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace PkgStudio
{
    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            // 诊断模式：PkgStudio.exe --probe <pkg路径> <结果文件>
            // 不启动界面，只跑一遍 PKG 读取并把结果写到文件，方便验证大包。
            string[] args = Environment.GetCommandLineArgs();
            if (args.Length >= 3 && args[1] == "--probe")
            {
                Probe(args[2], args[3]);
                return;
            }
            // 诊断模式：PkgStudio.exe --probe-local <分块包首卷> <结果文件> [密码] [npbind修复文件]
            if (args.Length >= 4 && args[1] == "--probe-local")
            {
                ProbeLocal(args[2], args[3], args.Length >= 5 ? args[4] : "",
                    args.Length >= 6 ? args[5] : "");
                return;
            }
            // 诊断模式：PkgStudio.exe --probe-remote <直链> <结果文件> [Cookie] [密码]
            if (args.Length >= 4 && args[1] == "--probe-remote")
            {
                ProbeRemote(args[2], args[3], args.Length >= 5 ? args[4] : "",
                    args.Length >= 6 ? args[5] : "");
                return;
            }
            // 生成 npbind：PkgStudio.exe --gen-npbind <NPWR编号> <nptitle.dat> [label] <输出.dat>
            // NPWR编号接受 "20023" / "NPWR20023" / "NPWR20023_00"，签名块用 nptitle 密钥加密
            if (args.Length >= 5 && args[1] == "--gen-npbind")
            {
                GenNpbind(args[2], args[3], args.Length >= 6 ? args[4] : "0", args[args.Length - 1]);
                return;
            }

            // 兜底：任何未捕获异常（包括 BeginInvoke 回调里的）都写日志再显示，
            // 不再悄悄闪退——用户能拿到具体错误，也好定位。
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += delegate(object sender, ThreadExceptionEventArgs e)
            {
                CrashLog("UI 线程异常", e.Exception);
                MessageBox.Show("发生错误（已记录到 " + CrashPath + "）：\n\n" + e.Exception.Message,
                    "PkgStudio 错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            };
            AppDomain.CurrentDomain.UnhandledException += delegate(object sender, UnhandledExceptionEventArgs e)
            {
                CrashLog("后台线程异常", e.ExceptionObject as Exception);
            };

            AppSettings.Load();

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
        }

        private static void Probe(string pkg, string outFile)
        {
            StringBuilder sb = new StringBuilder();
            Stopwatch watch = Stopwatch.StartNew();
            try
            {
                GameItem it = new GameItem { Origin = pkg, Source = "PKG" };
                bool ok = PkgFast.Fill(it);
                sb.AppendLine("ok=" + ok);
                sb.AppendLine("elapsed_ms=" + watch.ElapsedMilliseconds);
                sb.AppendLine("title=" + it.Title);
                sb.AppendLine("title_id=" + it.TitleId);
                sb.AppendLine("category=" + it.Category);
                sb.AppendLine("files_loaded=" + it.FilesLoaded);
                sb.AppendLine("param=" + (it.Param == null ? "null" : it.Param.Length.ToString()));
                sb.AppendLine("nptitle=" + (it.Nptitle == null ? "null" : it.Nptitle.Length.ToString()));
                sb.AppendLine("npbind=" + (it.Npbind == null ? "null" : it.Npbind.Length.ToString()));
                sb.AppendLine("trophy=" + (it.Trophy == null ? "null" : it.Trophy.Length.ToString()));
                sb.AppendLine("trophies=" + (it.Trophies == null ? 0 : it.Trophies.Count));
                sb.AppendLine("sfo_magic=" + (it.Param == null ? "-" :
                    Encoding.ASCII.GetString(it.Param, 0, Math.Min(4, it.Param.Length))));
                sb.AppendLine("nptitle_head=" + Hex(it.Nptitle, 8));
                sb.AppendLine("npbind_head=" + Hex(it.Npbind, 8));
                sb.AppendLine("trophy_head=" + Hex(it.Trophy, 8));
                sb.AppendLine("npbind_nonzero=" + TrophyCheck.CountNonZero(it.Npbind));
                sb.AppendLine("npbind_cleared=" + TrophyCheck.IsClearedNpbind(it.Npbind));
                sb.AppendLine("reg_risk=" + it.RegRisk);
                sb.AppendLine("reg_short=" + it.RegShort);
                if (it.RegWarnings != null)
                    foreach (string w in it.RegWarnings)
                        sb.AppendLine("reg_warning=" + w);
            }
            catch (Exception ex)
            {
                sb.AppendLine("exception=" + ex);
            }
            try { File.WriteAllText(outFile, sb.ToString(), Encoding.UTF8); } catch { }
        }

        private static void ProbeLocal(string firstVolume, string outFile, string password, string npbindFile)
        {
            StringBuilder sb = new StringBuilder();
            Stopwatch watch = Stopwatch.StartNew();
            long consumed = 0;
            try
            {
                GameItem it = new GameItem { Origin = firstVolume, Source = "LOCAL" };
                LocalArchive.Fill(firstVolume, password, it,
                    delegate (string m) { sb.AppendLine("log\t" + m); },
                    delegate (long n) { consumed += n; },
                    null);
                if (!string.IsNullOrEmpty(npbindFile))
                {
                    string ferr;
                    try
                    {
                        if (NpbindFix.Apply(it, File.ReadAllBytes(npbindFile), npbindFile, out ferr))
                            sb.AppendLine("npbind_fixed=ok");
                        else
                            sb.AppendLine("npbind_fixed_error=" + ferr);
                    }
                    catch (Exception fex) { sb.AppendLine("npbind_fixed_error=" + fex.Message); }
                }
                AppendItem(sb, it);
                sb.AppendLine("consumed_bytes=" + consumed);
                sb.AppendLine("elapsed_ms=" + watch.ElapsedMilliseconds);
            }
            catch (Exception ex)
            {
                sb.AppendLine("exception=" + ex);
                sb.AppendLine("consumed_bytes=" + consumed);
                sb.AppendLine("elapsed_ms=" + watch.ElapsedMilliseconds);
            }
            try { File.WriteAllText(outFile, sb.ToString(), Encoding.UTF8); } catch { }
        }

        private static void ProbeRemote(string url, string outFile, string cookie, string password)
        {
            StringBuilder sb = new StringBuilder();
            Stopwatch watch = Stopwatch.StartNew();
            long downloaded = 0;
            try
            {
                GameItem it = new GameItem { Origin = url, Source = "REMOTE" };
                downloaded = RemoteArchive.Fetch(url, cookie, password, 100L * 1024 * 1024, it,
                    delegate (string m) { sb.AppendLine("log\t" + m); },
                    delegate (long n) { downloaded += n; },
                    null);
                AppendItem(sb, it);
                sb.AppendLine("downloaded_bytes=" + downloaded);
                sb.AppendLine("elapsed_ms=" + watch.ElapsedMilliseconds);
            }
            catch (Exception ex)
            {
                sb.AppendLine("exception=" + ex);
                sb.AppendLine("downloaded_bytes=" + downloaded);
                sb.AppendLine("elapsed_ms=" + watch.ElapsedMilliseconds);
            }
            try { File.WriteAllText(outFile, sb.ToString(), Encoding.UTF8); } catch { }
        }

        private static void AppendItem(StringBuilder sb, GameItem it)
        {
            sb.AppendLine("title=" + it.Title);
            sb.AppendLine("title_id=" + it.TitleId);
            sb.AppendLine("category=" + it.Category);
            sb.AppendLine("files_loaded=" + it.FilesLoaded);
            sb.AppendLine("param=" + (it.Param == null ? "null" : it.Param.Length.ToString()));
            sb.AppendLine("nptitle=" + (it.Nptitle == null ? "null" : it.Nptitle.Length.ToString()));
            sb.AppendLine("npbind=" + (it.Npbind == null ? "null" : it.Npbind.Length.ToString()));
            sb.AppendLine("trophy=" + (it.Trophy == null ? "null" : it.Trophy.Length.ToString()));
            sb.AppendLine("trophies=" + (it.Trophies == null ? 0 : it.Trophies.Count));
            sb.AppendLine("trophy_head=" + Hex(it.Trophy, 8));
            sb.AppendLine("npbind_nonzero=" + TrophyCheck.CountNonZero(it.Npbind));
            sb.AppendLine("npbind_cleared=" + TrophyCheck.IsClearedNpbind(it.Npbind));
            sb.AppendLine("npbind_repaired=" + it.NpbindRepaired);
            if (it.Npbind != null)
            {
                int dec, mal; bool weird;
                List<TrophyCheck.SetInfo> sets = TrophyCheck.ParseNpBind(it.Npbind, out dec, out mal, out weird);
                if (sets.Count > 0)
                {
                    sb.AppendLine("npbind_commid=" + sets[0].CommId);
                    sb.AppendLine("npbind_label=" + sets[0].Label);
                    if (sets.Count > 1) sb.AppendLine("npbind_sets=" + sets.Count);
                }
            }
            sb.AppendLine("reg_risk=" + it.RegRisk);
            sb.AppendLine("reg_short=" + it.RegShort);
            if (it.RegWarnings != null)
                foreach (string w in it.RegWarnings)
                    sb.AppendLine("reg_warning=" + w);
        }

        /// <summary>
        /// --gen-npbind：用内置模板生成目标 NPWR 的 npbind.dat 并重算 SHA-1。
        /// 需要 nptitle.dat（源包解密出的 160B 原件）提供签名加密密钥。
        /// </summary>
        private static void GenNpbind(string npwrInput, string nptitlePath, string labelText, string outFile)
        {
            int label;
            if (!int.TryParse(labelText, out label)) label = 0;
            byte[] npt = File.ReadAllBytes(nptitlePath);
            byte[] data; string desc, err;
            if (!NpbindFix.BuildFromTemplate(npwrInput, label, npt, out data, out desc, out err))
            {
                Console.WriteLine("ERROR: " + err);
                Environment.Exit(2);
                return;
            }
            File.WriteAllBytes(outFile, data);
            Console.WriteLine("ok=" + desc);
            Console.WriteLine("out=" + Path.GetFullPath(outFile));
            Console.WriteLine("bytes=" + data.Length);
        }

        private static string Hex(byte[] b, int n)
        {
            if (b == null) return "null";
            StringBuilder s = new StringBuilder();
            for (int i = 0; i < Math.Min(n, b.Length); i++)
                s.Append(b[i].ToString("x2"));
            return s.ToString();
        }

        private static string CrashPath
        {
            get { return Path.Combine(Path.GetTempPath(), "pkgstudio-crash.log"); }
        }

        private static void CrashLog(string where, Exception ex)
        {
            try
            {
                string msg = "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] " + where +
                             "\n" + (ex == null ? "(null)" : ex.ToString()) + "\n\n";
                File.AppendAllText(CrashPath, msg);
            }
            catch { }
        }
    }
}
