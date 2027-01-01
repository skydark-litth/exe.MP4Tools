using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

using FormNewUI;

namespace FixVideoTimeLine
{
    /// <summary>视频混流窗口：轨级混流（mux）与多视频合并（concat）两种模式，纯 stream copy + 时间轴重编。</summary>
    internal class MuxForm : Form
    {
        private RadioButton _modeMux, _modeConcat;
        private Label _lblModeDesc;
        private DataGridView _dgvFiles, _dgvTracks;
        private Button _btnAddFile, _btnAddDir, _btnDelFile, _btnUpFile, _btnDownFile;
        private Button _btnUpTrack, _btnDownTrack, _btnSelectAllTracks, _btnOpenOut;
        private UiText _txtTarget;
        private Button _btnBrowseTarget;
        private Label _lblContainer;
        private Button _btnStart, _btnStop;
        private CheckBox _chkKeepCache;
        private Font _boldFont;
        private Font _monoFont;
        private UiCombo _cmbProfile;
        private Label _lblProfile;
        private UiProgressBar _progress;
        private Label _lblProgress;
        private RichTextBox _txtLog;
        private Panel _logBox;

        private readonly List<MuxFileInfo> _files = new List<MuxFileInfo>();
        private readonly List<MuxTrack> _tracks = new List<MuxTrack>();
        private bool _targetManual;
        private string _lastOkTarget;   // 最近一次混流成功的目标文件（完成后「打开输出文件夹」可用）
        private bool _uiLoading;
        private bool _autoSwitchedConcat;   // 当前「多视频合并」是否由勾选 ≥2 条视频轨自动切入（取消到不足 2 条时自动切回混流）
        private bool _switchingMode;        // 程序内部切换模式（避免把自动标记误清）
        private volatile bool _running;
        private volatile bool _stopRequested;
        private Process _proc;

