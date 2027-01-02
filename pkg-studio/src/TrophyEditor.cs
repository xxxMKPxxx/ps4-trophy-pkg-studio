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
    ///   3. trophy_local.db：只 UPDATE time_unlocked / time_unlocked_uc 与标题行 time_last_unlocked；
    ///      绝不动 revision、unlocked、progress、sync_req_num、sync_pending_num。
    ///
    /// 能力边界：PSN 服务端只增不改。已上传到 PSN 的杯，线上时间不会被覆盖；
    ///   尚未同步的杯在之后同步 PSN 时会按新时间上传。进游戏/重启不会再被打回。
    ///
    /// 备份（可选，默认不开启）：勾选后 DB 原件上传一份到主机 /data/trophy_bak/（方便集中删除），
    ///   TRPTITLE / TRPTRANS / DB 三份原件另存电脑 %LOCALAPPDATA%\PkgStudio\trophy_time_backup\，支持一键还原。
    /// </summary>
    internal class TrophyEditor : Form
    {
        private const string BACKUP_DIR = "/data/trophy_bak";
        private static readonly string[] UIDS = { "10000000", "10000002", "10000004", "1d8fccf0" };

        private TextBox txtHost;
        private TextBox txtPort;
        private Button btnConnect;
        private Button btnRefresh;
        private TextBox txtSearch;
        private ListView lvSets;
        private readonly List<GameEntry> allGames = new List<GameEntry>();
        private readonly Dictionary<string, string> npwrToCusa;
        private DataGridView grid;
        private TextBox txtTime;
        private DateTimePicker dtp;
        private Button btnApplyTime;
        private Button btnImport;
        private Button btnPsnine;
        private Button btnWrite;
        private Button btnRestore;
        private CheckBox chkPlatinum;
        private CheckBox chkBackup;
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
            public readonly string Title;
            public readonly DateTime? LastUnlockTime;   // tbl_trophy_title.time_last_unlocked（本地时间）
            public readonly string LastUnlock;          // 显示用：yyyy-MM-dd HH:mm，没有则 —
            public readonly string LastSynced;
            public readonly string Cusa;
            public string Label { get { return Title; } }
            public GameEntry(string np, string title, DateTime? lastUnlock, string lastSynced, string cusa)
            {
                Np = np; Title = title; LastUnlockTime = lastUnlock;
                LastUnlock = lastUnlock.HasValue ? lastUnlock.Value.ToString("yyyy-MM-dd HH:mm") : "—";
                LastSynced = lastSynced ?? ""; Cusa = cusa ?? "";
            }
            public override string ToString() { return Label; }
        }

        private volatile int cachedFtpPort = 2121;

        private int FtpPort
        {
            get { return cachedFtpPort; }
        }

        private void SaveSettings()
        {
            AppSettings.LastIp = (txtHost.Text ?? "").Trim();
            AppSettings.FtpPort = (txtPort.Text ?? "").Trim();
            if (string.IsNullOrWhiteSpace(AppSettings.FtpPort)) AppSettings.FtpPort = "2121";
            AppSettings.BackupBeforeWrite = chkBackup.Checked;
            AppSettings.Save();
        }

        public TrophyEditor(string host, int port = 0, Dictionary<string, string> npwrToCusa = null)
        {
            Text = "修改解锁时间 · PS4 奖杯时间戳（只改已解锁的时间）";
            ClientSize = new Size(1260, 740);
            MinimumSize = new Size(920, 560);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Microsoft YaHei UI", 9f);

            npwrToCusa = npwrToCusa ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            this.npwrToCusa = npwrToCusa;

            BuildUi();
            txtHost.Text = !string.IsNullOrWhiteSpace(host) ? host.Trim()
                : (string.IsNullOrWhiteSpace(AppSettings.LastIp) ? "192.168.1.10" : AppSettings.LastIp);
            txtPort.Text = port > 0 ? port.ToString()
                : (string.IsNullOrWhiteSpace(AppSettings.FtpPort) ? "2121" : AppSettings.FtpPort);
            cachedFtpPort = AppSettings.ParsePort(txtPort.Text, 2121);
            txtPort.TextChanged += delegate { cachedFtpPort = AppSettings.ParsePort(txtPort.Text, 2121); };
            chkBackup.Checked = AppSettings.BackupBeforeWrite;
            FormClosing += delegate { SaveSettings(); };

            Log("定位：只修改【已解锁】奖杯的时间，绝不解锁新杯。要解锁请先用 PKG 跳杯工具在 PS4 上解锁。");
            Log("链路：payload 挂载 trophy.img 改 TRPTITLE + TRPTRANS，再同步改 trophy_local.db（三份时间一致）。");
            Log("提示：先点「连接并读取」。需 GoldHEN FTP（默认 2121，可改端口）；首次写入若 9090 注入失败，去 GoldHEN 重开一次 Payload Server。");
            Log("写入前请退出正在运行的游戏（镜像被占用会报 0x80020060）。");
            Log("边界：PSN 服务器只增不改——已同步到 PSN 的杯线上时间不会变；未同步的杯之后同步 PSN 才会按新时间上传。");
        }

        private void BuildUi()
        {
            // 整体用 Dock + 两层 SplitContainer：窗口可任意缩放，左侧栏和中间奖杯表
            // 都能拖边框调整宽度，不再使用绝对坐标。
            Panel top = new Panel
            {
                Dock = DockStyle.Top,
                Height = 52,
                BackColor = Color.FromArgb(247, 249, 252),
                Padding = new Padding(12, 10, 12, 8)
            };
            FlowLayoutPanel topRow = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                WrapContents = false,
                AutoScroll = false,
                Margin = new Padding(0)
            };

            Label ipLabel = new Label { Text = "主机", AutoSize = true, Margin = new Padding(0, 7, 6, 0) };
            txtHost = new TextBox { Width = 130, BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(0, 5, 10, 0) };
            Label portLabel = new Label { Text = "端口", AutoSize = true, Margin = new Padding(0, 7, 6, 0) };
            txtPort = new TextBox { Width = 60, Text = "2121", BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(0, 5, 10, 0) };

            btnConnect = MakeBtn("连接并读取", false, 110, 30);
            btnConnect.Margin = new Padding(0, 0, 8, 0);
            btnConnect.Click += OnConnect;

            btnRefresh = MakeBtn("重新读取", false, 100, 30);
            btnRefresh.Margin = new Padding(0, 0, 14, 0);
            btnRefresh.Click += delegate { if (!busy && File.Exists(localDb ?? "")) { LoadGames(); } else OnConnect(null, null); };

            Label syncTip = new Label
            {
                Text = "只改已解锁杯的时间（不解锁新杯）",
                AutoSize = true,
                ForeColor = Color.FromArgb(180, 60, 40),
                Margin = new Padding(0, 7, 0, 0)
            };

            topRow.Controls.Add(ipLabel);
            topRow.Controls.Add(txtHost);
            topRow.Controls.Add(portLabel);
            topRow.Controls.Add(txtPort);
            topRow.Controls.Add(btnConnect);
            topRow.Controls.Add(btnRefresh);
            topRow.Controls.Add(syncTip);
            top.Controls.Add(topRow);

            StatusStrip status = new StatusStrip();
            lblStatus = new ToolStripStatusLabel("就绪");
            status.Items.Add(lblStatus);

            // ---- 左侧：游戏/最后解锁时间/编号 + 搜索 ----
            Panel leftHeader = new Panel { Dock = DockStyle.Top, Height = 62, Padding = new Padding(10, 6, 10, 4) };
            Label gameLbl = new Label { Text = "游戏（奖杯集）", Dock = DockStyle.Top, Height = 22, TextAlign = ContentAlignment.MiddleLeft };
            txtSearch = new TextBox
            {
                Dock = DockStyle.Fill,
                BorderStyle = BorderStyle.FixedSingle,
                Margin = new Padding(0, 2, 0, 0)
            };
            txtSearch.TextChanged += delegate { ApplyGameFilter(); };
            leftHeader.Controls.Add(txtSearch);
            leftHeader.Controls.Add(gameLbl);

            lvSets = new ListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true,
                HideSelection = false,
                GridLines = true,
                MultiSelect = false,
                BorderStyle = BorderStyle.FixedSingle
            };
            lvSets.Columns.Add("游戏", 160);
            lvSets.Columns.Add("最后解锁时间", 130);
            lvSets.Columns.Add("编号", 128);
            lvSets.ColumnClick += OnColumnClick;
            lvSets.SelectedIndexChanged += OnGameChanged;

            Panel leftPanel = new Panel { Dock = DockStyle.Fill };
            leftPanel.Controls.Add(lvSets);
            leftPanel.Controls.Add(leftHeader);

            // ---- 中间：奖杯列表 ----
            Label trophyLbl = new Label
            {
                Dock = DockStyle.Top,
                Height = 26,
                Text = "  奖杯列表（只改已解锁杯的时间）",
                TextAlign = ContentAlignment.MiddleLeft,
                BackColor = Color.FromArgb(245, 247, 250)
            };
            grid = new DataGridView
            {
                Dock = DockStyle.Fill,
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                ReadOnly = true,
                RowHeadersVisible = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                MultiSelect = true,
                BackgroundColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill
            };
            grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "id", HeaderText = "ID", Width = 38, MinimumWidth = 36, FillWeight = 8 });
            grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "grade", HeaderText = "等级", Width = 44, MinimumWidth = 40, FillWeight = 9 });
            grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "title", HeaderText = "奖杯名称", Width = 182, MinimumWidth = 100, FillWeight = 40 });
            grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "unlocked", HeaderText = "状态", Width = 56, MinimumWidth = 48, FillWeight = 12 });
            grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "time", HeaderText = "解锁时间（本地）", Width = 146, MinimumWidth = 120, FillWeight = 31 });
            grid.SelectionChanged += OnRowSelected;

            Panel trophyPanel = new Panel { Dock = DockStyle.Fill };
            trophyPanel.Controls.Add(grid);
            trophyPanel.Controls.Add(trophyLbl);

            // ---- 右侧：时间编辑（自动滚动适应窗口高度） ----
            FlowLayoutPanel editPanel = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                AutoScroll = true,
                Padding = new Padding(10, 6, 10, 6)
            };
            const int editW = 276;
            Padding gap = new Padding(0, 0, 0, 8);

            Label editLbl = new Label
            {
                Text = "时间编辑（本机时区，写入自动转 UTC）",
                AutoSize = true,
                Margin = gap
            };
            editPanel.Controls.Add(editLbl);

            FlowLayoutPanel dateRow = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, WrapContents = false, AutoSize = true, Margin = gap };
            dateRow.Controls.Add(new Label { Text = "日期", AutoSize = true, Margin = new Padding(0, 5, 8, 0) });
            dtp = new DateTimePicker { Format = DateTimePickerFormat.Short, Width = 150, Margin = new Padding(0) };
            dateRow.Controls.Add(dtp);
            editPanel.Controls.Add(dateRow);

            FlowLayoutPanel timeRow = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, WrapContents = false, AutoSize = true, Margin = gap };
            timeRow.Controls.Add(new Label { Text = "时间", AutoSize = true, Margin = new Padding(0, 5, 8, 0) });
            txtTime = new TextBox { Text = "12:34:56", Width = 100, BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(0) };
            timeRow.Controls.Add(txtTime);
            timeRow.Controls.Add(new Label { Text = "HH:mm:ss", AutoSize = true, ForeColor = Color.Gray, Margin = new Padding(8, 5, 0, 0) });
            editPanel.Controls.Add(timeRow);

            btnApplyTime = MakeBtn("应用到选中奖杯（只改时间，可多选）", true, editW, 32);
            btnApplyTime.Margin = gap;
            btnApplyTime.Click += OnApplyTime;
            editPanel.Controls.Add(btnApplyTime);

            chkPlatinum = new CheckBox { Text = "允许修改白金杯的时间", AutoSize = true, Checked = true, Margin = gap };
            editPanel.Controls.Add(chkPlatinum);

            btnImport = MakeBtn("导入时间 CSV（只改时间）…", false, editW, 32);
            btnImport.Margin = gap;
            btnImport.Click += OnImport;
            editPanel.Controls.Add(btnImport);

            btnPsnine = MakeBtn("从 psnine 导入时间轴（含整体偏移）…", false, editW, 32);
            btnPsnine.Margin = gap;
            btnPsnine.Click += OnImportPsnine;
            editPanel.Controls.Add(btnPsnine);

            Label tips = new Label
            {
                Size = new Size(editW, 140),
                Margin = gap,
                ForeColor = Color.FromArgb(60, 68, 80),
                Text = "规则说明：\n· 只改已解锁杯的时间；未解锁的自动跳过\n· 同时改 img 内两份 DAT + DB，进游戏不掉\n· 浅绿行 = 待写入改动；各游戏改动分别保存\n· CSV：ID,YYYY-MM-DD HH:mm:ss\n  例：1,2024-03-15 12:34:56（表头自动跳过）\n· psnine：只取网页已获得的杯，可整体偏移"
            };
            editPanel.Controls.Add(tips);

            chkBackup = new CheckBox
            {
                Text = "写入前备份（DAT + DB，可一键还原；默认关闭）",
                AutoSize = true,
                Checked = false,
                Margin = gap
            };
            editPanel.Controls.Add(chkBackup);

            btnWrite = MakeBtn("写入时间到 PS4", true, editW, 42);
            btnWrite.Margin = gap;
            btnWrite.Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold);
            btnWrite.Click += OnWrite;
            editPanel.Controls.Add(btnWrite);

            btnRestore = MakeBtn("从备份还原这套奖杯（DAT + DB）", false, editW, 30);
            btnRestore.Margin = gap;
            btnRestore.Click += OnRestore;
            editPanel.Controls.Add(btnRestore);

            txtLog = new TextBox
            {
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                Size = new Size(editW, 170),
                Margin = new Padding(0),
                BackColor = Color.FromArgb(250, 250, 250)
            };
            editPanel.Controls.Add(txtLog);

            SplitContainer innerSplit = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Orientation = Orientation.Vertical
            };
            innerSplit.Panel1.Controls.Add(trophyPanel);
            innerSplit.Panel2.Controls.Add(editPanel);

            SplitContainer outerSplit = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Orientation = Orientation.Vertical
            };
            outerSplit.Panel1.Controls.Add(leftPanel);
            outerSplit.Panel2.Controls.Add(innerSplit);

            // Dock=Fill 先加，再叠加 Top/Bottom，保证布局正确
            Controls.Add(outerSplit);
            Controls.Add(status);
            Controls.Add(top);

            // 构造阶段 SplitContainer 还是默认 150px 宽，此时设 Panel2MinSize 会触发
            // ApplyPanel2MinSize 校验并抛「SplitterDistance 必须在 Panel1MinSize 和
            // Width - Panel2MinSize 之间」。等窗口尺寸确定后再统一设最小宽与初始位置。
            Load += delegate
            {
                SetSplitBounds(outerSplit, 440, 300, 520);
                // 最小窗口 920 宽、外部分隔条拖到最右时，innerSplit 只有约 520 宽，
                // 所以内侧两项最小宽之和必须留足余量，避免缩窗口时再触发越界
                SetSplitBounds(innerSplit, innerSplit.Width - 310, 240, 240);
            };
        }

        private static void SetSplitBounds(SplitContainer sp, int preferred, int min1, int min2)
        {
            int maxTotal = sp.Width - sp.SplitterWidth;
            if (maxTotal <= 8) return;

            // 先清零最小宽，再设合法的分隔距，最后才设回最小宽（顺序反了会抛异常）
            sp.Panel1MinSize = 0;
            sp.Panel2MinSize = 0;
            if (min1 + min2 > maxTotal)
            {
                min1 = Math.Min(min1, maxTotal / 2);
                min2 = Math.Min(min2, maxTotal - min1);
            }
            int maxDist = Math.Max(min1, maxTotal - min2);
            int dist = Math.Max(min1, Math.Min(preferred, maxDist));
            sp.SplitterDistance = dist;
            sp.Panel1MinSize = min1;
            sp.Panel2MinSize = min2;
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

        private FtpWebRequest Req(string host, string path, string method)
        {
            FtpWebRequest r = (FtpWebRequest)WebRequest.Create(
                "ftp://" + host + ":" + FtpPort + path.Replace(" ", "%20"));
            r.Method = method;
            r.Credentials = new NetworkCredential("anonymous", "anonymous");
            r.UseBinary = true;
            r.UsePassive = true;
            r.KeepAlive = false;
            r.Timeout = 60000;
            r.ReadWriteTimeout = 60000;
            return r;
        }

        private void FtpDownload(string host, string remote, string local)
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
            throw new Exception("在主机各用户目录下都没找到 trophy_local.db（请确认 GoldHEN FTP " + FtpPort + " 已开启）");
        }

        // ---------------- 连接 / 读取 ----------------

        private void OnConnect(object sender, EventArgs e)
        {
            if (busy) return;
            string host = txtHost.Text.Trim();
            if (host.Length == 0) { MessageBox.Show(this, "先填 PS4 的 IP", "修改解锁时间"); return; }

            SaveSettings();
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
                            Status("已连接 " + host + ":" + FtpPort + " · uid " + uid);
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
            allGames.Clear();
            lvSets.Items.Clear();
            rows.Clear();
            grid.Rows.Clear();
            selectedNp = null;

            using (Sqlite3 db = new Sqlite3(localDb, true))
            {
                // 只列 status=0 的正常奖杯集：status=1 是系统删除/同步留下的墓碑空壳
                // （典型如 CUSA28183_00-00，trophy_num 为 NULL、无 conf、会被服务反复补回），
                // PS4 官方奖杯界面同样不显示它们。
                var t = db.Query("SELECT trophy_title_id, title, IFNULL(time_last_unlocked,''), IFNULL(time_last_synced,'') " +
                                 "FROM tbl_trophy_title WHERE status=0 ORDER BY title COLLATE NOCASE");
                for (int i = 1; i < t.Count; i++)
                {
                    string np = t[i][0];
                    string cusa;
                    npwrToCusa.TryGetValue(np, out cusa);
                    allGames.Add(new GameEntry(np, t[i][1], ParseDbLocal(t[i][2]), t[i][3], cusa));
                }
            }
            SortGames();
            ApplyGameFilter(prevNp);
            Log("读取到 " + allGames.Count + " 个奖杯集");
        }

        // 列排序：0=游戏名 1=最后解锁时间 2=编号；再点同一列切换升降序
        private int sortColumn = 0;
        private bool sortAscending = true;

        private void OnColumnClick(object sender, ColumnClickEventArgs e)
        {
            if (e.Column == sortColumn)
                sortAscending = !sortAscending;
            else
            {
                sortColumn = e.Column;
                sortAscending = true;
            }
            SortGames();
            ApplyGameFilter();
        }

        private void SortGames()
        {
            Comparison<GameEntry> cmp;
            if (sortColumn == 1)
            {
                cmp = delegate (GameEntry a, GameEntry b)
                {
                    int c = Nullable.Compare(a.LastUnlockTime, b.LastUnlockTime);
                    if (c == 0) c = string.Compare(a.Np, b.Np, StringComparison.OrdinalIgnoreCase);
                    return c;
                };
            }
            else if (sortColumn == 2)
            {
                cmp = delegate (GameEntry a, GameEntry b)
                {
                    return string.Compare(a.Np, b.Np, StringComparison.OrdinalIgnoreCase);
                };
            }
            else
            {
                cmp = delegate (GameEntry a, GameEntry b)
                {
                    int c = string.Compare(a.Title ?? "", b.Title ?? "", StringComparison.OrdinalIgnoreCase);
                    if (c == 0) c = string.Compare(a.Np, b.Np, StringComparison.OrdinalIgnoreCase);
                    return c;
                };
            }
            allGames.Sort(cmp);
            if (!sortAscending) allGames.Reverse();
        }

        /// <summary>左侧列表按游戏名 / 最后解锁时间 / NPWR / CUSA 搜索过滤，并保持原选中项。</summary>
        private void ApplyGameFilter(string preferNp = null)
        {
            string want = preferNp ?? selectedNp;
            string kw = (txtSearch.Text ?? "").Trim();
            lvSets.Items.Clear();
            ListViewItem selectItem = null;
            foreach (GameEntry ge in allGames)
            {
                string hay = ge.Title + " " + ge.LastUnlock + " " + ge.Np + " " + ge.Cusa;
                if (kw.Length > 0 && hay.IndexOf(kw, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                ListViewItem lvi = new ListViewItem(new string[] { ge.Title, ge.LastUnlock, ge.Np });
                lvi.Tag = ge;
                lvi.Selected = false;
                lvSets.Items.Add(lvi);
                if (selectItem == null && !string.IsNullOrEmpty(want) && ge.Np == want)
                    selectItem = lvi;
            }
            if (selectItem != null) selectItem.Selected = true;
            else if (lvSets.Items.Count > 0) lvSets.Items[0].Selected = true;
            else { selectedNp = null; grid.Rows.Clear(); rows.Clear(); }
        }

        private void OnGameChanged(object sender, EventArgs e)
        {
            if (lvSets.SelectedItems.Count == 0) return;
            GameEntry ge = lvSets.SelectedItems[0].Tag as GameEntry;
            if (ge == null) return;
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
                TextBox box = new TextBox { Location = new Point(14, 88), Width = 560, Text = "https://www.psnine.com/psngame/" };
                Button btnJump = new Button
                {
                    Text = "跳转连接",
                    Width = 92,
                    Height = 26,
                    Location = new Point(582, 86),
                    FlatStyle = FlatStyle.Flat
                };
                btnJump.FlatAppearance.BorderColor = Color.FromArgb(47, 111, 237);
                btnJump.Click += delegate
                {
                    Match m = Regex.Match(selectedNp ?? "", @"NPWR(\d+)", RegexOptions.IgnoreCase);
                    if (!m.Success)
                    {
                        MessageBox.Show(dlg, "当前奖杯集没有 NPWR 数字编号，无法生成 psnine 链接。", "跳转连接");
                        return;
                    }
                    string link = "https://www.psnine.com/psngame/" + m.Groups[1].Value;
                    // 若输入框里已贴了带 ?psnid= 的个人奖杯页，带上 psnid 方便直接看到「已获得」时间
                    Match psnid = Regex.Match(box.Text ?? "", @"[?&]psnid=([^&#]+)", RegexOptions.IgnoreCase);
                    if (psnid.Success)
                        link += "?psnid=" + psnid.Groups[1].Value;
                    try
                    {
                        System.Diagnostics.Process.Start(link);
                        Log("打开 psnine：" + link);
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show(dlg, "打开浏览器失败：" + ex.Message + "\n\n可手动打开：" + link, "跳转连接");
                    }
                };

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
                dlg.Controls.Add(btnJump);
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
            foreach (GameEntry ge in allGames)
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
                (chkBackup.Checked
                    ? "· 已勾选写入前备份：DB 备份到主机 " + BACKUP_DIR + "/；DAT+DB 原件备份到电脑，支持「从备份还原」\n\n"
                    : "· 未开启写入前备份（勾选右侧「写入前备份」可生成还原点）\n\n") +
                (hasSync ? "⚠ 这套有 PSN 同步记录（" + lastSynced + "）。已上传到 PSN 的杯，服务器只增不改、线上时间不变；只有未同步的杯才会按新时间上传。\n\n" : "") +
                "写入前请【退出正在运行的游戏】；过程中不要待机或断开网络。\n\n确认写入？";
            if (MessageBox.Show(this, text, "确认写入时间", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;

            var micros = new Dictionary<int, long>();
            foreach (KeyValuePair<int, DateTime> kv in npEdits) micros[kv.Key] = TrpDat.ToMicro(kv.Value, 0);

            string host = txtHost.Text.Trim();
            bool makeBackup = chkBackup.Checked;
            SetBusy(true, "写入时间中（挂载 img + 改库）…");
            Task.Run(() =>
            {
                TrophyTimeWriteResult result = null;
                Exception failure = null;
                try
                {
                    string uid = FindUid(host);
                    result = TrpTimeWriter.Write(host, uid, np, micros, Log, FtpPort, makeBackup);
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
                        string backupMsg = string.IsNullOrEmpty(result.LocalBackupDir) ? ""
                            : "\n本地三件套备份（可一键还原）：\n" + result.LocalBackupDir + "\n" +
                              (string.IsNullOrEmpty(result.HostDbBackup) ? "" : "主机 DB 备份：\n" + result.HostDbBackup + "\n");
                        ShowInfo(result.Message + "\n\n" + backupMsg +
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
                MessageBox.Show(this, "电脑本地还没有 " + selectedNp + " 的完整备份。\n（需先在右侧勾选「写入前备份」再写入时间，才会生成还原点；目录在 %LOCALAPPDATA%\\PkgStudio\\trophy_time_backup\\）", "没有备份");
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
                    result = TrpTimeWriter.Restore(host, uid, np, chosen, Log, FtpPort);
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
