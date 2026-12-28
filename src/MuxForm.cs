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

namespace FixVideoTimeLine
{
    /// <summary>视频混流窗口：轨级混流（mux）与多视频合并（concat）两种模式，纯 stream copy + 时间轴重编。</summary>
    internal class MuxForm : Form
    {
        private RadioButton _modeMux, _modeConcat;
        private Label _lblModeDesc;
        private DataGridView _dgvFiles, _dgvTracks;
        private Button _btnAddFile, _btnAddDir, _btnDelFile, _btnUpFile, _btnDownFile, _btnClearFiles;
        private Button _btnUpTrack, _btnDownTrack;
        private TextBox _txtTarget;
        private Button _btnResetTarget;
        private Label _lblContainer;
        private Button _btnStart, _btnStop;
        private CheckBox _chkKeepCache;
        private Font _boldFont;
        private Font _monoFont;
        private ComboBox _cmbProfile;
        private Label _lblProfile;
        private ProgressBar _progress;
        private ProgressBarSkin _progressSkin;
        private Label _lblProgress;
        private RichTextBox _txtLog;

        private readonly List<MuxFileInfo> _files = new List<MuxFileInfo>();
        private readonly List<MuxTrack> _tracks = new List<MuxTrack>();
        private bool _targetManual;
        private bool _uiLoading;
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
            ClientSize = new Size(1200, 760);
            Font = new Font("Microsoft YaHei UI", 9f);
            AllowDrop = true;
            InitializeUi();
            DpiScaling.Apply(this);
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
            var gMode = MakeGroup("模式", 8, 8, 1184, 60);
            _modeMux = new RadioButton();
            _modeMux.Text = "轨级混流（mux）";
            _modeMux.Location = new Point(14, 24);
            _modeMux.Size = new Size(160, 24);
            _modeMux.Checked = true;
            _modeMux.CheckedChanged += delegate { OnModeChanged(); };
            gMode.Controls.Add(_modeMux);
            _modeConcat = new RadioButton();
            _modeConcat.Text = "多视频合并（concat）";
            _modeConcat.Location = new Point(184, 24);
            _modeConcat.Size = new Size(190, 24);
            _modeConcat.CheckedChanged += delegate { OnModeChanged(); };
            gMode.Controls.Add(_modeConcat);
            _lblModeDesc = MakeLabel("", 390, 24, 420, 24, gMode);
            _lblModeDesc.ForeColor = Color.FromArgb(0x66, 0x66, 0x66);
            // 合并模式下参数不一致时使用的编码配置组（取「视频重编码」窗口「配置」页已保存的配置组）
            _lblProfile = MakeLabel("编码配置组：", 820, 24, 84, 24, gMode);
            _cmbProfile = new ComboBox();
            _cmbProfile.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbProfile.Location = new Point(906, 23);
            _cmbProfile.Size = new Size(262, 26);
            _cmbProfile.DropDown += delegate { LoadProfileCombo(); };
            _cmbProfile.SelectedIndexChanged += delegate { if (!_uiLoading) { UpdateTarget(!_targetManual); UpdateButtons(); } };
            gMode.Controls.Add(_cmbProfile);
            _lblProfile.Visible = false;
            _cmbProfile.Visible = false;
            LoadProfileCombo();

