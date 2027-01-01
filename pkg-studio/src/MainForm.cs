using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace PkgStudio
{
    internal class MainForm : Form
    {
        private DataGridView grid;
        private ListView outputs;
        // 右侧「输出文件」列表里每个 pkg 对应的游戏项（AdvancedForm 生成的可能没有，发送时按 null 处理）
        private readonly Dictionary<string, GameItem> outputItems = new Dictionary<string, GameItem>();
        private TextBox txtHost;
        private TextBox txtPort;
        private TextBox txtSearch;
        private TextBox txtOut;
        private CheckBox chkSendPs4;
        private Button btnSendPs4;
        private string lastBuiltPkg;
        private GameItem lastBuiltItem;
        private ToolStripStatusLabel lblStatus;
        private Button btnBuild;
        private readonly ToolTip tips = new ToolTip();

        private readonly List<GameItem> items = new List<GameItem>();
        private readonly string workRoot;

        public MainForm()
        {
            workRoot = Path.Combine(Path.GetTempPath(), "pkgstudio");
            Directory.CreateDirectory(workRoot);

            Text = "PS4 Trophy PKG Studio";
            ClientSize = new Size(1180, 700);
            MinimumSize = new Size(900, 520);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Microsoft YaHei UI", 9f);

            BuildUi();
            FormClosing += delegate { SaveSettings(); };

            // 默认输出目录（exe 同目录的 PKG）启动时就建好，第一次打包不用手建
            try { Directory.CreateDirectory(ResolveOutDir(txtOut.Text)); }
            catch (Exception ex) { Log.Write("创建默认输出目录失败: " + ex.Message); }

            // 导入缓存目录只留最近两周，避免越滚越大
            Task.Run(new Action(CleanupCache));
        }

        private void CleanupCache()
        {
            try
            {
                string root = Path.Combine(workRoot, "pkgcache");
                if (!Directory.Exists(root))
                    return;

                DateTime limit = DateTime.UtcNow.AddDays(-14);
                int removed = 0;
                foreach (string d in Directory.GetDirectories(root))
                {
                    try
                    {
                        if (Directory.GetLastWriteTimeUtc(d) < limit)
                        {
                            Directory.Delete(d, true);
                            removed++;
                        }
                    }
                    catch { }
                }
                if (removed > 0)
                    Log.Write("清理过期导入缓存 " + removed + " 个");
            }
            catch { }
        }

        private string TemplateDir
        {
            get
            {
                // 模板固定用 exe 同目录的 template，不再提供手动修改：
                // 相对路径跟着程序走，换机器/换目录都不会失效
                string def = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "template");
                if (Directory.Exists(def))
                    return def;

                return AppDomain.CurrentDomain.BaseDirectory;
            }
        }

        /// <summary>默认输出目录：exe 同目录下的 PKG（启动时就建好）。</summary>
        private static string DefaultOutDir
        {
            get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "PKG"); }
        }

        /// <summary>
        /// 把输入框里的内容变成可用的绝对路径：空 = 默认 PKG 目录；
        /// 相对路径按 exe 所在目录展开，避免用户写「PKG」时落到当前工作目录。
        /// </summary>
        private static string ResolveOutDir(string raw)
        {
            string t = (raw ?? "").Trim().Trim('"');
            if (t.Length == 0)
                t = DefaultOutDir;
            if (!Path.IsPathRooted(t))
                t = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, t);
            return t;
        }

        private string OrbisExe
        {
            get { return Path.Combine(TemplateDir, "orbis-pub-cmd.exe"); }
        }

        private int FtpPort
        {
            get { return AppSettings.ParsePort(txtPort.Text, 2121); }
        }

        private void SaveSettings()
        {
            AppSettings.LastIp = (txtHost.Text ?? "").Trim();
            AppSettings.FtpPort = (txtPort.Text ?? "").Trim();
            if (string.IsNullOrWhiteSpace(AppSettings.FtpPort)) AppSettings.FtpPort = "2121";
            AppSettings.Save();
        }

        private void BuildUi()
        {
            // ---- 顶部工具条（改成两行：普通按钮 + 可编辑的路径框） ----
            Panel bar = BuildTopBar();

            // ---- 左：游戏列表 ----
            grid = new DataGridView();
            grid.Dock = DockStyle.Fill;
            grid.AllowUserToAddRows = false;
            grid.AllowUserToDeleteRows = false;
            grid.ReadOnly = true;
            grid.RowHeadersVisible = false;
            grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            grid.MultiSelect = true;
            grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
            grid.BackgroundColor = Color.White;
            grid.BorderStyle = BorderStyle.None;
            grid.AllowDrop = true;
            grid.DragEnter += GridDragEnter;
            grid.DragDrop += GridDragDrop;

            grid.Columns.Add(MakeCol("来源", 60, 8));
            grid.Columns.Add(MakeCol("标题", 300, 40));
            grid.Columns.Add(MakeCol("Title ID", 90, 12));
            grid.Columns.Add(MakeCol("类型", 60, 8));
            grid.Columns.Add(MakeCol("状态", 220, 22));

            // 右键：编辑/上传这个游戏的奖杯解锁顺序表
            ContextMenuStrip menu = new ContextMenuStrip();
            ToolStripMenuItem miOrder = new ToolStripMenuItem("解锁顺序表（编辑，打包时写入 pkg）");
            miOrder.Click += OnEditOrder;
            menu.Items.Add(miOrder);
            grid.ContextMenuStrip = menu;

            grid.CellMouseDown += OnGridRightClick;

            Label lblLeft = new Label();
            lblLeft.Text = "  游戏列表 —— 直接把 .pkg 拖进来（支持多个），或点「导入 PKG」";
            lblLeft.Dock = DockStyle.Top;
            lblLeft.Height = 26;
            lblLeft.TextAlign = ContentAlignment.MiddleLeft;
            lblLeft.BackColor = Color.FromArgb(245, 247, 250);

            Panel searchRow = new Panel();
            searchRow.Dock = DockStyle.Top;
            searchRow.Height = 34;
            searchRow.Padding = new Padding(8, 4, 8, 4);
            searchRow.BackColor = Color.FromArgb(250, 251, 253);

            Label lblSearch = new Label
            {
                Text = "搜索",
                Dock = DockStyle.Left,
                Width = 40,
                TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = Color.FromArgb(72, 80, 92)
            };
            txtSearch = new TextBox
            {
                Dock = DockStyle.Fill,
                BorderStyle = BorderStyle.FixedSingle,
                Margin = new Padding(0, 2, 0, 2)
            };
            tips.SetToolTip(txtSearch, "按游戏名称、CUSA / Title ID、NPWR（如已识别）过滤列表");
            txtSearch.TextChanged += delegate { ApplyGridFilter(); };

            Button btnClearSearch = new Button
            {
                Text = "清除",
                Dock = DockStyle.Right,
                Width = 52,
                FlatStyle = FlatStyle.Flat,
                Margin = new Padding(6, 2, 0, 2),
                Cursor = Cursors.Hand
            };
            btnClearSearch.FlatAppearance.BorderColor = Color.FromArgb(196, 202, 212);
            btnClearSearch.Click += delegate { txtSearch.Text = ""; };

            searchRow.Controls.Add(txtSearch);
            searchRow.Controls.Add(lblSearch);
            searchRow.Controls.Add(btnClearSearch);

            Panel pnlLeft = new Panel();
            pnlLeft.Dock = DockStyle.Fill;
            pnlLeft.Controls.Add(grid);
            pnlLeft.Controls.Add(lblLeft);
            pnlLeft.Controls.Add(searchRow);

            // ---- 右：输出文件 ----
            outputs = new ListView();
            outputs.Dock = DockStyle.Fill;
            outputs.View = View.Details;
            outputs.FullRowSelect = true;
            outputs.MultiSelect = true;
            outputs.GridLines = false;
            outputs.Columns.Add("文件", 300);
            outputs.Columns.Add("大小", 80, HorizontalAlignment.Right);
            outputs.Columns.Add("时间", 90, HorizontalAlignment.Right);
            outputs.DoubleClick += delegate { OpenSelectedOutput(); };

            Label lblRight = new Label();
            lblRight.Text = "  输出文件（双击打开所在文件夹；Ctrl/Shift 可多选后点「发送到 PS4」）";
            lblRight.Dock = DockStyle.Top;
            lblRight.Height = 26;
            lblRight.TextAlign = ContentAlignment.MiddleLeft;
            lblRight.BackColor = Color.FromArgb(245, 247, 250);

            Panel pnlRight = new Panel();
            pnlRight.Dock = DockStyle.Fill;
            pnlRight.Controls.Add(outputs);
            pnlRight.Controls.Add(lblRight);

            SplitContainer split = new SplitContainer();
            split.Dock = DockStyle.Fill;
            split.Orientation = Orientation.Vertical;
            split.Panel1.Controls.Add(pnlLeft);
            split.Panel2.Controls.Add(pnlRight);
            // 构造阶段宽度未定，延后到加载后按实际宽度设置，避免不同 DPI / 屏幕尺寸下越界
            Load += delegate
            {
                int maxTotal = split.Width - split.SplitterWidth;
                if (maxTotal <= 8) return;
                split.Panel1MinSize = 0;
                split.Panel2MinSize = 0;
                int dist = Math.Max(200, Math.Min(720, maxTotal - 180));
                split.SplitterDistance = dist;
                split.Panel1MinSize = 200;
                split.Panel2MinSize = 180;
            };

            // ---- 底部状态栏 ----
            StatusStrip status = new StatusStrip();
            lblStatus = new ToolStripStatusLabel("就绪");
            lblStatus.Spring = true;
            lblStatus.TextAlign = ContentAlignment.MiddleLeft;
            status.Items.Add(lblStatus);

            Controls.Add(split);
            Controls.Add(status);
            Controls.Add(bar);

            AllowDrop = true;
            DragEnter += GridDragEnter;
            DragDrop += GridDragDrop;
        }

        /// <summary>
        /// 顶部两条：第一行放动作（导入 / 清除 / 扫描 FTP），第二行放输出目录。
        /// 原来挤在一个 ToolStrip 里，窗口一窄后面的项就掉进溢出菜单，
        /// 输出路径框点不进去也改不动，所以改成普通控件 + 真按钮。
        /// </summary>
        private Panel BuildTopBar()
        {
            Panel bar = new Panel();
            bar.Dock = DockStyle.Top;
            bar.Height = 96;
            bar.BackColor = Color.FromArgb(247, 249, 252);
            bar.Padding = new Padding(12, 10, 12, 8);

            // ---- 第一行 ----
            FlowLayoutPanel row1 = new FlowLayoutPanel();
            row1.Dock = DockStyle.Top;
            row1.Height = 36;
            row1.WrapContents = false;
            row1.AutoScroll = false;

            Button btnImport = MakeButton("导入 PKG…");
            btnImport.Click += OnImportClick;

            Button btnClear = MakeButton("清除列表");
            btnClear.Click += delegate { ClearList(); };

            Button btnFtp = MakeButton("扫描 FTP");
            btnFtp.Click += OnScanFtpClick;

            // 「修改解锁时间」（原「连接解锁」）：直连 PS4 改已解锁杯的时间（TRPTITLE/TRPTRANS/DB），
            // 不解锁新杯；解锁请先用 PKG 跳杯工具。实现细节见 TrophyEditor 注释。
            Button btnTrophyEditor = MakeButton("修改解锁时间", true);
            btnTrophyEditor.Click += delegate
            {
                SaveSettings();
                var editor = new TrophyEditor(txtHost.Text, FtpPort, BuildNpwrToCusaMap());
                editor.Show(this);
            };
            tips.SetToolTip(btnTrophyEditor, "修改已解锁奖杯的时间戳（同时写 trophy.img 与 DB；CSV / psnine 导入，支持时间偏移）");

            // 高级模式：网盘批量提取（pkg 直链 Range 直取）+ 本地压缩分块提取（7z/zip/rar 分卷、pkg 分块，不整体解压）
            Button btnAdvanced = MakeButton("高级模式");
            btnAdvanced.Click += delegate
            {
                SaveSettings();
                string outDir = ResolveOutDir(txtOut.Text);
                var adv = new AdvancedForm(TemplateDir, outDir, workRoot,
                    delegate (GameItem g)
                    {
                        Action add = delegate { AddRow(g); };
                        if (InvokeRequired) BeginInvoke(add); else add();
                    },
                    delegate (string pkg)
                    {
                        Action<string> add = AddOutput;
                        if (InvokeRequired) BeginInvoke(add, pkg); else AddOutput(pkg);
                    });
                adv.Show(this);
            };
            tips.SetToolTip(btnAdvanced, "网盘批量提取（pkg 直链按需 Range，不下载整包）与本地压缩分块提取（不整体解压直接出解锁包）");

            Label lblHost = MakeLabel("PS4 IP");
            txtHost = MakeText(string.IsNullOrWhiteSpace(AppSettings.LastIp) ? "192.168.1.10" : AppSettings.LastIp, 130);
            tips.SetToolTip(txtHost, "PS4 的 IP（会自动记住上次输入）");

            Label lblPort = MakeLabel("端口");
            txtPort = MakeText(string.IsNullOrWhiteSpace(AppSettings.FtpPort) ? "2121" : AppSettings.FtpPort, 56);
            tips.SetToolTip(txtPort, "GoldHEN FTP 端口，默认 2121（可修改并记住）");

            row1.Controls.Add(btnImport);
            row1.Controls.Add(btnClear);
            row1.Controls.Add(MakeSep());
            row1.Controls.Add(lblHost);
            row1.Controls.Add(txtHost);
            row1.Controls.Add(lblPort);
            row1.Controls.Add(txtPort);
            row1.Controls.Add(btnFtp);
            row1.Controls.Add(MakeSep());
            row1.Controls.Add(btnTrophyEditor);
            row1.Controls.Add(btnAdvanced);

            // ---- 第二行 ----
            TableLayoutPanel row2 = new TableLayoutPanel();
            row2.Dock = DockStyle.Top;
            row2.Height = 38;
            row2.ColumnCount = 6;
            row2.RowCount = 1;
            row2.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            row2.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            row2.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            row2.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            row2.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            row2.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            Label lblOut = MakeLabel("输出目录");
            txtOut = MakeText(DefaultOutDir, 10);
            txtOut.Dock = DockStyle.Fill;
            txtOut.Margin = new Padding(0, 5, 8, 0);
            tips.SetToolTip(txtOut, "生成的 pkg 放在这里，默认是 exe 同目录下的 PKG 文件夹（可改）");

            Button btnOut = MakeButton("浏览..");
            btnOut.Click += OnPickOutClick;
            tips.SetToolTip(btnOut, "选择输出文件夹");

            chkSendPs4 = new CheckBox
            {
                Text = "打包后发送到 PS4 安装",
                AutoSize = true,
                Checked = false,
                Margin = new Padding(12, 9, 8, 0),
                Cursor = Cursors.Hand
            };
            tips.SetToolTip(chkSendPs4, "生成 PKG 后立刻通过局域网发给 PS4 安装（主机需开 Remote Package Installer 端口 12800 或 GoldHEN Payload Server 9090；用上面填的 PS4 IP）");

            btnSendPs4 = MakeButton("发送到 PS4");
            btnSendPs4.Margin = new Padding(0, 4, 8, 0);
            btnSendPs4.Click += OnSendPs4Click;
            tips.SetToolTip(btnSendPs4, "把右侧「输出文件」里选中的 1 个或多个 PKG 依次发送到 PS4 安装（未选中时提示先选中）");

            btnBuild = MakeButton("生成 PKG", true);
            btnBuild.Click += OnBuildClick;

            row2.Controls.Add(lblOut, 0, 0);
            row2.Controls.Add(txtOut, 1, 0);
            row2.Controls.Add(btnOut, 2, 0);
            row2.Controls.Add(chkSendPs4, 3, 0);
            row2.Controls.Add(btnSendPs4, 4, 0);
            row2.Controls.Add(btnBuild, 5, 0);

            // Dock=Top 后加的在上，所以先加第二行
            bar.Controls.Add(row2);
            bar.Controls.Add(row1);
            return bar;
        }

        private static Button MakeButton(string text, bool primary = false)
        {
            Button b = new Button();
            b.Text = text;
            b.AutoSize = true;
            b.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            b.MinimumSize = new Size(0, 30);
            b.Padding = new Padding(14, 2, 14, 2);
            b.Margin = new Padding(0, 0, 8, 0);
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 1;
            b.UseVisualStyleBackColor = false;
            b.Cursor = Cursors.Hand;

            if (primary)
            {
                b.BackColor = Color.FromArgb(47, 111, 237);
                b.ForeColor = Color.White;
                b.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
                b.FlatAppearance.BorderColor = Color.FromArgb(36, 92, 205);
                b.FlatAppearance.MouseOverBackColor = Color.FromArgb(62, 126, 246);
                b.FlatAppearance.MouseDownBackColor = Color.FromArgb(33, 86, 194);
                b.Margin = new Padding(4, 0, 0, 0);
            }
            else
            {
                b.BackColor = Color.White;
                b.ForeColor = Color.FromArgb(32, 38, 48);
                b.FlatAppearance.BorderColor = Color.FromArgb(196, 202, 212);
                b.FlatAppearance.MouseOverBackColor = Color.FromArgb(236, 241, 249);
                b.FlatAppearance.MouseDownBackColor = Color.FromArgb(214, 224, 240);
            }

            return b;
        }

        private static Label MakeLabel(string text)
        {
            Label l = new Label();
            l.Text = text;
            l.AutoSize = true;
            l.ForeColor = Color.FromArgb(72, 80, 92);
            l.Margin = new Padding(0, 8, 7, 0);
            return l;
        }

        private static TextBox MakeText(string text, int width)
        {
            TextBox t = new TextBox();
            t.Text = text;
            t.Width = width;
            t.BorderStyle = BorderStyle.FixedSingle;
            t.Margin = new Padding(0, 5, 8, 0);
            t.Font = new Font("Microsoft YaHei UI", 9f);
            return t;
        }

        private static Panel MakeSep()
        {
            Panel p = new Panel();
            p.Width = 1;
            p.Height = 22;
            p.BackColor = Color.FromArgb(210, 216, 226);
            p.Margin = new Padding(6, 6, 14, 0);
            return p;
        }

        private void OnPickOutClick(object sender, EventArgs e)
        {
            using (FolderBrowserDialog dlg = new FolderBrowserDialog())
            {
                dlg.Description = "选择 pkg 输出目录";
                dlg.ShowNewFolderButton = true;
                string cur = ResolveOutDir(txtOut.Text);
                if (Directory.Exists(cur))
                    dlg.SelectedPath = cur;
                if (dlg.ShowDialog(this) == DialogResult.OK)
                    txtOut.Text = dlg.SelectedPath;
            }
        }

        private static DataGridViewTextBoxColumn MakeCol(string header, int width, int fill)
        {
            DataGridViewTextBoxColumn c = new DataGridViewTextBoxColumn();
            c.HeaderText = header;
            c.Width = width;
            c.FillWeight = fill;
            return c;
        }

        // ---------------- 拖拽 ----------------

        private void GridDragEnter(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
                e.Effect = DragDropEffects.Copy;
        }

        private async void GridDragDrop(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop))
                return;

            string[] paths = (string[])e.Data.GetData(DataFormats.FileDrop);
            await ImportAsync(paths);
        }

        // ---------------- 解锁顺序表 ----------------

        private void OnGridRightClick(object sender, DataGridViewCellMouseEventArgs e)
        {
            if (e.Button != MouseButtons.Right || e.RowIndex < 0)
                return;

            grid.ClearSelection();
            grid.Rows[e.RowIndex].Selected = true;
        }

        private void OnEditOrder(object sender, EventArgs e)
        {
            if (grid.SelectedRows.Count == 0)
            {
                Status("先选中一个游戏");
                return;
            }

            GameItem it = grid.SelectedRows[0].Tag as GameItem;
            if (it == null || string.IsNullOrEmpty(it.TitleId))
            {
                Status("这个条目没有 Title ID");
                return;
            }

            string dir = ResolveOutDir(txtOut.Text);
            Directory.CreateDirectory(dir);

            // 放在输出目录：打包时会自动写进 pkg 的 /app0/trophy_order.csv
            string local = Path.Combine(dir, "trophy_order_" + it.TitleId + ".csv");

            bool created = false;
            if (!File.Exists(local))
            {
                File.WriteAllText(local, OrderTemplate(it), new UTF8Encoding(false));
                created = true;
                Log.Write("已生成顺序表模板: " + local);
            }

            OpenInNotepad(local);

            if (created)
                Status("已生成顺序表，改完直接生成 PKG 就会带进包里");
            else
                Status("已打开现有顺序表（打 PKG 时会用这个文件）");
        }

        private static void OpenInNotepad(string file)
        {
            try
            {
                System.Diagnostics.Process.Start("notepad.exe", "\"" + file + "\"");
            }
            catch (Exception ex)
            {
                Log.Write("打开记事本失败: " + ex.Message);
            }
        }

        private static string OrderTemplate(GameItem it)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("# " + (it.Title ?? "") + "  " + it.TitleId + " 的奖杯解锁顺序");
            sb.AppendLine("# 一行一个：奖杯ID,延迟秒（延迟 = 解锁这个之后等多少秒做下一个）");
            sb.AppendLine("# 这个文件会被写进 pkg 的 /app0/trophy_order.csv，启动 Unlocker 就按它走。");
            sb.AppendLine("#");
            sb.AppendLine("# 全部注释掉 = 默认行为：除了白金以外全部解锁，间隔 0 秒（不再等 1 秒）。");
            sb.AppendLine("# 想自定义就去掉下面几行前面的 #，并按你的顺序填写；");
            sb.AppendLine("# 0 号是白金时不用写到这（写了也会被忽略）：其它奖杯全解锁后系统自动补发白金。");
            sb.AppendLine("#");
            sb.AppendLine("# 1,2");
            sb.AppendLine("# 2,2");
            sb.AppendLine("# 3,3");
            return sb.ToString();
        }

        // ---------------- 导入 ----------------

        private async void OnImportClick(object sender, EventArgs e)
        {
            using (OpenFileDialog dlg = new OpenFileDialog())
            {
                dlg.Title = "选择要导入的 pkg（可多选）";
                dlg.Filter = "PS4 PKG (*.pkg)|*.pkg|所有文件 (*.*)|*.*";
                dlg.Multiselect = true;
                if (dlg.ShowDialog() != DialogResult.OK)
                    return;
                await ImportAsync(dlg.FileNames);
            }
        }

        private async void OnScanFtpClick(object sender, EventArgs e)
        {
            await ScanFtpAsync();
        }

        private async void OnBuildClick(object sender, EventArgs e)
        {
            await BuildAsync();
        }

        private async Task ImportAsync(string[] paths)
        {
            List<string> pkgs = new List<string>();
            foreach (string p in paths)
            {
                if (p.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase))
                    pkgs.Add(p);
            }

            if (pkgs.Count == 0)
            {
                if (paths.Length == 1)
                    MessageBox.Show("拖进来的不是 .pkg 文件。", "导入",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            int ok = 0, notGame = 0, bad = 0;
            string singleError = null;
            string notGameTitle = null;
            List<GameItem> risky = new List<GameItem>();

            SetBusy(true, "读取 pkg…");

            foreach (string p in pkgs)
            {
                // 文件名里就有 Content ID / Title ID，先秒出一行，别让人干等
                GameItem quick = new GameItem();
                quick.Source = "PKG";
                quick.Origin = p;
                quick.TitleId = PkgName.TitleId(p) ?? "";
                quick.ContentId = PkgName.ContentId(p) ?? "";
                quick.AppVer = PkgName.AppVer(p) ?? "";
                quick.Title = PkgName.Label(p);
                quick.Kind = GameKind.Game;

                int row = AddRow(quick);
                grid.Rows[row].Cells[4].Value = "读取中…";

                Status("读取 " + Path.GetFileName(p) + " …");

                try
                {
                    // 和原版一样：Read_PKG 直接把四个文件从条目表里读出来，不解包
                    bool fast = await Task.Run(() => PkgFast.Fill(quick));

                    // 只有连条目都拿不到时才退回 orbis（正常情况下永远走不到这里）
                    if (!fast || !quick.FilesLoaded)
                    {
                        Log.Write("条目直读不完整，改用 orbis-pub-cmd 解包: " + p);
                        string path = p;
                        GameItem full = await Task.Run(() => PkgReader.FromPkg(path, TemplateDir, workRoot));

                        quick.Title = full.Title;
                        quick.TitleId = full.TitleId;
                        quick.ContentId = full.ContentId;
                        quick.Category = full.Category;
                        quick.AppVer = full.AppVer;
                        quick.Kind = full.Kind;
                        quick.Param = full.Param;
                        quick.Nptitle = full.Nptitle;
                        quick.Npbind = full.Npbind;
                        quick.Trophy = full.Trophy;
                        quick.CacheDir = full.CacheDir;
                    }

                    if (!quick.Usable)
                    {
                        notGame++;
                        notGameTitle = quick.Title;
                        Log.Write("非游戏跳过: " + quick.Title + " / " + quick.TitleId + " / CATEGORY=" + quick.Category);
                        items.Remove(quick);
                        grid.Rows.RemoveAt(row);
                        continue;
                    }

                    UpdateRow(row, quick);
                    if (quick.RegRisk > 0) risky.Add(quick);
                    ok++;
                }
                catch (Exception ex)
                {
                    bad++;
                    Log.Error("导入 " + Path.GetFileName(p), ex);
                    singleError = Path.GetFileName(p) + "\r\n\r\n" + ex.Message;
                    quick.Kind = GameKind.Unknown;
                    grid.Rows[row].Cells[4].Value = "读取失败（详见 pkgstudio.log）";
                    Status("导入失败 " + Path.GetFileName(p) + " : " + FirstLine(ex.Message));
                }
            }

            SetBusy(false, "导入完成：成功 " + ok + "，非游戏 " + notGame + "，失败 " + bad);

            // 单个拖拽给明确原因；批量只在下方报数量
            if (pkgs.Count == 1)
            {
                if (notGame == 1)
                {
                    MessageBox.Show("这不是游戏本体"
                        + (string.IsNullOrEmpty(notGameTitle) ? "" : "（" + notGameTitle + "）")
                        + "，可能是更新或 DLC，不能用来做奖杯包。",
                        "不是游戏", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                else if (bad == 1 && singleError != null)
                {
                    MessageBox.Show(singleError, "导入失败",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }

            ShowRegWarnings(risky);
        }

        private void ClearList()
        {
            if (items.Count == 0)
            {
                Status("列表已经是空的");
                return;
            }
            if (MessageBox.Show("清空游戏列表？已生成的 pkg 文件不会被删除。", "清除列表",
                    MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
                return;

            grid.Rows.Clear();
            items.Clear();
            Status("列表已清空");
        }

        private void ShowErrors(string title, List<string> errs)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("失败 " + errs.Count + " 个：");
            sb.AppendLine();

            int n = 0;
            foreach (string e in errs)
            {
                string text = e.Length > 900 ? e.Substring(0, 900) + "…" : e;
                sb.AppendLine("· " + text);
                sb.AppendLine();
                if (++n >= 5)
                {
                    sb.AppendLine("（还有 " + (errs.Count - n) + " 条，完整内容见 exe 同目录 pkgstudio.log）");
                    break;
                }
            }

            MessageBox.Show(sb.ToString(), title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        /// <summary>按游戏名称 / Title ID(CUSA) / Content ID / 已识别的 NPWR 过滤左侧列表。</summary>
        private void ApplyGridFilter()
        {
            string kw = (txtSearch.Text ?? "").Trim();
            bool filter = kw.Length > 0;
            foreach (DataGridViewRow row in grid.Rows)
            {
                GameItem it = row.Tag as GameItem;
                if (!filter || it == null)
                {
                    row.Visible = true;
                    continue;
                }
                string hay = (it.Title ?? "") + " " + (it.TitleId ?? "") + " " + (it.ContentId ?? "");
                if (it.Npbind != null)
                    hay += " " + Encoding.ASCII.GetString(it.Npbind);
                if (it.Nptitle != null)
                    hay += " " + Encoding.ASCII.GetString(it.Nptitle);
                row.Visible = hay.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0;
            }
        }

        /// <summary>从已导入的 PKG / FTP 项目里提取 NPWR → CUSA 对照，供修改解锁时间窗口按 CUSA 搜索。</summary>
        private Dictionary<string, string> BuildNpwrToCusaMap()
        {
            Dictionary<string, string> map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (GameItem it in items)
            {
                if (string.IsNullOrEmpty(it.TitleId) || it.Npbind == null) continue;
                string text = Encoding.ASCII.GetString(it.Npbind);
                foreach (System.Text.RegularExpressions.Match m in
                         System.Text.RegularExpressions.Regex.Matches(text, "NPWR[0-9]{5}_[0-9]{2}"))
                {
                    if (!map.ContainsKey(m.Value)) map[m.Value] = it.TitleId;
                }
            }
            return map;
        }

        private int AddRow(GameItem it)
        {
            items.Add(it);

            int i = grid.Rows.Add(
                it.Source,
                string.IsNullOrEmpty(it.Title) ? "(无标题)" : it.Title,
                it.TitleId,
                it.KindText,
                it.StatusText);

            DataGridViewRow row = grid.Rows[i];
            row.Tag = it;
            row.DefaultCellStyle.ForeColor = RowColor(it);
            row.Cells[4].ToolTipText = it.RegDetail ?? "";
            ApplyGridFilter();
            return i;
        }

        private void UpdateRow(int index, GameItem it)
        {
            if (index < 0 || index >= grid.Rows.Count)
                return;

            DataGridViewRow row = grid.Rows[index];
            row.Cells[0].Value = it.Source;
            row.Cells[1].Value = string.IsNullOrEmpty(it.Title) ? "(无标题)" : it.Title;
            row.Cells[2].Value = it.TitleId;
            row.Cells[3].Value = it.KindText;
            row.Cells[4].Value = it.StatusText;
            row.Tag = it;
            row.DefaultCellStyle.ForeColor = RowColor(it);
            row.Cells[4].ToolTipText = it.RegDetail ?? "";
            ApplyGridFilter();
        }

        private static Color RowColor(GameItem it)
        {
            if (!it.Usable || !string.IsNullOrEmpty(it.TrophyError)) return Color.Firebrick;
            if (it.RegRisk >= 2) return Color.DarkOrange;
            if (it.RegRisk == 1) return Color.DarkGoldenrod;
            return Color.Black;
        }

        /// <summary>导入/提取后在源头就把可能「打包装不进/注册不上奖杯」的游戏提醒出来。</summary>
        private void ShowRegWarnings(List<GameItem> risky)
        {
            if (risky == null || risky.Count == 0) return;
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("以下游戏打包后可能出现「无法注册奖杯 / RegisterContext 失败」，请先看提醒：");
            sb.AppendLine();
            int n = 0;
            bool hasBadNpbind = false;
            foreach (GameItem it in risky)
            {
                if (n >= 6)
                {
                    sb.AppendLine("……另有 " + (risky.Count - n) + " 个，详见列表橙色状态与悬停说明。");
                    break;
                }
                sb.AppendLine("· " + (it.Title ?? "") + " [" + it.TitleId + "]：" + it.RegShort);
                string detail = it.RegDetail ?? "";
                string firstLine = detail.Replace("· ", "").Replace("\r\n", "\n").Split('\n')[0];
                if (firstLine.Length > 0)
                    sb.AppendLine("  " + (firstLine.Length > 160 ? firstLine.Substring(0, 160) + "…" : firstLine));
                if (it.RegShort != null && (it.RegShort.StartsWith("npbind", StringComparison.OrdinalIgnoreCase)
                    || it.RegShort.StartsWith("label", StringComparison.OrdinalIgnoreCase)))
                    hasBadNpbind = true;
                n++;
            }
            sb.AppendLine();
            if (hasBadNpbind)
                sb.AppendLine("npbind 被清空的：这个包做不出能注册奖杯的解锁器（签名过不了主机验签），"
                    + "请换该游戏原版（未清空 npbind 的）安装包重新导入打包。");
            sb.AppendLine("多数情况：先在 PS4 上启动一次对应游戏（合集需各作都启动过），让系统生成奖杯定义，再打包/安装即可。");
            sb.AppendLine("完整说明见主列表「状态」列悬停提示，以及 pkgstudio.log。");
            MessageBox.Show(sb.ToString(), "奖杯注册提醒", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        /// <summary>
        /// 非 FTP 来源的包（本地 pkg / 压缩包 / 网盘直链）也能查主机奖杯定义是否齐全；
        /// 单奖杯集且缺定义时，弹窗确认后把包内 TRP 上传到 /user/trophy/conf/ 生成定义
        /// （实测打进包里的 TRP 会因生成 npbind 提升失败报 NP-32062-3，上传 conf 才是正解）。
        /// </summary>
        private void CheckHostTrophyDefsFor(GameItem it)
        {
            try
            {
                string host = txtHost.Text.Trim();
                if (host.Length == 0 || it == null || it.Npbind == null) return;
                if (TrophyCheck.IsClearedNpbind(it.Npbind)) return;
                if (it.HostTrophyDefsChecked) return;
                string root = "ftp://" + host + ":" + FtpPort + "/";
                FtpSource.CheckHostTrophyDefs(it, root, null);
                TrophyCheck.Analyze(it);

                if (it.HostMissingTrophyDefs != null && it.HostMissingTrophyDefs.Count > 0
                    && it.Trophy != null && TrophyCheck.IsValidTrp(it.Trophy))
                {
                    int dec, mal; bool weird;
                    List<TrophyCheck.SetInfo> sets = TrophyCheck.ParseNpBind(it.Npbind, out dec, out mal, out weird);
                    if (sets.Count == 1)
                    {
                        DialogResult r = MessageBox.Show(
                            (it.Title ?? it.TitleId) + " 的奖杯集 " + string.Join("、", it.HostMissingTrophyDefs.ToArray())
                            + " 在主机上没有定义，解锁器会注册失败（0x80551626）。\r\n\r\n"
                            + "是否把包内 TRP（" + (it.Trophy.Length / 1024) + " KB）上传到主机"
                            + " /user/trophy/conf/ 生成奖杯定义？\r\n生成后即可注册，无需先启动游戏。",
                            "生成主机奖杯定义", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                        if (r == DialogResult.Yes)
                        {
                            string err = FtpSource.UploadHostTrophyDef(host, FtpPort,
                                it.HostMissingTrophyDefs[0], it.Trophy);
                            if (err == null)
                            {
                                MessageBox.Show("已生成主机奖杯定义：" + it.HostMissingTrophyDefs[0]
                                    + "\r\n\r\n继续打包 / 安装解锁器即可注册。",
                                    "生成主机奖杯定义", MessageBoxButtons.OK, MessageBoxIcon.Information);
                                FtpSource.CheckHostTrophyDefs(it, root, null);
                                TrophyCheck.Analyze(it);
                            }
                            else
                            {
                                MessageBox.Show("上传失败：" + err, "生成主机奖杯定义",
                                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                            }
                        }
                    }
                }
            }
            catch { }
        }

        // ---------------- FTP ----------------

        private async Task ScanFtpAsync()
        {
            string host = txtHost.Text.Trim();
            if (host.Length == 0)
            {
                MessageBox.Show("先填 PS4 的 IP", "扫描 FTP", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            SaveSettings();
            int port = FtpPort;
            SetBusy(true, "扫描 FTP " + host + ":" + port + " …");
            try
            {
                string h = host;
                List<GameItem> found = await Task.Run(() => FtpSource.Scan(h, Status, port));

                int added = 0;
                foreach (GameItem it in found)
                {
                    bool dup = false;
                    foreach (GameItem old in items)
                    {
                        if (string.Equals(old.TitleId, it.TitleId, StringComparison.OrdinalIgnoreCase))
                        { dup = true; break; }
                    }
                    if (dup) continue;
                    AddRow(it);
                    added++;
                }
                SetBusy(false, "FTP 扫描完成：发现 " + found.Count + " 个，新增 " + added + " 个");
            }
            catch (Exception ex)
            {
                SetBusy(false, "FTP 扫描失败：" + FirstLine(ex.Message));
            }
        }

        // ---------------- 打包 ----------------

        private async Task BuildAsync()
        {
            List<GameItem> todo = new List<GameItem>();
            foreach (DataGridViewRow row in grid.SelectedRows)
            {
                GameItem it = row.Tag as GameItem;
                if (it != null && !todo.Contains(it))
                    todo.Add(it);
            }
            if (todo.Count == 0)
            {
                bool filtered = !string.IsNullOrWhiteSpace(txtSearch.Text);
                foreach (DataGridViewRow row in grid.Rows)
                {
                    if (filtered && !row.Visible) continue;
                    GameItem it = row.Tag as GameItem;
                    if (it != null && !todo.Contains(it))
                        todo.Add(it);
                }
            }
            if (todo.Count == 0)
            {
                MessageBox.Show("列表是空的，先导入 pkg 或扫描 FTP", "生成 PKG");
                return;
            }

            string outDir = ResolveOutDir(txtOut.Text);
            if (outDir.Length == 0)
            {
                MessageBox.Show("先设置输出路径", "生成 PKG");
                return;
            }
            try
            {
                Directory.CreateDirectory(outDir);
            }
            catch (Exception ex)
            {
                MessageBox.Show("输出目录建不出来：\r\n" + outDir + "\r\n\r\n" + ex.Message,
                    "生成 PKG", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            SetBusy(true, "开始打包…");
            int ok = 0, skip = 0, fail = 0;
            List<string> errs = new List<string>();
            List<KeyValuePair<string, GameItem>> built = new List<KeyValuePair<string, GameItem>>();

            Log.Write("==== 开始打包 ====");
            Log.Write("模板目录: " + TemplateDir);
            Log.Write("orbis: " + OrbisExe + "  存在=" + File.Exists(OrbisExe));
            Log.Write("输出目录: " + outDir);

            foreach (GameItem it in todo)
            {
                if (!it.Usable)
                {
                    skip++;
                    Status("跳过 " + it.Title + "：" + it.KindText + " 不可打包");
                    continue;
                }

                Status("打包 " + it.Title + " …");
                try
                {
                    GameItem cur = it;
                    string tpl = TemplateDir;
                    string od = outDir;
                    string wr = workRoot;

                    if (cur.Source == "FTP")
                        await Task.Run(() => FtpSource.EnsureFiles(cur, delegate (string s) { }));
                    else if (!cur.FilesLoaded)
                        await Task.Run(() => PkgReader.EnsureFiles(cur, tpl, wr, delegate (string s) { }));

                    // 源文件补齐/自检后刷新一次状态列与提醒
                    foreach (DataGridViewRow gr in grid.Rows)
                    {
                        if (ReferenceEquals(gr.Tag, cur))
                        {
                            UpdateRow(gr.Index, cur);
                            break;
                        }
                    }

                    if (cur.Source != "FTP")
                    {
                        // 本地/网盘来源也能查主机奖杯定义（缺定义时引导上传 TRP 生成）
                        CheckHostTrophyDefsFor(cur);
                        foreach (DataGridViewRow gr in grid.Rows)
                        {
                            if (ReferenceEquals(gr.Tag, cur))
                            {
                                UpdateRow(gr.Index, cur);
                                break;
                            }
                        }
                    }
                    else if (cur.Npbind != null && !cur.HostTrophyDefsChecked)
                    {
                        // FTP 源但 EnsureFiles 提前返回（文件已齐）没做 conf 检查，这里补上
                        CheckHostTrophyDefsFor(cur);
                        foreach (DataGridViewRow gr in grid.Rows)
                        {
                            if (ReferenceEquals(gr.Tag, cur))
                            {
                                UpdateRow(gr.Index, cur);
                                break;
                            }
                        }
                    }

                    if (cur.RegRisk > 0)
                        Status("打包 " + cur.Title + "（⚠ " + cur.RegShort + "）…");

                    string pkg = await Task.Run(() => PkgBuilder.Build(cur, tpl, od, wr,
                        delegate (string s) { }));

                    AddOutput(pkg, cur);
                    lastBuiltPkg = pkg;
                    lastBuiltItem = cur;
                    built.Add(new KeyValuePair<string, GameItem>(pkg, cur));
                    Log.Write("打包成功: " + pkg);
                    ok++;
                }
                catch (Exception ex)
                {
                    fail++;
                    Log.Error("打包 " + it.Title + " (" + it.TitleId + ")", ex);
                    errs.Add(it.Title + " [" + it.TitleId + "]\r\n" + ex.Message);
                    Status("打包失败 " + it.Title + " : " + FirstLine(ex.Message));
                    // 缺奖杯文件时把左侧状态改成红色提示，避免用户重复点生成还以为能成功
                    foreach (DataGridViewRow row in grid.Rows)
                    {
                        if (row.Tag == it) { UpdateRow(row.Index, it); break; }
                    }
                }
            }

            SetBusy(false, "完成：成功 " + ok + "，跳过 " + skip + "，失败 " + fail);
            if (errs.Count > 0)
                ShowErrors("打包失败", errs);

            // 勾了「打包后发送到 PS4 安装」：把这次生成的包依次发给主机
            if (chkSendPs4.Checked && built.Count > 0)
                await SendPkgsAsync(built);
        }

        // ---------------- 发送到 PS4 安装 ----------------

        private async void OnSendPs4Click(object sender, EventArgs e)
        {
            List<KeyValuePair<string, GameItem>> sel = new List<KeyValuePair<string, GameItem>>();
            foreach (ListViewItem lvi in outputs.SelectedItems)
            {
                string p = lvi.Tag as string;
                if (string.IsNullOrEmpty(p)) continue;
                if (!File.Exists(p))
                {
                    MessageBox.Show("文件不存在了：\r\n" + p, "发送到 PS4 安装",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                GameItem gi;
                outputItems.TryGetValue(p, out gi);
                sel.Add(new KeyValuePair<string, GameItem>(p, gi));
            }
            if (sel.Count == 0)
            {
                MessageBox.Show("请先在右侧「输出文件」列表里选中要发送的 PKG（按住 Ctrl 或 Shift 可多选）。",
                    "发送到 PS4 安装", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            await SendPkgsAsync(sel);
        }

        private async Task SendPkgsAsync(List<KeyValuePair<string, GameItem>> pkgs)
        {
            string host = (txtHost.Text ?? "").Trim();
            if (host.Length == 0)
            {
                MessageBox.Show("先在上面填 PS4 的 IP", "发送到 PS4 安装",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            StringBuilder sb = new StringBuilder();
            foreach (KeyValuePair<string, GameItem> kv in pkgs)
            {
                string pkg = kv.Key;
                GameItem it = kv.Value;
                Status("发送到 PS4 安装：" + Path.GetFileName(pkg) + " …");
                try
                {
                    string name = it == null ? Path.GetFileNameWithoutExtension(pkg) : it.Title;
                    string tid = it == null ? "" : it.TitleId;
                    // CONTENT_ID 必须用生成包自己的（EP3678-XDPXxxxxx_00-...）：用原游戏的 ID
                    // 会让 BGFT 按原游戏 TITLE_ID 认应用，原游戏已装时报 2289
                    // SAME_APPLICATION_ALREADY_INSTALLED（看起来就是「发送失败」）。
                    string cid = Ps4Sender.ReadPkgContentId(pkg);
                    if (string.IsNullOrEmpty(cid)) cid = it == null ? "" : it.ContentId;
                    string cat = it == null ? "gd" : it.Category;
                    byte[] icon = it == null ? null : it.Icon0;
                    string msg = await Task.Run(() => Ps4Sender.Send(host, pkg, name, tid, cid, cat, icon,
                        delegate (string line) { Log.Write("[PS4发送] " + line); }));
                    sb.AppendLine(Path.GetFileName(pkg) + "：" + msg.Split('\r')[0]);
                    Log.Write("发送到 PS4: " + pkg + " → " + msg.Replace("\r\n", " | "));
                }
                catch (Exception ex)
                {
                    sb.AppendLine(Path.GetFileName(pkg) + "：发送失败 - " + FirstLine(ex.Message));
                    Log.Write("发送到 PS4 失败: " + pkg + " → " + ex.Message);
                }
            }
            Status("发送到 PS4 完成");
            MessageBox.Show(sb.ToString()
                + "\r\nPS4 会从这台电脑下载并安装（保持本程序开着；若主机报 0x80990033，检查电脑防火墙是否放行 9898 端口）。",
                "发送到 PS4 安装", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void AddOutput(string path)
        {
            AddOutput(path, null);
        }

        private void AddOutput(string path, GameItem item)
        {
            if (item != null) outputItems[path] = item;
            FileInfo fi = new FileInfo(path);
            ListViewItem lvi = new ListViewItem(fi.Name);
            lvi.SubItems.Add((fi.Length / 1024.0 / 1024.0).ToString("0.0") + " MB");
            lvi.SubItems.Add(fi.CreationTime.ToString("HH:mm:ss"));
            lvi.Tag = path;
            for (int k = outputs.Items.Count - 1; k >= 0; k--)
            {
                if (string.Equals(outputs.Items[k].Tag as string, path, StringComparison.OrdinalIgnoreCase))
                    outputs.Items.RemoveAt(k);
            }
            outputs.Items.Insert(0, lvi);
        }

        private void OpenSelectedOutput()
        {
            if (outputs.SelectedItems.Count == 0)
                return;
            string p = outputs.SelectedItems[0].Tag as string;
            if (p != null && File.Exists(p))
                System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + p + "\"");
        }

        // ---------------- 杂项 ----------------

        private void SetBusy(bool busy, string message)
        {
            btnBuild.Enabled = !busy;
            Cursor = busy ? Cursors.WaitCursor : Cursors.Default;
            Status(message);
        }

        private void Status(string message)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action<string>(Status), message);
                return;
            }
            lblStatus.Text = "  " + message;
        }

        private static string FirstLine(string s)
        {
            if (string.IsNullOrEmpty(s))
                return "";
            int i = s.IndexOfAny(new char[] { '\r', '\n' });
            return i < 0 ? s : s.Substring(0, i);
        }
    }
}
