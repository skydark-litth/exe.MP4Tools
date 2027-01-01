using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;

using FormNewUI;

namespace FixVideoTimeLine
{
    /// <summary>音视频分离窗口：把源文件的视频、音频、字幕、章节、附件分别导出为独立文件。</summary>
    internal class SeparateForm : Form
    {
        private UiText _txtSource;
        private Button _btnPickSource;
        private Label _lblMedia;
        private ToolTip _tip;

        private UiTabs _tabs;
        private Panel _tpVideo, _tpAudio, _tpSubtitle, _tpChapter, _tpAttachment;
        private DataGridView _dgvVideo, _dgvAudio, _dgvSubtitle, _dgvChapter, _dgvAttachment;
        private Label _lblVideoEmpty, _lblAudioEmpty, _lblSubtitleEmpty, _lblChapterEmpty, _lblAttachmentEmpty;

        private UiCombo _cmbAudioCodec, _cmbAudioBitrate, _cmbAudioSampleRate;

        private Button _btnStart, _btnStop, _btnBrowseOutDir, _btnOpenOut;
        private UiText _txtOutDir;
        private bool _outDirManual;
        private string _lastOkOutDir;   // 最近一次分离成功的输出目录（分离完成后「打开输出文件夹」可用）
        private UiProgressBar _progress;
        private Label _lblProgress;
        private RichTextBox _txtLog;
        private Panel _logBox;
        private Font _boldFont, _monoFont;

        private SeparateInfo _info;
        private string _srcPath = "";
        private volatile bool _running;
        private volatile bool _stopRequested;
        private Process _proc;
        private int _probeSeq;
        private bool _uiLoading;

        public SeparateForm()
        {
            Icon = AppIcon.Load();
            Text = AppConfig.SeparateFeatureName + "  v" + AppConfig.AppVer;
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            ClientSize = new Size(1200, 728);
            Font = new Font("Microsoft YaHei UI", 9f);
            AllowDrop = true;
            InitializeUi();
            // 卡片式分组：子控件整体下移让出卡片内标题区（须在 UiDpi 之前，逻辑像素）
            UiTheme.CompactAllGroups(this, 12);
            UiTheme.SkinAllGroupsAsCards(this);
            UiDpi.Apply(this);
            // Win11 浅色外观：窗体底色 + 圆角卡片分组 + 圆角按钮/复选单选自绘 + DWM 圆角与 Mica
            UiTheme.Apply(this);
            UiTheme.MakePrimary(_btnStart);
            UiTheme.NormalizePanelBacks(this);
            UiTheme.SkinGrid(_dgvVideo);
            UiTheme.SkinGrid(_dgvAudio);
            UiTheme.SkinGrid(_dgvSubtitle);
            UiTheme.SkinGrid(_dgvChapter);
            UiTheme.SkinGrid(_dgvAttachment);
            UiTheme.SkinRecursive(this);
            LayoutRunButtons();
            DpiChanged += delegate { if (!IsDisposed && !Disposing) ApplyGridMetrics(); };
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
                if (items != null && items.Length > 0 && !_running) LoadSource(items[0]);
            };
        }

        // ---------------- 控件辅助 ----------------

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

        private static UiText MakeText(int x, int y, int w, int h, Control parent)
        {
            var t = new UiText();
            t.Location = new Point(x, y);
            t.Size = new Size(w, h);
            parent.Controls.Add(t);
            return t;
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
            g.AllowUserToAddRows = false;
            g.ReadOnly = false;
            g.AllowUserToResizeColumns = true;   // 列标题可横向拖动改变列宽
            g.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            g.MultiSelect = true;
            parent.Controls.Add(g);
            return g;
        }