            var gSrc = MakeGroup("源文件与轨道", 8, 76, 1184, 366);
            MakeLabel("文件列表（按顺序）", 14, 20, 406, 22, gSrc);
            _dgvFiles = MakeGrid(14, 44, 406, 264, gSrc);
            _dgvFiles.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            _dgvFiles.MultiSelect = true;
            _dgvFiles.AllowUserToAddRows = false;
            _dgvFiles.ReadOnly = true;
            _dgvFiles.RowHeadersVisible = false;
            AddColumn(_dgvFiles, "序号", 48);
            AddColumn(_dgvFiles, "文件名", 190);
            AddColumn(_dgvFiles, "时长", 76);
            AddColumn(_dgvFiles, "容器", 84);
            _btnAddFile = MakeButton("添加文件…", 14, 318, 92, 32, gSrc);
            _btnAddFile.Click += delegate { OnPickFiles(); };
            _btnAddDir = MakeButton("添加文件夹…", 112, 318, 104, 32, gSrc);
            _btnAddDir.Click += delegate { OnPickDir(); };
            _btnDelFile = MakeButton("删除选中", 222, 318, 84, 32, gSrc);
            _btnDelFile.Click += delegate { OnDeleteFiles(); };
            _btnUpFile = MakeButton("上移", 312, 318, 50, 32, gSrc);
            _btnUpFile.Click += delegate { OnMoveFile(-1); };
            _btnDownFile = MakeButton("下移", 368, 318, 50, 32, gSrc);
            _btnDownFile.Click += delegate { OnMoveFile(1); };
            MakeLabel("轨道列表（勾选输出轨，上下移决定输出轨顺序）", 432, 20, 738, 22, gSrc);
            _dgvTracks = MakeGrid(432, 44, 738, 264, gSrc);
            _dgvTracks.AllowUserToAddRows = false;
            _dgvTracks.ReadOnly = true;
            _dgvTracks.RowHeadersVisible = false;
            _dgvTracks.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            AddCheckColumn(_dgvTracks, "输出", 48);
            AddColumn(_dgvTracks, "来源文件", 150);
            AddColumn(_dgvTracks, "轨道说明", 500);
            _dgvTracks.CellClick += delegate(object s, DataGridViewCellEventArgs e)
            {
                if (_uiLoading || e.RowIndex < 0 || e.ColumnIndex != 0) return;
                bool next = !Convert.ToBoolean(_dgvTracks.Rows[e.RowIndex].Cells[0].Value);
                _dgvTracks.Rows[e.RowIndex].Cells[0].Value = next;
                if (e.RowIndex < _tracks.Count) _tracks[e.RowIndex].Selected = next;
                if (next && IsMuxMode && SelectedVideoTrackCount() >= 2)
                {
                    // 勾选两条及以上视频轨时自动切换为多视频合并（concat）
                    _modeConcat.Checked = true;
                    AppendLog(Color.FromArgb(0xB0, 0x50, 0x00),
                        "已勾选 " + SelectedVideoTrackCount() + " 条视频轨，自动切换为「多视频合并（concat）」");
                    return;
                }
                UpdateTarget(false);
            };
            _btnUpTrack = MakeButton("轨道上移", 432, 318, 92, 32, gSrc);
            _btnUpTrack.Click += delegate { OnMoveTrack(-1); };
            _btnDownTrack = MakeButton("轨道下移", 532, 318, 92, 32, gSrc);
            _btnDownTrack.Click += delegate { OnMoveTrack(1); };
            _btnClearFiles = MakeButton("清空", 634, 318, 80, 32, gSrc);
            _btnClearFiles.Click += delegate { OnClearFiles(); };
            _lblContainer = MakeLabel("", 726, 324, 440, 22, gSrc);
            _lblContainer.ForeColor = Color.FromArgb(0x66, 0x66, 0x66);

            var gOut = MakeGroup("输出", 8, 450, 1184, 76);
            MakeLabel("目标文件：", 14, 28, 76, 24, gOut);
            _txtTarget = new TextBox();
            _txtTarget.Location = new Point(94, 24);
            _txtTarget.Size = new Size(986, 26);
            gOut.Controls.Add(_txtTarget);
            _txtTarget.TextChanged += delegate { if (!_uiLoading) _targetManual = true; };
            _btnResetTarget = MakeButton("恢复默认", 1090, 22, 80, 30, gOut);
            _btnResetTarget.Click += delegate { _targetManual = false; UpdateTarget(true); };