        public MuxForm()
        {
            Icon = AppIcon.Load();
            Text = AppConfig.MuxFeatureName + "  v" + AppConfig.AppVer;
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            ClientSize = new Size(1200, 702);
            Font = new Font("Microsoft YaHei UI", 9f);
            AllowDrop = true;
            InitializeUi();
            // 卡片式分组：子控件整体下移让出卡片内标题区（须在 UiDpi 之前，逻辑像素）
            UiTheme.SkinAllGroupsAsCards(this);
            UiDpi.Apply(this);
            // Win11 浅色外观：窗体底色 + 圆角卡片分组 + 圆角按钮/复选单选自绘 + DWM 圆角与 Mica
            UiTheme.Apply(this);
            UiTheme.MakePrimary(_btnStart);
            UiTheme.NormalizePanelBacks(this);
            UiTheme.SkinGrid(_dgvFiles);
            UiTheme.SkinGrid(_dgvTracks);
            UiTheme.SkinRecursive(this);
            LayoutRunButtons();
            DpiChanged += delegate
            {
                if (!IsDisposed && !Disposing) ApplyGridMetrics();
            };
            FormClosing += delegate(object s, FormClosingEventArgs e)
            {
                if (_running)
                {
                    MessageBox.Show(this, "任务正在执行，请先点击「停止」再关闭窗口。",
                        AppConfig.AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    e.Cancel = true;
                    return;
                }
                _stopRequested = true;
            };
            DragEnter += delegate(object s, DragEventArgs e)
            {
                if (e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy;
            };
            DragDrop += delegate(object s, DragEventArgs e)
            {
                string[] items = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (items != null && items.Length > 0) AddPaths(new List<string>(items));
            };
        }

        private static Label MakeLabel(string text, int x, int y, int w, int h, Control parent)
        {
            var l = new Label();
            l.Text = text;
            l.Location = new Point(x, y);
            l.Size = new Size(w, h);
            l.UseMnemonic = false;
            parent.Controls.Add(l);
            return l;
        }

        private static Button MakeButton(string text, int x, int y, int w, int h, Control parent)
        {
            var b = new Button();
            b.Text = text;
            b.Location = new Point(x, y);
            b.Size = new Size(w, h);
            parent.Controls.Add(b);
            return b;
        }

        private GroupBox MakeGroup(string text, int x, int y, int w, int h)
        {
            var g = new GroupBox();
            g.Text = text;
            g.Location = new Point(x, y);
            g.Size = new Size(w, h);
            Controls.Add(g);
            return g;
        }

        private void InitializeUi()
        {
            var gMode = MakeGroup("", 8, 8, 1184, 44);
            _modeMux = new RadioButton();
            _modeMux.Text = "轨级混流（mux）";
            _modeMux.Location = new Point(14, 6);
            _modeMux.Size = new Size(160, 24);
            _modeMux.Checked = true;
            _modeMux.CheckedChanged += delegate { OnModeChanged(); };
            gMode.Controls.Add(_modeMux);
            _modeConcat = new RadioButton();
            _modeConcat.Text = "多视频合并（concat）";
            _modeConcat.Location = new Point(184, 6);
            _modeConcat.Size = new Size(190, 24);
            _modeConcat.CheckedChanged += delegate { OnModeChanged(); };
            gMode.Controls.Add(_modeConcat);
            // 编码配置组（合并模式下参数不一致时使用；取「视频重编码」窗口「配置」页已保存的配置组）放在模式区右侧，平时隐藏也不留空档
            _lblProfile = MakeLabel("编码配置组：", 760, 5, 96, 26, gMode);
            _lblProfile.TextAlign = ContentAlignment.MiddleLeft;   // 与左侧说明文字一致：垂直居中
            _cmbProfile = new UiCombo();
            _cmbProfile.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbProfile.Location = new Point(860, 5);
            _cmbProfile.Size = new Size(UiTheme.ComboWidth, 26);
            _cmbProfile.DropDown += delegate { LoadProfileCombo(); };
            _cmbProfile.SelectedIndexChanged += delegate { if (!_uiLoading) { UpdateTarget(!_targetManual); UpdateButtons(); } };
            gMode.Controls.Add(_cmbProfile);
            _lblProfile.Visible = false;
            _cmbProfile.Visible = false;
            LoadProfileCombo();
            // 模式说明文字紧跟模式单选右侧（固定 384..754），两种模式文案均完整显示；右侧留给按需出现的编码配置组（760..1020）
            _lblModeDesc = MakeLabel("勾选轨道按序封装成一个文件（stream copy）", 384, 6, 370, 24, gMode);
            _lblModeDesc.TextAlign = ContentAlignment.MiddleLeft;
            _lblModeDesc.ForeColor = Color.FromArgb(0x66, 0x66, 0x66);

            var gSrc = MakeGroup("", 8, 60, 1184, 366);
            MakeLabel("文件列表（按顺序）", 14, 2, 406, 22, gSrc);
            _dgvFiles = MakeGrid(14, 28, 406, 290, gSrc);
            _dgvFiles.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            _dgvFiles.MultiSelect = true;
            _dgvFiles.AllowUserToAddRows = false;
            _dgvFiles.ReadOnly = true;
            _dgvFiles.RowHeadersVisible = false;
            AddColumn(_dgvFiles, "序号", 48);
            AddColumn(_dgvFiles, "文件名", 190);
            AddColumn(_dgvFiles, "时长", 76);
            AddColumn(_dgvFiles, "容器", 92);
            UiGrid.EnableLastColumnDrag(_dgvFiles);
            UiGrid.MarkLastColumn(_dgvFiles);
            UiGrid.EnableLastColumnFit(_dgvFiles, 60);
            // 文件列表与轨道列表按钮行统一下端对齐（两表底边同为 318，按钮 y=326 高 32，底部 358 与卡片底 12 留白）
            _btnAddFile = MakeButton("添加文件…", 14, 326, 92, 32, gSrc);
            _btnAddFile.Click += delegate { OnPickFiles(); };
            _btnAddDir = MakeButton("添加文件夹…", 112, 326, 104, 32, gSrc);
            _btnAddDir.Click += delegate { OnPickDir(); };
            _btnDelFile = MakeButton("删除选中", 222, 326, 84, 32, gSrc);
            _btnDelFile.Click += delegate { OnDeleteFiles(); };
            _btnUpFile = MakeButton("上移", 312, 326, 50, 32, gSrc);
            _btnUpFile.Click += delegate { OnMoveFile(-1); };
            _btnDownFile = MakeButton("下移", 368, 326, 50, 32, gSrc);
            _btnDownFile.Click += delegate { OnMoveFile(1); };
            MakeLabel("轨道列表（勾选输出轨，上下移决定输出轨顺序）", 432, 2, 738, 22, gSrc);
            _dgvTracks = MakeGrid(432, 26, 738, 292, gSrc);
            _dgvTracks.AllowUserToAddRows = false;
            _dgvTracks.ReadOnly = true;
            _dgvTracks.RowHeadersVisible = false;
            _dgvTracks.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            AddCheckColumn(_dgvTracks, "输出", 48);
            AddColumn(_dgvTracks, "来源文件", 150);
            AddColumn(_dgvTracks, "轨道说明", 540);
            UiGrid.EnableLastColumnDrag(_dgvTracks);
            UiGrid.MarkLastColumn(_dgvTracks);
            UiGrid.EnableLastColumnFit(_dgvTracks, 120);
            // 选择变化即时刷新按钮状态（删除选中/上移/下移/全选的禁用逻辑依赖当前选中集合）
            _dgvFiles.SelectionChanged += delegate { if (_uiLoading || _btnStart == null) return; UpdateButtons(); };
            _dgvTracks.SelectionChanged += delegate { if (_uiLoading || _btnStart == null) return; UpdateButtons(); };
            // 文件列表与轨道列表之间的灰色细分隔线（两表间隙 420..432，线居中于 x=426，纵跨列表与按钮行 26..358）
            var listSep = new Panel();
            listSep.Location = new Point(426, 26);
            listSep.Size = new Size(1, 332);
            listSep.BackColor = UiTheme.Divider;
            gSrc.Controls.Add(listSep);
            _dgvTracks.CellClick += delegate(object s, DataGridViewCellEventArgs e)
            {
                if (_uiLoading || _running || e.RowIndex < 0 || e.ColumnIndex != 0) return;
                bool next = !Convert.ToBoolean(_dgvTracks.Rows[e.RowIndex].Cells[0].Value);
                _dgvTracks.Rows[e.RowIndex].Cells[0].Value = next;
                if (e.RowIndex < _tracks.Count) _tracks[e.RowIndex].Selected = next;
                if (next && IsMuxMode && SelectedVideoTrackCount() >= 2)
                {
                    // 勾选两条及以上视频轨时自动切换为多视频合并（concat）
                    _autoSwitchedConcat = true;
                    _switchingMode = true;
                    try { _modeConcat.Checked = true; }
                    finally { _switchingMode = false; }
                    AppendLog(Color.FromArgb(0xB0, 0x50, 0x00),
                        "已勾选 " + SelectedVideoTrackCount() + " 条视频轨，自动切换为「多视频合并（concat）」");
                    return;
                }
                if (!next && !IsMuxMode && _autoSwitchedConcat && SelectedVideoTrackCount() < 2)
                {
                    // 自动切入合并后，取消勾选到不足 2 条视频轨时自动切回轨级混流
                    _autoSwitchedConcat = false;
                    _switchingMode = true;
                    try { _modeMux.Checked = true; }
                    finally { _switchingMode = false; }
                    AppendLog(Color.FromArgb(0xB0, 0x50, 0x00),
                        "已取消勾选，选中视频轨不足 2 条，自动切回「轨级混流（mux）」");
                    return;
                }
                UpdateTarget(false);
            };
            // 轨道列表按钮组右对齐到列表右缘（432+738=1170）：全选、上移、下移
            _btnSelectAllTracks = MakeButton("全选", 1008, 326, 50, 32, gSrc);
            _btnSelectAllTracks.Click += delegate { OnSelectAllTracks(); };
            _btnUpTrack = MakeButton("上移", 1064, 326, 50, 32, gSrc);
            _btnUpTrack.Click += delegate { OnMoveTrack(-1); };
            _btnDownTrack = MakeButton("下移", 1120, 326, 50, 32, gSrc);
            _btnDownTrack.Click += delegate { OnMoveTrack(1); };
            // 容器说明文字：右缘贴到「全选」按钮左侧（1002），与按钮行同行
            _lblContainer = MakeLabel("", 432, 332, 570, 22, gSrc);
            _lblContainer.TextAlign = ContentAlignment.MiddleRight;
            _lblContainer.ForeColor = Color.FromArgb(0x66, 0x66, 0x66);

            var gOut = MakeGroup("", 8, 434, 1184, 54);
            MakeLabel("目标文件：", 14, 19, 76, 24, gOut).TextAlign = ContentAlignment.MiddleLeft;
            _txtTarget = new UiText();
            _txtTarget.Location = new Point(94, 18);
            _txtTarget.Size = new Size(986, 26);
            gOut.Controls.Add(_txtTarget);
            _txtTarget.TextChanged += delegate { if (!_uiLoading) _targetManual = true; };
            _btnBrowseTarget = MakeButton("浏览…", 1090, 16, 80, 30, gOut);
            _btnBrowseTarget.Click += delegate { OnBrowseTarget(); };

            var gRun = MakeGroup("", 8, 496, 1184, 198);
            // 操作按钮统一风格：按钮靠右集中、主操作加粗（与重编码窗口操作条一致）
            _boldFont = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
            _btnStart = MakeButton("开始混流", 14, 6, 110, 34, gRun);
            _btnStart.Font = _boldFont;
            _btnStart.Click += delegate { OnStart(); };
            _btnStop = MakeButton("停止", 14, 6, 110, 34, gRun);
            _btnStop.Click += delegate { _stopRequested = true; };
            _btnStop.Enabled = false;
            // 打开输出文件夹：最右；混流全部完成后才可用（与截取/分离窗一致）
            _btnOpenOut = MakeButton("打开输出文件夹", 14, 6, 124, 34, gRun);
            _btnOpenOut.Enabled = false;
            _btnOpenOut.Click += delegate { OnOpenOutFolder(); };
            // 合并重编码失败/停止时保留已完成分段，重试时可复用（默认勾选）
            _chkKeepCache = new CheckBox();
            _chkKeepCache.Text = "失败后保留已完成分段以便重试";
            _chkKeepCache.Location = new Point(14, 12);
            _chkKeepCache.Size = new Size(360, 26);
            _chkKeepCache.Checked = true;
            gRun.Controls.Add(_chkKeepCache);
            gRun.Resize += delegate { LayoutRunButtons(); };
            LayoutRunButtons();
            _progress = new UiProgressBar();
            _progress.Location = new Point(14, 48);
            _progress.Size = new Size(1156, 26);
            _progress.Minimum = 0;
            _progress.Maximum = 100;
            gRun.Controls.Add(_progress);
            // 进度条统一风格：文字绘制在条形内部（与修复/重编码/截取一致），百分比另在下方状态行展示
            _monoFont = new Font("Consolas", 9f);
            _progress.TextFont = Font;
            _progress.SetText("总进度：0%", null);
            // 日志区（含状态行）：状态文字放进圆角框内顶部，框外不再有游离文字
            _logBox = new Panel();
            _logBox.Location = new Point(14, 80);
            _logBox.Size = new Size(1156, 102);
            _logBox.BackColor = Color.White;
            gRun.Controls.Add(_logBox);
            UiTheme.MakeInputBox(_logBox);

            _lblProgress = MakeLabel("就绪", 10, 4, 1136, 18, _logBox);
            _lblProgress.ForeColor = Color.FromArgb(0x55, 0x55, 0x55);
            _lblProgress.TextAlign = ContentAlignment.MiddleLeft;
            _lblProgress.AutoEllipsis = true;
            _lblProgress.BackColor = Color.White;

            _txtLog = new RichTextBox();
            _txtLog.Location = new Point(2, 24);
            _txtLog.Size = new Size(_logBox.Width - 4, _logBox.Height - 26);
            _txtLog.ReadOnly = true;
            _txtLog.BackColor = Color.White;
            _txtLog.BorderStyle = BorderStyle.None;
            _txtLog.Font = new Font("Microsoft YaHei UI", 9f);   // 工作日志区字体全程序统一（与重编码页一致）
            _txtLog.ScrollBars = RichTextBoxScrollBars.Vertical;
            _txtLog.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            _logBox.Controls.Add(_txtLog);

            UpdateModeUi();
            UpdateButtons();
        }

        /// <summary>执行区按钮靠右排列：打开输出文件夹 ← 停止 ← 开始混流（按组内当前客户区宽度右对齐，右端留 14 逻辑像素边距）。</summary>
        private void LayoutRunButtons()
        {
            if (_btnStart == null || _btnStop == null || _btnOpenOut == null) return;
            Control g = _btnStart.Parent;
            if (g == null) return;
            int pad = g.LogicalToDeviceUnits(14);
            int gap = g.LogicalToDeviceUnits(10);
            int right = g.ClientSize.Width - pad;
            int y = _btnStart.Top;
            _btnOpenOut.Location = new Point(right - _btnOpenOut.Width, y);
            _btnStop.Location = new Point(_btnOpenOut.Left - gap - _btnStop.Width, y);
            _btnStart.Location = new Point(_btnStop.Left - gap - _btnStart.Width, y);
        }

        private static DataGridView MakeGrid(int x, int y, int w, int h, Control parent)
        {
            var g = new DataGridView();
            g.Location = new Point(x, y);
            g.Size = new Size(w, h);
            g.BackgroundColor = Color.White;
            g.BorderStyle = BorderStyle.FixedSingle;
            g.EnableHeadersVisualStyles = false;
            g.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
            g.ColumnHeadersHeight = g.LogicalToDeviceUnits(26);
            g.RowHeadersVisible = false;
            g.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.None;
            g.RowTemplate.Height = g.LogicalToDeviceUnits(24);
            g.AllowUserToResizeColumns = true;   // 列标题可横向拖动改变列宽
            parent.Controls.Add(g);
            return g;
        }

        private static void AddColumn(DataGridView g, string name, int width)
        {
            var c = new DataGridViewTextBoxColumn();
            c.HeaderText = name;
            c.Name = name;
            c.Tag = width;
            c.Width = g.LogicalToDeviceUnits(width);
            c.ReadOnly = true;
            g.Columns.Add(c);
        }

        private static void AddCheckColumn(DataGridView g, string name, int width)
        {
            var c = new DataGridViewCheckBoxColumn();
            c.HeaderText = name;
            c.Name = name;
            c.Tag = width;
            c.Width = g.LogicalToDeviceUnits(width);
            c.ReadOnly = false;
            g.Columns.Add(c);
        }

        /// <summary>跨屏 DPI 变化后按逻辑列宽/行高重新换算网格尺寸。</summary>
        private void ApplyGridMetrics()
        {
            DataGridView[] grids = new DataGridView[] { _dgvFiles, _dgvTracks };
            for (int i = 0; i < grids.Length; i++)
            {
                DataGridView g = grids[i];
                if (g == null) continue;
                g.ColumnHeadersHeight = g.LogicalToDeviceUnits(32);
                g.RowTemplate.Height = g.LogicalToDeviceUnits(28);
                for (int j = 0; j < g.Columns.Count; j++)
                {
                    object tag = g.Columns[j].Tag;
                    if (tag is int) g.Columns[j].Width = g.LogicalToDeviceUnits((int)tag);
                }
                UiGrid.FitLastColumn(g, i == 0 ? 60 : 120);
            }
        }

        private bool IsMuxMode { get { return _modeMux.Checked; } }

        private void OnModeChanged()
        {
            if (_lblModeDesc == null || _dgvTracks == null || _txtTarget == null) return;
            // 用户手动切换模式时清除「自动切入合并」标记
            if (!_switchingMode) _autoSwitchedConcat = false;
            _lblModeDesc.Text = IsMuxMode
                ? "勾选轨道按序封装成一个文件（stream copy）"
                : "按文件顺序拼接；参数不一致时按配置组重编码后合并";
            if (!IsMuxMode && !_switchingMode) AutoSelectAllTracks();
            UpdateModeUi();
            UpdateTarget(true);
            UpdateButtons();
        }

        /// <summary>合并模式下参数不一致时是否需要重编码：多文件且预检有差异。</summary>
        private bool NeedConcatReencode()
        {
            if (IsMuxMode || _files.Count < 2) return false;
            return MuxPlanner.CheckConcatCompatibility(_files).Count > 0;
        }

        /// <summary>读取 encode_config.xml 中已保存的编码配置组名称到下拉框（不修改配置文件）。</summary>
        private void LoadProfileCombo()
        {
            if (_cmbProfile == null) return;
            try
            {
                EncodeConfigStore store = EncodeConfigStore.Load(Path.Combine(AppConfig.Root, AppConfig.EncodeConfigFile));
                _uiLoading = true;
                try
                {
                    string cur = Convert.ToString(_cmbProfile.SelectedItem);
                    if (string.IsNullOrEmpty(cur)) cur = store.CurrentProfile;
                    _cmbProfile.Items.Clear();
                    for (int i = 0; i < store.Profiles.Count; i++) _cmbProfile.Items.Add(store.Profiles[i].Name);
                    if (_cmbProfile.Items.Count > 0)
                    {
                        int idx = 0;
                        for (int i = 0; i < _cmbProfile.Items.Count; i++)
                            if (string.Equals(Convert.ToString(_cmbProfile.Items[i]), cur, StringComparison.Ordinal)) { idx = i; break; }
                        _cmbProfile.SelectedIndex = idx;
                    }
                }
                finally { _uiLoading = false; }
            }
            catch { }
        }

        private void UpdateProfileUi()
        {
            if (_lblProfile == null || _cmbProfile == null) return;
            // 多视频合并模式下配置组恒显示（供用户随时选择；参数一致时仅作预选，不参与无损合并）
            bool show = !IsMuxMode;
            _lblProfile.Visible = show;
            _cmbProfile.Visible = show;
            if (_chkKeepCache != null) _chkKeepCache.Visible = show && NeedConcatReencode();
            if (show && _cmbProfile.Items.Count == 0) LoadProfileCombo();
        }

        private void UpdateModeUi()
        {
            // 两个列表的上移/下移在两种模式下都可用（由 UpdateButtons 按选中状态与越界情况启用）
            UpdateProfileUi();
        }

        private EncodeProfile SelectedProfile()
        {
            string name = Convert.ToString(_cmbProfile.SelectedItem);
            if (string.IsNullOrEmpty(name)) return null;
            EncodeConfigStore store = EncodeConfigStore.Load(Path.Combine(AppConfig.Root, AppConfig.EncodeConfigFile));
            return store.Find(name);
        }

        private void UpdateButtons()
        {
            bool busy = _running;
            _btnStart.Enabled = !busy && _files.Count > 0;
            _btnStop.Enabled = busy;
            _btnAddFile.Enabled = !busy;
            _btnAddDir.Enabled = !busy;
            _btnDelFile.Enabled = !busy && _dgvFiles.SelectedRows.Count > 0;
            // 上移/下移按选中集合计算：只要存在「可移动的选中行」（未压边界）即启用，支持多选
            bool[] selF = SelectionMap(_dgvFiles, _files.Count);
            _btnUpFile.Enabled = !busy && CanShift(selF, -1);
            _btnDownFile.Enabled = !busy && CanShift(selF, 1);
            bool[] selT = SelectionMap(_dgvTracks, _tracks.Count);
            _btnUpTrack.Enabled = !busy && CanShift(selT, -1);
            _btnDownTrack.Enabled = !busy && CanShift(selT, 1);
            _btnSelectAllTracks.Enabled = !busy && _tracks.Count > 0;
            _btnBrowseTarget.Enabled = !busy;
            _btnOpenOut.Enabled = !busy && !string.IsNullOrEmpty(_lastOkTarget);
            _txtTarget.ReadOnly = busy;
            _modeMux.Enabled = !busy;
            _modeConcat.Enabled = !busy;
            _dgvTracks.Enabled = !busy;
            if (_chkKeepCache != null) _chkKeepCache.Enabled = !busy;
        }

        private void SetProgressValue(int pct)
        {
            int p = Math.Min(100, Math.Max(0, pct));
            try { _progress.Value = p; } catch { }
            _progress.SetText("总进度：" + p.ToString(CultureInfo.InvariantCulture) + "%", null);
            if (_lblProgress != null) _lblProgress.Text = _progressNote + " " + p.ToString(CultureInfo.InvariantCulture) + "%";
        }

        private volatile string _progressNote = "";

        private void AppendLog(Color c, string text)
        {
            Log.Ui(c, text);
            if (_txtLog == null || IsDisposed || Disposing) return;
            try
            {
                _txtLog.SelectionStart = _txtLog.TextLength;
                _txtLog.SelectionColor = c;
                _txtLog.AppendText(DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "  " + text + "\r\n");
                _txtLog.ScrollToCaret();
            }
            catch { }
        }

        private void Post(Action a)
        {
            if (a == null || IsDisposed || Disposing || !IsHandleCreated) return;
            try { BeginInvoke(a); } catch { }
        }

        private void OnPickFiles()
        {
            var dlg = new OpenFileDialog();
            dlg.Multiselect = true;
            dlg.Title = "选择视频 / 音频 / 字幕文件";
            var exts = new List<string>();
            for (int i = 0; i < AppConfig.VideoExt.Length; i++) exts.Add("*" + AppConfig.VideoExt[i]);
            string[] extra = new string[] { "*.mp3", "*.wav", "*.flac", "*.m4a", "*.aac", "*.ogg", "*.opus",
                "*.srt", "*.ass", "*.ssa", "*.vtt", "*.mks" };
            for (int i = 0; i < extra.Length; i++) exts.Add(extra[i]);
            dlg.Filter = "媒体文件|" + string.Join(";", exts.ToArray()) + "|所有文件|*.*";
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            AddPaths(new List<string>(dlg.FileNames));
        }

        private void OnPickDir()
        {
            string dir = NativeDialog.PickFolder("选择包含媒体文件的文件夹", null, Handle);
            if (string.IsNullOrEmpty(dir)) return;
            try
            {
                string[] items = Directory.GetFiles(dir, "*", SearchOption.TopDirectoryOnly);
                AddPaths(new List<string>(items));
            }
            catch { }
        }

        private void AddPaths(List<string> paths)
        {
            if (_running) return;
            var added = new List<string>();
            for (int i = 0; i < paths.Count; i++)
            {
                string p = paths[i];
                if (string.IsNullOrEmpty(p) || !File.Exists(p)) continue;
                bool dup = false;
                for (int j = 0; j < _files.Count; j++)
                    if (string.Equals(_files[j].Path, p, StringComparison.OrdinalIgnoreCase)) { dup = true; break; }
                if (!dup)
                {
                    dup = false;
                    for (int j = 0; j < added.Count; j++)
                        if (string.Equals(added[j], p, StringComparison.OrdinalIgnoreCase)) { dup = true; break; }
                }
                if (!dup) added.Add(p);
            }
            if (added.Count == 0) return;
            AppendLog(Color.FromArgb(0x1B, 0x4F, 0x8A), "正在探测 " + added.Count + " 个文件的轨道…");
            var th = new Thread(delegate()
            {
                string ff = FfmpegManager.Find();
                string probe = "";
                if (!string.IsNullOrEmpty(ff))
                {
                    string d = Path.GetDirectoryName(ff);
                    if (!string.IsNullOrEmpty(d)) probe = Path.Combine(d, "ffprobe.exe");
                }
                var results = new List<MuxFileInfo>();
                for (int i = 0; i < added.Count; i++)
                {
                    MuxFileInfo info = ProbeOne(probe, ff, added[i]);
                    if (info != null) results.Add(info);
                }
                Post(delegate { OnProbed(results); });
            });
            th.IsBackground = true;
            th.Start();
        }

        private static MuxFileInfo ProbeOne(string ffprobe, string ffmpeg, string path)
        {
            if (!string.IsNullOrEmpty(ffprobe) && File.Exists(ffprobe))
            {
                try
                {
                    string text = RunRead(ffprobe, "-v error -print_format json -show_format -show_streams " + FixEngine.QuoteArg(path));
                    MuxFileInfo info = MuxPlanner.ParseProbeJson(text);
                    if (info != null)
                    {
                        info.Path = path;
                        if (info.Tracks.Count > 0) return info;
                    }
                }
                catch { }
            }
            if (!string.IsNullOrEmpty(ffmpeg) && File.Exists(ffmpeg))
            {
                try
                {
                    string text = RunRead(ffmpeg, "-hide_banner -i " + FixEngine.QuoteArg(path));
                    if (!string.IsNullOrEmpty(text)) return ParseFfmpegText(text, path);
                }
                catch { }
            }
            return null;
        }

        private static string RunRead(string exe, string args)
        {
            var psi = new ProcessStartInfo();
            psi.FileName = exe;
            psi.Arguments = args;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;
            using (var p = Process.Start(psi))
            {
                string output = p.StandardOutput.ReadToEnd();
                string error = p.StandardError.ReadToEnd();
                p.WaitForExit(30000);
                return !string.IsNullOrEmpty(output) ? output : error;
            }
        }

        /// <summary>无 ffprobe 时用 ffmpeg -i 文本兜底解析轨道（保留全局流顺序）。</summary>
        private static MuxFileInfo ParseFfmpegText(string text, string path)
        {
            var info = new MuxFileInfo();
            info.Path = path;
            string[] lines = text.Replace("\r", "").Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string ln = lines[i].Trim();
                Match dm = Regex.Match(ln, @"Duration:\s*(\d+):(\d+):([\d.]+)");
                if (dm.Success && info.DurationSeconds <= 0)
                {
                    double h = double.Parse(dm.Groups[1].Value, CultureInfo.InvariantCulture);
                    double m = double.Parse(dm.Groups[2].Value, CultureInfo.InvariantCulture);
                    double s = double.Parse(dm.Groups[3].Value, CultureInfo.InvariantCulture);
                    info.DurationSeconds = h * 3600 + m * 60 + s;
                }
                Match sm = Regex.Match(ln, @"^\s*Stream #\d+:(\d+)(?:\[[^\]]*\])?([^:]*):\s*([A-Za-z0-9_]+)");
                if (!sm.Success) continue;
                var t = new MuxTrack();
                t.StreamIndex = int.Parse(sm.Groups[1].Value, CultureInfo.InvariantCulture);
                t.Kind = sm.Groups[2].Value.Trim().ToLowerInvariant();
                if (t.Kind.StartsWith("v")) t.Kind = "video";
                else if (t.Kind.StartsWith("a")) t.Kind = "audio";
                else if (t.Kind.StartsWith("s")) t.Kind = "subtitle";
                else continue;
                t.Codec = sm.Groups[3].Value.ToLowerInvariant();
                Match vm = Regex.Match(ln, @"(\d{2,5})x(\d{2,5})");
                if (vm.Success)
                {
                    t.Width = int.Parse(vm.Groups[1].Value, CultureInfo.InvariantCulture);
                    t.Height = int.Parse(vm.Groups[2].Value, CultureInfo.InvariantCulture);
                }
                Match am = Regex.Match(ln, @"(\d+)\s*Hz");
                if (am.Success) t.SampleRate = int.Parse(am.Groups[1].Value, CultureInfo.InvariantCulture);
                Match cm = Regex.Match(ln, @"(\d+)\s*channels");
                if (cm.Success) t.Channels = int.Parse(cm.Groups[1].Value, CultureInfo.InvariantCulture);
                info.Tracks.Add(t);
            }
            return info.Tracks.Count > 0 ? info : null;
        }

        private void OnProbed(List<MuxFileInfo> results)
        {
            if (IsDisposed || Disposing) return;
            for (int i = 0; i < results.Count; i++) _files.Add(results[i]);
            RebuildTracks();
            RefreshGrids();
            UpdateTarget(!_targetManual);
            UpdateButtons();
            if (results.Count > 0)
                AppendLog(Color.FromArgb(0x0F, 0x6E, 0x56), "已载入 " + results.Count + " 个文件，共 " + _tracks.Count + " 条轨道。");
            for (int i = 0; i < results.Count; i++)
                if (results[i].Tracks.Count == 0)
                    AppendLog(Color.FromArgb(0xC0, 0x30, 0x30), "未读到轨道：" + Path.GetFileName(results[i].Path));
        }

        private void RebuildTracks()
        {
            _tracks.Clear();
            for (int i = 0; i < _files.Count; i++)
            {
                _files[i].Path = _files[i].Path;
                for (int j = 0; j < _files[i].Tracks.Count; j++)
                {
                    MuxTrack t = _files[i].Tracks[j];
                    t.FilePath = _files[i].Path;
                    t.FileIndex = i;
                    // 默认勾选：首个视频源的视频轨与首个音频源的一条音频轨
                    t.Selected = (t.Kind == "video" && i == FirstVideoFileIndex())
                        || (t.Kind == "audio" && j == FirstAudioTrackIndex(_files[i]));
                    _tracks.Add(t);
                }
            }
        }

        private int FirstVideoFileIndex()
        {
            for (int i = 0; i < _files.Count; i++)
                if (_files[i].FirstVideo() != null) return i;
            return 0;
        }

        private int FirstAudioTrackIndex(MuxFileInfo info)
        {
            for (int j = 0; j < info.Tracks.Count; j++)
                if (info.Tracks[j].Kind == "audio") return j;
            return -1;
        }

        private void RefreshGrids()
        {
            _uiLoading = true;
            try
            {
                _dgvFiles.Rows.Clear();
                for (int i = 0; i < _files.Count; i++)
                {
                    MuxFileInfo f = _files[i];
                    _dgvFiles.Rows.Add(new string[]
                    {
                        (i + 1).ToString(CultureInfo.InvariantCulture),
                        Path.GetFileName(f.Path),
                        FormatTime(f.DurationSeconds),
                        f.FormatName
                    });
                }
                _dgvTracks.Rows.Clear();
                for (int i = 0; i < _tracks.Count; i++)
                {
                    MuxTrack t = _tracks[i];
                    _dgvTracks.Rows.Add(new object[]
                    {
                        t.Selected,
                        Path.GetFileName(t.FilePath),
                        t.Describe()
                    });
                }
            }
            finally { _uiLoading = false; }
        }

        private static string FormatTime(double sec)
        {
            if (sec <= 0) return "--:--:--";
            int s = (int)Math.Round(sec);
            return (s / 3600).ToString("00", CultureInfo.InvariantCulture) + ":"
                + ((s / 60) % 60).ToString("00", CultureInfo.InvariantCulture) + ":"
                + (s % 60).ToString("00", CultureInfo.InvariantCulture);
        }

        private void OnDeleteFiles()
        {
            if (_running || _dgvFiles.SelectedRows.Count == 0) return;
            var remove = new List<int>();
            for (int i = 0; i < _dgvFiles.SelectedRows.Count; i++) remove.Add(_dgvFiles.SelectedRows[i].Index);
            remove.Sort();
            for (int i = remove.Count - 1; i >= 0; i--) _files.RemoveAt(remove[i]);
            RebuildTracks();
            RefreshGrids();
            UpdateTarget(!_targetManual);
            UpdateButtons();
        }

        /// <summary>打开最近一次混流成功的目标文件所在文件夹（不存在时日志提示）。</summary>
        private void OnOpenOutFolder()
        {
            string dir = "";
            try
            {
                string t = _lastOkTarget;
                if (!string.IsNullOrEmpty(t)) dir = Path.GetDirectoryName(t) ?? "";
            }
            catch { }
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            {
                AppendLog(Color.FromArgb(0xB0, 0x50, 0x00), "输出文件夹不存在" + (dir.Length > 0 ? "：" + dir : ""));
                return;
            }
            try { System.Diagnostics.Process.Start("explorer.exe", "\"" + dir + "\""); } catch { }
        }

        /// <summary>浏览指定输出文件的位置与文件名（SaveFileDialog，确认后写回目标框）。</summary>
        private void OnBrowseTarget()
        {
            using (var dlg = new SaveFileDialog())
            {
                dlg.Title = "指定输出文件";
                dlg.OverwritePrompt = false;
                dlg.Filter = "MP4 视频|*.mp4|MKV 视频|*.mkv|所有文件|*.*";
                string cur = _txtTarget.Text.Trim();
                try
                {
                    if (cur.Length > 0)
                    {
                        dlg.FileName = Path.GetFileName(cur);
                        string d = Path.GetDirectoryName(cur);
                        if (Directory.Exists(d)) dlg.InitialDirectory = d;
                    }
                }
                catch { }
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                _uiLoading = true;
                try { _txtTarget.Text = dlg.FileName; }
                finally { _uiLoading = false; }
                _targetManual = true;
                UpdateTarget(false);
                UpdateButtons();
            }
        }

        private static bool[] SelectionMap(DataGridView g, int count)
        {
            bool[] sel = new bool[count];
            for (int i = 0; i < g.SelectedRows.Count; i++)
            {
                int idx = g.SelectedRows[i].Index;
                if (idx >= 0 && idx < count) sel[idx] = true;
            }
            return sel;
        }

        /// <summary>是否存在可移动的选中行：上移需有选中行且其上一行未被选中（下移对称）。</summary>
        private static bool CanShift(bool[] sel, int delta)
        {
            int n = sel.Length;
            if (delta < 0) { for (int i = 1; i < n; i++) if (sel[i] && !sel[i - 1]) return true; }
            else { for (int i = n - 2; i >= 0; i--) if (sel[i] && !sel[i + 1]) return true; }
            return false;
        }

        /// <summary>把选中行整体上移/下移一位（同为选中的相邻行视为一个块）；无可移动返回 null。</summary>
        private static List<T> ShiftSelected<T>(List<T> list, bool[] sel, int delta) where T : class
        {
            if (!CanShift(sel, delta)) return null;
            int n = list.Count;
            var moved = new List<T>();
            if (delta < 0)
            {
                for (int i = 0; i < n; i++)
                {
                    if (sel[i] && i > 0 && !sel[i - 1])
                    {
                        T tmp = list[i]; list[i] = list[i - 1]; list[i - 1] = tmp;
                        moved.Add(list[i - 1]);
                    }
                }
            }
            else
            {
                for (int i = n - 1; i >= 0; i--)
                {
                    if (sel[i] && i < n - 1 && !sel[i + 1])
                    {
                        T tmp = list[i]; list[i] = list[i + 1]; list[i + 1] = tmp;
                        moved.Add(list[i + 1]);   // 交换后 list[i+1] 才是「向下移动的选中项」，选中应跟随它
                    }
                }
            }
            return moved;
        }

        private static void ReselectRows<T>(DataGridView g, List<T> list, List<T> items) where T : class
        {
            g.ClearSelection();
            for (int i = 0; i < items.Count; i++)
            {
                int idx = list.IndexOf(items[i]);
                if (idx >= 0 && idx < g.Rows.Count) g.Rows[idx].Selected = true;
            }
        }

        /// <summary>全选：勾选轨道列表的全部行（输出列全部置为勾选）。</summary>
        private void OnSelectAllTracks()
        {
            if (_running || _tracks.Count == 0) return;
            for (int i = 0; i < _tracks.Count; i++)
            {
                _tracks[i].Selected = true;
                if (i < _dgvTracks.Rows.Count) _dgvTracks.Rows[i].Cells[0].Value = true;
            }
            AppendLog(Color.FromArgb(0x1F, 0x6F, 0x3F),
                "已勾选全部 " + _tracks.Count.ToString(CultureInfo.InvariantCulture) + " 条轨道");
            UpdateTarget(false);
            UpdateButtons();
        }

        /// <summary>切换到多视频合并时默认勾选全部轨道（合并输出按文件顺序，与轨道勾选无关）。</summary>
        private void AutoSelectAllTracks()
        {
            if (_tracks.Count == 0) return;
            bool changed = false;
            for (int i = 0; i < _tracks.Count; i++)
                if (!_tracks[i].Selected) { changed = true; break; }
            if (!changed) return;
            for (int i = 0; i < _tracks.Count; i++)
            {
                _tracks[i].Selected = true;
                if (i < _dgvTracks.Rows.Count) _dgvTracks.Rows[i].Cells[0].Value = true;
            }
            AppendLog(Color.FromArgb(0xB0, 0x50, 0x00),
                "已默认勾选全部 " + _tracks.Count.ToString(CultureInfo.InvariantCulture) + " 条轨道（多视频合并）");
        }

        private void OnMoveFile(int delta)
        {
            if (_running || delta == 0 || _files.Count == 0) return;
            bool[] sel = SelectionMap(_dgvFiles, _files.Count);
            List<MuxFileInfo> moved = ShiftSelected(_files, sel, delta);
            if (moved == null) return;
            // 记录移动前的轨道勾选状态：文件移动只改变顺序，不重置各轨道的勾选
            var checkedKeys = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < _tracks.Count; i++)
                if (_tracks[i].Selected)
                    checkedKeys.Add(_tracks[i].FilePath + "|" + _tracks[i].StreamIndex.ToString(CultureInfo.InvariantCulture));
            // 文件顺序变化 → 轨道列表按文件顺序整体重建（左侧移动会带动右侧轨道整体移动）
            RebuildTracks();
            for (int i = 0; i < _tracks.Count; i++)
                _tracks[i].Selected = checkedKeys.Contains(_tracks[i].FilePath + "|" + _tracks[i].StreamIndex.ToString(CultureInfo.InvariantCulture));
            RefreshGrids();
            ReselectRows(_dgvFiles, _files, moved);
            UpdateTarget(!_targetManual);
            UpdateButtons();
        }

