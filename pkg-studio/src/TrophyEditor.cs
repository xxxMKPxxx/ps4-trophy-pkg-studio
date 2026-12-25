using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace PkgStudio
{
    /// <summary>
    /// 「修改解锁时间」工具（原「连接解锁」改版）。
    ///
    /// 定位：只修改**已经解锁**的奖杯时间，绝不解锁新杯、绝不改进度/统计/sync_* 字段。
    ///   - 解锁请先用 PKG 跳杯工具在 PS4 上正常解锁；直接改 DB 的 unlocked 字段不会写进 trophy.img，同步 PSN 必被还原。
    ///
    /// 改时间的正确链路（参考 Trophy Unlocker Pro 的 Form7/TrpWriter/TrpDat，已在本机 14.05 固件只读实测通过）：
    ///   1. 经 GoldHEN BinLoader(9090) 注入内置 tu_payload.elf（若主机已有 v7+ 实例则直接复用），
    ///      用 TMOUNT 把 trophy.img 挂成明文目录，GET 出 TRPTITLE.DAT 与 TRPTRANS.DAT。
    ///   2. TRPTITLE（显示用）：0x800 每杯时间对、0x600/0x700 本套最后解锁时间；
    ///      TRPTRANS（同步上传数据源）：0x200 里按 +0x30 的 trophyid 匹配并扫描时间对改写。
    ///      只处理 img 内 unlocked==1 的杯，写回后 SHA256 回读校验并确认卸载 ret=0。
    ///   3. trophy_local.db：只 UPDATE time_unlocked / time_unlocked_uc / revision=''（防 NP-35645-3），
    ///      标题行 time_last_unlocked 与 revision=''；绝不动 unlocked、progress、sync_req_num、sync_pending_num。
    ///
    /// 能力边界：PSN 服务端只增不改。已上传到 PSN 的杯，线上时间不会被覆盖；
    ///   尚未同步的杯在之后同步 PSN 时会按新时间上传。进游戏/重启不会再被打回。
    ///
    /// 备份：DB 原件同时上传一份到主机 /data/trophy_bak/（方便集中删除）；
    ///   TRPTITLE / TRPTRANS / DB 三份原件另存电脑 %LOCALAPPDATA%\PkgStudio\trophy_time_backup\，支持一键还原。
    /// </summary>
    internal class TrophyEditor : Form
    {
        private const string BACKUP_DIR = "/data/trophy_bak";
        private static readonly string[] UIDS = { "10000000", "10000002", "10000004", "1d8fccf0" };

        private TextBox txtHost;
        private Button btnConnect;
        private Button btnRefresh;
        private ListBox lstGame;
        private DataGridView grid;
        private TextBox txtTime;
        private DateTimePicker dtp;
        private Button btnApplyTime;
        private Button btnImport;
        private Button btnPsnine;
        private Button btnWrite;
        private Button btnRestore;
        private CheckBox chkPlatinum;
        private ToolStripStatusLabel lblStatus;
        private TextBox txtLog;

        private string localDb;
        private string selectedNp;
        private bool busy;

        /// <summary>未写入的改动：NPWR → (trophyid → 新本机时间)。切游戏列表时保留，各套分别写入。</summary>
        private readonly Dictionary<string, Dictionary<int, DateTime>> edits = new Dictionary<string, Dictionary<int, DateTime>>();

        private sealed class TrophyRow
        {
            public int TrophyId;
            public int GradeCode;      // 1=白金 2=金 3=银 4=铜
            public string GradeLabel;
            public string Title;
            public bool Unlocked;      // DB 里的原始解锁状态（只读展示，永不修改）
            public DateTime? OrigLocal;
            public DateTime? NewLocal; // 本次待写入的新时间

            public DateTime? EffectiveLocal { get { return NewLocal ?? OrigLocal; } }
        }

        private readonly List<TrophyRow> rows = new List<TrophyRow>();

        private sealed class GameEntry
        {
            public readonly string Np;
            public readonly string Label;
            public readonly string LastSynced;
            public GameEntry(string np, string label, string lastSynced) { Np = np; Label = label; LastSynced = lastSynced; }
            public override string ToString() { return Label; }
        }

        public TrophyEditor(string host)
        {
            Text = "修改解锁时间 · PS4 奖杯时间戳（只改已解锁的时间）";
            ClientSize = new Size(1070, 722);
            MinimumSize = new Size(1086, 762);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Microsoft YaHei UI", 9f);

            BuildUi();
            if (!string.IsNullOrWhiteSpace(host)) txtHost.Text = host.Trim();

            Log("定位：只修改【已解锁】奖杯的时间，绝不解锁新杯。要解锁请先用 PKG 跳杯工具在 PS4 上解锁。");
            Log("链路：payload 挂载 trophy.img 改 TRPTITLE + TRPTRANS，再同步改 trophy_local.db（三份时间一致）。");
            Log("提示：先点「连接并读取」。需 GoldHEN FTP(2121)；首次写入若 9090 注入失败，去 GoldHEN 重开一次 Payload Server。");
            Log("边界：PSN 服务器只增不改——已同步到 PSN 的杯线上时间不会变；未同步的杯之后同步 PSN 才会按新时间上传。");
        }

        private void BuildUi()
        {
            Panel top = new Panel
            {
                Dock = DockStyle.Top,
                Height = 52,
                BackColor = Color.FromArgb(247, 249, 252),
                Padding = new Padding(12, 10, 12, 8)
            };
            Label ipLabel = new Label { Text = "PS4 IP", AutoSize = true, Location = new Point(14, 15) };
            txtHost = new TextBox { Text = "192.168.1.10", Width = 140, Location = new Point(62, 11), BorderStyle = BorderStyle.FixedSingle };
            btnConnect = MakeBtn("连接并读取", false, 110, 30);
            btnConnect.Location = new Point(212, 8);
            btnConnect.Click += OnConnect;

            btnRefresh = MakeBtn("重新读取", false, 100, 30);
            btnRefresh.Location = new Point(330, 8);
            btnRefresh.Click += delegate { if (!busy && File.Exists(localDb ?? "")) { LoadGames(); } else OnConnect(null, null); };

            Label syncTip = new Label
            {
                Text = "只改已解锁杯的时间（不解锁新杯）",
                AutoSize = true,
                ForeColor = Color.FromArgb(180, 60, 40),
                Location = new Point(448, 15)
            };

            top.Controls.Add(ipLabel);
            top.Controls.Add(txtHost);
            top.Controls.Add(btnConnect);
            top.Controls.Add(btnRefresh);
            top.Controls.Add(syncTip);

            Panel body = new Panel { Dock = DockStyle.Fill, Padding = new Padding(12, 8, 12, 8) };

            Label gameLbl = new Label { Text = "游戏（奖杯集）", AutoSize = true, Location = new Point(14, 8) };
            lstGame = new ListBox
            {
                Location = new Point(14, 30),
                Size = new Size(246, 662),
                IntegralHeight = false,
                BorderStyle = BorderStyle.FixedSingle,
                HorizontalScrollbar = true
            };
            lstGame.SelectedIndexChanged += OnGameChanged;
            body.Controls.Add(gameLbl);
            body.Controls.Add(lstGame);

            grid = new DataGridView
            {
                Location = new Point(270, 30),
                Size = new Size(486, 662),
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                ReadOnly = true,
                RowHeadersVisible = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                MultiSelect = true,
                BackgroundColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None
            };
            grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "id", HeaderText = "ID", Width = 38 });
            grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "grade", HeaderText = "等级", Width = 44 });
            grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "title", HeaderText = "奖杯名称", Width = 182 });
            grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "unlocked", HeaderText = "状态", Width = 56 });
            grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "time", HeaderText = "解锁时间（本地）", Width = 146 });
            grid.SelectionChanged += OnRowSelected;
            body.Controls.Add(grid);

            // 右侧编辑区
            int rx = 766;
            Label editLbl = new Label { Text = "时间编辑（本机时区，写入自动转 UTC）", AutoSize = true, Location = new Point(rx, 30) };
            body.Controls.Add(editLbl);

            Label dateLbl = new Label { Text = "日期", AutoSize = true, Location = new Point(rx, 64) };
            dtp = new DateTimePicker { Format = DateTimePickerFormat.Short, Location = new Point(rx + 44, 60), Width = 150 };
            body.Controls.Add(dateLbl);
            body.Controls.Add(dtp);

            Label timeLbl = new Label { Text = "时间", AutoSize = true, Location = new Point(rx, 98) };
            txtTime = new TextBox { Text = "12:34:56", Width = 100, Location = new Point(rx + 44, 94), BorderStyle = BorderStyle.FixedSingle };
            Label fmtLbl = new Label { Text = "HH:mm:ss", AutoSize = true, ForeColor = Color.Gray, Location = new Point(rx + 152, 98) };
            body.Controls.Add(timeLbl);
            body.Controls.Add(txtTime);
            body.Controls.Add(fmtLbl);

            btnApplyTime = MakeBtn("应用到选中奖杯（只改时间，可多选）", true, 290, 32);
            btnApplyTime.Location = new Point(rx, 126);
            btnApplyTime.Click += OnApplyTime;
            body.Controls.Add(btnApplyTime);

            chkPlatinum = new CheckBox { Text = "允许修改白金杯的时间", AutoSize = true, Location = new Point(rx, 166), Checked = true };
            body.Controls.Add(chkPlatinum);

            btnImport = MakeBtn("导入时间 CSV（只改时间）…", false, 290, 32);
            btnImport.Location = new Point(rx, 196);
            btnImport.Click += OnImport;
            body.Controls.Add(btnImport);

            btnPsnine = MakeBtn("从 psnine 导入时间轴（含整体偏移）…", false, 290, 32);
            btnPsnine.Location = new Point(rx, 234);
            btnPsnine.Click += OnImportPsnine;
            body.Controls.Add(btnPsnine);

            Label tips = new Label
            {
                Location = new Point(rx, 276),
                Size = new Size(292, 144),
                ForeColor = Color.FromArgb(60, 68, 80),
                Text = "规则说明：\n· 只改已解锁杯的时间；未解锁的自动跳过\n· 同时改 img 内两份 DAT + DB，进游戏不掉\n· 浅绿行 = 待写入改动；各游戏改动分别保存\n· CSV：ID,YYYY-MM-DD HH:mm:ss\n  例：1,2024-03-15 12:34:56（表头自动跳过）\n· psnine：只取网页已获得的杯，可整体偏移"
            };
            body.Controls.Add(tips);

            btnWrite = MakeBtn("写入时间到 PS4（自动备份）", true, 290, 42);
            btnWrite.Location = new Point(rx, 428);
            btnWrite.Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold);
            btnWrite.Click += OnWrite;
            body.Controls.Add(btnWrite);

            btnRestore = MakeBtn("从备份还原这套奖杯（DAT + DB）", false, 290, 30);
            btnRestore.Location = new Point(rx, 478);
            btnRestore.Click += OnRestore;
            body.Controls.Add(btnRestore);

            txtLog = new TextBox
            {
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                Location = new Point(rx, 516),
                Size = new Size(290, 176),
                BackColor = Color.FromArgb(250, 250, 250)
            };
            body.Controls.Add(txtLog);

            Controls.Add(body);
            Controls.Add(top);

            StatusStrip status = new StatusStrip();
            lblStatus = new ToolStripStatusLabel("就绪");
            status.Items.Add(lblStatus);
            Controls.Add(status);
        }

        private static Button MakeBtn(string text, bool primary, int width, int height)
        {
            Button b = new Button
            {
                Text = text,
                AutoSize = false,
                Size = new Size(width, height),
                Cursor = Cursors.Hand,
                FlatStyle = FlatStyle.Flat
            };
            b.FlatAppearance.BorderSize = 1;
            if (primary)
            {
                b.BackColor = Color.FromArgb(47, 111, 237);
                b.ForeColor = Color.White;
                b.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
                b.FlatAppearance.BorderColor = Color.FromArgb(36, 92, 205);
            }
            else
            {
                b.BackColor = Color.White;
                b.ForeColor = Color.FromArgb(32, 38, 48);
                b.FlatAppearance.BorderColor = Color.FromArgb(196, 202, 212);
            }
            return b;
        }

        // ---------------- 日志 / 状态 / 弹窗 ----------------

        private void Log(string msg)
        {
            string line = "[" + DateTime.Now.ToString("HH:mm:ss") + "] " + msg + "\r\n";
            try
            {
                if (!IsHandleCreated || txtLog.IsDisposed) return;
                if (txtLog.InvokeRequired) { txtLog.BeginInvoke(new Action(() => Log(msg))); return; }
                txtLog.AppendText(line);
            }
            catch { }
        }

        private void Status(string s)
        {
            try
            {
                if (!IsHandleCreated || IsDisposed) return;
                if (InvokeRequired) { BeginInvoke(new Action(() => lblStatus.Text = s)); return; }
                lblStatus.Text = s;
            }
            catch { }
        }

        private void ShowError(string msg, string title)
        {
            if (InvokeRequired) { BeginInvoke(new Action(() => ShowError(msg, title))); return; }
            MessageBox.Show(this, msg, title, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        private void ShowInfo(string msg, string title)
        {
            if (InvokeRequired) { BeginInvoke(new Action(() => ShowInfo(msg, title))); return; }
            MessageBox.Show(this, msg, title, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void SetBusy(bool on, string statusText)
        {
            busy = on;
            btnConnect.Enabled = !on;
            btnRefresh.Enabled = !on;
            btnWrite.Enabled = !on;
            btnRestore.Enabled = !on;
            btnImport.Enabled = !on;
            btnPsnine.Enabled = !on;
            btnApplyTime.Enabled = !on;
            if (!string.IsNullOrEmpty(statusText)) Status(statusText);
        }

        // ---------------- FTP ----------------

        private static FtpWebRequest Req(string host, string path, string method)
        {
            FtpWebRequest r = (FtpWebRequest)WebRequest.Create("ftp://" + host + ":2121" + path.Replace(" ", "%20"));
            r.Method = method;
            r.Credentials = new NetworkCredential("anonymous", "anonymous");
            r.UseBinary = true;
            r.UsePassive = true;
            r.KeepAlive = false;
            r.Timeout = 60000;
            r.ReadWriteTimeout = 60000;
            return r;
        }

        private static void FtpDownload(string host, string remote, string local)
        {
            using (FtpWebResponse resp = (FtpWebResponse)Req(host, remote, WebRequestMethods.Ftp.DownloadFile).GetResponse())
            using (Stream src = resp.GetResponseStream())
            using (FileStream dst = File.Create(local))
                src.CopyTo(dst);
        }

        private string FindUid(string host)
        {
            foreach (string uid in UIDS)
            {
                try
                {
                    using (FtpWebResponse resp = (FtpWebResponse)Req(host,
                        "/user/home/" + uid + "/trophy/db/trophy_local.db", WebRequestMethods.Ftp.GetFileSize).GetResponse())
                    {
                        if (resp.ContentLength > 0) return uid;
                    }
                }
                catch { }
            }
            throw new Exception("在主机各用户目录下都没找到 trophy_local.db（请确认 GoldHEN FTP 2121 已开启）");
        }

        // ---------------- 连接 / 读取 ----------------

        private void OnConnect(object sender, EventArgs e)
        {
            if (busy) return;
            string host = txtHost.Text.Trim();
            if (host.Length == 0) { MessageBox.Show(this, "先填 PS4 的 IP", "修改解锁时间"); return; }

            SetBusy(true, "连接中…");
            Task.Run(() =>
            {
                try
                {
                    string uid = FindUid(host);
                    Log("找到用户目录: " + uid);

                    string tmp = Path.Combine(Path.GetTempPath(), "pkgstudio", "trophy_time_edit");
                    Directory.CreateDirectory(tmp);
                    string local = Path.Combine(tmp, "trophy_local.db");
                    FtpDownload(host, "/user/home/" + uid + "/trophy/db/trophy_local.db", local);
                    Log("已下载 trophy_local.db (" + new FileInfo(local).Length + " 字节)");

                    BeginInvoke(new Action(() =>
                    {
                        try
                        {
                            localDb = local;
                            edits.Clear();
                            LoadGames();
                            Status("已连接 " + host + " · uid " + uid);
                        }
                        catch (Exception ex)
                        {
                            Log("解析奖杯库失败: " + ex.Message);
                            ShowError("解析奖杯库失败：\n" + ex.Message, "读取失败");
                        }
                    }));
                }
                catch (Exception ex)
                {
                    Log("连接失败: " + ex.Message);
                    BeginInvoke(new Action(() => ShowError(ex.Message, "连接失败")));
                }
                finally
                {
                    BeginInvoke(new Action(() => SetBusy(false, null)));
                }
            });
        }

        private void LoadGames()
        {
            string prevNp = selectedNp;
            lstGame.Items.Clear();
            rows.Clear();
            grid.Rows.Clear();
            selectedNp = null;

            using (Sqlite3 db = new Sqlite3(localDb, true))
            {
                var t = db.Query("SELECT trophy_title_id, title, trophy_num, unlocked_trophy_num, IFNULL(time_last_synced,'') " +
                                 "FROM tbl_trophy_title ORDER BY title COLLATE NOCASE");
                for (int i = 1; i < t.Count; i++)
                {
                    string np = t[i][0];
                    string u = t[i][3], n = t[i][2];
                    lstGame.Items.Add(new GameEntry(np, t[i][1] + "  " + u + "/" + n, t[i][4]));
                }
            }
            Log("读取到 " + lstGame.Items.Count + " 个奖杯集");
            if (lstGame.Items.Count == 0) return;

            int selectIdx = 0;
            if (!string.IsNullOrEmpty(prevNp))
            {
                for (int i = 0; i < lstGame.Items.Count; i++)
                {
                    if (((GameEntry)lstGame.Items[i]).Np == prevNp) { selectIdx = i; break; }
                }
            }
            lstGame.SelectedIndex = selectIdx;
        }

        private void OnGameChanged(object sender, EventArgs e)
        {
            if (lstGame.SelectedItem == null) return;
            GameEntry ge = (GameEntry)lstGame.SelectedItem;
            selectedNp = ge.Np;
            LoadTrophies();
            int editCount = EditCount(selectedNp);
            Status(ge.Np + " · " + ge.Label + (editCount > 0 ? "（待写入改动 " + editCount + " 条）" : ""));
        }

        private void LoadTrophies()
        {
            grid.Rows.Clear();
            rows.Clear();
            Dictionary<int, DateTime> npEdits = null;
            bool hasEdits = !string.IsNullOrEmpty(selectedNp) && edits.TryGetValue(selectedNp, out npEdits);

            using (Sqlite3 db = new Sqlite3(localDb, true))
            {
                var t = db.Query("SELECT trophyid, grade, title, unlocked, time_unlocked " +
                                 "FROM tbl_trophy_flag WHERE trophy_title_id='" + Esc(selectedNp) + "' ORDER BY trophyid");
                for (int i = 1; i < t.Count; i++)
                {
                    int gradeCode;
                    int.TryParse(t[i][1], out gradeCode);
                    bool unl = t[i][3] == "1";
                    var r = new TrophyRow
                    {
                        TrophyId = int.Parse(t[i][0]),
                        GradeCode = gradeCode,
                        GradeLabel = GradeName(gradeCode),
                        Title = t[i][2],
                        Unlocked = unl,
                        OrigLocal = unl ? ParseDbLocal(t[i][4]) : (DateTime?)null
                    };
                    DateTime newDt;
                    if (hasEdits && npEdits.TryGetValue(r.TrophyId, out newDt)) r.NewLocal = newDt;
                    rows.Add(r);
                    AddGridRow(r);
                }
            }
            Status("已载入 " + rows.Count + " 个奖杯");
        }

        private void AddGridRow(TrophyRow r)
        {
            DateTime? eff = r.EffectiveLocal;
            int idx = grid.Rows.Add(
                r.TrophyId.ToString(),
                r.GradeLabel,
                r.Title,
                r.Unlocked ? "已解锁" : "未解锁",
                r.Unlocked && eff.HasValue ? eff.Value.ToString("yyyy-MM-dd HH:mm:ss") : "—");
            StyleGridRow(idx, r);
        }

        private void StyleGridRow(int idx, TrophyRow r)
        {
            var row = grid.Rows[idx];
            if (r.NewLocal.HasValue)
            {
                row.DefaultCellStyle.BackColor = Color.FromArgb(218, 246, 224);
                row.DefaultCellStyle.ForeColor = Color.FromArgb(20, 90, 40);
            }
            else if (r.Unlocked)
            {
                row.DefaultCellStyle.BackColor = Color.White;
                row.DefaultCellStyle.ForeColor = Color.FromArgb(25, 30, 40);
            }
            else
            {
                row.DefaultCellStyle.BackColor = Color.FromArgb(245, 246, 248);
                row.DefaultCellStyle.ForeColor = Color.FromArgb(155, 160, 170);
            }
        }

        private void RefreshAllRows()
        {
            grid.SuspendLayout();
            grid.Rows.Clear();
            foreach (TrophyRow r in rows) AddGridRow(r);
            grid.ResumeLayout();
        }

        private static string GradeName(int g)
        {
            switch (g)
            {
                case 1: return "白金";
                case 2: return "金";
                case 3: return "银";
                case 4: return "铜";
                default: return g.ToString();
            }
        }

        private static DateTime? ParseDbLocal(string utc)
        {
            DateTime d;
            if (DateTime.TryParse(utc, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out d))
            {
                DateTime local = d.ToLocalTime();
                if (local.Year < 2000) return null;
                return local;
            }
            return null;
        }

        private static string Esc(string s) { return (s ?? "").Replace("'", "''"); }

        private void OnRowSelected(object sender, EventArgs e)
        {
            if (grid.SelectedRows.Count == 0) return;
            int idx = grid.SelectedRows[0].Index;
            if (idx < 0 || idx >= rows.Count) return;
            TrophyRow r = rows[idx];
            if (r.Unlocked && r.EffectiveLocal.HasValue)
            {
                DateTime d = r.EffectiveLocal.Value;
                if (d >= dtp.MinDate && d <= dtp.MaxDate) dtp.Value = d.Date;
                txtTime.Text = d.ToString("HH:mm:ss");
            }
        }

        private int EditCount(string np)
        {
            Dictionary<int, DateTime> d;
            return !string.IsNullOrEmpty(np) && edits.TryGetValue(np, out d) ? d.Count : 0;
        }

        private void SetNewTime(TrophyRow r, DateTime local)
        {
            Dictionary<int, DateTime> npEdits;
            if (!edits.TryGetValue(selectedNp, out npEdits))
            {
                npEdits = new Dictionary<int, DateTime>();
                edits[selectedNp] = npEdits;
            }
            npEdits[r.TrophyId] = local;
            r.NewLocal = local;
        }

        // ---------------- 手动改时间 / CSV 导入 ----------------

        private void OnApplyTime(object sender, EventArgs e)
        {
            if (grid.SelectedRows.Count == 0) { MessageBox.Show(this, "先选中一个或多个已解锁奖杯"); return; }

            TimeSpan tod;
            if (!TimeSpan.TryParseExact(txtTime.Text.Trim(), "hh\\:mm\\:ss", CultureInfo.InvariantCulture, out tod))
            {
                MessageBox.Show(this, "时间格式应为 HH:mm:ss（24小时制），例如 12:34:56", "格式错误");
                return;
            }
            DateTime stamp = dtp.Value.Date.Add(tod);
            DateTime maxNow = DateTime.Now;
            if (stamp < Psnine.MinTime || stamp > maxNow)
            {
                MessageBox.Show(this, "时间需在 " + Psnine.MinTime.ToString("yyyy-MM-dd") + " ~ 当前时刻（" +
                    maxNow.ToString("yyyy-MM-dd HH:mm") + "）之间。\n超过当前时间的奖杯时间 PSN 不会接受。", "时间超出范围");
                return;
            }

            int applied = 0, locked = 0, plat = 0;
            var indexes = new List<int>();
            foreach (DataGridViewRow gr in grid.SelectedRows) indexes.Add(gr.Index);
            indexes.Sort();
            foreach (int idx in indexes)
            {
                TrophyRow r = rows[idx];
                if (!r.Unlocked) { locked++; continue; }
                if (r.GradeCode == 1 && !chkPlatinum.Checked) { plat++; continue; }
                SetNewTime(r, stamp);
                applied++;
            }
            RefreshAllRows();
            string msg = "已标记 " + applied + " 个已解锁杯的时间为 " + stamp.ToString("yyyy-MM-dd HH:mm:ss") + "（只改时间，未解锁不改状态）。";
            if (locked > 0) msg += "\n未解锁跳过 " + locked + " 个。";
            if (plat > 0) msg += "\n白金杯按勾选设置跳过 " + plat + " 个。";
            msg += "\n\n点下方「写入时间到 PS4」才会写入主机。";
            Log(msg.Replace("\n", " "));
            if (applied == 0 || locked > 0 || plat > 0) MessageBox.Show(this, msg, "应用到选中奖杯");
            Status(msg.Split('\n')[0]);
        }

        private void OnImport(object sender, EventArgs e)
        {
            if (rows.Count == 0) { MessageBox.Show(this, "先连接并选择一套游戏"); return; }
            using (OpenFileDialog dlg = new OpenFileDialog())
            {
                dlg.Title = "导入时间 CSV（只修改已解锁杯的时间）";
                dlg.Filter = "CSV 文件|*.csv|文本文件|*.txt|所有文件|*.*";
                if (dlg.ShowDialog(this) != DialogResult.OK) return;

                int applied = 0, locked = 0, plat = 0, invalid = 0, clamped = 0;
                foreach (string raw in File.ReadAllLines(dlg.FileName, Encoding.UTF8))
                {
                    string line = (raw ?? "").Trim().Replace('，', ',');
                    if (line.Length == 0 || line.StartsWith("#") || line.StartsWith("//")) continue;
                    string[] parts = line.Split(',');
                    if (parts.Length < 2) { invalid++; continue; }

                    int id;
                    if (!int.TryParse(parts[0].Trim(), out id)) { invalid++; continue; }   // 表头自动跳过
                    DateTime local;
                    if (!DateTime.TryParse(parts[1].Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out local)
                        && !DateTime.TryParse(parts[1].Trim(), out local))
                    {
                        invalid++; continue;
                    }

                    TrophyRow r = rows.Find(x => x.TrophyId == id);
                    if (r == null) { invalid++; continue; }
                    if (!r.Unlocked) { locked++; continue; }   // ★ 只改已解锁杯的时间，绝不改解锁状态
                    if (r.GradeCode == 1 && !chkPlatinum.Checked) { plat++; continue; }

                    DateTime maxNow = DateTime.Now;
                    if (local < Psnine.MinTime || local > maxNow)
                    {
                        local = Psnine.ClampTime(local, maxNow);
                        clamped++;
                    }
                    SetNewTime(r, local);
                    applied++;
                }
                RefreshAllRows();
                string summary = "CSV 导入完成（只改时间，不改解锁状态）：\n" +
                    "  应用 " + applied + " 条\n" +
                    "  未解锁跳过 " + locked + " 条\n" +
                    "  白金按设置跳过 " + plat + " 条\n" +
                    "  格式/ID 不符跳过 " + invalid + " 条" +
                    (clamped > 0 ? "\n  超出合法时间窗已钳制 " + clamped + " 条" : "") +
                    "\n\n确认无误后点「写入时间到 PS4」。";
                Log("CSV 导入: 应用 " + applied + ", 未解锁跳过 " + locked + ", 白金跳过 " + plat + ", 无效 " + invalid);
                MessageBox.Show(this, summary, "导入 CSV");
            }
        }

        // ---------------- psnine 导入（含整体偏移） ----------------

        private void OnImportPsnine(object sender, EventArgs e)
        {
            if (rows.Count == 0 || string.IsNullOrEmpty(selectedNp)) { MessageBox.Show(this, "先在左侧选一套游戏"); return; }

            string url;
            TimeSpan offset;
            using (Form dlg = new Form())
            {
                dlg.Text = "从 psnine 导入时间轴（支持整体偏移）";
                dlg.ClientSize = new Size(690, 330);
                dlg.StartPosition = FormStartPosition.CenterParent;
                dlg.FormBorderStyle = FormBorderStyle.FixedDialog;
                dlg.MaximizeBox = false;
                dlg.MinimizeBox = false;
                dlg.Font = Font;

                Label info = new Label { AutoSize = true, Location = new Point(14, 14), Text = "粘贴 psnine 个人奖杯页网址（带 ?psnid= 才能读到「已获得」的时间）：" };
                Label warn = new Label
                {
                    AutoSize = true,
                    Location = new Point(14, 38),
                    ForeColor = Color.FromArgb(180, 40, 30),
                    Text = "注意：网页 /psngame/ 编号必须与当前选中游戏一致；只改本地已解锁杯的时间，不解锁。"
                };
                Label cur = new Label { AutoSize = true, Location = new Point(14, 62), Text = "当前选中：" + selectedNp + " · " + rows.Count + " 个奖杯（网页 #编号 = trophyid + 1 匹配）" };
                TextBox box = new TextBox { Location = new Point(14, 88), Width = 660, Text = "https://www.psnine.com/psngame/" };

                GroupBox gb = new GroupBox { Text = "整体时间偏移（对所有匹配到的时间统一偏移）", Location = new Point(14, 124), Size = new Size(660, 112) };
                Label dirLbl = new Label { Text = "方向", AutoSize = true, Location = new Point(14, 32) };
                ComboBox cmbDir = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Location = new Point(56, 28), Width = 210 };
                cmbDir.Items.Add("向后推迟（时间加 +）");
                cmbDir.Items.Add("向前提前（时间减 -）");
                cmbDir.SelectedIndex = 0;

                NumericUpDown numDay = MakeNum(gb, 300, 28, 0, 36500);
                NumericUpDown numHour = MakeNum(gb, 398, 28, 0, 23);
                NumericUpDown numMin = MakeNum(gb, 484, 28, 0, 59);
                NumericUpDown numSec = MakeNum(gb, 570, 28, 0, 59);
                gb.Controls.Add(MakeSmallLbl("天", 362, 32));
                gb.Controls.Add(MakeSmallLbl("时", 460, 32));
                gb.Controls.Add(MakeSmallLbl("分", 546, 32));
                gb.Controls.Add(MakeSmallLbl("秒", 634, 32));

                Label lblPreview = new Label { AutoSize = true, ForeColor = Color.FromArgb(47, 111, 237), Location = new Point(14, 76) };
                Action updatePreview = delegate
                {
                    TimeSpan t = new TimeSpan((int)numDay.Value, (int)numHour.Value, (int)numMin.Value, (int)numSec.Value);
                    string sign = cmbDir.SelectedIndex == 1 ? "-" : "+";
                    lblPreview.Text = "实际偏移量 = " + sign + t.Days + " 天 " + t.Hours + " 小时 " + t.Minutes + " 分 " + t.Seconds + " 秒";
                };
                cmbDir.SelectedIndexChanged += delegate { updatePreview(); };
                numDay.ValueChanged += delegate { updatePreview(); };
                numHour.ValueChanged += delegate { updatePreview(); };
                numMin.ValueChanged += delegate { updatePreview(); };
                numSec.ValueChanged += delegate { updatePreview(); };
                updatePreview();

                gb.Controls.Add(dirLbl);
                gb.Controls.Add(cmbDir);
                gb.Controls.Add(lblPreview);

                Button ok = new Button { Text = "抓取并预览到表格", Width = 130, Height = 34, Location = new Point(414, 264), DialogResult = DialogResult.OK, BackColor = Color.FromArgb(47, 111, 237), ForeColor = Color.White, FlatStyle = FlatStyle.Flat };
                Button cancel = new Button { Text = "取消", Width = 90, Height = 34, Location = new Point(562, 264), DialogResult = DialogResult.Cancel };
                dlg.Controls.Add(info);
                dlg.Controls.Add(warn);
                dlg.Controls.Add(cur);
                dlg.Controls.Add(box);
                dlg.Controls.Add(gb);
                dlg.Controls.Add(ok);
                dlg.Controls.Add(cancel);
                dlg.AcceptButton = ok;
                dlg.CancelButton = cancel;
                box.SelectAll();

                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                url = box.Text.Trim();
                TimeSpan span = new TimeSpan((int)numDay.Value, (int)numHour.Value, (int)numMin.Value, (int)numSec.Value);
                offset = cmbDir.SelectedIndex == 1 ? -span : span;
            }

            if (url.IndexOf("psnine.com/psngame/", StringComparison.OrdinalIgnoreCase) < 0)
            {
                MessageBox.Show(this, "链接不对，需要形如 https://www.psnine.com/psngame/25224?psnid=XXXX 的奖杯页。", "链接格式不对");
                return;
            }

            string webNum = Psnine.ExtractGameNumber(url);
            Match localMatch = Regex.Match(selectedNp, @"(\d+)");
            string localNum = localMatch.Success ? localMatch.Groups[1].Value : "";
            long wn = 0, ln = -1;
            long.TryParse(webNum, out wn);
            if (localNum.Length > 0) long.TryParse(localNum, out ln);
            if (webNum == null || wn != ln)
            {
                MessageBox.Show(this,
                    "编号对不上，这不是左侧选中的那一套奖杯。\n\n网页 psngame 编号：" + (webNum ?? "?") +
                    "\n本地奖杯集：" + selectedNp +
                    "\n\n同名游戏可能有多套奖杯，请先在 psnine 上选到编号一致的那套。",
                    "编号不一致", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            SetBusy(true, "正在抓取 psnine 页面…");
            Log("抓取 psnine：" + url + "（偏移 " + (offset.TotalSeconds >= 0 ? "+" : "") + offset.ToString() + "）");
            string hostCopy = url;
            TimeSpan offCopy = offset;
            Task.Run(() =>
            {
                List<Psnine.WebTrophy> list = null;
                string err = null;
                try
                {
                    string html = Psnine.FetchUrl(hostCopy);
                    list = Psnine.Parse(html);
                }
                catch (Exception ex) { err = ex.Message; }

                BeginInvoke(new Action(() =>
                {
                    try
                    {
                        if (err != null)
                        {
                            Log("psnine 抓取失败: " + err);
                            ShowError("抓取 psnine 失败：\n" + err, "抓取失败");
                            return;
                        }
                        if (list.Count == 0)
                        {
                            ShowInfo("网页里没解析到奖杯列表，确认链接是「奖杯」页而不是排行页。", "psnine 导入");
                            return;
                        }

                        var localItems = new List<Psnine.LocalItem>();
                        foreach (TrophyRow r in rows)
                            localItems.Add(new Psnine.LocalItem { TrophyId = r.TrophyId, Grade = r.GradeCode, Name = r.Title, Unlocked = r.Unlocked });

                        Psnine.MatchStats st;
                        Dictionary<int, DateTime> matched = Psnine.MatchAndOffset(list, localItems, chkPlatinum.Checked, offCopy, out st);
                        foreach (KeyValuePair<int, DateTime> kv in matched)
                        {
                            TrophyRow r = rows.Find(x => x.TrophyId == kv.Key);
                            if (r != null) SetNewTime(r, kv.Value);
                        }
                        RefreshAllRows();

                        int webEarned = list.FindAll(w => w.Earned).Count;
                        string summary = "psnine 导入完成（只改时间，不改解锁状态）：\n" +
                            "  网页解析奖杯 " + list.Count + " 个（已获得 " + webEarned + " 个）\n" +
                            "  按名称匹配 " + st.ByName + " 个、按编号匹配 " + st.ByNumber + " 个\n" +
                            "  写入新时间 " + st.Applied + " 个\n" +
                            (st.LockedSkipped > 0 ? "  本地未解锁跳过 " + st.LockedSkipped + " 个\n" : "") +
                            (st.PlatinumSkipped > 0 ? "  白金按勾选设置跳过 " + st.PlatinumSkipped + " 个\n" : "") +
                            (st.NoTimeOrUnmatched > 0 ? "  未匹配/网页无时间 " + st.NoTimeOrUnmatched + " 个\n" : "") +
                            (st.Clamped > 0 ? "  超出合法时间窗已钳制 " + st.Clamped + " 个\n" : "") +
                            "\n请核对浅绿色行的时间，无误后点「写入时间到 PS4」。";
                        Log("psnine 导入: 应用 " + st.Applied + "（名称 " + st.ByName + "/编号 " + st.ByNumber + "），未解锁跳过 " + st.LockedSkipped);
                        MessageBox.Show(this, summary, "psnine 导入结果");
                    }
                    catch (Exception ex)
                    {
                        ShowError("应用 psnine 时间出错：\n" + ex.Message, "导入失败");
                    }
                    finally
                    {
                        SetBusy(false, null);
                    }
                }));
            });
        }

        private static NumericUpDown MakeNum(Control parent, int x, int y, int min, int max)
        {
            NumericUpDown n = new NumericUpDown { Location = new Point(x, y), Width = 58, Minimum = min, Maximum = max, Value = 0 };
            parent.Controls.Add(n);
            return n;
        }

        private static Label MakeSmallLbl(string text, int x, int y)
        {
            return new Label { Text = text, AutoSize = true, Location = new Point(x, y) };
        }

        // ---------------- 写入 / 还原 ----------------

        private void OnWrite(object sender, EventArgs e)
        {
            if (busy) return;
            if (string.IsNullOrEmpty(localDb)) { MessageBox.Show(this, "先连接并读取"); return; }
            if (string.IsNullOrEmpty(selectedNp)) { MessageBox.Show(this, "先在左侧选一个游戏"); return; }

            Dictionary<int, DateTime> npEdits;
            if (!edits.TryGetValue(selectedNp, out npEdits) || npEdits.Count == 0)
            {
                MessageBox.Show(this, "当前选中的这套游戏没有待写入的时间改动。");
                return;
            }

            string np = selectedNp;
            string title = "";
            string lastSynced = "";
            foreach (GameEntry ge in lstGame.Items)
            {
                if (ge.Np == np) { title = ge.Label; lastSynced = ge.LastSynced; break; }
            }

            DateTime ls;
            bool hasSync = DateTime.TryParse(lastSynced, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out ls)
                           && ls.Year >= 2000;

            string text = title + "\n\n" +
                "要修改 " + npEdits.Count + " 个已解锁奖杯的时间。\n" +
                "· 同时改写 trophy.img 内的 TRPTITLE + TRPTRANS 和 trophy_local.db（三份时间一致）\n" +
                "· 绝不修改解锁状态和进度统计；img 里未解锁的杯会自动跳过\n" +
                "· DB 备份到主机 " + BACKUP_DIR + "/；DAT+DB 原件备份到电脑，支持「从备份还原」\n\n" +
                (hasSync ? "⚠ 这套有 PSN 同步记录（" + lastSynced + "）。已上传到 PSN 的杯，服务器只增不改、线上时间不变；只有未同步的杯才会按新时间上传。\n\n" : "") +
                "写入前请【退出正在运行的游戏】；过程中不要待机或断开网络。\n\n确认写入？";
            if (MessageBox.Show(this, text, "确认写入时间", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;

            var micros = new Dictionary<int, long>();
            foreach (KeyValuePair<int, DateTime> kv in npEdits) micros[kv.Key] = TrpDat.ToMicro(kv.Value, 0);

            string host = txtHost.Text.Trim();
            SetBusy(true, "写入时间中（挂载 img + 改库）…");
            Task.Run(() =>
            {
                TrophyTimeWriteResult result = null;
                Exception failure = null;
                try
                {
                    string uid = FindUid(host);
                    result = TrpTimeWriter.Write(host, uid, np, micros, Log);
                }
                catch (Exception ex) { failure = ex; }

                BeginInvoke(new Action(() =>
                {
                    try
                    {
                        if (failure != null)
                        {
                            Log("写入异常: " + failure.Message);
                            Status("写入失败");
                            ShowError("写入失败：\n" + failure.Message, "写入失败");
                            return;
                        }
                        if (result == null || !result.Ok)
                        {
                            string msg = result != null ? result.Message : "未知失败";
                            Log("写入未完成: " + msg);
                            Status("写入未完成");
                            ShowError(msg, "写入未完成");
                            return;
                        }

                        // 用主机回读校验过的 DB 刷新本地缓存
                        if (!string.IsNullOrEmpty(result.VerifyDbPath) && File.Exists(result.VerifyDbPath))
                            File.Copy(result.VerifyDbPath, localDb, true);
                        edits.Remove(np);
                        LoadGames();
                        Status("写入完成 · " + np);
                        ShowInfo(result.Message + "\n\n" +
                                 "本地三件套备份（可一键还原）：\n" + result.LocalBackupDir + "\n" +
                                 (string.IsNullOrEmpty(result.HostDbBackup) ? "" : "主机 DB 备份：\n" + result.HostDbBackup + "\n") +
                                 "\n现在可以直接打开奖杯页或进游戏查看，不会被旧 img 打回。\n未同步的杯在同步 PSN 后按新时间上传。",
                                 "写入完成");
                    }
                    catch (Exception ex)
                    {
                        ShowError("刷新本地数据时出错（写入本身已完成）：\n" + ex.Message, "刷新提示");
                    }
                    finally
                    {
                        SetBusy(false, null);
                    }
                }));
            });
        }

        private void OnRestore(object sender, EventArgs e)
        {
            if (busy) return;
            if (string.IsNullOrEmpty(selectedNp)) { MessageBox.Show(this, "先在左侧选一套要还原的游戏"); return; }

            List<string> backups = TrpTimeWriter.ListLocalBackups(selectedNp);
            if (backups.Count == 0)
            {
                MessageBox.Show(this, "电脑本地还没有 " + selectedNp + " 的完整备份。\n（每次用本工具改时间前会自动备份，目录在 %LOCALAPPDATA%\\PkgStudio\\trophy_time_backup\\）", "没有备份");
                return;
            }

            string chosen;
            using (Form dlg = new Form())
            {
                dlg.Text = "选择要还原的备份 — " + selectedNp;
                dlg.ClientSize = new Size(520, 250);
                dlg.StartPosition = FormStartPosition.CenterParent;
                dlg.Font = Font;
                ListBox lb = new ListBox { Location = new Point(14, 14), Size = new Size(490, 186), IntegralHeight = false };
                foreach (string dir in backups) lb.Items.Add(Path.GetFileName(dir));
                if (lb.Items.Count > 0) lb.SelectedIndex = 0;
                Button ok = new Button { Text = "还原选中备份", Location = new Point(310, 210), Size = new Size(100, 30), DialogResult = DialogResult.OK };
                Button cancel = new Button { Text = "取消", Location = new Point(418, 210), Size = new Size(84, 30), DialogResult = DialogResult.Cancel };
                dlg.Controls.Add(lb);
                dlg.Controls.Add(ok);
                dlg.Controls.Add(cancel);
                dlg.AcceptButton = ok;
                dlg.CancelButton = cancel;
                if (dlg.ShowDialog(this) != DialogResult.OK || lb.SelectedIndex < 0) return;
                chosen = backups[lb.SelectedIndex];
            }

            if (MessageBox.Show(this, "将把这套奖杯的 TRPTITLE.DAT、TRPTRANS.DAT 和 trophy_local.db 整份还原为：\n" + chosen +
                "\n\n当前在 img / DB 里这套的状态会被覆盖。确认还原？", "确认还原", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                return;

            string np = selectedNp;
            string host = txtHost.Text.Trim();
            SetBusy(true, "还原备份中…");
            Task.Run(() =>
            {
                TrophyTimeWriteResult result = null;
                Exception failure = null;
                try
                {
                    string uid = FindUid(host);
                    result = TrpTimeWriter.Restore(host, uid, np, chosen, Log);
                }
                catch (Exception ex) { failure = ex; }

                BeginInvoke(new Action(() =>
                {
                    try
                    {
                        if (failure != null) { ShowError("还原失败：\n" + failure.Message, "还原失败"); return; }
                        if (result == null || !result.Ok) { ShowError(result != null ? result.Message : "还原失败", "还原未完成"); return; }
                        if (!string.IsNullOrEmpty(result.VerifyDbPath) && File.Exists(result.VerifyDbPath))
                            File.Copy(result.VerifyDbPath, localDb, true);
                        edits.Remove(np);
                        LoadGames();
                        Status("已还原 " + np);
                        ShowInfo(result.Message, "还原完成");
                    }
                    catch (Exception ex) { ShowError(ex.Message, "刷新提示"); }
                    finally { SetBusy(false, null); }
                }));
            });
        }
    }
}