            var gRun = MakeGroup("执行", 8, 534, 1184, 218);
            // 操作按钮统一风格：按钮靠右集中、主操作加粗（与重编码窗口操作条一致）
            _boldFont = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
            _btnStart = MakeButton("开始混流", 14, 20, 110, 34, gRun);
            _btnStart.Font = _boldFont;
            _btnStart.Click += delegate { OnStart(); };
            _btnStop = MakeButton("停止", 14, 20, 110, 34, gRun);
            _btnStop.Click += delegate { _stopRequested = true; };
            _btnStop.Enabled = false;
            // 合并重编码失败/停止时保留已完成分段，重试时可复用（默认勾选）
            _chkKeepCache = new CheckBox();
            _chkKeepCache.Text = "失败后保留已完成分段以便重试";
            _chkKeepCache.Location = new Point(14, 24);
            _chkKeepCache.Size = new Size(360, 26);
            _chkKeepCache.Checked = true;
            gRun.Controls.Add(_chkKeepCache);
            gRun.Resize += delegate { LayoutRunButtons(); };
            LayoutRunButtons();
            _progress = new ProgressBar();
            _progress.Location = new Point(14, 64);
            _progress.Size = new Size(1156, 26);
            _progress.Minimum = 0;
            _progress.Maximum = 100;
            gRun.Controls.Add(_progress);
            // 进度条统一风格：文字绘制在条形内部（与修复/重编码/截取一致），百分比另在下方状态行展示
            _monoFont = new Font("Consolas", 9f);
            _progressSkin = new ProgressBarSkin(_progress, _monoFont);
            _progressSkin.SetText("总进度：0%", null);
            _lblProgress = MakeLabel("就绪", 14, 96, 1156, 22, gRun);
            _lblProgress.ForeColor = Color.FromArgb(0x55, 0x55, 0x55);
            _txtLog = new RichTextBox();
            _txtLog.Location = new Point(14, 124);
            _txtLog.Size = new Size(1156, 80);
            _txtLog.ReadOnly = true;
            _txtLog.BorderStyle = BorderStyle.FixedSingle;
            _txtLog.BackColor = Color.White;
            _txtLog.Font = new Font("Microsoft YaHei UI", 8.5f);
            _txtLog.ScrollBars = RichTextBoxScrollBars.Vertical;
            gRun.Controls.Add(_txtLog);

            UpdateModeUi();
            UpdateButtons();
        }