        private void OnMoveTrack(int delta)
        {
            if (_running || delta == 0 || _tracks.Count == 0) return;
            bool[] sel = SelectionMap(_dgvTracks, _tracks.Count);
            List<MuxTrack> moved = ShiftSelected(_tracks, sel, delta);
            if (moved == null) return;
            // 仅调整轨道顺序（影响 ffmpeg -map 参数中各轨道顺序），不改变文件列表顺序
            RefreshGrids();
            ReselectRows(_dgvTracks, _tracks, moved);
            UpdateTarget(false);
            UpdateButtons();
        }

        private string DefaultTarget()
        {
            if (_files.Count == 0) return "";
            if (IsMuxMode)
            {
                var selected = SelectedTracks();
                string firstVideo = "";
                for (int i = 0; i < selected.Count; i++)
                    if (selected[i].Kind == "video") { firstVideo = selected[i].FilePath; break; }
                if (string.IsNullOrEmpty(firstVideo)) firstVideo = _files[FirstVideoFileIndex()].Path;
                string fmt = "";
                for (int i = 0; i < _files.Count; i++)
                    if (string.Equals(_files[i].Path, firstVideo, StringComparison.OrdinalIgnoreCase))
                    { fmt = _files[i].FormatName; break; }
                string ext = MuxPlanner.ResolveContainer(selected, fmt);
                return MuxPlanner.DefaultTargetPath(firstVideo, "mux", ext);
            }
            string format = _files[0].FormatName;
            EncodeSettings prof = SelectedProfileSettings();
            string ext2 = (NeedConcatReencode() && prof != null)
                ? MuxPlanner.ConcatProfileExtension(prof)
                : MuxPlanner.ResolveContainer(new List<MuxTrack>(), format);
            return MuxPlanner.DefaultTargetPath(_files[0].Path, "merge", ext2);
        }