        private static void AddColumn(DataGridView g, string name, int width, bool readOnly)
        {
            var c = new DataGridViewTextBoxColumn();
            c.HeaderText = name;
            c.Name = name;
            c.Tag = width;
            c.Width = g.LogicalToDeviceUnits(width);
            c.ReadOnly = readOnly;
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
            DataGridView[] grids = new DataGridView[] { _dgvVideo, _dgvAudio, _dgvSubtitle, _dgvChapter, _dgvAttachment };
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
                UiGrid.FitLastColumn(g, 90);
            }
        }

        // ---------------- 界面 ----------------

        private void InitializeUi()
        {
            _tip = new ToolTip();

            var gSrc = MakeGroup("", 8, 8, 1184, 108);
            MakeLabel("源文件：", 14, 26, 64, 24, gSrc);
            _txtSource = MakeText(78, 22, 964, 26, gSrc);
            _txtSource.ReadOnly = true;
            _btnPickSource = MakeButton("选择文件…", 1052, 20, 118, 32, gSrc);
            _btnPickSource.Click += delegate { OnPickSource(); };
            _lblMedia = MakeLabel("尚未选择文件", 14, 54, 1160, 40, gSrc);
            _lblMedia.ForeColor = Color.FromArgb(0x55, 0x55, 0x55);
            _lblMedia.UseMnemonic = false;

            _tabs = new UiTabs();
            _tabs.Location = new Point(8, 124);
            _tabs.Size = new Size(1184, 282);
            Controls.Add(_tabs);

            // 输出目录：默认 <源目录>\FFoutput，可浏览指定（分离一次产出多个文件，按目录输出）
            MakeLabel("输出文件夹：", 14, 418, 76, 26, this).TextAlign = ContentAlignment.MiddleLeft;
            _txtOutDir = MakeText(94, 417, 1000, 28, this);
            _txtOutDir.TextChanged += delegate { if (!_uiLoading) _outDirManual = true; };
            _btnBrowseOutDir = MakeButton("浏览…", 1102, 415, 82, 30, this);
            _btnBrowseOutDir.Click += delegate { OnBrowseOutDir(); };

            _tpVideo = MakeTabPage("视频");
            _lblVideoEmpty = MakeEmptyLabel(_tpVideo);
            _dgvVideo = MakeGrid(10, 10, 1156, 190, _tpVideo);
            AddCheckColumn(_dgvVideo, "导出", 48);
            AddColumn(_dgvVideo, "轨道说明", 520, true);
            AddColumn(_dgvVideo, "编码", 110, true);
            AddColumn(_dgvVideo, "分辨率", 120, true);
            AddColumn(_dgvVideo, "帧率", 100, true);
            AddColumn(_dgvVideo, "语言 / 标题", 258, true);

            _tpAudio = MakeTabPage("音频");
            _lblAudioEmpty = MakeEmptyLabel(_tpAudio);
            _dgvAudio = MakeGrid(10, 10, 1156, 190, _tpAudio);
            AddCheckColumn(_dgvAudio, "导出", 48);
            AddColumn(_dgvAudio, "轨道说明", 460, true);
            AddColumn(_dgvAudio, "编码", 110, true);
            AddColumn(_dgvAudio, "声道", 80, true);
            AddColumn(_dgvAudio, "采样率", 110, true);
            AddColumn(_dgvAudio, "码率", 140, true);
            AddColumn(_dgvAudio, "语言 / 标题", 208, true);
            // 统一音频设置行放到列表下方（与视频重编码音频页一致），文字与控件垂直居中对齐
            MakeLabel("音频编码：", 14, 212, 68, 28, _tpAudio).TextAlign = ContentAlignment.MiddleLeft;
            _cmbAudioCodec = new UiCombo();
            _cmbAudioCodec.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbAudioCodec.Location = new Point(86, 212);
            _cmbAudioCodec.Size = new Size(UiTheme.ComboWidth, 28);
            _cmbAudioCodec.Items.Add("copy"); _cmbAudioCodec.Items.Add("AAC"); _cmbAudioCodec.Items.Add("MP3");
            _cmbAudioCodec.SelectedIndex = 0;
            _cmbAudioCodec.SelectedIndexChanged += delegate { OnAudioSettingChanged(); };
            _tpAudio.Controls.Add(_cmbAudioCodec);
            MakeLabel("码率：", 256, 212, 44, 28, _tpAudio).TextAlign = ContentAlignment.MiddleLeft;
            _cmbAudioBitrate = new UiCombo();
            _cmbAudioBitrate.DropDownStyle = ComboBoxStyle.DropDown;
            _cmbAudioBitrate.Location = new Point(302, 212);
            _cmbAudioBitrate.Size = new Size(UiTheme.ComboWidth, 28);
            string[] brs = EncodePlanner.AudioBitratePresetLabels();
            for (int i = 0; i < brs.Length; i++) _cmbAudioBitrate.Items.Add(brs[i]);
            _cmbAudioBitrate.Text = "192";
            _cmbAudioBitrate.TextChanged += delegate { OnAudioSettingChanged(); };
            _tpAudio.Controls.Add(_cmbAudioBitrate);
            MakeLabel("采样率：", 472, 212, 56, 28, _tpAudio).TextAlign = ContentAlignment.MiddleLeft;
            _cmbAudioSampleRate = new UiCombo();
            _cmbAudioSampleRate.DropDownStyle = ComboBoxStyle.DropDown;
            _cmbAudioSampleRate.Location = new Point(530, 212);
            _cmbAudioSampleRate.Size = new Size(UiTheme.ComboWidth, 28);
            string[] srs = EncodePlanner.SampleRatePresetLabels();
            for (int i = 0; i < srs.Length; i++) _cmbAudioSampleRate.Items.Add(srs[i]);
            _cmbAudioSampleRate.Text = "原始";
            _cmbAudioSampleRate.TextChanged += delegate { OnAudioSettingChanged(); };
            _tpAudio.Controls.Add(_cmbAudioSampleRate);
            Label lblCopyNote = MakeLabel("选择 copy 时码率与采样率不可用，保持源音频原样导出", 702, 212, 450, 28, _tpAudio);
            lblCopyNote.ForeColor = Color.FromArgb(0x66, 0x66, 0x66);
            lblCopyNote.TextAlign = ContentAlignment.MiddleLeft;   // v3.5：与同一行下拉框垂直中心对齐

            _tpSubtitle = MakeTabPage("字幕");
            _lblSubtitleEmpty = MakeEmptyLabel(_tpSubtitle);
            _dgvSubtitle = MakeGrid(10, 10, 1156, 190, _tpSubtitle);
            AddCheckColumn(_dgvSubtitle, "导出", 48);
            AddColumn(_dgvSubtitle, "轨道说明", 660, true);
            AddColumn(_dgvSubtitle, "编码", 130, true);
            AddColumn(_dgvSubtitle, "语言 / 标题", 318, true);

            _tpChapter = MakeTabPage("章节");
            _lblChapterEmpty = MakeEmptyLabel(_tpChapter);
            _dgvChapter = MakeGrid(10, 10, 1156, 190, _tpChapter);
            AddCheckColumn(_dgvChapter, "导出", 48);
            AddColumn(_dgvChapter, "序号", 84, true);
            AddColumn(_dgvChapter, "开始", 130, true);
            AddColumn(_dgvChapter, "结束", 130, true);
            AddColumn(_dgvChapter, "标题", 764, true);

            _tpAttachment = MakeTabPage("附件");
            _lblAttachmentEmpty = MakeEmptyLabel(_tpAttachment);
            _dgvAttachment = MakeGrid(10, 10, 1156, 190, _tpAttachment);
            AddCheckColumn(_dgvAttachment, "导出", 48);
            AddColumn(_dgvAttachment, "文件名", 500, true);
            AddColumn(_dgvAttachment, "类型", 290, true);
            AddColumn(_dgvAttachment, "编码", 190, true);
            AddColumn(_dgvAttachment, "大小", 128, true);
            DataGridView[] allGrids = new DataGridView[] { _dgvVideo, _dgvAudio, _dgvSubtitle, _dgvChapter, _dgvAttachment };
            for (int gi = 0; gi < allGrids.Length; gi++)
            {
                UiGrid.EnableLastColumnDrag(allGrids[gi]);
                UiGrid.MarkLastColumn(allGrids[gi]);
                // v3.4：末列填满可用宽度（扣除竖滚动条），列宽合计正好等于表宽，不再出现横向滚动条
                UiGrid.EnableLastColumnFit(allGrids[gi], 90);
            }

            var gRun = MakeGroup("", 8, 462, 1184, 262);
            _boldFont = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
            _btnStart = MakeButton("开始分离", 14, 20, 110, 34, gRun);
            _btnStart.Font = _boldFont;
            _btnStart.Click += delegate { OnStart(); };
            _btnStop = MakeButton("停止", 14, 20, 110, 34, gRun);
            _btnStop.Click += delegate { _stopRequested = true; };
            _btnStop.Enabled = false;
            // 打开输出文件夹：最右；分离成功后才可用（与截取/重编码窗一致）
            _btnOpenOut = MakeButton("打开输出文件夹", 14, 20, 128, 34, gRun);
            _btnOpenOut.Enabled = false;
            _btnOpenOut.Click += delegate { OnOpenOutFolder(); };
            gRun.Resize += delegate { LayoutRunButtons(); };

            _progress = new UiProgressBar();
            _progress.Location = new Point(14, 58);
            _progress.Size = new Size(1156, 26);
            _progress.Minimum = 0;
            _progress.Maximum = 100;
            gRun.Controls.Add(_progress);
            _monoFont = new Font("Consolas", 9f);
            _progress.TextFont = Font;
            _progress.SetText("总进度：0%", null);
            // 日志区（含状态行）：状态文字放进圆角框内顶部，框外不再有游离文字
            _logBox = new Panel();
            _logBox.Location = new Point(14, 90);
            _logBox.Size = new Size(1156, 160);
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

            UpdateAudioEnable();
            UpdateButtons();
        }

        private Panel MakeTabPage(string text)
        {
            return _tabs.AddPage(text);
        }

        private static Label MakeEmptyLabel(Panel tp)
        {
            var l = new Label();
            l.AutoSize = false;
            l.Location = new Point(14, 18);
            l.Size = new Size(1130, 26);
            l.Font = new Font("Microsoft YaHei UI", 9f);
            l.ForeColor = Color.FromArgb(0x77, 0x77, 0x77);
            l.Text = "";
            l.Visible = false;
            tp.Controls.Add(l);
            return l;
        }

        /// <summary>执行区按钮靠右排列：打开输出文件夹 ← 停止 ← 开始分离（按组内当前客户区宽度右对齐，右端留 14 逻辑像素边距）。</summary>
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

        private void UpdateButtons()
        {
            bool busy = _running;
            _btnStart.Enabled = !busy && _info != null && _info.Probed && _info.TracksOf(SeparatePlanner.KindVideo).Count + _info.Audios.Count + _info.Subtitles.Count + _info.Chapters.Count + _info.Attachments.Count > 0;
            _btnStop.Enabled = busy;
            _btnOpenOut.Enabled = !busy && !string.IsNullOrEmpty(_lastOkOutDir) && Directory.Exists(_lastOkOutDir);
            _btnPickSource.Enabled = !busy;
            _btnBrowseOutDir.Enabled = !busy;
            _cmbAudioCodec.Enabled = !busy;
            UpdateAudioEnable();
        }

        /// <summary>打开最近一次分离成功的输出文件夹。</summary>
        private void OnOpenOutFolder()
        {
            string dir = _lastOkOutDir;
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
            try { System.Diagnostics.Process.Start("explorer.exe", "\"" + dir + "\""); } catch { }
        }

        /// <summary>浏览选择分离输出文件夹（分离一次产出多个文件，按目录输出）。</summary>
        private void OnBrowseOutDir()
        {
            string init = _txtOutDir.Text.Trim();
            if (init.Length == 0 && !string.IsNullOrEmpty(_srcPath)) init = SeparatePlanner.OutDir(_srcPath);
            string picked = NativeDialog.PickFolder("选择分离输出文件夹", init, Handle);
            if (string.IsNullOrEmpty(picked)) return;
            _uiLoading = true;
            try { _txtOutDir.Text = picked; }
            finally { _uiLoading = false; }
            _outDirManual = true;
        }

        private void UpdateAudioEnable()
        {
            if (_cmbAudioCodec == null || _cmbAudioBitrate == null || _cmbAudioSampleRate == null) return;
            bool copy = _cmbAudioCodec.SelectedIndex <= 0;
            _cmbAudioBitrate.Enabled = !copy;
            _cmbAudioSampleRate.Enabled = !copy;
        }

        private void OnAudioSettingChanged()
        {
            if (_uiLoading) return;
            UpdateAudioEnable();
        }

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

        // ---------------- 载入源文件 ----------------

        private void OnPickSource()
        {
            if (_running) return;
            var dlg = new OpenFileDialog();
            dlg.Title = "选择视频文件";
            var exts = new List<string>();
            for (int i = 0; i < AppConfig.VideoExt.Length; i++) exts.Add("*" + AppConfig.VideoExt[i]);
            dlg.Filter = "视频文件|" + string.Join(";", exts.ToArray()) + "|所有文件|*.*";
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            LoadSource(dlg.FileName);
        }

        private void LoadSource(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
            _srcPath = path;
            _info = null;
            _txtSource.Text = path;
            if (!_outDirManual)
            {
                _uiLoading = true;
                try { _txtOutDir.Text = SeparatePlanner.OutDir(path); }
                finally { _uiLoading = false; }
            }
            _lblMedia.Text = "正在读取媒体信息…";
            _lblMedia.ForeColor = Color.FromArgb(0x55, 0x55, 0x55);
            _tip.SetToolTip(_lblMedia, "");
            SetGridsEmpty("");
            UpdateButtons();
            int seq = ++_probeSeq;
            var th = new Thread(delegate()
            {
                string ff = FfmpegManager.Find();
                string probe = "";
                if (!string.IsNullOrEmpty(ff))
                {
                    string d = Path.GetDirectoryName(ff);
                    if (!string.IsNullOrEmpty(d)) probe = Path.Combine(d, "ffprobe.exe");
                }
                SeparateInfo info = null;
                string detail = "";
                string err = "";
                try
                {
                    if (!string.IsNullOrEmpty(probe) && File.Exists(probe))
                    {
                        string json = SeparatePlanner.RunFfprobe(probe, path);
                        info = SeparatePlanner.ParseProbeJson(json, path);
                    }
                    if (info == null || !info.Probed)
                    {
                        // 无 ffprobe 时用 MediaProbe（ffmpeg -i 文本兜底）
                        MediaInfo mi = MediaProbe.Probe(ff, path);
                        if (mi != null && mi.Probed)
                        {
                            info = FromMediaInfo(mi, path);
                            detail = mi.Describe();
                        }
                        else err = "无法读取媒体信息";
                    }
                    else
                    {
                        MediaInfo mi = MediaProbe.Probe(ff, path);
                        if (mi != null && mi.Probed) detail = mi.Describe();
                    }
                }
                catch (Exception ex) { err = ex.Message; }
                Post(delegate
                {
                    if (IsDisposed || Disposing || seq != _probeSeq) return;
                    OnProbed(info, detail, err);
                });
            });
            th.IsBackground = true;
            th.Start();
        }

        /// <summary>由 MediaInfo（ffmpeg 文本兜底）构造 SeparatedInfo。</summary>
        private static SeparateInfo FromMediaInfo(MediaInfo mi, string path)
        {
            var info = new SeparateInfo();
            info.Path = path;
            info.Probed = true;
            info.FormatName = mi.FormatName;
            info.FormatLongName = mi.FormatLongName;
            info.DurationSeconds = mi.DurationSeconds;
            info.SizeBytes = mi.SizeBytes;
            info.BitRate = mi.BitRate;
            if (mi.FormatTags != null)
            {
                foreach (KeyValuePair<string, string> kv in mi.FormatTags) info.FormatTags[kv.Key] = kv.Value;
            }
            info.VideoCodec = mi.VideoCodec;
            info.Width = mi.Width;
            info.Height = mi.Height;
            info.Fps = mi.Fps;
            info.PixelFormat = mi.PixFmt;
            if (mi.VideoCodec.Length > 0)
            {
                var t = new SeparateTrack();
                t.Kind = SeparatePlanner.KindVideo; t.Index = 0; t.Codec = mi.VideoCodec;
                t.Width = mi.Width; t.Height = mi.Height; t.Fps = mi.Fps; t.PixelFormat = mi.PixFmt;
                info.Videos.Add(t);
            }
            for (int i = 0; i < mi.Audio.Count; i++)
            {
                AudioStreamInfo a = mi.Audio[i];
                var t = new SeparateTrack();
                t.Kind = SeparatePlanner.KindAudio; t.Index = i; t.Codec = a.Codec;
                t.Channels = a.Channels; t.SampleRate = a.SampleRate; t.BitRate = a.BitRate;
                t.Language = a.Language; t.Title = a.Title;
                info.Audios.Add(t);
            }
            for (int i = 0; i < mi.Subtitles.Count; i++)
            {
                SubtitleStreamInfo s = mi.Subtitles[i];
                var t = new SeparateTrack();
                t.Kind = SeparatePlanner.KindSubtitle; t.Index = i; t.Codec = s.Codec; t.IsDefault = s.IsDefault;
                t.Language = s.Language; t.Title = s.Title;
                info.Subtitles.Add(t);
            }
            for (int i = 0; i < mi.Chapters.Count; i++)
            {
                ChapterInfo c = mi.Chapters[i];
                var ch = new SeparateChapter();
                ch.StartSeconds = c.StartSeconds; ch.EndSeconds = c.EndSeconds; ch.Title = c.Title;
                info.Chapters.Add(ch);
            }
            info.HasChapters = info.Chapters.Count > 0;
            return info;
        }

        private void OnProbed(SeparateInfo info, string detail, string err)
        {
            if (info == null || !info.Probed)
            {
                _lblMedia.Text = "无法读取媒体信息：" + (err ?? "未知错误");
                _lblMedia.ForeColor = Color.FromArgb(0xC0, 0x30, 0x30);
                SetGridsEmpty("无法读取媒体信息");
                UpdateButtons();
                return;
            }
            _info = info;
            _lblMedia.Text = info.SummaryLine1() + "\r\n" + info.SummaryLine2();
            _lblMedia.ForeColor = Color.FromArgb(0x55, 0x55, 0x55);
            if (!string.IsNullOrEmpty(detail)) _tip.SetToolTip(_lblMedia, detail);
            FillGrids(info);
            UpdateButtons();
        }

        private void SetGridsEmpty(string reason)
        {
            _uiLoading = true;
            try
            {
                _dgvVideo.Rows.Clear(); _dgvAudio.Rows.Clear(); _dgvSubtitle.Rows.Clear(); _dgvChapter.Rows.Clear(); _dgvAttachment.Rows.Clear();
                ShowEmpty(_lblVideoEmpty, _dgvVideo, reason.Length > 0 ? reason : "该文件没有视频轨");
                ShowEmpty(_lblAudioEmpty, _dgvAudio, reason.Length > 0 ? reason : "该文件没有音频轨");
                ShowEmpty(_lblSubtitleEmpty, _dgvSubtitle, reason.Length > 0 ? reason : "该文件没有字幕轨");
                ShowEmpty(_lblChapterEmpty, _dgvChapter, reason.Length > 0 ? reason : "该文件没有章节");
                ShowEmpty(_lblAttachmentEmpty, _dgvAttachment, reason.Length > 0 ? reason : "该文件没有附件");
            }
            finally { _uiLoading = false; }
        }

        private static void ShowEmpty(Label lbl, DataGridView g, string text)
        {
            lbl.Text = text;
            lbl.Visible = true;
            g.Visible = false;
        }

        private static void ShowGrid(Label lbl, DataGridView g)
        {
            lbl.Visible = false;
            g.Visible = true;
        }

        private void FillGrids(SeparateInfo info)
        {
            _uiLoading = true;
            try
            {
                _dgvVideo.Rows.Clear();
                _dgvAudio.Rows.Clear();
                _dgvSubtitle.Rows.Clear();
                _dgvChapter.Rows.Clear();
                _dgvAttachment.Rows.Clear();

                if (info.Videos.Count == 0) ShowEmpty(_lblVideoEmpty, _dgvVideo, "该文件没有视频轨");
                else
                {
                    ShowGrid(_lblVideoEmpty, _dgvVideo);
                    for (int i = 0; i < info.Videos.Count; i++)
                    {
                        SeparateTrack t = info.Videos[i]; t.Selected = true;
                        _dgvVideo.Rows.Add(new object[] { true, t.Describe(), t.Codec,
                            t.Width > 0 ? t.Width + "×" + t.Height : "", t.Fps > 0 ? t.Fps.ToString("0.###", CultureInfo.InvariantCulture) : "",
                            JoinLangTitle(t.Language, t.Title) });
                    }
                }
                if (info.Audios.Count == 0) ShowEmpty(_lblAudioEmpty, _dgvAudio, "该文件没有音频轨");
                else
                {
                    ShowGrid(_lblAudioEmpty, _dgvAudio);
                    for (int i = 0; i < info.Audios.Count; i++)
                    {
                        SeparateTrack t = info.Audios[i]; t.Selected = true;
                        _dgvAudio.Rows.Add(new object[] { true, t.Describe(), t.Codec,
                            t.Channels > 0 ? t.Channels.ToString(CultureInfo.InvariantCulture) : "",
                            t.SampleRate > 0 ? t.SampleRate.ToString(CultureInfo.InvariantCulture) : "",
                            t.BitRate > 0 ? MediaInfo.FormatBitrate(t.BitRate) : "",
                            JoinLangTitle(t.Language, t.Title) });
                    }
                }
                if (info.Subtitles.Count == 0) ShowEmpty(_lblSubtitleEmpty, _dgvSubtitle, "该文件没有字幕轨");
                else
                {
                    ShowGrid(_lblSubtitleEmpty, _dgvSubtitle);
                    for (int i = 0; i < info.Subtitles.Count; i++)
                    {
                        SeparateTrack t = info.Subtitles[i]; t.Selected = true;
                        _dgvSubtitle.Rows.Add(new object[] { true, t.Describe(), t.Codec, JoinLangTitle(t.Language, t.Title) });
                    }
                }
                if (info.Chapters.Count == 0) ShowEmpty(_lblChapterEmpty, _dgvChapter, "该文件没有章节");
                else
                {
                    ShowGrid(_lblChapterEmpty, _dgvChapter);
                    for (int i = 0; i < info.Chapters.Count; i++)
                    {
                        SeparateChapter c = info.Chapters[i];
                        _dgvChapter.Rows.Add(new object[] { true, (i + 1).ToString(CultureInfo.InvariantCulture),
                            SeparatePlanner.FormatTimestamp(c.StartSeconds), SeparatePlanner.FormatTimestamp(c.EndSeconds), c.Title });
                    }
                }
                if (info.Attachments.Count == 0) ShowEmpty(_lblAttachmentEmpty, _dgvAttachment, "该文件没有附件");
                else
                {
                    ShowGrid(_lblAttachmentEmpty, _dgvAttachment);
                    for (int i = 0; i < info.Attachments.Count; i++)
                    {
                        SeparateTrack t = info.Attachments[i]; t.Selected = true;
                        _dgvAttachment.Rows.Add(new object[] { true, t.Name, t.MimeType, t.Codec,
                            t.SizeBytes > 0 ? SeparateTrack.FormatSize(t.SizeBytes) : "" });
                    }
                }
            }
            finally { _uiLoading = false; }
        }

        private static string JoinLangTitle(string lang, string title)
        {
            if (!string.IsNullOrEmpty(lang) && !string.IsNullOrEmpty(title)) return lang + " / " + title;
            return !string.IsNullOrEmpty(lang) ? lang : (title ?? "");
        }

        // ---------------- 执行分离 ----------------

        /// <summary>不是 ffmpeg 输出的步骤（章节写文件）。</summary>
        private class Step
        {
            public string Kind = "";
            public int Index;
            public string Output = "";
            public List<string> Args;
            public string ChapterTxt;
            public string ChapterMeta;
        }

        private bool IsChecked(DataGridView g, int row)
        {
            if (row < 0 || row >= g.Rows.Count) return false;
            try { return Convert.ToBoolean(g.Rows[row].Cells[0].Value); } catch { return false; }
        }

        private void OnStart()
        {
            if (_running || _info == null || !_info.Probed) return;
            string ff = FfmpegManager.Find();
            if (string.IsNullOrEmpty(ff))
            {
                MessageBox.Show(this, "未找到 FFmpeg，请等待启动页下载完成后重试。",
                    AppConfig.AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            // 从界面同步勾选状态
            List<SeparateTrack> selV = new List<SeparateTrack>();
            List<SeparateTrack> selA = new List<SeparateTrack>();
            List<SeparateTrack> selS = new List<SeparateTrack>();
            List<SeparateTrack> selAtt = new List<SeparateTrack>();
            bool selChapter = false;
            for (int i = 0; i < _info.Videos.Count && i < _dgvVideo.Rows.Count; i++) { _info.Videos[i].Selected = IsChecked(_dgvVideo, i); if (_info.Videos[i].Selected) selV.Add(_info.Videos[i]); }
            for (int i = 0; i < _info.Audios.Count && i < _dgvAudio.Rows.Count; i++) { _info.Audios[i].Selected = IsChecked(_dgvAudio, i); if (_info.Audios[i].Selected) selA.Add(_info.Audios[i]); }
            for (int i = 0; i < _info.Subtitles.Count && i < _dgvSubtitle.Rows.Count; i++) { _info.Subtitles[i].Selected = IsChecked(_dgvSubtitle, i); if (_info.Subtitles[i].Selected) selS.Add(_info.Subtitles[i]); }
            for (int i = 0; i < _info.Attachments.Count && i < _dgvAttachment.Rows.Count; i++) { _info.Attachments[i].Selected = IsChecked(_dgvAttachment, i); if (_info.Attachments[i].Selected) selAtt.Add(_info.Attachments[i]); }
            for (int i = 0; i < _info.Chapters.Count && i < _dgvChapter.Rows.Count; i++) if (IsChecked(_dgvChapter, i)) { selChapter = true; break; }

            int totalSel = selV.Count + selA.Count + selS.Count + (selChapter ? 1 : 0) + selAtt.Count;
            if (totalSel == 0)
            {
                MessageBox.Show(this, "请至少勾选一项要导出的轨道。", AppConfig.AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            AudioCodecKind ac = _cmbAudioCodec.SelectedIndex == 1 ? AudioCodecKind.Aac
                : (_cmbAudioCodec.SelectedIndex == 2 ? AudioCodecKind.Mp3 : AudioCodecKind.Copy);
            int abr = 192;
            int.TryParse(_cmbAudioBitrate.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out abr);
            if (abr <= 0) abr = 192;
            int asr = 0;
            if (!EncodePlanner.TryParseSampleRate(_cmbAudioSampleRate.Text, out asr)) asr = 0;

            string outDir = _txtOutDir.Text.Trim();
            if (outDir.Length == 0) outDir = SeparatePlanner.OutDir(_srcPath);
            string outWay = "视频 stream copy（无损）";
            if (selA.Count > 0)
            {
                if (ac == AudioCodecKind.Copy) outWay += "；音频 stream copy";
                else outWay += "；音频 " + (ac == AudioCodecKind.Aac ? "AAC" : "MP3") + " " + abr.ToString(CultureInfo.InvariantCulture) + " kbps"
                    + (asr > 0 ? " " + asr.ToString(CultureInfo.InvariantCulture) + " Hz" : "");
            }
            if (MessageBox.Show(this,
                "即将执行 1 个音视频分离任务\r\n输出方式：" + outWay + "\r\n输出位置：" + outDir,
                AppConfig.AppName, MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK)
                return;

            // 构建步骤
            var steps = new List<Step>();
            for (int i = 0; i < selV.Count; i++)
            {
                SeparateTrack t = selV[i];
                string name = SeparatePlanner.VideoTargetName(_srcPath, t.Index, _info.Videos.Count);
                string outPath = SeparatePlanner.ResolveTarget(Path.Combine(outDir, name));
                var st = new Step();
                st.Kind = SeparatePlanner.KindVideo; st.Index = t.Index; st.Output = outPath;
                st.Args = SeparatePlanner.BuildVideoArgs(_srcPath, t.Index, outPath);
                steps.Add(st);
            }
            for (int i = 0; i < selA.Count; i++)
            {
                SeparateTrack t = selA[i];
                string ext = SeparatePlanner.AudioExtension(ac, t.Codec);
                string name = SeparatePlanner.AudioTargetName(_srcPath, t.Index, _info.Audios.Count, ext);
                string outPath = SeparatePlanner.ResolveTarget(Path.Combine(outDir, name));
                var st = new Step();
                st.Kind = SeparatePlanner.KindAudio; st.Index = t.Index; st.Output = outPath;
                st.Args = SeparatePlanner.BuildAudioArgs(_srcPath, t.Index, outPath, ac, abr, asr);
                steps.Add(st);
            }
            for (int i = 0; i < selS.Count; i++)
            {
                SeparateTrack t = selS[i];
                string ext = SeparatePlanner.SubtitleExtension(t.Codec);
                string name = SeparatePlanner.SubtitleTargetName(_srcPath, t.Index, _info.Subtitles.Count, ext);
                string outPath = SeparatePlanner.ResolveTarget(Path.Combine(outDir, name));
                var st = new Step();
                st.Kind = SeparatePlanner.KindSubtitle; st.Index = t.Index; st.Output = outPath;
                st.Args = SeparatePlanner.BuildSubtitleArgs(_srcPath, t.Index, outPath);
                steps.Add(st);
            }
            if (selChapter)
            {
                string txtPath = SeparatePlanner.ResolveTarget(Path.Combine(outDir, SeparatePlanner.ChaptersTxtName(_srcPath)));
                string metaPath = SeparatePlanner.ResolveTarget(Path.Combine(outDir, SeparatePlanner.ChaptersMetaName(_srcPath)));
                var st = new Step();
                st.Kind = SeparatePlanner.KindChapter; st.Output = txtPath;
                st.ChapterTxt = txtPath; st.ChapterMeta = metaPath;
                steps.Add(st);
            }
            for (int i = 0; i < selAtt.Count; i++)
            {
                SeparateTrack t = selAtt[i];
                if (t.IsCover)
                {
                    // 内嵌封面图：单流复制为图片文件（attached_pic 是视频流，不能用 -dump_attachment）
                    string covName = SeparatePlanner.CoverTargetName(_srcPath, t.Codec);
                    string covOut = SeparatePlanner.ResolveTarget(Path.Combine(outDir, covName));
                    var covStep = new Step();
                    covStep.Kind = SeparatePlanner.KindAttachment; covStep.Index = t.Index; covStep.Output = covOut;
                    covStep.Args = SeparatePlanner.BuildCoverArgs(_srcPath, t.StreamIndex, covOut);
                    steps.Add(covStep);
                    continue;
                }
                string name = SeparatePlanner.AttachmentTargetName(_srcPath, t.Index, t.Name);
                string outPath = SeparatePlanner.ResolveTarget(Path.Combine(outDir, name));
                var st = new Step();
                st.Kind = SeparatePlanner.KindAttachment; st.Index = t.Index; st.Output = outPath;
                st.Args = SeparatePlanner.BuildAttachmentArgs(_srcPath, t.StreamIndex, outPath);
                steps.Add(st);
            }

            _running = true;
            _stopRequested = false;
            _lastOkOutDir = null;   // 新一轮分离：先收回「打开输出文件夹」，全部成功后再开放
            SetProgressValue(0);
            UpdateButtons();
            AppendLog(Color.FromArgb(0x1B, 0x4F, 0x8A), "开始音视频分离：共 " + steps.Count + " 个输出");
            int id = ++_runSeq;
            var th = new Thread(delegate() { RunSteps(ff, steps, outDir, id); });
            th.IsBackground = true;
            th.Start();
        }

        private int _runSeq;

        private void SetProgressValue(int pct)
        {
            int p = Math.Min(100, Math.Max(0, pct));
            try { _progress.Value = p; } catch { }
            _progress.SetText("总进度：" + p.ToString(CultureInfo.InvariantCulture) + "%", null);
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

        private int RunOneFfmpeg(string ffmpeg, List<string> args)
        {
            var psi = new ProcessStartInfo();
            psi.FileName = ffmpeg;
            psi.Arguments = JoinArgs(args);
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
                    if (e.Data != null) Log.Ff("[分离] " + e.Data);
                };
                p.OutputDataReceived += delegate(object s, DataReceivedEventArgs e)
                {
                    if (e.Data != null) Log.Ff("[分离] " + e.Data);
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
                int exit = p.HasExited ? p.ExitCode : -1;
                _proc = null;
                return _stopRequested ? EncodeEngine.StoppedExitCode : exit;
            }
        }

        private void RunSteps(string ffmpeg, List<Step> steps, string outDir, int runId)
        {
            Log.Open();
            Log.Info("===== " + AppConfig.SeparateFeatureName + " v" + AppConfig.AppVer + " 开始 =====");
            int done = 0;
            int total = steps.Count;
            bool stopped = false;
            string failMsg = "";
            string failName = "";
            int produced = 0;
            try
            {
                string outDirAbs = outDir;
                Directory.CreateDirectory(outDirAbs);
                for (int i = 0; i < total; i++)
                {
                    if (_stopRequested) { stopped = true; break; }
                    Step st = steps[i];
                    string stepName = Path.GetFileName(st.Output);
                    int idx = i;
                    Post(delegate
                    {
                        if (IsDisposed || Disposing) return;
                        _lblProgress.Text = "正在输出 第 " + (idx + 1) + "/" + total + " 个：" + stepName;
                    });
                    Log.Info("分离步骤 " + (i + 1) + "/" + total + "：" + st.Kind + " → " + st.Output);
                    bool ok = true;
                    string err = "";
                    if (st.Kind == SeparatePlanner.KindChapter)
                    {
                        try
                        {
                            string txt = SeparatePlanner.FormatChaptersTxt(_info.Chapters);
                            File.WriteAllText(st.ChapterTxt, txt, new UTF8Encoding(false));
                            string meta = SeparatePlanner.FormatChaptersFfmeta(_info.Chapters, _info.FormatTags);
                            File.WriteAllText(st.ChapterMeta, meta, new UTF8Encoding(false));
                        }
                        catch (Exception ex) { ok = false; err = ex.Message; }
                    }
                    else
                    {
                        int exit = RunOneFfmpeg(ffmpeg, st.Args);
                        if (exit == EncodeEngine.StoppedExitCode) { stopped = true; err = "已停止"; ok = false; }
                        else if (exit != 0) { ok = false; err = "ffmpeg 退出码 " + exit.ToString(CultureInfo.InvariantCulture); }
                        else if (!File.Exists(st.Output) || new FileInfo(st.Output).Length <= 0) { ok = false; err = "未生成输出文件"; }
                    }
                    if (!ok)
                    {
                        try { if (File.Exists(st.Output)) File.Delete(st.Output); } catch { }
                        if (!stopped) { failMsg = err; failName = stepName; }
                        break;
                    }
                    produced++;
                    done++;
                    Log.Ok("导出完成：" + st.Output);
                    int pct = (int)Math.Min(100, (done * 100.0) / total);
                    Post(delegate
                    {
                        if (IsDisposed || Disposing) return;
                        SetProgressValue(pct);
                        AppendLog(Color.FromArgb(0x0F, 0x6E, 0x56), "完成：" + stepName);
                    });
                }
            }
            catch (Exception ex)
            {
                failMsg = ex.Message;
                Log.Err(ex.ToString());
            }
            if (produced > 0) Log.Ok("输出文件夹：" + outDir);
            Log.Close();

            int totalOut = produced;
            Post(delegate
            {
                if (IsDisposed || Disposing || runId != _runSeq) return;
                _running = false;
                if (stopped)
                {
                    SetProgressValue(0);
                    _progress.SetText("已停止", null);
                    _lblProgress.Text = "已停止";
                    AppendLog(Color.FromArgb(0x99, 0x35, 0x56), "已停止，已输出的 " + totalOut + " 个文件保留，当前半成品已清理。");
                }
                else if (failMsg.Length == 0)
                {
                    SetProgressValue(100);
                    _progress.SetText("总进度：100%", null);
                    _lblProgress.Text = "完成 " + totalOut + "/" + total + " 个输出";
                    _lastOkOutDir = Directory.Exists(outDir) ? outDir : null;   // 分离完成 → 「打开输出文件夹」可用
                    AppendLog(Color.FromArgb(0x0F, 0x6E, 0x56), "全部完成，输出文件夹：" + outDir);
                    MessageBox.Show(this, "音视频分离完成，共输出 " + totalOut + " 个文件\r\n输出位置：" + outDir,
                        AppConfig.AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                else
                {
                    SetProgressValue((int)Math.Min(100, (produced * 100.0) / Math.Max(1, total)));
                    _progress.SetText("失败", null);
                    _lblProgress.Text = "失败";
                    AppendLog(Color.FromArgb(0xC0, 0x30, 0x30), "失败（" + (failName.Length > 0 ? failName + "：" : "") + failMsg + "），已完成 " + totalOut + " 个输出保留。");
                }
                UpdateButtons();
            });
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _stopRequested = true;
                                if (_boldFont != null) { _boldFont.Dispose(); _boldFont = null; }
                if (_monoFont != null) { _monoFont.Dispose(); _monoFont = null; }
                if (_tip != null) { _tip.Dispose(); _tip = null; }
            }
            base.Dispose(disposing);
        }
    }
}