        /// <summary>执行区按钮靠右排列：停止 ← 开始混流（按组内当前客户区宽度右对齐，右端留 14 逻辑像素边距）。</summary>
        private void LayoutRunButtons()
        {
            if (_btnStart == null || _btnStop == null) return;
            Control g = _btnStart.Parent;
            if (g == null) return;
            int pad = g.LogicalToDeviceUnits(14);
            int gap = g.LogicalToDeviceUnits(10);
            int right = g.ClientSize.Width - pad;
            int y = _btnStart.Top;
            _btnStop.Location = new Point(right - _btnStop.Width, y);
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
                g.ColumnHeadersHeight = g.LogicalToDeviceUnits(26);
                g.RowTemplate.Height = g.LogicalToDeviceUnits(24);
                for (int j = 0; j < g.Columns.Count; j++)
                {
                    object tag = g.Columns[j].Tag;
                    if (tag is int) g.Columns[j].Width = g.LogicalToDeviceUnits((int)tag);
                }
            }
        }

        private bool IsMuxMode { get { return _modeMux.Checked; } }

        private void OnModeChanged()
        {
            if (_lblModeDesc == null || _dgvTracks == null || _txtTarget == null) return;
            _lblModeDesc.Text = IsMuxMode
                ? "勾选轨道按序封装成一个文件（stream copy）"
                : "按文件顺序拼接；参数不一致时按配置组重编码后合并";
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
            bool show = NeedConcatReencode();
            _lblProfile.Visible = show;
            _cmbProfile.Visible = show;
            if (_chkKeepCache != null) _chkKeepCache.Visible = show;
            // 配置组可见时说明文字标签收窄，避免与下拉框重叠（按设备像素换算，不再改 Left，保持 DPI 缩放后的位置）
            if (_lblModeDesc != null)
                _lblModeDesc.Width = DpiScaling.S(_lblModeDesc, show ? 410 : 780);
        }

        private void UpdateModeUi()
        {
            bool mux = IsMuxMode;
            _dgvTracks.Enabled = mux;
            _btnUpTrack.Enabled = mux;
            _btnDownTrack.Enabled = mux;
            _btnUpFile.Enabled = !mux;
            _btnDownFile.Enabled = !mux;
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
            _btnClearFiles.Enabled = !busy && _files.Count > 0;
            _btnUpFile.Enabled = !busy && !IsMuxMode && _dgvFiles.SelectedRows.Count == 1 && _dgvFiles.SelectedRows[0].Index > 0;
            _btnDownFile.Enabled = !busy && !IsMuxMode && _dgvFiles.SelectedRows.Count == 1
                && _dgvFiles.SelectedRows[0].Index < _dgvFiles.Rows.Count - 1;
            _btnUpTrack.Enabled = !busy && IsMuxMode && _dgvTracks.SelectedRows.Count == 1 && _dgvTracks.SelectedRows[0].Index > 0;
            _btnDownTrack.Enabled = !busy && IsMuxMode && _dgvTracks.SelectedRows.Count == 1
                && _dgvTracks.SelectedRows[0].Index < _dgvTracks.Rows.Count - 1;
            _btnResetTarget.Enabled = !busy;
            _txtTarget.ReadOnly = busy;
            _modeMux.Enabled = !busy;
            _modeConcat.Enabled = !busy;
            if (_chkKeepCache != null) _chkKeepCache.Enabled = !busy;
        }

        private void SetProgressValue(int pct)
        {
            int p = Math.Min(100, Math.Max(0, pct));
            try { _progress.Value = p; } catch { }
            if (_progressSkin != null) _progressSkin.SetText("总进度：" + p.ToString(CultureInfo.InvariantCulture) + "%", null);
            if (_lblProgress != null) _lblProgress.Text = _progressNote + " " + p.ToString(CultureInfo.InvariantCulture) + "%";
        }

        private volatile string _progressNote = "";

        private void AppendLog(Color c, string text)
        {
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

        private void OnClearFiles()
        {
            if (_running) return;
            _files.Clear();
            _tracks.Clear();
            RefreshGrids();
            UpdateTarget(true);
            UpdateButtons();
        }

        private void OnMoveFile(int delta)
        {
            if (_running || IsMuxMode || _dgvFiles.SelectedRows.Count != 1) return;
            int i = _dgvFiles.SelectedRows[0].Index;
            int j = i + delta;
            if (j < 0 || j >= _files.Count) return;
            MuxFileInfo tmp = _files[i]; _files[i] = _files[j]; _files[j] = tmp;
            RebuildTracks();
            RefreshGrids();
            _dgvFiles.Rows[j].Selected = true;
            UpdateTarget(!_targetManual);
            UpdateButtons();
        }

        private void OnMoveTrack(int delta)
        {
            if (_running || !IsMuxMode || _dgvTracks.SelectedRows.Count != 1) return;
            int i = _dgvTracks.SelectedRows[0].Index;
            int j = i + delta;
            if (j < 0 || j >= _tracks.Count) return;
            MuxTrack tmp = _tracks[i]; _tracks[i] = _tracks[j]; _tracks[j] = tmp;
            RefreshGrids();
            _dgvTracks.Rows[j].Selected = true;
            UpdateTarget(!_targetManual);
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
                    _progressSkin.SetText("已停止", null);
                    _lblProgress.Text = "已停止";
                    AppendLog(Color.FromArgb(0x99, 0x35, 0x56), "已停止，半成品已清理。");
                }
                else if (exit == 0)
                {
                    _progress.Value = 100;
                    _progressSkin.SetText("总进度：100%", null);
                    _lblProgress.Text = "完成 100%";
                    AppendLog(Color.FromArgb(0x0F, 0x6E, 0x56), "完成，输出：" + target);
                }
                else
                {
                    _progress.Value = 0;
                    _progressSkin.SetText("失败", null);
                    _lblProgress.Text = "失败";
                    AppendLog(Color.FromArgb(0xC0, 0x30, 0x30), "失败（退出码 " + exit + "），详见 log 目录。");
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

                    GpuCapability cap = GpuCapabilityProbe.Get(ffmpeg);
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
                    if (_progressSkin != null) _progressSkin.SetText("已停止", null);
                    _lblProgress.Text = "已停止";
                    AppendLog(Color.FromArgb(0x99, 0x35, 0x56), "已停止，半成品已清理。");
                    if (keptAny) AppendLog(Color.FromArgb(0xB0, 0x50, 0x00), "已保留 " + keptTotal + "/" + totalForUi + " 段已完成分段，重新开始时可复用。");
                }
                else if (exit == 0)
                {
                    _progress.Value = 100;
                    if (_progressSkin != null) _progressSkin.SetText("总进度：100%", null);
                    _lblProgress.Text = "完成 100%";
                    AppendLog(Color.FromArgb(0x0F, 0x6E, 0x56), "完成，输出：" + target);
                }
                else
                {
                    _progress.Value = 0;
                    if (_progressSkin != null) _progressSkin.SetText("失败", null);
                    _lblProgress.Text = "失败";
                    AppendLog(Color.FromArgb(0xC0, 0x30, 0x30),
                        "失败" + (failMsg.Length > 0 ? "：" + failMsg : "（退出码 " + exit + "）") + "，详见 log 目录。");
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
                if (_progressSkin != null) { _progressSkin.Dispose(); _progressSkin = null; }
                if (_boldFont != null) { _boldFont.Dispose(); _boldFont = null; }
                if (_monoFont != null) { _monoFont.Dispose(); _monoFont = null; }
            }
            base.Dispose(disposing);
        }
    }
}