        /// <summary>读取当前所选配置组的设置副本（从 encode_config.xml 实时读取，不修改文件）。</summary>
        private EncodeSettings SelectedProfileSettings()
        {
            EncodeProfile p = SelectedProfile();
            return p != null && p.Settings != null ? p.Settings : null;
        }

        private List<MuxTrack> SelectedTracks()
        {
            var list = new List<MuxTrack>();
            for (int i = 0; i < _tracks.Count; i++)
                if (_tracks[i].Selected) list.Add(_tracks[i]);
            return list;
        }

        private int SelectedVideoTrackCount()
        {
            int n = 0;
            for (int i = 0; i < _tracks.Count; i++)
                if (_tracks[i].Selected && _tracks[i].Kind == "video") n++;
            return n;
        }

        private void UpdateTarget(bool overwriteCurrent)
        {
            string def = DefaultTarget();
            if (overwriteCurrent || !_targetManual)
            {
                _uiLoading = true;
                try { _txtTarget.Text = def; }
                finally { _uiLoading = false; }
                _targetManual = false;
            }
            if (IsMuxMode)
            {
                string ext = MuxPlanner.ResolveContainer(SelectedTracks(), FirstFormat());
                _lblContainer.Text = "自动容器：" + ext + "（不兼容或多轨时自动切 .mkv）";
            }
            else if (NeedConcatReencode())
            {
                EncodeSettings prof = SelectedProfileSettings();
                string pname = Convert.ToString(_cmbProfile.SelectedItem);
                if (prof != null)
                {
                    string ext3 = MuxPlanner.ConcatProfileExtension(prof);
                    string cacheNote = "";
                    try
                    {
                        string err0 = "";
                        EncodeSettings unified0 = MuxPlanner.BuildConcatReencodeSettings(prof, _files[0], out err0);
                        if (unified0 != null && err0.Length == 0)
                        {
                            MergeCache.CacheStatus cs0 = MergeCache.Check(_files, unified0);
                            if (cs0.HasCache) cacheNote = "；可复用 " + cs0.DoneCount + "/" + _files.Count + " 段缓存";
                        }
                    }
                    catch { }
                    _lblContainer.Text = "参数不一致：将按配置组「" + pname + "」重编码后合并（" + ext3.TrimStart('.').ToUpperInvariant() + "）" + cacheNote;
                }
                else
                    _lblContainer.Text = "参数不一致：请选择用于重编码合并的编码配置组";
            }
            else _lblContainer.Text = "参数一致，可直接无损合并（stream copy）";
            UpdateProfileUi();
        }

