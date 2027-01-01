using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace PkgStudio
{
    /// <summary>
    /// 高级模式窗口：移植自 Trophy Unlocker Pro 的「网盘批量提取」页签，
    /// 并新增「本地压缩分块提取」（.7z/.zip/.rar 分卷与 .pkg.001 分块，均不整体解压）。
    /// 两条流程都只用按需读取拿到 param/nptitle/npbind/trophyNN/icon0，
    /// 再复用 PkgBuilder 生成解锁包。
    /// </summary>
    internal sealed class AdvancedForm : Form
    {
        private readonly string templateDir;
        private readonly string workRoot;
        private readonly bool fastMode;
        private readonly Action<GameItem> onItemReady;
        private readonly Action<string> onOutput;
        private readonly ToolTip tips = new ToolTip();

        private readonly Button[] tabButtons = new Button[3];
        private readonly Panel[] tabPanels = new Panel[3];
        private int activeTab = 0;

        // 网盘页签
        private TextBox txtOut;
        private TextBox txtPwd;
        private TextBox txtSize;
        private DataGridView gridRemote;
        private Button btnRemoteStart, btnRemoteCancel;
        private ProgressBar barRemote;
        private Label lblRemoteStatus;
        private TextBox txtRemoteLog;
        private readonly BackgroundWorker remoteWorker = new BackgroundWorker();
        private volatile bool remoteCancel;

        // 本地分块页签
        private TextBox txtLocalOut;
        private TextBox txtLocalPwd;
        private DataGridView gridLocal;
        private Button btnLocalStart, btnLocalCancel;
        private ProgressBar barLocal;
        private Label lblLocalStatus;
        private TextBox txtLocalLog;
        private CheckBox chkAddToList;
        private readonly BackgroundWorker localWorker = new BackgroundWorker();
        private volatile bool localCancel;

        private const int R_NO = 0, R_URL = 1, R_PWD = 2, R_COOKIE = 3, R_STATE = 4, R_RESULT = 5;
        private const int L_NO = 0, L_PATH = 1, L_PWD = 2, L_STATE = 3, L_RESULT = 4;

        public AdvancedForm(string templateDir, string outDir, string workRoot, bool fastMode,
            Action<GameItem> onItemReady, Action<string> onOutput)
        {
            this.templateDir = templateDir;
            this.workRoot = workRoot;
            this.fastMode = fastMode;
            this.onItemReady = onItemReady;
            this.onOutput = onOutput;

            Text = "高级模式 —— 网盘批量提取 / 本地压缩分块提取";
            StartPosition = FormStartPosition.CenterParent;
            Size = new Size(1020, 660);
            MinimumSize = new Size(880, 560);
            Font = new Font("Microsoft YaHei", 9F);
            BackColor = Color.FromArgb(248, 250, 252);

            BuildUi(outDir);
            SelectTab(0);
            FormClosing += delegate
            {
                remoteCancel = true;
                localCancel = true;
            };
        }

        private void BuildUi(string outDir)
        {
            Panel top = new Panel();
            top.Dock = DockStyle.Top;
            top.Height = 48;
            top.BackColor = Color.FromArgb(240, 244, 249);
            top.Padding = new Padding(10, 8, 10, 6);

            FlowLayoutPanel tabs = new FlowLayoutPanel();
            tabs.Dock = DockStyle.Fill;
            tabs.WrapContents = false;
            string[] names = { "网盘批量提取", "本地压缩分块提取", "说明" };
            for (int i = 0; i < names.Length; i++)
            {
                Button b = new Button
                {
                    Text = names[i],
                    AutoSize = true,
                    Height = 30,
                    FlatStyle = FlatStyle.Flat,
                    BackColor = Color.White,
                    ForeColor = Color.FromArgb(40, 55, 75),
                    Margin = new Padding(0, 0, 8, 0),
                    Padding = new Padding(10, 2, 10, 2),
                    Cursor = Cursors.Hand
                };
                b.FlatAppearance.BorderColor = Color.FromArgb(190, 200, 214);
                int idx = i;
                b.Click += delegate { SelectTab(idx); };
                tabButtons[i] = b;
                tabs.Controls.Add(b);
            }
            top.Controls.Add(tabs);
            chkAddToList = new CheckBox
            {
                Text = "提取后加入主列表",
                Checked = true,
                AutoSize = true,
                Location = new Point(800, 14),
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                Cursor = Cursors.Hand
            };
            tips.SetToolTip(chkAddToList, "提取成功后顺带把游戏加入主界面列表，方便继续改时间或手动生成");
            top.Controls.Add(chkAddToList);

            tabPanels[0] = BuildRemotePanel(outDir);
            tabPanels[1] = BuildLocalPanel(outDir);
            tabPanels[2] = BuildHelpPanel();

            for (int i = 2; i >= 0; i--)
            {
                tabPanels[i].Dock = DockStyle.Fill;
                Controls.Add(tabPanels[i]);
            }
            Controls.Add(top);
        }

        private void SelectTab(int idx)
        {
            activeTab = idx;
            for (int i = 0; i < tabPanels.Length; i++)
            {
                tabPanels[i].Visible = i == idx;
                Button b = tabButtons[i];
                b.BackColor = i == idx ? Color.FromArgb(37, 99, 178) : Color.White;
                b.ForeColor = i == idx ? Color.White : Color.FromArgb(40, 55, 75);
                b.FlatAppearance.BorderColor = i == idx ? Color.FromArgb(37, 99, 178)
                    : Color.FromArgb(190, 200, 214);
            }
        }

        // ---------------- 网盘批量提取 ----------------

        private Panel BuildRemotePanel(string outDir)
        {
            Panel p = new Panel();
            p.Padding = new Padding(12, 10, 12, 10);

            int y = 6;
            p.Controls.Add(MakeLabelAt("输出文件夹", 0, y + 4, 76));
            txtOut = MakeTextAt(outDir, 82, y, 760, true);
            p.Controls.Add(txtOut);
            Button btnOut = MakeBtn("浏览..", 850, y - 2, 80, 28);
            btnOut.Click += delegate
            {
                string v = PickFolder(txtOut.Text);
                if (v != null) txtOut.Text = v;
            };
            p.Controls.Add(btnOut);

            y = 42;
            p.Controls.Add(MakeLabelAt("全局密码", 0, y + 4, 76));
            txtPwd = MakeTextAt("", 82, y, 300, false);
            SetCue(txtPwd, "选填，压缩包解压密码");
            p.Controls.Add(txtPwd);
            p.Controls.Add(MakeLabelAt("下载量(MIB)", 400, y + 4, 82));
            txtSize = MakeTextAt("100", 486, y, 70, false);
            tips.SetToolTip(txtSize, "pkg 直链先取 1MB 读条目表；压缩包直链按此上限顺序下载尝试");
            p.Controls.Add(txtSize);
            Label hint = MakeLabelAt("夸克直链须带 Cookie：粘含 -b 或 -H Cookie 的整段 cURL", 574, y + 4, 380);
            hint.ForeColor = Color.Gray;
            p.Controls.Add(hint);

            y = 78;
            gridRemote = MakeGrid(new string[] { "序号", "直链 / cURL 命令（一行一条）", "密码", "Cookie", "状态", "结果" },
                new int[] { 46, 470, 70, 140, 76, 150 });
            gridRemote.Location = new Point(0, y);
            gridRemote.Size = new Size(970, 220);
            gridRemote.CellFormatting += delegate (object s, DataGridViewCellFormattingEventArgs e)
            {
                if (e.RowIndex < 0 || e.ColumnIndex != R_STATE) return;
                string st = e.Value as string ?? "";
                if (st == "成功") e.CellStyle.ForeColor = Color.FromArgb(16, 130, 84);
                else if (st.Contains("失败") || st.Contains("错误")) e.CellStyle.ForeColor = Color.FromArgb(190, 45, 45);
            };
            // 直接 Ctrl+V 粘到表格里时走和「粘贴」按钮相同的解析（拆 URL / Cookie / 密码），
            // 否则整段 cURL 会原样塞进单元格、Cookie 列为空，夸克直链就会 412。
            gridRemote.KeyDown += delegate (object s, KeyEventArgs e)
            {
                if (e.Control && e.KeyCode == Keys.V && !gridRemote.IsCurrentCellInEditMode)
                {
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    PasteRemoteLines(Clipboard.GetText());
                }
            };
            p.Controls.Add(gridRemote);

            y = 306;
            btnRemoteStart = MakeBtn("开始提取", 0, y, 106, 32, true);
            btnRemoteStart.Click += BtnRemoteStart_Click;
            btnRemoteCancel = MakeBtn("取消", 114, y, 80, 32);
            btnRemoteCancel.Click += delegate { remoteCancel = true; };
            Button btnHelp = MakeBtn("说明", 202, y, 74, 32);
            btnHelp.Click += delegate { SelectTab(2); };
            Button btnPaste = MakeBtn("粘贴", 284, y, 74, 32);
            btnPaste.Click += delegate { PasteRemoteLines(Clipboard.GetText()); };
            Button btnImport = MakeBtn("导入txt", 366, y, 84, 32);
            btnImport.Click += BtnRemoteImport_Click;
            Button btnAddRow = MakeBtn("添加一行", 458, y, 88, 32);
            btnAddRow.Click += delegate { AddRemoteRow(""); };
            Button btnDelRow = MakeBtn("删除选中", 554, y, 88, 32);
            btnDelRow.Click += delegate { DeleteSelectedRows(gridRemote); };
            Button btnClear = MakeBtn("清空", 650, y, 74, 32);
            btnClear.Click += delegate
            {
                if (remoteWorker.IsBusy) return;
                gridRemote.Rows.Clear();
                AddRemoteRow("");
            };
            p.Controls.AddRange(new Control[] { btnRemoteStart, btnRemoteCancel, btnHelp, btnPaste, btnImport,
                btnAddRow, btnDelRow, btnClear });

            y = 352;
            barRemote = new ProgressBar { Location = new Point(0, y), Size = new Size(970, 18), Style = ProgressBarStyle.Continuous };
            p.Controls.Add(barRemote);
            lblRemoteStatus = MakeLabelAt("就绪", 0, y + 24, 960);
            p.Controls.Add(lblRemoteStatus);
            txtRemoteLog = MakeLogAt(0, y + 48, 970, 190);
            p.Controls.Add(txtRemoteLog);

            remoteWorker.WorkerReportsProgress = true;
            remoteWorker.WorkerSupportsCancellation = true;
            remoteWorker.DoWork += RemoteWorker_DoWork;
            remoteWorker.ProgressChanged += RemoteWorker_ProgressChanged;
            remoteWorker.RunWorkerCompleted += RemoteWorker_Completed;

            AddRemoteRow("");
            return p;
        }

        private void AddRemoteRow(string line)
        {
            RemoteFetch.CurlLine c = RemoteFetch.ParseLine(line);
            int n = gridRemote.Rows.Count;
            gridRemote.Rows.Add(new string[] {
                (n + 1).ToString(), c.Url, c.Password, c.Cookie, "待处理", ""
            });
            RefreshRowNumbers(gridRemote, 0);
        }

        private void PasteRemoteLines(string text)
        {
            List<string> lines = RemoteFetch.ExtractUrlLines(text);
            if (lines.Count == 0)
            {
                MessageBox.Show("剪贴板里没有找到 http(s) 直链或 cURL 命令。", "粘贴",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            // 清掉末尾空行
            for (int i = gridRemote.Rows.Count - 1; i >= 0; i--)
            {
                if (string.IsNullOrEmpty(RemoteCell(i, R_URL))) gridRemote.Rows.RemoveAt(i);
            }
            int added = 0;
            int withCookie = 0;
            foreach (string line in lines)
            {
                RemoteFetch.CurlLine c = RemoteFetch.ParseLine(line);
                bool dup = false;
                for (int i = 0; i < gridRemote.Rows.Count; i++)
                {
                    if (string.Equals(RemoteFetch.NormalizeUrl(RemoteCell(i, R_URL)), c.Url,
                        StringComparison.OrdinalIgnoreCase)) { dup = true; break; }
                }
                if (dup) continue;
                int n = gridRemote.Rows.Count;
                gridRemote.Rows.Add(new string[] { (n + 1).ToString(), c.Url, c.Password, c.Cookie, "待处理", "" });
                added++;
                if (c.Cookie.Length > 0) withCookie++;
            }
            AddRemoteRow("");
            RefreshRowNumbers(gridRemote, 0);
            lblRemoteStatus.Text = "已粘贴 " + added + " 条新链接"
                + (withCookie > 0 ? "（其中 " + withCookie + " 条已识别 Cookie）" : "（未识别到 Cookie）");
        }

        /// <summary>
        /// 把表格里被整段粘进「直链 / cURL 命令」列的原始 cURL 重新拆成 URL / Cookie / 密码：
        /// 兼容直接 Ctrl+V 到单元格、编辑单元格后粘贴、或一格里粘了多行 cURL 的情况。
        /// 已经手工填入的 Cookie / 密码优先保留。
        /// </summary>
        private void ReparseRemoteRows()
        {
            List<string[]> rows = new List<string[]>();
            bool changed = false;
            for (int i = 0; i < gridRemote.Rows.Count; i++)
            {
                string raw = RemoteCell(i, R_URL).Trim();
                if (raw.Length == 0) continue;
                string cookie = RemoteCell(i, R_COOKIE).Trim();
                string pwd = RemoteCell(i, R_PWD).Trim();
                string state = RemoteCell(i, R_STATE);
                string result = RemoteCell(i, R_RESULT);
                if (string.IsNullOrEmpty(state)) state = "待处理";
                List<string> lines = RemoteFetch.ExtractUrlLines(raw);
                if (lines.Count == 0) lines.Add(raw);
                if (lines.Count > 1) changed = true;
                foreach (string line in lines)
                {
                    RemoteFetch.CurlLine c = RemoteFetch.ParseLine(line);
                    if (c.Url.Length == 0) continue;
                    string usePwd = pwd.Length > 0 ? pwd : c.Password;
                    string useCookie = cookie.Length > 0 ? cookie : c.Cookie;
                    if (raw.IndexOf("curl", StringComparison.OrdinalIgnoreCase) >= 0
                        || !string.Equals(raw, c.Url, StringComparison.Ordinal))
                        changed = true;
                    rows.Add(new string[] { "", c.Url, usePwd, useCookie, state, result ?? "" });
                }
            }
            if (!changed) return;
            gridRemote.Rows.Clear();
            foreach (string[] r in rows) gridRemote.Rows.Add(r);
            RefreshRowNumbers(gridRemote, 0);
            AddRemoteRow("");
        }

        private void BtnRemoteImport_Click(object sender, EventArgs e)
        {
            using (OpenFileDialog dlg = new OpenFileDialog())
            {
                dlg.Title = "导入直链 / cURL 列表";
                dlg.Filter = "文本 (*.txt;*.csv)|*.txt;*.csv|所有文件 (*.*)|*.*";
                if (dlg.ShowDialog() != DialogResult.OK) return;
                string text = File.ReadAllText(dlg.FileName, Encoding.UTF8);
                PasteRemoteLines(text);
            }
        }

        private void BtnRemoteStart_Click(object sender, EventArgs e)
        {
            if (remoteWorker.IsBusy) return;
            ReparseRemoteRows();
            List<RemoteJob> jobs = new List<RemoteJob>();
            for (int i = 0; i < gridRemote.Rows.Count; i++)
            {
                string url = RemoteFetch.NormalizeUrl(RemoteCell(i, R_URL));
                if (url.Length == 0) continue;
                jobs.Add(new RemoteJob
                {
                    Row = i,
                    Url = url,
                    Cookie = RemoteCell(i, R_COOKIE),
                    Password = RemoteCell(i, R_PWD)
                });
            }
            if (jobs.Count == 0)
            {
                MessageBox.Show("请先粘贴至少一条直链或 cURL 命令。", "网盘批量提取",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            // 整段 cURL 列表常把 part01..part15 全粘进来：同系列分卷只要首卷，
            // 其余行直接跳过，否则每个分卷都会白下一遍再失败。
            Dictionary<string, List<RemoteJob>> groups = new Dictionary<string, List<RemoteJob>>(StringComparer.OrdinalIgnoreCase);
            foreach (RemoteJob j in jobs)
            {
                RemoteFetch.VolumeInfo v = RemoteFetch.VolumeOf(j.Url);
                if (v == null) continue;
                j.VolumeIndex = v.Index;
                List<RemoteJob> g;
                if (!groups.TryGetValue(v.Series, out g))
                {
                    g = new List<RemoteJob>();
                    groups[v.Series] = g;
                }
                g.Add(j);
            }
            foreach (KeyValuePair<string, List<RemoteJob>> kv in groups)
            {
                if (kv.Value.Count <= 1) continue;
                int min = int.MaxValue;
                foreach (RemoteJob j in kv.Value) if (j.VolumeIndex < min) min = j.VolumeIndex;
                foreach (RemoteJob j in kv.Value)
                {
                    if (j.VolumeIndex == min) continue;
                    j.Skip = true;
                    j.SkipReason = "同系列分卷，只需首卷 part" + min.ToString("00");
                }
            }

            string outDir = ResolveOut(txtOut.Text);
            Directory.CreateDirectory(outDir);
            long headBytes = 100L * 1024 * 1024;
            long hb;
            if (long.TryParse(txtSize.Text.Trim(), out hb) && hb >= 1) headBytes = hb * 1024L * 1024;
            string globalPwd = txtPwd.Text.Trim();
            foreach (RemoteJob j in jobs)
                if (string.IsNullOrEmpty(j.Password)) j.Password = globalPwd;

            remoteCancel = false;
            btnRemoteStart.Enabled = false;
            barRemote.Value = 0;
            remoteWorker.RunWorkerAsync(new RemoteArgs { Jobs = jobs, OutDir = outDir, HeadBytes = headBytes });
        }

        private void RemoteWorker_DoWork(object sender, DoWorkEventArgs e)
        {
            RemoteArgs args = (RemoteArgs)e.Argument;
            int ok = 0, fail = 0;
            for (int i = 0; i < args.Jobs.Count; i++)
            {
                if (remoteCancel) break;
                RemoteJob job = args.Jobs[i];
                if (job.Skip)
                {
                    ReportRemote(new RemoteTick { Row = job.Row, State = "跳过", Result = job.SkipReason });
                    int skipPct = (int)((i + 1) * 100L / args.Jobs.Count);
                    remoteWorker.ReportProgress(skipPct, new RemoteTick
                    {
                        Status = "第 " + (i + 1) + "/" + args.Jobs.Count + " 条  成功 " + ok + " / 失败 " + fail
                    });
                    continue;
                }
                ReportRemote(new RemoteTick { Row = job.Row, State = "处理中", Result = "",
                    Log = "[" + (i + 1) + "/" + args.Jobs.Count + "] " + job.Url });
                try
                {
                    GameItem item = new GameItem { Source = "REMOTE" };
                    if (string.IsNullOrEmpty(job.Cookie))
                        ReportRemote(new RemoteTick { Log = "  未带 Cookie：夸克等网盘直链会返回 412，"
                            + "请粘贴含 -b 或 -H 'Cookie: ...' 的完整 cURL" });
                    long got = RemoteArchive.Fetch(job.Url, job.Cookie, job.Password, args.HeadBytes, item,
                        delegate (string m) { ReportRemote(new RemoteTick { Log = "  " + m }); },
                        null,
                        delegate { return remoteCancel; });
                    if (!item.Usable || !item.FilesLoaded)
                        throw new Exception("读到的元数据不完整（param/nptitle/npbind 缺件）");
                    foreach (string w in item.RegWarnings)
                        ReportRemote(new RemoteTick { Log = "  ⚠ 奖杯注册提醒：" + w });
                    ReportRemote(new RemoteTick { Log = "  本次下载 " + FormatSize(got)
                        + "，" + item.Title + " / " + item.TitleId });
                    string pkg = BuildOne(item, args.OutDir,
                        delegate (string m) { ReportRemote(new RemoteTick { Log = "  " + m }); });
                    if (chkAddToList.Checked && onItemReady != null) onItemReady(item);
                    if (onOutput != null) onOutput(pkg);
                    ok++;
                    ReportRemote(new RemoteTick { Row = job.Row, State = "成功", Result = Path.GetFileName(pkg) });
                }
                catch (OperationCanceledException)
                {
                    ReportRemote(new RemoteTick { Row = job.Row, State = "已取消" });
                    break;
                }
                catch (Exception ex)
                {
                    fail++;
                    Log.Error("网盘提取 " + job.Url, ex);
                    ReportRemote(new RemoteTick { Row = job.Row, State = "失败", Result = ex.Message,
                        Log = "  失败：" + ex.Message });
                }
                int percent = (int)((i + 1) * 100L / args.Jobs.Count);
                remoteWorker.ReportProgress(percent, new RemoteTick
                {
                    Status = "第 " + (i + 1) + "/" + args.Jobs.Count + " 条  成功 " + ok + " / 失败 " + fail
                });
            }
            e.Result = "完成：成功 " + ok + "，失败 " + fail;
        }

        private void RemoteWorker_ProgressChanged(object sender, ProgressChangedEventArgs e)
        {
            RemoteTick t = e.UserState as RemoteTick;
            if (t == null) return;
            if (e.ProgressPercentage > 0) barRemote.Value = Math.Min(100, e.ProgressPercentage);
            if (t.Status != null) lblRemoteStatus.Text = t.Status;
            if (t.Log != null) AppendLog(txtRemoteLog, t.Log);
            if (t.Row >= 0 && t.Row < gridRemote.Rows.Count)
            {
                if (t.State != null) gridRemote.Rows[t.Row].Cells[R_STATE].Value = t.State;
                if (t.Result != null) gridRemote.Rows[t.Row].Cells[R_RESULT].Value = t.Result;
            }
        }

        private void RemoteWorker_Completed(object sender, RunWorkerCompletedEventArgs e)
        {
            btnRemoteStart.Enabled = true;
            lblRemoteStatus.Text = e.Error != null ? "异常：" + e.Error.Message
                : e.Cancelled ? "已取消" : (e.Result as string ?? "完成");
            AppendLog(txtRemoteLog, "== " + lblRemoteStatus.Text + " ==");
        }

        private void ReportRemote(RemoteTick t)
        {
            remoteWorker.ReportProgress(0, t);
        }

        // ---------------- 本地压缩分块提取 ----------------

        private Panel BuildLocalPanel(string outDir)
        {
            Panel p = new Panel();
            p.Padding = new Padding(12, 10, 12, 10);

            int y = 6;
            p.Controls.Add(MakeLabelAt("输出文件夹", 0, y + 4, 76));
            txtLocalOut = MakeTextAt(outDir, 82, y, 760, true);
            p.Controls.Add(txtLocalOut);
            Button btnOut = MakeBtn("浏览..", 850, y - 2, 80, 28);
            btnOut.Click += delegate
            {
                string v = PickFolder(txtLocalOut.Text);
                if (v != null) txtLocalOut.Text = v;
            };
            p.Controls.Add(btnOut);

            y = 42;
            p.Controls.Add(MakeLabelAt("全局密码", 0, y + 4, 76));
            txtLocalPwd = MakeTextAt("", 82, y, 300, false);
            SetCue(txtLocalPwd, "选填，压缩包解压密码");
            p.Controls.Add(txtLocalPwd);
            Label hint = MakeLabelAt("支持 .7z.001 / .zip.001 / .z01 / .part1.rar / .r00 / .pkg.001 等分卷，只填首卷即可", 400, y + 4, 560);
            hint.ForeColor = Color.Gray;
            p.Controls.Add(hint);

            y = 78;
            gridLocal = MakeGrid(new string[] { "序号", "分块包路径（首卷，可多选/拖入）", "密码", "状态", "结果" },
                new int[] { 46, 600, 90, 76, 158 });
            gridLocal.Location = new Point(0, y);
            gridLocal.Size = new Size(970, 220);
            gridLocal.AllowDrop = true;
            gridLocal.DragEnter += delegate (object s, DragEventArgs e)
            {
                if (e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy;
            };
            gridLocal.DragDrop += delegate (object s, DragEventArgs e)
            {
                string[] files = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (files != null) AddLocalRows(files);
            };
            gridLocal.CellFormatting += delegate (object s, DataGridViewCellFormattingEventArgs e)
            {
                if (e.RowIndex < 0 || e.ColumnIndex != L_STATE) return;
                string st = e.Value as string ?? "";
                if (st == "成功") e.CellStyle.ForeColor = Color.FromArgb(16, 130, 84);
                else if (st.Contains("失败") || st.Contains("错误")) e.CellStyle.ForeColor = Color.FromArgb(190, 45, 45);
            };
            p.Controls.Add(gridLocal);

            y = 306;
            btnLocalStart = MakeBtn("开始提取", 0, y, 106, 32, true);
            btnLocalStart.Click += BtnLocalStart_Click;
            btnLocalCancel = MakeBtn("取消", 114, y, 80, 32);
            btnLocalCancel.Click += delegate { localCancel = true; };
            Button btnPick = MakeBtn("选择分块包…", 202, y, 110, 32);
            btnPick.Click += delegate
            {
                using (OpenFileDialog dlg = new OpenFileDialog())
                {
                    dlg.Title = "选择分块包首卷（可多选）";
                    dlg.Filter = "分卷/压缩包/PKG (*.001;*.z01;*.r00;*.7z;*.zip;*.rar;*.pkg)|*.001;*.z01;*.r00;*.7z;*.zip;*.rar;*.pkg|所有文件 (*.*)|*.*";
                    dlg.Multiselect = true;
                    if (dlg.ShowDialog() == DialogResult.OK) AddLocalRows(dlg.FileNames);
                }
            };
            Button btnAddRow = MakeBtn("添加一行", 320, y, 88, 32);
            btnAddRow.Click += delegate { AddLocalRows(new string[] { "" }); };
            Button btnDelRow = MakeBtn("删除选中", 416, y, 88, 32);
            btnDelRow.Click += delegate { DeleteSelectedRows(gridLocal); };
            Button btnClear = MakeBtn("清空", 512, y, 74, 32);
            btnClear.Click += delegate
            {
                if (localWorker.IsBusy) return;
                gridLocal.Rows.Clear();
                AddLocalRows(new string[] { "" });
            };
            p.Controls.AddRange(new Control[] { btnLocalStart, btnLocalCancel, btnPick, btnAddRow, btnDelRow, btnClear });

            y = 352;
            barLocal = new ProgressBar { Location = new Point(0, y), Size = new Size(970, 18) };
            p.Controls.Add(barLocal);
            lblLocalStatus = MakeLabelAt("就绪", 0, y + 24, 960);
            p.Controls.Add(lblLocalStatus);
            txtLocalLog = MakeLogAt(0, y + 48, 970, 190);
            p.Controls.Add(txtLocalLog);

            localWorker.WorkerReportsProgress = true;
            localWorker.WorkerSupportsCancellation = true;
            localWorker.DoWork += LocalWorker_DoWork;
            localWorker.ProgressChanged += LocalWorker_ProgressChanged;
            localWorker.RunWorkerCompleted += LocalWorker_Completed;

            AddLocalRows(new string[] { "" });
            return p;
        }

        private void AddLocalRows(string[] files)
        {
            for (int i = gridLocal.Rows.Count - 1; i >= 0; i--)
            {
                if (string.IsNullOrEmpty(LocalCell(i, L_PATH))) gridLocal.Rows.RemoveAt(i);
            }
            foreach (string f in files)
            {
                int n = gridLocal.Rows.Count;
                gridLocal.Rows.Add(new string[] { (n + 1).ToString(), f, "", "待处理", "" });
            }
            if (gridLocal.Rows.Count == 0) AddLocalRows(new string[] { "" });
            else RefreshRowNumbers(gridLocal, L_NO);
        }

        private void BtnLocalStart_Click(object sender, EventArgs e)
        {
            if (localWorker.IsBusy) return;
            List<LocalJob> jobs = new List<LocalJob>();
            for (int i = 0; i < gridLocal.Rows.Count; i++)
            {
                string path = LocalCell(i, L_PATH).Trim().Trim('"');
                if (path.Length == 0) continue;
                jobs.Add(new LocalJob { Row = i, Path = path, Password = LocalCell(i, L_PWD) });
            }
            if (jobs.Count == 0)
            {
                MessageBox.Show("请先选择或拖入分块包首卷。", "本地压缩分块提取",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            string outDir = ResolveOut(txtLocalOut.Text);
            Directory.CreateDirectory(outDir);
            string globalPwd = txtLocalPwd.Text.Trim();
            foreach (LocalJob j in jobs)
                if (string.IsNullOrEmpty(j.Password)) j.Password = globalPwd;

            localCancel = false;
            btnLocalStart.Enabled = false;
            barLocal.Value = 0;
            localWorker.RunWorkerAsync(new LocalArgs { Jobs = jobs, OutDir = outDir });
        }

        private void LocalWorker_DoWork(object sender, DoWorkEventArgs e)
        {
            LocalArgs args = (LocalArgs)e.Argument;
            int ok = 0, fail = 0;
            for (int i = 0; i < args.Jobs.Count; i++)
            {
                if (localCancel) break;
                LocalJob job = args.Jobs[i];
                ReportLocal(new LocalTick { Row = job.Row, State = "处理中", Result = "",
                    Log = "[" + (i + 1) + "/" + args.Jobs.Count + "] " + job.Path });
                try
                {
                    GameItem item = new GameItem { Source = "LOCAL" };
                    long consumed = 0;
                    LocalArchive.Fill(job.Path, job.Password, item,
                        delegate (string m) { ReportLocal(new LocalTick { Log = "  " + m }); },
                        delegate (long n) { consumed += n; },
                        delegate { return localCancel; });
                    if (!item.Usable || !item.FilesLoaded)
                        throw new Exception("读到的元数据不完整（param/nptitle/npbind 缺件）");
                    foreach (string w in item.RegWarnings)
                        ReportLocal(new LocalTick { Log = "  ⚠ 奖杯注册提醒：" + w });
                    ReportLocal(new LocalTick { Log = "  仅消费 " + FormatSize(consumed)
                        + "，" + item.Title + " / " + item.TitleId });
                    string pkg = BuildOne(item, args.OutDir,
                        delegate (string m) { ReportLocal(new LocalTick { Log = "  " + m }); });
                    if (chkAddToList.Checked && onItemReady != null) onItemReady(item);
                    if (onOutput != null) onOutput(pkg);
                    ok++;
                    ReportLocal(new LocalTick { Row = job.Row, State = "成功", Result = Path.GetFileName(pkg) });
                }
                catch (OperationCanceledException)
                {
                    ReportLocal(new LocalTick { Row = job.Row, State = "已取消" });
                    break;
                }
                catch (Exception ex)
                {
                    fail++;
                    Log.Error("本地分块提取 " + job.Path, ex);
                    ReportLocal(new LocalTick { Row = job.Row, State = "失败", Result = ex.Message,
                        Log = "  失败：" + ex.Message });
                }
                int percent = (int)((i + 1) * 100L / args.Jobs.Count);
                localWorker.ReportProgress(percent, new LocalTick
                {
                    Status = "第 " + (i + 1) + "/" + args.Jobs.Count + " 个  成功 " + ok + " / 失败 " + fail
                });
            }
            e.Result = "完成：成功 " + ok + "，失败 " + fail;
        }

        private void LocalWorker_ProgressChanged(object sender, ProgressChangedEventArgs e)
        {
            LocalTick t = e.UserState as LocalTick;
            if (t == null) return;
            if (e.ProgressPercentage > 0) barLocal.Value = Math.Min(100, e.ProgressPercentage);
            if (t.Status != null) lblLocalStatus.Text = t.Status;
            if (t.Log != null) AppendLog(txtLocalLog, t.Log);
            if (t.Row >= 0 && t.Row < gridLocal.Rows.Count)
            {
                if (t.State != null) gridLocal.Rows[t.Row].Cells[L_STATE].Value = t.State;
                if (t.Result != null) gridLocal.Rows[t.Row].Cells[L_RESULT].Value = t.Result;
            }
        }

        private void LocalWorker_Completed(object sender, RunWorkerCompletedEventArgs e)
        {
            btnLocalStart.Enabled = true;
            lblLocalStatus.Text = e.Error != null ? "异常：" + e.Error.Message
                : e.Cancelled ? "已取消" : (e.Result as string ?? "完成");
            AppendLog(txtLocalLog, "== " + lblLocalStatus.Text + " ==");
        }

        private void ReportLocal(LocalTick t) { localWorker.ReportProgress(0, t); }

        // ---------------- 共用 ----------------

        private string BuildOne(GameItem item, string outDir, Action<string> log)
        {
            log("生成解锁包…");
            // 主机缺奖杯定义时自动上传 TRP 生成 /user/trophy/conf/（与主列表打包前的引导一致，静默执行）
            try
            {
                string ip = AppSettings.LastIp;
                if (!string.IsNullOrWhiteSpace(ip) && item != null)
                {
                    int port = AppSettings.ParsePort(AppSettings.FtpPort, 2121);
                    string res = FtpSource.EnsureHostTrophyDef(item, ip, port);
                    if (res != null && res.StartsWith("uploaded:", StringComparison.Ordinal))
                        log("已在主机生成奖杯定义：" + res.Substring("uploaded:".Length) + "（/user/trophy/conf/）");
                    else if (res != null && res.StartsWith("ERROR:", StringComparison.Ordinal))
                        log("主机奖杯定义生成失败：" + res.Substring("ERROR:".Length));
                }
            }
            catch { }
            string pkg = PkgBuilder.Build(item, templateDir, outDir, workRoot, log, fastMode);
            log("已生成：" + pkg);
            return pkg;
        }

        private Panel BuildHelpPanel()
        {
            Panel p = new Panel();
            p.Padding = new Padding(16, 14, 16, 14);
            TextBox txt = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                BorderStyle = BorderStyle.None,
                BackColor = Color.White,
                Font = new Font("Microsoft YaHei", 10F),
                Text =
@"网盘批量提取
1. 每行一条直链或整段 cURL 命令，支持「粘贴」与「导入txt」，自动去重。
   行末可加 |密码 指定单条解压密码；cURL 里的 Cookie 会自动拆到 Cookie 列
   （-b / --cookie，以及浏览器「复制为 cURL」的 -H 'Cookie: ...' 都支持）。
2. 对 .pkg 直链：先 Range 取开头 1MB 读 PKG 条目表，再只下载
   param.sfo / nptitle.dat / npbind.dat / trophyNN.trp / icon0.png 等命中条目
   以及解密所需的 ENTRY_KEYS，不下载整包；入口密钥按 PS4 key3 解密。
3. 对 RAR / ZIP 分卷直链（.part1.rar / .part01.rar / .rar+.r00 / .zip / .zip.001）：
   按「下载量(MIB)」下开头 N MB，用内置 UnRAR / Deflate 只解出包内 PKG 的
   条目表与命中条目；数据不够自动翻倍重试（上限 2GB），不下载整个游戏。
   7z / .7z.001 目录在压缩流末尾，在线只取片段走不通，请下载到本地走下一页签。
4. 夸克网盘直链必须带 Cookie（不带会 412 Precondition Failed）：
   请从网盘脚本复制包含 Cookie 的整段 cURL 粘进来；直链有时效，过期需重新生成。
   百度直链自带签名，一般不用 Cookie。

本地压缩分块提取
1. 选中或拖入分卷首卷即可，自动按序找齐同系列全部分卷：
   .7z.001/.002、.zip.001/.002、.z01/.z02 + .zip、.part1.rar/.part2.rar、
   .r00/.r01 + .rar、.pkg.001/.002、.part1/.part2 等。
2. 不把压缩包整体解压、也不落地完整 PKG：
   - 分块 PKG：虚拟拼接流随机读条目表与目标条目；
   - 7z / ZIP / RAR 分卷：列目录定位包内 .pkg，用内置 7za / UnRAR
     流式输出，仅消费「头部 + 条目表 + 命中条目」，读齐立刻终止解压。
3. 若包内直接是 param.sfo / nptitle.dat / npbind.dat / trophyNN.trp，
   则只读这几个文件。
4. 有密码时在「全局密码」或行内「密码」列填写。
5. 所有流程最终都复用 PkgBuilder 生成解锁包，输出到「输出文件夹」。"
            };
            p.Controls.Add(txt);
            return p;
        }

        private static string ResolveOut(string raw)
        {
            string s = (raw ?? "").Trim();
            if (s.Length == 0) s = "PKG";
            if (!Path.IsPathRooted(s)) s = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, s);
            return s;
        }

        private string PickFolder(string current)
        {
            using (FolderBrowserDialog dlg = new FolderBrowserDialog())
            {
                dlg.SelectedPath = Directory.Exists(current) ? current : AppDomain.CurrentDomain.BaseDirectory;
                return dlg.ShowDialog() == DialogResult.OK ? dlg.SelectedPath : null;
            }
        }

        private static DataGridView MakeGrid(string[] headers, int[] widths)
        {
            DataGridView g = new DataGridView();
            g.AllowUserToAddRows = false;
            g.AllowUserToDeleteRows = false;
            g.AllowUserToResizeRows = false;
            g.RowHeadersVisible = false;
            g.MultiSelect = true;
            g.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            g.BackgroundColor = Color.White;
            g.BorderStyle = BorderStyle.FixedSingle;
            g.EditMode = DataGridViewEditMode.EditOnKeystrokeOrF2;
            g.RowTemplate.Height = 26;
            g.ColumnHeadersHeight = 28;
            g.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
            g.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None;
            for (int i = 0; i < headers.Length; i++)
            {
                DataGridViewTextBoxColumn c = new DataGridViewTextBoxColumn();
                c.HeaderText = headers[i];
                c.Width = widths[i];
                c.SortMode = DataGridViewColumnSortMode.NotSortable;
                if (i == 0 || i >= headers.Length - 2) c.ReadOnly = true;
                if (i == 0) c.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
                g.Columns.Add(c);
            }
            return g;
        }

        private static void RefreshRowNumbers(DataGridView g, int colNo)
        {
            for (int i = 0; i < g.Rows.Count; i++)
                g.Rows[i].Cells[colNo].Value = (i + 1).ToString();
        }

        private static void DeleteSelectedRows(DataGridView g)
        {
            List<DataGridViewRow> rows = new List<DataGridViewRow>();
            foreach (DataGridViewRow r in g.SelectedRows) rows.Add(r);
            foreach (DataGridViewRow r in rows) g.Rows.Remove(r);
            RefreshRowNumbers(g, 0);
            if (g.Rows.Count == 0) g.Rows.Add(g.Columns.Count);
            RefreshRowNumbers(g, 0);
        }

        private string RemoteCell(int row, int col)
        {
            return row >= 0 && row < gridRemote.Rows.Count
                ? (gridRemote.Rows[row].Cells[col].Value as string ?? "") : "";
        }

        private string LocalCell(int row, int col)
        {
            return row >= 0 && row < gridLocal.Rows.Count
                ? (gridLocal.Rows[row].Cells[col].Value as string ?? "") : "";
        }

        private string FormatSize(long b)
        {
            if (b >= 1024L * 1024 * 1024) return (b / 1024.0 / 1024 / 1024).ToString("F2") + " GB";
            if (b >= 1024L * 1024) return (b / 1024.0 / 1024).ToString("F1") + " MB";
            return (b / 1024.0).ToString("F1") + " KB";
        }

        private static void AppendLog(TextBox box, string text)
        {
            if (box.InvokeRequired) { box.BeginInvoke(new Action<TextBox, string>(AppendLog), box, text); return; }
            box.AppendText(text + Environment.NewLine);
            if (box.TextLength > 40000) box.Text = box.Text.Substring(box.TextLength - 20000);
        }

        private static Label MakeLabelAt(string text, int x, int y, int w)
        {
            return new Label { Text = text, Location = new Point(x, y), Size = new Size(w, 24),
                TextAlign = ContentAlignment.MiddleLeft };
        }

        private static TextBox MakeTextAt(string text, int x, int y, int w, bool anchorRight)
        {
            return new TextBox { Text = text, Location = new Point(x, y), Size = new Size(w, 24),
                BorderStyle = BorderStyle.FixedSingle,
                Anchor = anchorRight ? AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
                                     : AnchorStyles.Top | AnchorStyles.Left };
        }

        private static TextBox MakeLogAt(int x, int y, int w, int h)
        {
            return new TextBox { Location = new Point(x, y), Size = new Size(w, h), Multiline = true,
                ReadOnly = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.FixedSingle,
                BackColor = Color.White, Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
        }

        private static Button MakeBtn(string text, int x, int y, int w, int h, bool primary = false)
        {
            Button b = new Button { Text = text, Location = new Point(x, y), Size = new Size(w, h),
                FlatStyle = FlatStyle.Flat, Cursor = Cursors.Hand };
            b.FlatAppearance.BorderColor = primary ? Color.FromArgb(37, 99, 178) : Color.FromArgb(190, 200, 214);
            b.BackColor = primary ? Color.FromArgb(37, 99, 178) : Color.White;
            b.ForeColor = primary ? Color.White : Color.FromArgb(40, 55, 75);
            return b;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, string lParam);
        private static void SetCue(TextBox box, string cue)
        {
            try { SendMessage(box.Handle, 0x1501, (IntPtr)1, cue); } catch { }
        }

        private sealed class RemoteJob
        {
            public int Row; public string Url; public string Cookie; public string Password;
            public int VolumeIndex;
            public bool Skip; public string SkipReason;
        }
        private sealed class RemoteArgs
        {
            public List<RemoteJob> Jobs; public string OutDir; public long HeadBytes;
        }
        private sealed class RemoteTick
        {
            public int Row = -1; public string State; public string Result; public string Log; public string Status;
        }
        private sealed class LocalJob
        {
            public int Row; public string Path; public string Password;
        }
        private sealed class LocalArgs
        {
            public List<LocalJob> Jobs; public string OutDir;
        }
        private sealed class LocalTick
        {
            public int Row = -1; public string State; public string Result; public string Log; public string Status;
        }
    }
}