        private string FirstFormat()
        {
            for (int i = 0; i < _files.Count; i++)
                if (_files[i].FirstVideo() != null) return _files[i].FormatName;
            return _files.Count > 0 ? _files[0].FormatName : "";
        }

        private void OnStart()
        {
            _lastOkTarget = null;   // 新一轮混流：先收回「打开输出文件夹」，全部成功后再开放
            if (_running || _files.Count == 0) return;
            string ff = FfmpegManager.Find();
            if (string.IsNullOrEmpty(ff))
            {
                MessageBox.Show(this, "未找到 FFmpeg，请等待启动页下载完成后重试。",
                    AppConfig.AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            var selected = SelectedTracks();
            if (IsMuxMode && selected.Count == 0)
            {
                MessageBox.Show(this, "请至少勾选一条输出轨。", AppConfig.AppName,
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            List<string> diffs = IsMuxMode ? new List<string>() : MuxPlanner.CheckConcatCompatibility(_files);
            EncodeSettings prof = null;
            if (diffs.Count > 0)
            {
                prof = SelectedProfileSettings();
                string perr = MuxPlanner.ValidateConcatProfile(prof);
                if (perr.Length > 0)
                {
                    var sb = new StringBuilder();
                    sb.Append("以下文件参数不一致：\r\n");
                    for (int i = 0; i < diffs.Count && i < 12; i++) sb.Append("· ").Append(diffs[i]).Append("\r\n");
                    if (diffs.Count > 12) sb.Append("……另 ").Append(diffs.Count - 12).Append(" 项\r\n");
                    sb.Append(perr + "。请先在「视频重编码」窗口的「配置」页保存 H.264/H.265 配置组，再在此选择用于重编码合并的编码配置组。");
                    MessageBox.Show(this, sb.ToString(), AppConfig.AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
            }

            string target = _txtTarget.Text.Trim();
            if (string.IsNullOrEmpty(target)) target = DefaultTarget();
            target = MuxPlanner.ResolveTarget(target);
            string modeName = IsMuxMode ? "轨级混流" : "多视频合并";
            string confirmWay = "stream copy + 时间轴重编";
            if (diffs.Count > 0)
            {
                confirmWay = "按配置组「" + Convert.ToString(_cmbProfile.SelectedItem) + "」重编码各段后合并（" +
                    MuxPlanner.ConcatProfileExtension(prof).TrimStart('.').ToUpperInvariant() + "）";
                try
                {
                    string err1 = "";
                    EncodeSettings unified1 = MuxPlanner.BuildConcatReencodeSettings(prof, _files[0], out err1);
                    if (unified1 != null && err1.Length == 0 && (_chkKeepCache == null || _chkKeepCache.Checked))
                    {
                        MergeCache.CacheStatus cs1 = MergeCache.Check(_files, unified1);
                        if (cs1.HasCache)
                            confirmWay += "；复用 " + cs1.DoneCount + "/" + _files.Count + " 段缓存";
                        else if (cs1.FailedIndex >= 0 && cs1.FailedIndex < _files.Count)
                            confirmWay += "；上次第 " + (cs1.FailedIndex + 1) + " 段失败";
                    }
                }
                catch { }
            }
            if (MessageBox.Show(this,
                "即将执行 1 个" + modeName + "任务\r\n输出方式：" + confirmWay + "\r\n输出位置：" + target,
                AppConfig.AppName, MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK)
                return;

            if (diffs.Count > 0)
            {
                StartConcatReencode(ff, prof, target);
                return;
            }

            string listFile = "";
            List<string> args;
            if (IsMuxMode)
            {
                int metaIdx = FirstVideoFileIndex();
                args = MuxPlanner.BuildMuxArgs(selected, metaIdx);
            }
            else
            {
                try
                {
                    string tempDir = AppConfig.TempRoot;
                    if (!Directory.Exists(tempDir)) Directory.CreateDirectory(tempDir);
                    listFile = Path.Combine(tempDir, "mux_concat_" + Guid.NewGuid().ToString("N") + ".txt");
                    var paths = new List<string>();
                    for (int i = 0; i < _files.Count; i++) paths.Add(_files[i].Path);
                    File.WriteAllText(listFile, MuxPlanner.BuildConcatListContent(paths), new UTF8Encoding(false));
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, "写入合并列表失败：" + ex.Message, AppConfig.AppName,
                        MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
                args = MuxPlanner.BuildConcatArgs(listFile);
            }
            args.Add(target);
            double total = TotalSeconds();

            _progressNote = "";
            _running = true;
            _stopRequested = false;
            SetProgressValue(0);
            UpdateButtons();
            AppendLog(Color.FromArgb(0x1B, 0x4F, 0x8A), "开始" + modeName + "：" + _files.Count + " 个源文件");

            var th = new Thread(delegate() { RunFfmpeg(ff, args, target, listFile, total); });
            th.IsBackground = true;
            th.Start();
        }

        private double TotalSeconds()
        {
            if (IsMuxMode)
            {
                double max = 0;
                var seen = new List<string>();
                var selected = SelectedTracks();
                for (int i = 0; i < selected.Count; i++)
                {
                    string p = selected[i].FilePath;
                    bool dup = false;
                    for (int j = 0; j < seen.Count; j++) if (string.Equals(seen[j], p, StringComparison.OrdinalIgnoreCase)) { dup = true; break; }
                    if (dup) continue;
                    seen.Add(p);
                    for (int j = 0; j < _files.Count; j++)
                        if (string.Equals(_files[j].Path, p, StringComparison.OrdinalIgnoreCase))
                        { if (_files[j].DurationSeconds > max) max = _files[j].DurationSeconds; break; }
                }
                return max;
            }
            double sum = 0;
            for (int i = 0; i < _files.Count; i++) sum += _files[i].DurationSeconds;
            return sum;
        }

        private void RunFfmpeg(string ffmpeg, List<string> args, string target, string listFile, double total)
        {
            int exit = -1;
            string errTail = "";
            try
            {
                string outDir = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);
                string joined = JoinArgs(args);
                Log.Open();
                Log.Info("===== " + AppConfig.MuxFeatureName + " v" + AppConfig.AppVer + " 开始 =====");
                Log.Info("命令：" + ffmpeg + " " + joined);
                var psi = new ProcessStartInfo();
                psi.FileName = ffmpeg;
                psi.Arguments = joined;
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.StandardOutputEncoding = Encoding.UTF8;
                psi.StandardErrorEncoding = Encoding.UTF8;
                using (var p = new Process())
                {
                    p.StartInfo = psi;
                    p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
                    {
                        if (e.Data == null) return;
                        Log.FfErr(e.Data);
                        lock (this)
                        {
                            if (errTail.Length > 2000) errTail = errTail.Substring(errTail.Length - 2000);
                            errTail += e.Data + "\r\n";
                        }
                        Match tm = Regex.Match(e.Data, @"time=(\d+):(\d+):([\d.]+)");
                        if (tm.Success && total > 0)
                        {
                            double h = double.Parse(tm.Groups[1].Value, CultureInfo.InvariantCulture);
                            double m = double.Parse(tm.Groups[2].Value, CultureInfo.InvariantCulture);
                            double sec = double.Parse(tm.Groups[3].Value, CultureInfo.InvariantCulture);
                            double cur = h * 3600 + m * 60 + sec;
                            int pct = (int)Math.Max(0, Math.Min(100, cur / total * 100));
                            Post(delegate
                            {
                                if (!IsDisposed && !Disposing)
                                {
                                    SetProgressValue(pct);
                                }
                            });
                        }
                    };
                    p.OutputDataReceived += delegate(object s, DataReceivedEventArgs e)
                    {
                        if (e.Data != null) Log.Ff(e.Data);
                    };
                    p.Start();
                    _proc = p;
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    while (!p.WaitForExit(50))
                    {
                        if (_stopRequested)
                        {
                            try { p.Kill(); } catch { }
                            break;
                        }
                    }
                    p.WaitForExit(3000);
                    exit = p.HasExited ? p.ExitCode : -1;
                    _proc = null;
                }
            }
            catch (Exception ex)
            {
                errTail = ex.Message;
                Log.Err(ex.ToString());
            }
            finally
            {
                if (!string.IsNullOrEmpty(listFile))
                {
                    try { if (File.Exists(listFile)) File.Delete(listFile); } catch { }
                }
            }

            bool stopped = _stopRequested;
            if (stopped || exit != 0)
            {
                try { if (File.Exists(target)) File.Delete(target); } catch { }
            }
            if (stopped) Log.Warn("用户停止");
            else if (exit == 0) Log.Ok("完成：" + target);
            else Log.Err("失败：退出码 " + exit + " " + errTail);
            Log.Close();

            Post(delegate
            {
                if (IsDisposed || Disposing) return;
                _running = false;
                _proc = null;
                if (stopped)
                {
                    _progress.Value = 0;
                    _progress.SetText("已停止", null);
                    _lblProgress.Text = "已停止";
                    AppendLog(Color.FromArgb(0x99, 0x35, 0x56), "已停止，半成品已清理。");
                }
                else if (exit == 0)
                {
                    _progress.Value = 100;
                    _progress.SetText("总进度：100%", null);
                    _lblProgress.Text = "完成 100%";
                    _lastOkTarget = target;   // 混流完成 → 「打开输出文件夹」可用
                    AppendLog(Color.FromArgb(0x0F, 0x6E, 0x56), "完成，输出：" + target);
                }
                else
                {
                    _progress.Value = 0;
                    _progress.SetText("失败", null);
                    _lblProgress.Text = "失败";
                    AppendLog(Color.FromArgb(0xC0, 0x30, 0x30), "失败（退出码 " + exit + "），详见 log 文件夹。");
                }
                UpdateButtons();
            });
        }

        // ---------------- 合并重编码（参数不一致时按配置组统一编码后再 concat） ----------------

        private void StartConcatReencode(string ffmpeg, EncodeSettings profile, string target)
        {
            _progressNote = "重编码合并";
            _running = true;
            _stopRequested = false;
            SetProgressValue(0);
            UpdateButtons();
            AppendLog(Color.FromArgb(0x1B, 0x4F, 0x8A),
                "开始多视频合并（参数不一致）：按配置组「" + Convert.ToString(_cmbProfile.SelectedItem) + "」重编码 "
                + _files.Count + " 段后拼接");
            string dir = Path.Combine(AppConfig.TempRoot, "concat_reenc_" + Guid.NewGuid().ToString("N"));
            bool keepCache = _chkKeepCache == null || _chkKeepCache.Checked;
            var th = new Thread(delegate() { RunConcatReencode(ffmpeg, profile, target, dir, keepCache); });
            th.IsBackground = true;
            th.Start();
        }

        private void RunConcatReencode(string ffmpeg, EncodeSettings profile, string target, string tempDir, bool keepCache)
        {
            Log.Open();
            Log.Info("===== " + AppConfig.MuxFeatureName + " v" + AppConfig.AppVer + " · 多视频合并（重编码） 开始 =====");
            int exit = -1;
            string errTail = "";
            string cacheDir = "";
            int failedIndex = -1;
            int okCount = 0;
            int skippedCount = 0;
            try
            {
                Directory.CreateDirectory(tempDir);
                string error = "";
                EncodeSettings unified = MuxPlanner.BuildConcatReencodeSettings(profile, _files[0], out error);
                if (unified == null || error.Length > 0)
                {
                    errTail = error.Length > 0 ? error : "配置组无法用于重编码合并";
                    exit = -2;
                }
                else
                {
                    string cfgFp = MergeCache.ConfigFingerprint(unified);
                    string key = MergeCache.ComputeKey(_files, unified);
                    cacheDir = MergeCache.CacheDir(key);
                    // 配置组参数 / 源文件列表（顺序）/ 源文件变动 → 指纹变化 → 自动删除旧缓存
                    MergeCache.DeleteOtherCaches(key);
                    MergeCache.CacheStatus st = MergeCache.Check(_files, unified);
                    MergeCache.InitManifest(cacheDir, key, cfgFp, _files.Count);
                    if (!keepCache)
                    {
                        // 未勾选保留：与旧行为一致，每次都从头重编码
                        for (int z = 0; z < st.Reusable.Length; z++) st.Reusable[z] = false;
                        st.DoneCount = 0;
                    }
                    if (st.HasCache)
                    {
                        string logLine = "发现可复用的已缓存分段：" + st.DoneCount + "/" + _files.Count + " 段（跳过重编码）";
                        if (st.FailedIndex >= 0 && st.FailedIndex < _files.Count)
                            logLine += "；上次失败于第 " + (st.FailedIndex + 1) + " 段"
                                + (string.IsNullOrEmpty(st.LastError) ? "" : "：" + st.LastError);
                        Log.Info(logLine);
                        AppendLog(Color.FromArgb(0x1B, 0x4F, 0x8A), logLine);
                    }
                    else if (st.FailedIndex >= 0 && st.FailedIndex < _files.Count)
                    {
                        // 失败记录存在但无可用分段（例如上次第 1 段就失败）：仍提示上次失败原因
                        Log.Info("上次合并失败于第 " + (st.FailedIndex + 1) + " 段：" + (st.LastError ?? ""));
                    }

                    GpuCapability cap = GpuCapabilityProbe.GetCached(ffmpeg);
                    int count = _files.Count;
                    double totalDur = 0;
                    for (int i = 0; i < count; i++) totalDur += Math.Max(0.1, _files[i].DurationSeconds);
                    string ext = MuxPlanner.ConcatProfileExtension(unified);
                    var segments = new List<string>();
                    int exitCode = 0;
                    for (int i = 0; i < count && exitCode == 0; i++)
                    {
                        if (_stopRequested) { exitCode = EncodeEngine.StoppedExitCode; failedIndex = i; break; }
                        string src = _files[i].Path;
                        string segPath = MergeCache.SegmentPath(cacheDir, i, ext);
                        if (st.Reusable[i] && MergeCache.IsValidSegmentFile(segPath))
                        {
                            segments.Add(segPath);
                            skippedCount++;
                            Log.Ok("段 " + (i + 1) + " 复用缓存：" + segPath);
                            int overall = (int)Math.Min(99, ((double)(i + 1) / count) * 100);
                            int idxSkip = i;
                            Post(delegate
                            {
                                if (IsDisposed || Disposing) return;
                                SetProgressValue(overall);
                                _lblProgress.Text = "第 " + (idxSkip + 1) + "/" + count + " 段 复用缓存";
                            });
                            continue;
                        }
                        // 非复用分支：清除该段可能残留的旧文件/不完整文件，保证重新编码后路径仍是 segPath
                        try { if (File.Exists(segPath)) File.Delete(segPath); } catch { }
                        MediaInfo info = MediaProbe.Probe(ffmpeg, src);
                        if (info == null || !info.Probed)
                        {
                            errTail = "无法读取媒体信息：" + Path.GetFileName(src);
                            exitCode = -1;
                            failedIndex = i;
                            break;
                        }
                        EncodeTask task = EncodePlanner.CreateTask(src, info, unified);
                        task.Capability = cap;
                        task.Overwrite = false;
                        task.Settings = unified.Clone();
                        task.Settings.DefaultSubtitleMode = SubtitleMode.None;
                        task.BurnSourceKind = SubKind.External;
                        task.BurnExternalPath = "";
                        task.SoftSubtitles.Clear();
                        int ch = 0;
                        if (_files[0].FirstAudio() != null) ch = _files[0].FirstAudio().Channels;
                        for (int a = 0; a < task.AudioTracks.Count; a++)
                        {
                            AudioTrackPlan tp = task.AudioTracks[a];
                            tp.Keep = true;
                            tp.Codec = unified.DefaultAudioCodec;
                            tp.BitrateKbps = unified.DefaultAudioBitrateKbps;
                            tp.SampleRateHz = unified.DefaultAudioSampleRateHz;
                            tp.Channels = ch;
                            tp.OffsetSeconds = 0;
                        }
                        task.TargetPathManual = true;
                        task.TargetPath = segPath;
                        EncodePlanner.NormalizeTask(task);
                        AppRuntimeHardwareFallback(task);
                        EncodePlanner.NormalizeTask(task);
                        int idx = i;
                        int pctDone = 0;
                        var res = EncodeEngine.EncodeTask(ffmpeg, task,
                            delegate(string line) { if (line != null) Log.Ff("[段 " + (idx + 1) + "/" + count + "] " + line); },
                            delegate(int pct)
                            {
                                pctDone = pct;
                                int overall = (int)Math.Min(99, ((double)idx / count + (pct / 100.0) / count) * 100);
                                Post(delegate
                                {
                                    if (IsDisposed || Disposing) return;
                                    SetProgressValue(overall);
                                    _lblProgress.Text = "第 " + (idx + 1) + "/" + count + " 段 " + pct + "%";
                                });
                            },
                            delegate(string note) { if (!string.IsNullOrEmpty(note)) Log.Warn("  " + note); },
                            delegate { return _stopRequested; },
                            null);
                        if (res.ExitCode == 0)
                        {
                            segments.Add(res.OutputPath);
                            okCount++;
                            MergeCache.MarkDone(cacheDir, key, cfgFp, idx, count, src, res.OutputPath);
                            Log.Ok("段 " + (idx + 1) + " 完成：" + res.OutputPath);
                        }
                        else
                        {
                            exitCode = res.ExitCode;
                            failedIndex = idx;
                            errTail = "第 " + (idx + 1) + " 段重编码失败：" + (string.IsNullOrEmpty(res.Error) ? "退出码 " + res.ExitCode : res.Error);
                        }
                    }
                    if (exitCode == 0)
                    {
                        exit = RunConcatProcess(ffmpeg, segments, target, totalDur, tempDir);
                        if (exit != 0 && string.IsNullOrEmpty(errTail))
                            errTail = "最终拼接失败（退出码 " + exit + "）";
                    }
                    else exit = exitCode;
                }
            }
            catch (Exception ex)
            {
                errTail = ex.Message;
                Log.Err(ex.ToString());
                exit = -1;
            }
            if (exit == 0)
            {
                // 合并成功（A）：删除该任务的缓存目录，不留磁盘占用
                MergeCache.DeleteDir(cacheDir);
            }
            else if (!string.IsNullOrEmpty(cacheDir))
            {
                if (!keepCache)
                {
                    // 未勾选保留：清理缓存目录（含本次已完成的分段）
                    MergeCache.DeleteDir(cacheDir);
                }
                else if (exit != -2)
                {
                    // 失败/停止：保留已完成分段与 manifest，记录失败段与原因供下次续跑
                    MergeCache.MarkFailed(cacheDir, failedIndex, errTail);
                    int kept = okCount + skippedCount;
                    if (kept > 0)
                    {
                        string note = "已保留 " + kept + "/" + _files.Count + " 段已完成分段，重试时可直接复用";
                        Log.Warn(note);
                        AppendLog(Color.FromArgb(0xB0, 0x50, 0x00), note);
                    }
                }
            }
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }

            bool stopped = _stopRequested || exit == EncodeEngine.StoppedExitCode;
            if (stopped || exit != 0)
            {
                try { if (File.Exists(target)) File.Delete(target); } catch { }
            }
            if (stopped) Log.Warn("用户停止");
            else if (exit == 0) Log.Ok("完成：" + target);
            else Log.Err("失败：" + errTail);
            Log.Close();

            string failMsg = errTail;
            int failIdx = failedIndex;
            int keptTotal = okCount + skippedCount;
            bool keptAny = keepCache && exit != 0 && !string.IsNullOrEmpty(cacheDir) && keptTotal > 0;
            int totalForUi = _files.Count;

            Post(delegate
            {
                if (IsDisposed || Disposing) return;
                _running = false;
                if (stopped)
                {
                    _progress.Value = 0;
                    _progress.SetText("已停止", null);
                    _lblProgress.Text = "已停止";
                    AppendLog(Color.FromArgb(0x99, 0x35, 0x56), "已停止，半成品已清理。");
                    if (keptAny) AppendLog(Color.FromArgb(0xB0, 0x50, 0x00), "已保留 " + keptTotal + "/" + totalForUi + " 段已完成分段，重新开始时可复用。");
                }
                else if (exit == 0)
                {
                    _progress.Value = 100;
                    _progress.SetText("总进度：100%", null);
                    _lblProgress.Text = "完成 100%";
                    _lastOkTarget = target;   // 混流完成 → 「打开输出文件夹」可用
                    AppendLog(Color.FromArgb(0x0F, 0x6E, 0x56), "完成，输出：" + target);
                }
                else
                {
                    _progress.Value = 0;
                    _progress.SetText("失败", null);
                    _lblProgress.Text = "失败";
                    AppendLog(Color.FromArgb(0xC0, 0x30, 0x30),
                        "失败" + (failMsg.Length > 0 ? "：" + failMsg : "（退出码 " + exit + "）") + "，详见 log 文件夹。");
                    if (keptAny)
                    {
                        AppendLog(Color.FromArgb(0xB0, 0x50, 0x00),
                            "已保留 " + keptTotal + "/" + totalForUi + " 段已完成分段（含成功与复用）；处理后重新开始将只重编码未完成的分段。");
                        if (failIdx >= 0 && failIdx < totalForUi && failMsg.Length > 0)
                            AppendLog(Color.FromArgb(0xC0, 0x30, 0x30), "失败段（第 " + (failIdx + 1) + " 段）原因：" + failMsg);
                    }
                }
                UpdateButtons();
            });
        }

        private void AppRuntimeHardwareFallback(EncodeTask task)
        {
            if (task == null || task.Settings == null || !task.Settings.UseHardware) return;
            GpuCapability cap = task.Capability;
            if (cap == null) return;
            if (task.Settings.Hardware == HardwareKind.None)
            {
                if (task.Settings.VideoCodec == VideoCodecKind.H264) task.Settings.Hardware = cap.HasEncoder("h264_nvenc") ? HardwareKind.Nvenc : (cap.HasEncoder("h264_qsv") ? HardwareKind.Qsv : (cap.HasEncoder("h264_amf") ? HardwareKind.Amf : HardwareKind.None));
                else if (task.Settings.VideoCodec == VideoCodecKind.H265) task.Settings.Hardware = cap.HasEncoder("hevc_nvenc") ? HardwareKind.Nvenc : (cap.HasEncoder("hevc_qsv") ? HardwareKind.Qsv : (cap.HasEncoder("hevc_amf") ? HardwareKind.Amf : HardwareKind.None));
            }
            string enc = EncodePlanner.VideoEncoderName(task.Settings.VideoCodec, true, task.Settings.Hardware);
            if (task.Settings.Hardware == HardwareKind.None || !cap.HasEncoder(enc))
                task.Settings.UseHardware = false;
        }

        /// <summary>对已统一重编码的各段执行 concat（stream copy + 时间轴重编），返回退出码。</summary>
        private int RunConcatProcess(string ffmpeg, List<string> segments, string target, double totalDur, string tempDir)
        {
            int exit = -1;
            string listFile = Path.Combine(tempDir, "list.txt");
            string outDir = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);
            File.WriteAllText(listFile, MuxPlanner.BuildConcatListContent(segments), new UTF8Encoding(false));
            var args = MuxPlanner.BuildConcatArgs(listFile);
            args.Add(target);
            string joined = JoinArgs(args);
            Log.Info("合并命令：" + ffmpeg + " " + joined);
            var psi = new ProcessStartInfo();
            psi.FileName = ffmpeg;
            psi.Arguments = joined;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;
            using (var p = new Process())
            {
                p.StartInfo = psi;
                p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
                {
                    if (e.Data == null) return;
                    Log.FfErr(e.Data);
                    Match tm = Regex.Match(e.Data, @"time=(\d+):(\d+):([\d.]+)");
                    if (tm.Success && totalDur > 0)
                    {
                        double h = double.Parse(tm.Groups[1].Value, CultureInfo.InvariantCulture);
                        double m = double.Parse(tm.Groups[2].Value, CultureInfo.InvariantCulture);
                        double sec = double.Parse(tm.Groups[3].Value, CultureInfo.InvariantCulture);
                        double cur = h * 3600 + m * 60 + sec;
                        int pct = 99 + (int)Math.Min(1, Math.Max(0, cur / totalDur));
                        Log.Ff("[合并] " + e.Data);
                    }
                };
                p.OutputDataReceived += delegate(object s, DataReceivedEventArgs e)
                {
                    if (e.Data != null) Log.Ff(e.Data);
                };
                p.Start();
                _proc = p;
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                while (!p.WaitForExit(50))
                {
                    if (_stopRequested)
                    {
                        try { p.Kill(); } catch { }
                        break;
                    }
                }
                p.WaitForExit(3000);
                exit = p.HasExited ? p.ExitCode : -1;
                _proc = null;
            }
            return _stopRequested ? EncodeEngine.StoppedExitCode : exit;
        }

        private static string JoinArgs(List<string> args)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < args.Count; i++)
            {
                if (i > 0) sb.Append(' ');
                sb.Append(FixEngine.QuoteArg(args[i]));
            }
            return sb.ToString();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _stopRequested = true;
                                if (_boldFont != null) { _boldFont.Dispose(); _boldFont = null; }
                if (_monoFont != null) { _monoFont.Dispose(); _monoFont = null; }
            }
            base.Dispose(disposing);
        }
    }
}
