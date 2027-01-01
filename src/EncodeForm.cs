using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

using FormNewUI;

namespace FixVideoTimeLine
{
    /// <summary>视频重编码功能窗口（v1.3 新增；v1.4 放大窗口与间距、增强媒体信息、修复表格编辑重入）。</summary>
    internal class EncodeForm : Form
    {
        // ---------------- 状态 ----------------
        private class QueuedItem
        {
            public EncodeTask Task;
            /// <summary>任务状态标记位：唯一真源，Status 文本由它派生。</summary>
            public QueueItemState State = QueueItemState.NotStarted;
            public string Status = "未开始";
            public string DoneSuffix = "";   // 完成时的体积变化后缀（如 " +12.3%"）
            public int Progress;
        }

        private class RunItem
        {
            public int QueueIndex;
            public EncodeTask Task;
            public bool Claimed;             // 是否已被工作线程领取（动态队列用）
        }

        private EncodeConfigStore _store;
        private EncodeSettings _settings;
        private HardwareProbe _probe;
        private GpuCapability _capability;
        private bool _probeReady;
        private string _probeExe;
        private bool _probing;
        private string _probingExe;
        private int _probeGen;
        private bool _pendingStartAfterProbe;
        private string _ffmpeg;
        private string _configPath;
        private string _queuePath;

        private bool _uiLoading;
        private bool _audioColsCustomized;   // 用户已拖动列标题调整过列宽：后续自动布局不再覆盖该表的列宽
        private bool _softColsCustomized;
        private bool _queueColsCustomized;
        private bool _editing;
        private int _editIndex = -1;
        private EncodeTask _editTask;

        private MediaInfo _previewInfo;
        private EncodeTask _draft;
        private readonly List<string> _pendingFiles = new List<string>();

        private readonly List<QueuedItem> _queue = new List<QueuedItem>();
        private volatile bool _running;
        private bool _preparing;
        private volatile bool _ownsLog;
        private bool _stoppingUi;
        private volatile bool _busyIo;
        private volatile bool _ioStop;
        private volatile int _ioSeq;
        private volatile bool _formClosing;
        private volatile bool _stopRequested;
        private int _concurrency = 2;
        private int _runConcurrency = 2;

        private readonly SlotPool _slots = new SlotPool(5);

        private readonly object _runGate = new object();
        private readonly object _taskGate = new object();
        private int _runOk, _runFail, _runSkip, _runStop, _runTotal, _runSkipRun;
        private List<RunItem> _runItems;
        private List<int> _runProgress;
        private HashSet<string> _runReserved;
        private volatile bool _appending;   // 运行中追加任务的写入窗口（UI 线程写、worker 线程读）

        // ---------------- 控件：主结构 ----------------
        private UiTabs _tabs;
        private Panel _tpFile, _tpVideo;
        private bool _trimFileLocked;
        private readonly List<int> _trimEditIndices = new List<int>();   // 精确交接的截取任务在队列中的下标
        private bool _trimAutoEdit;   // 当前编辑态是否由精确交接自动进入（点开始编码时自动保存）
        private UiList _lvQueue;
        private UiCombo _cmbConcurrency;
        private UiCombo _cmbDecode, _cmbScaleMode, _cmbBitDepth;
        private Button _btnStart, _btnStop;
        private Button _btnSaveQueue, _btnLoadQueue, _btnClearQueue;
        private Label _lblBanner;
        private Button _btnSaveEdit, _btnCancelEdit;
        private UiProgressBar _pgTotal;
        private Label _lblSlots;
        private RichTextBox _txtLog;
        private Panel _logBox;
        private Panel _mediaBox;
        private System.Windows.Forms.Timer _slotTimer;

        // 文件页
        private UiText _txtSource, _txtTarget;
        private TextBox _txtMediaInfo;
        private Button _btnPickFiles, _btnPickFolder, _btnAddQueue, _btnBrowseTarget;
        private CheckBox _chkSubDir, _chkOverwrite, _chkSkipExists;
        private static string _lastPickedFolder;   // 仅本次运行内记忆（静态）：下次打开定位到其上级文件夹，不写盘、重启后为 null
        private Label _lblFileNote, _lblPendingInfo;

        // 视频页
        private UiCombo _cmbCodec, _cmbHwMode, _cmbHardware, _cmbResolution, _cmbFps, _cmbBitrate, _cmbPreset, _cmbContainer, _cmbRotation;
        private CheckBox _chkFlipH, _chkFlipV;
        private UiText _txtWidth, _txtHeight, _txtFps;
        private CheckBox _chkLockAspect;
        private Label _lblHwNote, _lblContainerNote, _lblVideoNote;
        private ToolTip _tipContainerNote;
        private readonly List<HardwareKind> _hwChoices = new List<HardwareKind>();

        // 音频页
        private DataGridView _dgvAudio;
        private Button _btnAddExtAudio, _btnRemoveAudio;
        private Label _lblAudioHint;
        private UiCombo _cmbAudioCodec, _cmbAudioBitrate, _cmbAudioSampleRate;
        private Label _lblAudioUniformNote;

        // 字幕页
        private UiCombo _cmbSubMode, _cmbBurnSource, _cmbBurnEmbedded, _cmbAlign;
        private GroupBox _grpBurn, _grpSoft;
        private Panel _pnlSrtStyle;
        private Label _lblAssNote;
        private UiText _txtBurnFile, _txtFont, _txtBurnDelay;
        private Button _btnPickBurnFile, _btnPrimaryColor, _btnOutlineColor;
        private UiNumeric _numFontSize, _numOutlineW, _numShadow, _numMarginL, _numMarginR, _numMarginV;
        private DataGridView _dgvSoft;
        private Button _btnAddSoftSub, _btnRemoveSoftSub;
        private CheckBox _chkSubDefault, _chkSubForced;
        private UiText _txtSubName, _txtSubLang;
        private Button _btnOpenOut;
        private string _lastDoneDir;
        private Label _lblSubNote;
        private readonly List<int> _burnEmbIndices = new List<int>();

        // 封面页（v2.6）
        private UiCombo _cmbCoverMode;
        private GroupBox _grpCoverSrc, _grpCoverFrame, _grpCoverPrev;
        private Label _lblCoverNoneHint, _lblCoverTime;
        private UiText _txtCoverImage;
        private Button _btnPickCoverImage;
        private UiTrackBar _barCoverFrame;
        private UiText _txtCoverFrameSec;
        private PictureBox _picCover;
        private Label _lblCoverNote;
        private int _coverFrameSeq;
        private Image _coverImage;

        // 配置页
        private UiCombo _cmbProfile;
        private Button _btnProfileSaveAs, _btnProfileSave, _btnProfileRename, _btnProfileDelete;
        private Label _lblConfigInfo;

        private Font _boldFont;
        private Font _monoFont;

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        private readonly List<TrimRequest> _pendingTrimRequests;
        private readonly List<CropRequest> _pendingCropRequests;

        public EncodeForm() : this((List<TrimRequest>)null) { }

        /// <summary>由「视频截取」窗口精确重编码交接调用：窗口载入后把区间作为未开始任务加入队列（不自动开始）。</summary>
        public EncodeForm(List<TrimRequest> trimRequests) : this(trimRequests, null) { }

        /// <summary>由「视频裁切」窗口交接调用：窗口载入后把画面裁切区域作为未开始任务加入队列（不自动开始）。</summary>
        public EncodeForm(List<CropRequest> cropRequests) : this(null, cropRequests) { }

        private EncodeForm(List<TrimRequest> trimRequests, List<CropRequest> cropRequests)
        {
            _pendingTrimRequests = trimRequests;
            _pendingCropRequests = cropRequests;
            Icon = AppIcon.Load();
            _configPath = Path.Combine(AppConfig.Root, AppConfig.EncodeConfigFile);
            _queuePath = Path.Combine(AppConfig.Root, AppConfig.QueueFile);
            _store = EncodeConfigStore.Load(_configPath);
            EncodeProfile cur = _store.Find(_store.CurrentProfile);
            if (cur == null) { cur = _store.Find("默认"); _store.CurrentProfile = "默认"; }
            _settings = cur.Settings.Clone();
            _settings.Sanitize();
            _concurrency = _settings.Concurrency;

            InitializeUi();
            Load += delegate { OnFormLoad(); };
            FormClosing += OnFormClosingHandler;
        }

        private static double[] StdFpsValues()
        {
            double[] a = new double[5];
            a[0] = 24; a[1] = 25; a[2] = 30; a[3] = 50; a[4] = 60;
            return a;
        }

        private static int[] StdFpsIntValues()
        {
            int[] a = new int[5];
            a[0] = 24; a[1] = 25; a[2] = 30; a[3] = 50; a[4] = 60;
            return a;
        }

        private static int[] AlignValues()
        {
            int[] a = new int[9];
            a[0] = 7; a[1] = 8; a[2] = 9; a[3] = 4; a[4] = 5; a[5] = 6; a[6] = 1; a[7] = 2; a[8] = 3;
            return a;
        }

        private static char[] PathSepChars()
        {
            char[] a = new char[2];
            a[0] = '\\'; a[1] = '/';
            return a;
        }

        // ======================= 界面构建 =======================

        private void InitializeUi()
        {
            UiPrefs.EnsureLoaded();
            Text = AppConfig.EncodeFeatureName + "  v" + AppConfig.AppVer;
            // 屏幕工作区是物理像素：先按当前 DPI 换算为逻辑像素，再限制初始尺寸，避免缩放后窗口高出屏幕
            float dpiFactor = DeviceDpi <= 0 ? 1f : DeviceDpi / 96f;
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            int logicalW = wa.Width > 0 ? (int)Math.Floor(wa.Width / dpiFactor) : 0;
            int logicalH = wa.Height > 0 ? (int)Math.Floor(wa.Height / dpiFactor) : 0;
            int cw = 1280, ch = 880;
            if (logicalW > 0) cw = Math.Min(cw, Math.Max(1000, logicalW - 24));
            if (logicalH > 0) ch = Math.Min(ch, Math.Max(726, logicalH - 64));
            ClientSize = new Size(cw, ch);
            MinimumSize = new Size(Math.Min(1032, cw), Math.Min(720, ch));
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Microsoft YaHei UI", 9f);
            _boldFont = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
            _monoFont = new Font("Consolas", 9f);

            _tabs = new UiTabs();
            _tabs.Location = new Point(8, 8);
            _tabs.Size = new Size(872, 478);
            _tabs.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(_tabs);

            Panel tpFile = _tabs.AddPage("文件");
            Panel tpVideo = _tabs.AddPage("视频");
            _tpFile = tpFile;
            _tpVideo = tpVideo;
            Panel tpAudio = _tabs.AddPage("音频");
            Panel tpSub = _tabs.AddPage("字幕");
            Panel tpCover = _tabs.AddPage("封面");
            Panel tpConfig = _tabs.AddPage("配置");
            _tabs.Selecting += delegate(object s, TabSelectingEventArgs e)
            {
                if (e.Index == 0 && _tpFile != null && !_tpFile.Enabled) e.Cancel = true;
            };

            BuildFileTab(tpFile);
            BuildVideoTab(tpVideo);
            BuildAudioTab(tpAudio);
            BuildSubtitleTab(tpSub);
            BuildCoverTab(tpCover);
            BuildConfigTab(tpConfig);
            tpFile.AutoScroll = true;
            tpVideo.AutoScroll = true;
            tpAudio.AutoScroll = true;
            tpSub.AutoScroll = true;
            tpCover.AutoScroll = true;
            tpConfig.AutoScroll = true;

            BuildQueuePanel();
            BuildActionBar();
            BuildWorkPanel();
            // 整个窗体（任意位置，含子控件）都接受文件/文件夹拖入（须在全部控件建好后挂接）
            EnableWholeWindowDrop();
            LayoutTableHeaders();
            // 卡片式分组（v3.0 无标题卡片：不再下移子控件）
            UiTheme.CompactAllGroups(this, 12);
            UiTheme.SkinAllGroupsAsCards(this);
            UiDpi.Apply(this);
            // Win11 浅色外观：窗体底色 + 圆角卡片分组 + 圆角按钮/复选单选自绘 + DWM 圆角与 Mica
            UiTheme.Apply(this);
            UiTheme.MakePrimary(_btnStart);
            UiTheme.NormalizePanelBacks(this);
            UiTheme.SkinGrid(_dgvAudio);
            UiTheme.SkinGrid(_dgvSoft);
            UiTheme.SkinRecursive(this);
            LayoutActionBar();
            LayoutTableHeaders();
            // 跨不同 DPI 显示器移动/缩放后重算表头高度与列宽
            DpiChanged += delegate
            {
                if (IsDisposed || Disposing) return;
                try
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        if (IsDisposed || Disposing) return;
                        // 跨屏 DPI 变化：清除「已手动调列宽」标记，按新 DPI 重新分配列宽
                        _audioColsCustomized = false;
                        _softColsCustomized = false;
                        _queueColsCustomized = false;
                        LayoutActionBar();
                        LayoutTableHeaders();
                    });
                }
                catch { }
            };
        }

        private GroupBox MakeGroup(string text, int x, int y, int w, int h, Control parent)
        {
            var g = new GroupBox();
            g.Text = text;
            g.Location = new Point(x, y);
            g.Size = new Size(w, h);
            parent.Controls.Add(g);
            return g;
        }

        private Label MakeLabel(string text, int x, int y, int w, int h, Control parent)
        {
            var l = new Label();
            l.Text = text;
            l.Location = new Point(x, y);
            l.Size = new Size(w, h);
            l.TextAlign = ContentAlignment.MiddleLeft;
            parent.Controls.Add(l);
            return l;
        }

        private UiText MakeText(int x, int y, int w, int h, Control parent)
        {
            var t = new UiText();
            t.Location = new Point(x, y);
            t.Size = new Size(w, h);
            parent.Controls.Add(t);
            return t;
        }

        private Button MakeButton(string text, int x, int y, int w, int h, Control parent)
        {
            var b = new Button();
            b.Text = text;
            b.Location = new Point(x, y);
            b.Size = new Size(w, h);
            parent.Controls.Add(b);
            return b;
        }

        /// <summary>锁定/解锁「文件」页（页签 + 页内全部控件）；交接后的截取任务不允许在文件页改路径/覆盖。</summary>
        private void SetFileTabEnabled(bool enabled)
        {
            _trimFileLocked = !enabled;
            if (_tpFile == null) return;
            _tpFile.Enabled = enabled;
            for (int i = 0; i < _tpFile.Controls.Count; i++) _tpFile.Controls[i].Enabled = enabled;
        }

        private void BuildFileTab(Panel p)
        {
            MakeLabel("源文件：", 16, 19, 76, 26, p);
            _txtSource = MakeText(94, 18, 560, 28, p);
            _txtSource.ReadOnly = true;
            _btnPickFiles = MakeButton("选择文件…", 664, 16, 132, 32, p);
            _btnPickFiles.Click += delegate { OnPickFiles(); };

            _lblPendingInfo = MakeLabel("尚未选择文件", 94, 72, 540, 24, p);
            _lblPendingInfo.ForeColor = Color.FromArgb(0x66, 0x66, 0x66);
            _lblPendingInfo.AutoEllipsis = true;
            _btnPickFolder = MakeButton("选择文件夹…", 664, 68, 132, 32, p);
            _btnPickFolder.Click += delegate { OnPickFolder(); };

            // 目标组与上方打开区间距拉大；按钮改为「浏览…」（浏览指定输出文件位置与文件名）
            MakeLabel("目标文件：", 16, 139, 76, 26, p);
            _txtTarget = MakeText(94, 138, 560, 28, p);
            _txtTarget.Leave += delegate { OnTargetEdited(); };
            _btnBrowseTarget = MakeButton("浏览…", 664, 136, 132, 32, p);
            _btnBrowseTarget.Click += delegate { OnBrowseTarget(); };

            // 「选择文件夹时含子文件夹」：文字右对齐到控件右缘=796（选择文件夹…按钮右缘）。
            // FormNewUI v1.1.2 起 DrawCheck 支持 TextAlign（MiddleRight 时文字右对齐并留 2 逻辑像素内缩），
            // 不再依赖 MeasureText 实测宽度（实测宽度与真实渲染在不同 DPI/字体环境下有偏差）。
            _chkSubDir = new CheckBox();
            _chkSubDir.Text = "选择文件夹时含子文件夹";
            _chkSubDir.AutoSize = false;   // AutoSize 默认 true 会改写宽度
            _chkSubDir.Location = new Point(604, 104);
            _chkSubDir.Size = new Size(192, 24);   // 右缘 796 = 选择文件夹…按钮（664+132）右缘
            _chkSubDir.TextAlign = ContentAlignment.MiddleRight;
            _chkSubDir.Checked = UiPrefs.EncodeFolderSubdir;
            _chkSubDir.CheckedChanged += delegate
            {
                UiPrefs.EncodeFolderSubdir = _chkSubDir.Checked;
                UiPrefs.Save();
            };
            p.Controls.Add(_chkSubDir);
            _chkOverwrite = new CheckBox();
            _chkOverwrite.Text = "覆盖原文件";
            _chkOverwrite.Location = new Point(94, 190);
            _chkOverwrite.Size = new Size(140, 24);
            _chkOverwrite.Checked = UiPrefs.EncodeOverwrite;
            _chkOverwrite.CheckedChanged += delegate { OnOverwriteChanged(); };
            p.Controls.Add(_chkOverwrite);
            _chkSkipExists = new CheckBox();
            _chkSkipExists.Text = "目标已存在时跳过";
            _chkSkipExists.Location = new Point(250, 190);
            _chkSkipExists.Size = new Size(190, 24);
            _chkSkipExists.Checked = UiPrefs.EncodeSkipExists;
            _chkSkipExists.CheckedChanged += delegate { OnSkipExistsChanged(); };
            p.Controls.Add(_chkSkipExists);

            _lblFileNote = new Label();
            _lblFileNote.Location = new Point(16, 226);
            _lblFileNote.Size = new Size(836, 24);
            _lblFileNote.ForeColor = Color.FromArgb(0xB0, 0x50, 0x00);
            p.Controls.Add(_lblFileNote);

            MakeLabel("媒体信息：", 16, 260, 160, 24, p);
            _mediaBox = new Panel();
            _mediaBox.Location = new Point(16, 290);
            _mediaBox.Size = new Size(836, 150);
            _mediaBox.BackColor = Color.White;
            p.Controls.Add(_mediaBox);
            UiTheme.MakeInputBox(_mediaBox);
            _txtMediaInfo = new TextBox();
            _txtMediaInfo.Location = new Point(4, 4);
            _txtMediaInfo.Size = new Size(828, 142);
            _txtMediaInfo.Multiline = true;
            _txtMediaInfo.ReadOnly = true;
            _txtMediaInfo.BorderStyle = BorderStyle.None;
            _txtMediaInfo.ScrollBars = ScrollBars.Vertical;
            _txtMediaInfo.BackColor = SystemColors.Window;
            _mediaBox.Controls.Add(_txtMediaInfo);
        }

        private void BuildVideoTab(Panel p)
        {
            MakeLabel("编码格式：", 16, 23, 84, 26, p);
            _cmbCodec = new UiCombo();
            _cmbCodec.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbCodec.Location = new Point(104, 22);
            _cmbCodec.Size = new Size(UiTheme.ComboWidth, 28);
            _cmbCodec.Items.Add("H.264");
            _cmbCodec.Items.Add("H.265");
            _cmbCodec.Items.Add("复制视频流（copy）");
            _cmbCodec.SelectedIndexChanged += delegate { OnVideoControlChanged(); };
            p.Controls.Add(_cmbCodec);

            MakeLabel("编码方式：", 292, 23, 84, 26, p);
            _cmbHwMode = new UiCombo();
            _cmbHwMode.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbHwMode.Location = new Point(380, 22);
            _cmbHwMode.Size = new Size(UiTheme.ComboWidth, 28);
            _cmbHwMode.Items.Add("软件");
            _cmbHwMode.Items.Add("硬件");
            _cmbHwMode.SelectedIndexChanged += delegate { OnVideoControlChanged(); };
            p.Controls.Add(_cmbHwMode);

            MakeLabel("硬件编码器：", 556, 23, 96, 26, p);
            _cmbHardware = new UiCombo();
            _cmbHardware.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbHardware.Location = new Point(656, 22);
            _cmbHardware.Size = new Size(UiTheme.ComboWidth, 28);
            _cmbHardware.SelectedIndexChanged += delegate { OnVideoControlChanged(); };
            p.Controls.Add(_cmbHardware);

            _lblHwNote = new Label();
            _lblHwNote.Location = new Point(104, 62);
            _lblHwNote.Size = new Size(760, 24);
            _lblHwNote.ForeColor = Color.FromArgb(0xB0, 0x50, 0x00);
            p.Controls.Add(_lblHwNote);

            MakeLabel("输出容器：", 16, 99, 84, 26, p);
            _cmbContainer = new UiCombo();
            _cmbContainer.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbContainer.Location = new Point(104, 98);
            _cmbContainer.Size = new Size(UiTheme.ComboWidth, 28);
            _cmbContainer.Items.Add("MP4");
            _cmbContainer.Items.Add("MKV");
            _cmbContainer.SelectedIndexChanged += delegate { OnContainerChanged(); };
            p.Controls.Add(_cmbContainer);
            _lblContainerNote = new Label();
            _lblContainerNote.Location = new Point(724, 100);   // 右移让出翻转复选框（翻转组与硬件编码器列 556 左对齐后占 556..716）
            _lblContainerNote.Size = new Size(146, 24);   // 右缘 870 ≤ 选项卡面板宽 872（v3.17 起 176 宽越界 28 触发横向滚动条）
            _lblContainerNote.AutoEllipsis = true;
            _lblContainerNote.ForeColor = Color.FromArgb(0xB0, 0x50, 0x00);
            p.Controls.Add(_lblContainerNote);
            _tipContainerNote = new ToolTip();
            _tipContainerNote.AutoPopDelay = 20000;

            // 旋转组左移：与上方「编码方式：」左对齐（292），下拉同宽 160，右侧并排两个翻转复选框
            MakeLabel("旋转：", 292, 99, 44, 26, p);
            _cmbRotation = new UiCombo();
            _cmbRotation.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbRotation.Location = new Point(340, 98);
            _cmbRotation.Size = new Size(UiTheme.ComboWidth, 28);
            _cmbRotation.Items.Add("不旋转");
            _cmbRotation.Items.Add("向右 90°");
            _cmbRotation.Items.Add("向右 180°");
            _cmbRotation.Items.Add("向左 90°");
            _cmbRotation.Items.Add("向左 180°");
            _cmbRotation.SelectedIndex = 0;
            _cmbRotation.SelectedIndexChanged += delegate { OnRotationChanged(); };
            p.Controls.Add(_cmbRotation);
            // 翻转组与上方「硬件编码器：」标签列（556）左对齐
            _chkFlipH = new CheckBox();
            _chkFlipH.Text = "水平翻转";
            _chkFlipH.Location = new Point(556, 100);
            _chkFlipH.Size = new Size(78, 24);
            _chkFlipH.CheckedChanged += delegate { OnFlipChanged(); };
            p.Controls.Add(_chkFlipH);
            _chkFlipV = new CheckBox();
            _chkFlipV.Text = "垂直翻转";
            _chkFlipV.Location = new Point(638, 100);
            _chkFlipV.Size = new Size(78, 24);
            _chkFlipV.CheckedChanged += delegate { OnFlipChanged(); };
            p.Controls.Add(_chkFlipV);

            MakeLabel("分辨率：", 16, 147, 84, 26, p);
            _cmbResolution = new UiCombo();
            _cmbResolution.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbResolution.Location = new Point(104, 146);
            _cmbResolution.Size = new Size(UiTheme.ComboWidth, 28);
            _cmbResolution.Items.Add("原始分辨率");
            _cmbResolution.Items.Add("1080p");
            _cmbResolution.Items.Add("720p");
            _cmbResolution.Items.Add("480p");
            _cmbResolution.Items.Add("自定义");
            _cmbResolution.SelectedIndexChanged += delegate { OnVideoControlChanged(); };
            p.Controls.Add(_cmbResolution);

            // 右列与上方 旋转/编码方式 标签列（292）左对齐，行距统一 48
            MakeLabel("宽", 292, 147, 24, 26, p);
            _txtWidth = MakeText(320, 146, 80, 28, p);
            _txtWidth.Leave += delegate { OnDimensionEdited(true); };
            MakeLabel("高", 412, 147, 24, 26, p);
            _txtHeight = MakeText(440, 146, 80, 28, p);
            _txtHeight.Leave += delegate { OnDimensionEdited(false); };
            _chkLockAspect = new CheckBox();
            _chkLockAspect.Text = "锁定宽高比";
            _chkLockAspect.AutoSize = false;
            _chkLockAspect.Location = new Point(536, 148);
            _chkLockAspect.Size = new Size(170, 24);
            _chkLockAspect.Checked = true;
            p.Controls.Add(_chkLockAspect);

            MakeLabel("帧率：", 16, 195, 84, 26, p);
            _cmbFps = new UiCombo();
            _cmbFps.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbFps.Location = new Point(104, 194);
            _cmbFps.Size = new Size(UiTheme.ComboWidth, 28);
            _cmbFps.Items.Add("原始帧率");
            _cmbFps.Items.Add("24");
            _cmbFps.Items.Add("25");
            _cmbFps.Items.Add("30");
            _cmbFps.Items.Add("50");
            _cmbFps.Items.Add("60");
            _cmbFps.Items.Add("自定义");
            _cmbFps.SelectedIndexChanged += delegate { OnVideoControlChanged(); };
            p.Controls.Add(_cmbFps);
            _txtFps = MakeText(292, 194, 80, 28, p);
            _txtFps.Leave += delegate { OnFpsCustomEdited(); };
            MakeLabel("（自定义填写数值）", 382, 195, 220, 26, p);

            MakeLabel("目标码率：", 16, 243, 84, 26, p);
            _cmbBitrate = new UiCombo();
            _cmbBitrate.DropDownStyle = ComboBoxStyle.DropDown;
            _cmbBitrate.Location = new Point(104, 242);
            _cmbBitrate.Size = new Size(UiTheme.ComboWidth, 28);
            string[] bl = EncodePlanner.BitratePresetLabels();
            for (int i = 0; i < bl.Length; i++) _cmbBitrate.Items.Add(bl[i]);
            // 下拉选项由 SelectedIndexChanged/SelectionChangeCommitted 提交；
            // 手输值在回车或焦点离开后提交。Leave 延迟到消息空闲再处理：
            // 点击下拉列表项时 Leave 可能先于选中生效触发，若立刻把旧值写回会冲掉选择。
            _cmbBitrate.SelectedIndexChanged += delegate { OnBitrateEdited(); };
            _cmbBitrate.SelectionChangeCommitted += delegate { OnBitrateEdited(); };
            _cmbBitrate.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Enter)
                {
                    OnBitrateEdited();
                    e.SuppressKeyPress = true;
                }
            };
            _cmbBitrate.Leave += delegate
            {
                if (IsDisposed) return;
                BeginInvoke((MethodInvoker)delegate { if (!IsDisposed) OnBitrateEdited(); });
            };
            p.Controls.Add(_cmbBitrate);
            MakeLabel("可直接输入如 1800、1.5M、2M（1M = 1000 kbps）", 292, 243, 560, 26, p);

            MakeLabel("编码预设：", 16, 291, 84, 26, p);
            _cmbPreset = new UiCombo();
            _cmbPreset.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbPreset.Location = new Point(104, 290);
            _cmbPreset.Size = new Size(UiTheme.ComboWidth, 28);
            _cmbPreset.SelectedIndexChanged += delegate { OnVideoControlChanged(); };
            p.Controls.Add(_cmbPreset);
            MakeLabel("越靠后，压缩所需时间越多，但画质越好", 292, 291, 420, 26, p);

            // GPU 链路设置：只列出本机实测可用的解码方式
            MakeLabel("硬件解码：", 16, 339, 84, 26, p);
            _cmbDecode = new UiCombo();
            _cmbDecode.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbDecode.Location = new Point(104, 338);
            _cmbDecode.Size = new Size(UiTheme.ComboWidth, 28);
            _cmbDecode.SelectedIndexChanged += delegate { OnPipelineControlChanged(); };
            p.Controls.Add(_cmbDecode);
            MakeLabel("缩放处理：", 292, 339, 84, 26, p);
            _cmbScaleMode = new UiCombo();
            _cmbScaleMode.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbScaleMode.Location = new Point(380, 338);
            _cmbScaleMode.Size = new Size(UiTheme.ComboWidth, 28);
            _cmbScaleMode.Items.Add("自动（推荐）");
            _cmbScaleMode.Items.Add("CPU 处理");
            _cmbScaleMode.Items.Add("GPU 处理");
            _cmbScaleMode.SelectedIndexChanged += delegate { OnPipelineControlChanged(); };
            p.Controls.Add(_cmbScaleMode);
            // 输出位深与硬件解码/缩放处理同一行，避免页面过高出现滚动条
            MakeLabel("输出位深：", 556, 339, 84, 26, p);
            _cmbBitDepth = new UiCombo();
            _cmbBitDepth.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbBitDepth.Location = new Point(644, 338);
            _cmbBitDepth.Size = new Size(UiTheme.ComboWidth, 28);
            _cmbBitDepth.Items.Add("自动（按源推荐）");
            _cmbBitDepth.Items.Add("8bit");
            _cmbBitDepth.Items.Add("10bit");
            _cmbBitDepth.SelectedIndexChanged += delegate { OnPipelineControlChanged(); };
            p.Controls.Add(_cmbBitDepth);
            RebuildDecodeCombo();

            _lblVideoNote = new Label();
            _lblVideoNote.Location = new Point(16, 372);
            _lblVideoNote.Size = new Size(836, 76);
            _lblVideoNote.ForeColor = Color.FromArgb(0x66, 0x66, 0x66);
            p.Controls.Add(_lblVideoNote);
        }

        /// <summary>按当前文字与字体实测视频页说明区高度，避免末行被裁切；同时不超出选项卡可视区。</summary>
        private void FitVideoNoteHeight()
        {
            if (_lblVideoNote == null || _lblVideoNote.Parent == null) return;
            Control parent = _lblVideoNote.Parent;
            if (parent.ClientSize.Height <= 0) return;
            string text = _lblVideoNote.Text ?? "";
            Size measured = TextRenderer.MeasureText(text, _lblVideoNote.Font,
                new Size(_lblVideoNote.Width, 0), TextFormatFlags.WordBreak | TextFormatFlags.NoPadding);
            int h = measured.Height + UiDpi.S(parent, 4);
            if (h < UiDpi.S(parent, 24)) h = UiDpi.S(parent, 24);
            int maxBottom = parent.ClientSize.Height - UiDpi.S(parent, 4);
            int y = UiDpi.S(parent, 372);
            if (y + h > maxBottom) y = Math.Max(UiDpi.S(parent, 366), maxBottom - h);
            _lblVideoNote.Location = new Point(UiDpi.S(parent, 16), y);
            _lblVideoNote.Size = new Size(_lblVideoNote.Width,
                Math.Max(UiDpi.S(parent, 24), Math.Min(h, maxBottom - y)));
        }

        private void BuildAudioTab(Panel p)
        {
            _lblAudioHint = new Label();
            _lblAudioHint.Location = new Point(16, 14);
            _lblAudioHint.Size = new Size(830, 24);
            _lblAudioHint.ForeColor = Color.FromArgb(0x66, 0x66, 0x66);
            p.Controls.Add(_lblAudioHint);

            _dgvAudio = MakeAudioGrid();
            _dgvAudio.Location = new Point(16, 46);
            _dgvAudio.Size = new Size(836, 286);
            _dgvAudio.CellEndEdit += delegate { OnAudioGridChanged(); };
            _dgvAudio.CurrentCellDirtyStateChanged += delegate
            {
                if (_dgvAudio.IsCurrentCellDirty)
                    _dgvAudio.CommitEdit(DataGridViewDataErrorContexts.Commit);
            };
            _dgvAudio.CellValueChanged += delegate(object s, DataGridViewCellEventArgs e)
            {
                if (_uiLoading || e.RowIndex < 0) return;
                if (e.ColumnIndex == 0 || e.ColumnIndex == 5) OnAudioGridChanged();
            };
            _dgvAudio.DataError += delegate(object s, DataGridViewDataErrorEventArgs e) { e.ThrowException = false; };
            UiGrid.EnableLastColumnDrag(_dgvAudio);
            UiGrid.MarkLastColumn(_dgvAudio);
            _dgvAudio.RowsAdded += delegate { ScheduleTableLayout(); };
            _dgvAudio.RowsRemoved += delegate { ScheduleTableLayout(); };
            _dgvAudio.VisibleChanged += delegate { ScheduleTableLayout(); };
            p.Controls.Add(_dgvAudio);

            _btnAddExtAudio = MakeButton("添加外部音轨…", 16, 338, 160, 34, p);
            _btnAddExtAudio.Click += delegate { OnAddExternalAudio(); };
            _btnRemoveAudio = MakeButton("移除选中音轨", 182, 338, 132, 34, p);
            _btnRemoveAudio.Click += delegate { OnRemoveAudio(); };
            // 统一音频设置行（1 号红框设置项移至按钮下方一行）；所有音轨编码统一采用此设置
            MakeLabel("统一音频编码：", 16, 380, 104, 26, p);
            _cmbAudioCodec = new UiCombo();
            _cmbAudioCodec.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbAudioCodec.Location = new Point(124, 380);
            _cmbAudioCodec.Size = new Size(UiTheme.ComboWidth, 26);
            _cmbAudioCodec.Items.Add("copy"); _cmbAudioCodec.Items.Add("AAC"); _cmbAudioCodec.Items.Add("MP3");
            _cmbAudioCodec.SelectedIndexChanged += delegate { OnUniformAudioChanged(); };
            p.Controls.Add(_cmbAudioCodec);
            MakeLabel("码率：", 292, 380, 44, 26, p);
            _cmbAudioBitrate = new UiCombo();
            _cmbAudioBitrate.DropDownStyle = ComboBoxStyle.DropDown;
            _cmbAudioBitrate.Location = new Point(340, 380);
            _cmbAudioBitrate.Size = new Size(UiTheme.ComboWidth, 26);
            string[] brs = EncodePlanner.AudioBitratePresetLabels();
            for (int i = 0; i < brs.Length; i++) _cmbAudioBitrate.Items.Add(brs[i]);
            _cmbAudioBitrate.TextChanged += delegate { OnUniformAudioChanged(); };
            p.Controls.Add(_cmbAudioBitrate);
            MakeLabel("采样率：", 510, 380, 56, 26, p);
            _cmbAudioSampleRate = new UiCombo();
            _cmbAudioSampleRate.DropDownStyle = ComboBoxStyle.DropDown;
            _cmbAudioSampleRate.Location = new Point(570, 380);
            _cmbAudioSampleRate.Size = new Size(UiTheme.ComboWidth, 26);
            string[] srs = EncodePlanner.SampleRatePresetLabels();
            for (int i = 0; i < srs.Length; i++) _cmbAudioSampleRate.Items.Add(srs[i]);
            _cmbAudioSampleRate.TextChanged += delegate { OnUniformAudioChanged(); };
            p.Controls.Add(_cmbAudioSampleRate);
            _lblAudioUniformNote = MakeLabel("", 16, 414, 820, 24, p);
            _lblAudioUniformNote.ForeColor = Color.FromArgb(0x66, 0x66, 0x66);
        }

        private DataGridView MakeAudioGrid()
        {
            var g = new DataGridView();
            g.AllowUserToAddRows = false;
            g.AllowUserToDeleteRows = false;
            g.AllowUserToResizeRows = false;
            g.RowHeadersVisible = false;
            g.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            g.MultiSelect = false;
            g.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None;
            g.AllowUserToResizeColumns = true;
            g.BackgroundColor = SystemColors.Window;
            g.EditMode = DataGridViewEditMode.EditOnEnter;
            g.ColumnWidthChanged += delegate(object s, DataGridViewColumnEventArgs e)
            {
                // 构造期加列会触发本事件，句柄未创建前不视为用户拖动
                if (!_uiLoading && g.IsHandleCreated) _audioColsCustomized = true;
            };

            var c0 = new DataGridViewCheckBoxColumn();
            c0.HeaderText = "保留"; c0.Width = 52;
            var c1 = new DataGridViewTextBoxColumn();
            c1.HeaderText = "来源"; c1.Width = 292; c1.ReadOnly = true;
            var c2 = new DataGridViewTextBoxColumn();
            c2.HeaderText = "原始编码"; c2.Width = 88; c2.ReadOnly = true;
            var c3 = new DataGridViewTextBoxColumn();
            c3.HeaderText = "原始码率"; c3.Width = 92; c3.ReadOnly = true;
            var c4 = new DataGridViewTextBoxColumn();
            c4.HeaderText = "原始采样率"; c4.Width = 96; c4.ReadOnly = true;
            var c5 = new DataGridViewTextBoxColumn();
            c5.HeaderText = "负数提前/正数延后(秒)"; c5.Width = 164;
            var c6 = new DataGridViewTextBoxColumn();
            c6.HeaderText = "备注"; c6.Width = 130; c6.ReadOnly = true;
            g.Columns.Add(c0); g.Columns.Add(c1); g.Columns.Add(c2); g.Columns.Add(c3);
            g.Columns.Add(c4); g.Columns.Add(c5); g.Columns.Add(c6);
            return g;
        }

        /// <summary>可下拉选择、也可直接录入的表格列（码率 / 采样率）。</summary>
        private class ComboEntryColumn : DataGridViewTextBoxColumn
        {
            public string[] Options;
            public ComboEntryColumn()
            {
                CellTemplate = new ComboEntryCell();
                SortMode = DataGridViewColumnSortMode.NotSortable;
            }
            public override object Clone()
            {
                ComboEntryColumn c = (ComboEntryColumn)base.Clone();
                c.Options = Options;
                return c;
            }
        }

        private class ComboEntryCell : DataGridViewTextBoxCell
        {
            public override Type EditType { get { return typeof(ComboEntryEditingControl); } }
            public override Type ValueType { get { return typeof(string); } }
            public override object DefaultNewRowValue { get { return ""; } }
            public override void InitializeEditingControl(int rowIndex, object initialFormattedValue, DataGridViewCellStyle dataGridViewCellStyle)
            {
                base.InitializeEditingControl(rowIndex, initialFormattedValue, dataGridViewCellStyle);
                ComboEntryEditingControl ctl = DataGridView.EditingControl as ComboEntryEditingControl;
                if (ctl == null) return;
                ComboEntryColumn col = OwningColumn as ComboEntryColumn;
                ctl.DropDownStyle = ComboBoxStyle.DropDown;
                ctl.Items.Clear();
                if (col != null && col.Options != null)
                {
                    for (int i = 0; i < col.Options.Length; i++) ctl.Items.Add(col.Options[i]);
                }
                ctl.Text = initialFormattedValue == null ? "" : Convert.ToString(initialFormattedValue);
            }
        }

        private class ComboEntryEditingControl : ComboBox, IDataGridViewEditingControl
        {
            private DataGridView _grid;
            private bool _changed;
            private int _rowIndex;

            public ComboEntryEditingControl()
            {
                DropDownStyle = ComboBoxStyle.DropDown;
            }
            public object EditingControlFormattedValue
            {
                get { return Text; }
                set { Text = value == null ? "" : Convert.ToString(value); }
            }
            public object GetEditingControlFormattedValue(DataGridViewDataErrorContexts context) { return Text; }
            public void ApplyCellStyleToEditingControl(DataGridViewCellStyle style)
            {
                Font = style.Font;
                ForeColor = style.ForeColor;
                BackColor = style.BackColor;
            }
            public int EditingControlRowIndex { get { return _rowIndex; } set { _rowIndex = value; } }
            public bool EditingControlWantsInputKey(Keys keyData, bool dataGridViewWantsInputKey)
            {
                Keys k = keyData & Keys.KeyCode;
                if (DroppedDown)
                    return k == Keys.Up || k == Keys.Down || k == Keys.Enter || k == Keys.Escape;
                if (k == Keys.Left || k == Keys.Right || k == Keys.Home || k == Keys.End)
                    return true;
                return !dataGridViewWantsInputKey;
            }
            public void PrepareEditingControlForEdit(bool selectAll)
            {
                if (selectAll) SelectAll(); else SelectionStart = Text.Length;
            }
            public bool RepositionEditingControlOnValueChange { get { return false; } }
            public DataGridView EditingControlDataGridView { get { return _grid; } set { _grid = value; } }
            public bool EditingControlValueChanged { get { return _changed; } set { _changed = value; } }
            public Cursor EditingPanelCursor { get { return Cursors.Default; } }
            protected override void OnTextChanged(EventArgs e)
            {
                base.OnTextChanged(e);
                Notify();
            }
            protected override void OnSelectedIndexChanged(EventArgs e)
            {
                base.OnSelectedIndexChanged(e);
                Notify();
            }
            private void Notify()
            {
                if (_changed) return;
                _changed = true;
                if (_grid != null) _grid.NotifyCurrentCellDirty(true);
            }
        }

        private UiNumeric MakeNum(int x, int y, int w, decimal min, decimal max, decimal val, int decimals, Control parent)
        {
            // v3.4：原生 NumericUpDown 换成与 UiText 同款的自绘数值框（圆角浅边框 + 右侧上下箭头步进）
            var n = new UiNumeric();
            n.Location = new Point(x, y);
            n.Size = new Size(w, 26);
            n.BackColor = UiTheme.CardBack;
            n.Minimum = min;
            n.Maximum = max;
            n.DecimalPlaces = decimals;
            n.Increment = decimals > 0 ? 0.5m : 1m;
            n.Value = Math.Min(max, Math.Max(min, val));
            n.ValueChanged += delegate { OnSubtitleStyleChanged(); };
            parent.Controls.Add(n);
            return n;
        }

        private void BuildSubtitleTab(Panel p)
        {
            MakeLabel("字幕处理：", 16, 19, 84, 26, p);
            _cmbSubMode = new UiCombo();
            _cmbSubMode.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbSubMode.Location = new Point(104, 18);
            _cmbSubMode.Size = new Size(UiTheme.ComboWidth, 28);
            _cmbSubMode.Items.Add("不处理");
            _cmbSubMode.Items.Add("烧录（硬字幕）");
            _cmbSubMode.Items.Add("MKV 软字幕（封装）");
            _cmbSubMode.SelectedIndexChanged += delegate { OnSubModeChanged(); };
            p.Controls.Add(_cmbSubMode);
            _lblSubNote = new Label();
            _lblSubNote.Location = new Point(280, 19);
            _lblSubNote.Size = new Size(560, 26);
            _lblSubNote.TextAlign = ContentAlignment.MiddleLeft;   // v3.5：与左侧下拉框垂直中心对齐（32）
            _lblSubNote.ForeColor = Color.FromArgb(0xB0, 0x50, 0x00);
            p.Controls.Add(_lblSubNote);

            _grpBurn = MakeGroup("", 16, 62, 836, 368, p);
            MakeLabel("来源：", 16, 25, 48, 24, _grpBurn);
            _cmbBurnSource = new UiCombo();
            _cmbBurnSource.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbBurnSource.Location = new Point(72, 24);
            _cmbBurnSource.Size = new Size(UiTheme.ComboWidth, 26);
            _cmbBurnSource.Items.Add("外部字幕文件");
            _cmbBurnSource.Items.Add("内嵌字幕轨");
            _cmbBurnSource.SelectedIndexChanged += delegate { OnBurnSourceChanged(); };
            _grpBurn.Controls.Add(_cmbBurnSource);

            _txtBurnFile = new UiText();
            _txtBurnFile.Location = new Point(242, 24);
            _txtBurnFile.Size = new Size(482, 26);
            _grpBurn.Controls.Add(_txtBurnFile);
            _btnPickBurnFile = new Button();
            _btnPickBurnFile.Text = "选择…";
            _btnPickBurnFile.Location = new Point(734, 22);
            _btnPickBurnFile.Size = new Size(80, 30);
            _btnPickBurnFile.Click += delegate { OnPickBurnFile(); };
            _grpBurn.Controls.Add(_btnPickBurnFile);

            MakeLabel("内嵌字幕轨：", 16, 71, 96, 24, _grpBurn);
            _cmbBurnEmbedded = new UiCombo();
            _cmbBurnEmbedded.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbBurnEmbedded.Location = new Point(120, 70);
            _cmbBurnEmbedded.Size = new Size(UiTheme.ComboWidth, 26);
            _cmbBurnEmbedded.SelectedIndexChanged += delegate { OnBurnEmbeddedChanged(); };
            _grpBurn.Controls.Add(_cmbBurnEmbedded);
            MakeLabel("负数提前/正数延后(秒)：", 288, 71, 156, 24, _grpBurn);
            _txtBurnDelay = new UiText();
            _txtBurnDelay.Location = new Point(452, 70);
            _txtBurnDelay.Size = new Size(120, 26);
            _txtBurnDelay.Leave += delegate { OnBurnDelayEdited(); };
            _grpBurn.Controls.Add(_txtBurnDelay);

            // SRT 专用样式区：独立面板，烧录 ASS/SSA 时整体隐藏（ASS 使用文件自带样式）
            _pnlSrtStyle = new Panel();
            _pnlSrtStyle.Location = new Point(8, 104);
            _pnlSrtStyle.Size = new Size(820, 256);
            _pnlSrtStyle.BackColor = UiTheme.CardBack;
            _grpBurn.Controls.Add(_pnlSrtStyle);

            MakeLabel("SRT 样式（仅 SRT 字幕使用；ASS/SSA 使用文件自带样式）：", 6, 4, 560, 22, _pnlSrtStyle);
            MakeLabel("字体", 6, 39, 38, 24, _pnlSrtStyle);
            _txtFont = new UiText();
            _txtFont.Location = new Point(52, 38);
            _txtFont.Size = new Size(150, 26);
            _txtFont.Leave += delegate { OnSubtitleStyleChanged(); };
            _pnlSrtStyle.Controls.Add(_txtFont);
            MakeLabel("字号", 226, 39, 38, 24, _pnlSrtStyle);
            _numFontSize = MakeNum(270, 38, 68, 6, 300, 24, 0, _pnlSrtStyle);
            MakeLabel("主色", 368, 39, 38, 24, _pnlSrtStyle);
            _btnPrimaryColor = new Button();
            _btnPrimaryColor.Location = new Point(414, 38);
            _btnPrimaryColor.Size = new Size(110, 26);
            _btnPrimaryColor.Click += delegate { OnPickColor(true); };
            _pnlSrtStyle.Controls.Add(_btnPrimaryColor);
            MakeLabel("描边色", 554, 39, 52, 24, _pnlSrtStyle);
            _btnOutlineColor = new Button();
            _btnOutlineColor.Location = new Point(614, 38);
            _btnOutlineColor.Size = new Size(110, 26);
            _btnOutlineColor.Click += delegate { OnPickColor(false); };
            _pnlSrtStyle.Controls.Add(_btnOutlineColor);

            MakeLabel("描边宽", 6, 83, 56, 24, _pnlSrtStyle);
            _numOutlineW = MakeNum(68, 82, 66, 0, 20, 1.0m, 1, _pnlSrtStyle);
            MakeLabel("阴影", 158, 83, 38, 24, _pnlSrtStyle);
            _numShadow = MakeNum(202, 82, 66, 0, 20, 1.0m, 1, _pnlSrtStyle);
            MakeLabel("对齐", 292, 83, 38, 24, _pnlSrtStyle);
            _cmbAlign = new UiCombo();
            _cmbAlign.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbAlign.Location = new Point(336, 82);
            _cmbAlign.Size = new Size(UiTheme.ComboWidth, 26);
            _cmbAlign.Items.Add("左上"); _cmbAlign.Items.Add("上中"); _cmbAlign.Items.Add("右上");
            _cmbAlign.Items.Add("左中"); _cmbAlign.Items.Add("居中"); _cmbAlign.Items.Add("右中");
            _cmbAlign.Items.Add("左下"); _cmbAlign.Items.Add("下中"); _cmbAlign.Items.Add("右下");
            _cmbAlign.SelectedIndexChanged += delegate { OnSubtitleStyleChanged(); };
            _pnlSrtStyle.Controls.Add(_cmbAlign);

            MakeLabel("边距左", 6, 127, 56, 24, _pnlSrtStyle);
            _numMarginL = MakeNum(68, 126, 66, 0, 500, 10, 0, _pnlSrtStyle);
            MakeLabel("边距右", 156, 127, 56, 24, _pnlSrtStyle);
            _numMarginR = MakeNum(216, 126, 66, 0, 500, 10, 0, _pnlSrtStyle);
            MakeLabel("垂直边距", 304, 127, 72, 24, _pnlSrtStyle);
            _numMarginV = MakeNum(382, 126, 66, 0, 500, 20, 0, _pnlSrtStyle);

            var lblStyleNote = new Label();
            lblStyleNote.Text = "说明：SRT 样式通过 libass 强制样式生效；时间为负 = 字幕提前出现，为正 = 延后出现。";
            lblStyleNote.Location = new Point(6, 174);
            lblStyleNote.Size = new Size(800, 56);
            lblStyleNote.ForeColor = Color.FromArgb(0x66, 0x66, 0x66);
            _pnlSrtStyle.Controls.Add(lblStyleNote);

            _lblAssNote = new Label();
            _lblAssNote.Text = "当前字幕格式不是 SRT（如 ASS/SSA/VTT 等）：使用文件自带样式，无需设置 SRT 样式参数（字体/字号/颜色/描边/阴影/对齐/边距）。\r\n"
                + "如需修改样式请在字幕文件内调整；「负数提前/正数延后(秒)」对其它格式同样生效。";
            _lblAssNote.Location = new Point(16, 112);
            _lblAssNote.Size = new Size(800, 56);
            _lblAssNote.ForeColor = Color.FromArgb(0x55, 0x55, 0x55);
            _lblAssNote.Visible = false;
            _grpBurn.Controls.Add(_lblAssNote);

            _grpSoft = MakeGroup("", 16, 62, 836, 368, p);
            _dgvSoft = new DataGridView();
            _dgvSoft.AllowUserToAddRows = false;
            _dgvSoft.AllowUserToDeleteRows = false;
            _dgvSoft.AllowUserToResizeRows = false;
            _dgvSoft.RowHeadersVisible = false;
            _dgvSoft.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            _dgvSoft.MultiSelect = false;
            _dgvSoft.BackgroundColor = SystemColors.Window;
            _dgvSoft.AllowUserToResizeColumns = true;
            _dgvSoft.ColumnWidthChanged += delegate(object s, DataGridViewColumnEventArgs e)
            {
                if (!_uiLoading && _dgvSoft.IsHandleCreated) _softColsCustomized = true;
            };
            _dgvSoft.Location = new Point(14, 24);
            _dgvSoft.Size = new Size(808, 250);
            var sc0 = new DataGridViewCheckBoxColumn(); sc0.HeaderText = "保留"; sc0.Width = 50;
            var sc1 = new DataGridViewTextBoxColumn(); sc1.HeaderText = "来源"; sc1.Width = 280; sc1.ReadOnly = true;
            var sc2 = new DataGridViewTextBoxColumn(); sc2.HeaderText = "编码"; sc2.Width = 90; sc2.ReadOnly = true;
            var sc3 = new DataGridViewTextBoxColumn(); sc3.HeaderText = "负数提前/正数延后(秒)"; sc3.Width = 164;
            var sc4 = new DataGridViewTextBoxColumn(); sc4.HeaderText = "备注"; sc4.Width = 250; sc4.ReadOnly = true;
            _dgvSoft.Columns.Add(sc0); _dgvSoft.Columns.Add(sc1); _dgvSoft.Columns.Add(sc2); _dgvSoft.Columns.Add(sc3); _dgvSoft.Columns.Add(sc4);
            _dgvSoft.CellEndEdit += delegate { OnSoftGridChanged(); };
            _dgvSoft.CurrentCellDirtyStateChanged += delegate
            {
                if (_dgvSoft.IsCurrentCellDirty)
                    _dgvSoft.CommitEdit(DataGridViewDataErrorContexts.Commit);
            };
            _dgvSoft.CellValueChanged += delegate(object s, DataGridViewCellEventArgs e)
            {
                if (_uiLoading || e.RowIndex < 0) return;
                if (e.ColumnIndex == 0) OnSoftGridChanged();
            };
            _dgvSoft.DataError += delegate(object s, DataGridViewDataErrorEventArgs e) { e.ThrowException = false; };
            _dgvSoft.SelectionChanged += delegate { LoadSoftTrackSettings(); };
            UiGrid.EnableLastColumnDrag(_dgvSoft);
            UiGrid.MarkLastColumn(_dgvSoft);
            _dgvSoft.RowsAdded += delegate { ScheduleTableLayout(); };
            _dgvSoft.RowsRemoved += delegate { ScheduleTableLayout(); };
            _dgvSoft.VisibleChanged += delegate { ScheduleTableLayout(); };
            _grpSoft.Controls.Add(_dgvSoft);
            _btnAddSoftSub = new Button();
            _btnAddSoftSub.Text = "添加外部字幕…";
            _btnAddSoftSub.Location = new Point(14, 284);
            _btnAddSoftSub.Size = new Size(150, 32);
            _btnAddSoftSub.Click += delegate { OnAddSoftSubtitle(); };
            _grpSoft.Controls.Add(_btnAddSoftSub);
            _btnRemoveSoftSub = new Button();
            _btnRemoveSoftSub.Text = "移除选中字幕";
            _btnRemoveSoftSub.Location = new Point(176, 284);
            _btnRemoveSoftSub.Size = new Size(140, 32);
            _btnRemoveSoftSub.Click += delegate { OnRemoveSoftSubtitle(); };
            _grpSoft.Controls.Add(_btnRemoveSoftSub);
            var softNote = new Label();
            softNote.Text = "软字幕可多条，仅 MKV；位图字幕仅原样搬运，不能偏移。";
            softNote.Location = new Point(332, 287);
            softNote.Size = new Size(490, 26);
            softNote.TextAlign = ContentAlignment.MiddleLeft;   // v3.5：与左侧按钮垂直中心对齐
            softNote.ForeColor = Color.FromArgb(0x66, 0x66, 0x66);
            _grpSoft.Controls.Add(softNote);

            // 选中字幕轨逐轨设置：默认轨/强制轨/轨道名称/语言（随 MKV 软字幕封装写入元数据与 disposition）
            MakeLabel("选中轨道：", 14, 324, 84, 24, _grpSoft).TextAlign = ContentAlignment.MiddleLeft;
            _chkSubDefault = new CheckBox();
            _chkSubDefault.Text = "默认轨";
            _chkSubDefault.Location = new Point(104, 324);
            _chkSubDefault.Size = new Size(76, 24);
            _chkSubDefault.CheckedChanged += delegate { OnSoftTrackSettingChanged(); };
            _grpSoft.Controls.Add(_chkSubDefault);
            _chkSubForced = new CheckBox();
            _chkSubForced.Text = "强制轨";
            _chkSubForced.Location = new Point(186, 324);
            _chkSubForced.Size = new Size(76, 24);
            _chkSubForced.CheckedChanged += delegate { OnSoftTrackSettingChanged(); };
            _grpSoft.Controls.Add(_chkSubForced);
            MakeLabel("轨道名称：", 276, 326, 76, 22, _grpSoft).TextAlign = ContentAlignment.MiddleLeft;
            _txtSubName = MakeText(356, 324, 230, 26, _grpSoft);
            _txtSubName.TextChanged += delegate { OnSoftTrackSettingChanged(); };
            MakeLabel("语言：", 602, 326, 60, 22, _grpSoft).TextAlign = ContentAlignment.MiddleLeft;
            _txtSubLang = MakeText(666, 324, 156, 26, _grpSoft);
            _txtSubLang.TextChanged += delegate { OnSoftTrackSettingChanged(); };
        }

        // ======================= 封面页（v2.6） =======================

        private void BuildCoverTab(Panel p)
        {
            // v3.2 封面页重排：上方一行「封面来源」下拉（不使用 / 图片文件 / 视频帧）+ 图片路径行，
            // 取帧滑块与时间行，下方整块留给预览框（尽可能高，便于看清封面）。
            MakeLabel("封面来源：", 16, 15, 84, 26, p);
            _cmbCoverMode = new UiCombo();
            _cmbCoverMode.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbCoverMode.Location = new Point(104, 14);
            _cmbCoverMode.Size = new Size(280, 28);
            _cmbCoverMode.Items.Add("不使用封面");
            _cmbCoverMode.Items.Add("使用图片文件（jpg / png / bmp）");
            _cmbCoverMode.Items.Add("使用视频中的某一帧（按源视频时间轴）");
            _cmbCoverMode.SelectedIndex = 0;
            _cmbCoverMode.SelectedIndexChanged += delegate { OnCoverModeChanged(); };
            p.Controls.Add(_cmbCoverMode);

            _lblCoverNoneHint = MakeLabel("不添加封面（保持源视频原有封面状态）。", 400, 15, 440, 26, p);
            _lblCoverNoneHint.ForeColor = Color.FromArgb(0x66, 0x66, 0x66);

            // 注：InitializeUi 末尾 CompactAllGroups(this,12) 会把组内子控件上移 12、组高减 12，这里按补偿后的最终位置写
            var grpSrc = MakeGroup("", 16, 50, 836, 76, p);
            _grpCoverSrc = grpSrc;
            MakeLabel("图片文件：", 16, 30, 68, 26, grpSrc);
            _txtCoverImage = new UiText();
            _txtCoverImage.Location = new Point(88, 30);
            _txtCoverImage.Size = new Size(626, 26);
            _txtCoverImage.TextChanged += delegate { OnCoverImageTextChanged(); };
            grpSrc.Controls.Add(_txtCoverImage);
            _btnPickCoverImage = MakeButton("浏览…", 724, 28, 90, 30, grpSrc);
            _btnPickCoverImage.Click += delegate { OnPickCoverImage(); };

            var grpFrame = MakeGroup("", 16, 122, 836, 100, p);
            _grpCoverFrame = grpFrame;
            _barCoverFrame = new UiTrackBar();
            _barCoverFrame.Location = new Point(14, 22);
            _barCoverFrame.Size = new Size(626, 38);
            _barCoverFrame.Minimum = 0;
            _barCoverFrame.Maximum = 1000;
            _barCoverFrame.ValueChanged += delegate { OnCoverBarChanged(); };
            _barCoverFrame.DragEnded += delegate { OnCoverBarDragEnded(); };
            grpFrame.Controls.Add(_barCoverFrame);
            _lblCoverTime = MakeLabel("时间(秒)：", 654, 28, 70, 26, grpFrame);
            _txtCoverFrameSec = new UiText();
            _txtCoverFrameSec.Location = new Point(728, 28);
            _txtCoverFrameSec.Size = new Size(92, 26);
            _txtCoverFrameSec.TextAlign = HorizontalAlignment.Right;
            _txtCoverFrameSec.Text = "0";
            _txtCoverFrameSec.Leave += delegate { OnCoverFrameSecLeave(); };
            _txtCoverFrameSec.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; OnCoverFrameSecLeave(); }
            };
            grpFrame.Controls.Add(_txtCoverFrameSec);
            _lblCoverNote = new Label();
            _lblCoverNote.Location = new Point(16, 62);
            _lblCoverNote.Size = new Size(804, 26);
            _lblCoverNote.ForeColor = Color.FromArgb(0x66, 0x66, 0x66);
            grpFrame.Controls.Add(_lblCoverNote);

            var grpPrev = MakeGroup("", 16, 206, 836, 236, p);
            _grpCoverPrev = grpPrev;
            _picCover = new PictureBox();
            _picCover.Location = new Point(14, 22);
            _picCover.Size = new Size(808, 204);
            _picCover.SizeMode = PictureBoxSizeMode.Zoom;
            _picCover.BackColor = Color.FromArgb(0xF7, 0xF7, 0xF7);
            _picCover.BorderStyle = BorderStyle.None;
            grpPrev.Controls.Add(_picCover);
            _picCover.Paint += delegate(object s, PaintEventArgs pe)
            {
                pe.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                Rectangle r = new Rectangle(0, 0, _picCover.Width - 1, _picCover.Height - 1);
                using (System.Drawing.Drawing2D.GraphicsPath gp = UiTheme.RoundedPath(r, _picCover.LogicalToDeviceUnits(UiTheme.Radius)))
                using (Pen pen = new Pen(UiTheme.CardBorder, 1f))
                    pe.Graphics.DrawPath(pen, gp);
            };

            // 初始即按「封面来源」选项决定三组显示/隐藏（默认「不使用封面」→ 全部隐藏）
            UpdateCoverModeUi();
        }

        private static int CoverModeToIndex(CoverMode m)
        {
            if (m == CoverMode.Image) return 1;
            if (m == CoverMode.Frame) return 2;
            return 0;
        }

        private static CoverMode IndexToCoverMode(int idx)
        {
            if (idx == 1) return CoverMode.Image;
            if (idx == 2) return CoverMode.Frame;
            return CoverMode.None;
        }

        /// <summary>当前任务的封面参数（编辑态=编辑任务；草稿=草稿任务；无任务=全局临时封面设置）。</summary>
        private CoverSpec ActiveCover()
        {
            EncodeTask t = ActiveTask();
            if (t != null)
            {
                if (t.Cover == null) t.Cover = new CoverSpec();
                return t.Cover;
            }
            return _coverDraft;
        }

        private readonly CoverSpec _coverDraft = new CoverSpec();

        /// <summary>把任务的封面参数刷新到封面页控件并触发预览刷新（不触发事件）。</summary>
        private void LoadCoverUiFromTask(EncodeTask t)
        {
            CoverSpec c = t != null ? (t.Cover ?? new CoverSpec()) : _coverDraft;
            _uiLoading = true;
            try
            {
                int idx = CoverModeToIndex(c.Mode);
                _cmbCoverMode.SelectedIndex = idx;
                _txtCoverImage.Text = c.ImagePath ?? "";
                _txtCoverFrameSec.Text = c.FrameSeconds.ToString("0.###", CultureInfo.InvariantCulture);
                double dur = t != null && t.SourceInfo != null ? t.SourceInfo.DurationSeconds : 0;
                _barCoverFrame.Maximum = 1000;
                _barCoverFrame.Value = FrameSecondsToBar(c.FrameSeconds, dur);
            }
            finally { _uiLoading = false; }
            // 载入任务/配置后按「封面来源」选项决定三组显示/隐藏
            UpdateCoverModeUi();
            RefreshCoverPanels();
            RequestCoverPreview();
        }

        private static int FrameSecondsToBar(double sec, double dur)
        {
            if (dur <= 0.0005) return 0;
            double f = sec / dur;
            if (f < 0) f = 0;
            if (f > 1) f = 1;
            return (int)Math.Round(f * 1000);
        }

        private static double BarToFrameSeconds(int v, double dur)
        {
            if (dur <= 0.0005) return 0;
            double t = dur * v / 1000.0;
            if (t < 0) t = 0;
            return Math.Round(t, 3);
        }

        /// <summary>按当前模式与任务状态刷新封面页控件使能、提示文字。</summary>
        private void RefreshCoverPanels()
        {
            if (_cmbCoverMode == null) return;
            CoverMode mode = IndexToCoverMode(_cmbCoverMode.SelectedIndex);
            bool none = mode == CoverMode.None;
            bool image = mode == CoverMode.Image;
            bool frame = mode == CoverMode.Frame;
            _lblCoverNoneHint.Visible = none;
            _txtCoverImage.Enabled = image;
            _btnPickCoverImage.Enabled = image;
            _barCoverFrame.Enabled = frame;
            _txtCoverFrameSec.Enabled = frame;
            _lblCoverTime.Enabled = frame;
            EncodeTask t = ActiveTask();
            double dur = t != null && t.SourceInfo != null ? t.SourceInfo.DurationSeconds : 0;
            if (t == null)
            {
                _lblCoverNote.Text = "请先在「文件」页选择源文件后再设置封面（可先选图片文件）。";
                _lblCoverNote.ForeColor = Color.FromArgb(0x66, 0x66, 0x66);
            }
            else
            {
                int w, h;
                CoverPlanner.ComputeOutputSize(t, out w, out h);
                string size = (w > 0 && h > 0) ? (w.ToString(CultureInfo.InvariantCulture) + "×" + h.ToString(CultureInfo.InvariantCulture)) : "未知";
                string fmt = CoverPlanner.CoverIsPng(t) ? "PNG（无损）" : "JPEG（-q:v 2，接近视觉无损）";
                string durText = dur > 0 ? ("视频时长 " + TrimPlanner.FormatTime(dur)) : "视频时长未知";
                string err = CoverPlanner.Validate(t);
                if (err.Length > 0)
                {
                    _lblCoverNote.Text = err;
                    _lblCoverNote.ForeColor = Color.FromArgb(0xC0, 0x30, 0x30);
                }
                else
                {
                    _lblCoverNote.Text = "封面将强制转换为成片分辨率 " + size + "（宽高比不一致时直接拉伸），格式 " + fmt
                        + "；" + durText + "。取帧应用当前旋转、翻转与裁切，不烧录字幕。";
                    _lblCoverNote.ForeColor = Color.FromArgb(0x66, 0x66, 0x66);
                }
            }
        }

        private void OnCoverModeChanged()
        {
            // 「不使用封面」时隐藏 图片文件/取帧/预览 三个组（按需显示）
            UpdateCoverModeUi();
            if (_uiLoading) return;
            CoverSpec c = ActiveCover();
            c.Mode = IndexToCoverMode(_cmbCoverMode.SelectedIndex);
            if (c.Mode == CoverMode.Frame && c.FrameSeconds < 0) c.FrameSeconds = 0;
            CommitCoverChange();
        }

        /// <summary>封面来源变化时按需显示/隐藏图片文件、取帧与预览组。</summary>
        private void UpdateCoverModeUi()
        {
            if (_grpCoverSrc == null || _grpCoverFrame == null || _grpCoverPrev == null || _cmbCoverMode == null) return;
            bool show = _cmbCoverMode.SelectedIndex > 0;
            _grpCoverSrc.Visible = show;
            _grpCoverFrame.Visible = show;
            _grpCoverPrev.Visible = show;
        }

        private void OnCoverImageTextChanged()
        {
            if (_uiLoading) return;
            CoverSpec c = ActiveCover();
            c.ImagePath = _txtCoverImage.Text.Trim();
            if (c.ImagePath.Length > 0 && c.Mode == CoverMode.None)
            {
                // 手动输入路径即视为选择图片模式
                _uiLoading = true;
                try { _cmbCoverMode.SelectedIndex = 1; } finally { _uiLoading = false; }
                c.Mode = CoverMode.Image;
            }
            CommitCoverChange();
        }

        private void OnCoverBarChanged()
        {
            if (_uiLoading) return;
            CoverSpec c = ActiveCover();
            if (c.Mode != CoverMode.Frame) return;
            EncodeTask t = ActiveTask();
            double dur = t != null && t.SourceInfo != null ? t.SourceInfo.DurationSeconds : 0;
            c.FrameSeconds = BarToFrameSeconds(_barCoverFrame.Value, dur);
            _uiLoading = true;
            try { _txtCoverFrameSec.Text = c.FrameSeconds.ToString("0.###", CultureInfo.InvariantCulture); }
            finally { _uiLoading = false; }
        }

        private void OnCoverBarDragEnded()
        {
            if (_uiLoading) return;
            CommitCoverChange();
        }

        private void OnCoverFrameSecLeave()
        {
            if (_uiLoading) return;
            CoverSpec c = ActiveCover();
            double v;
            if (!double.TryParse(_txtCoverFrameSec.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v) || v < 0)
            {
                v = c.FrameSeconds;
                _uiLoading = true;
                try { _txtCoverFrameSec.Text = v.ToString("0.###", CultureInfo.InvariantCulture); } finally { _uiLoading = false; }
            }
            EncodeTask t = ActiveTask();
            double dur = t != null && t.SourceInfo != null ? t.SourceInfo.DurationSeconds : 0;
            if (dur > 0 && v > dur - 0.1) v = Math.Max(0, dur - 0.1);
            if (Math.Abs(v - c.FrameSeconds) < 0.0005)
            {
                _uiLoading = true;
                try { _barCoverFrame.Value = FrameSecondsToBar(c.FrameSeconds, dur); } finally { _uiLoading = false; }
                return;
            }
            c.FrameSeconds = Math.Round(v, 3);
            _uiLoading = true;
            try
            {
                _txtCoverFrameSec.Text = c.FrameSeconds.ToString("0.###", CultureInfo.InvariantCulture);
                _barCoverFrame.Value = FrameSecondsToBar(c.FrameSeconds, dur);
            }
            finally { _uiLoading = false; }
            CommitCoverChange();
        }

        private void OnPickCoverImage()
        {
            using (var dlg = new OpenFileDialog())
            {
                dlg.Title = "选择封面图片（jpg / jpeg / png / bmp）";
                dlg.Filter = CoverPlanner.ImageFilter;
                dlg.CheckFileExists = true;
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                if (!CoverPlanner.IsSupportedImage(dlg.FileName))
                {
                    MessageBox.Show(this, "封面图片仅支持 jpg / jpeg / png / bmp。", AppConfig.EncodeFeatureName);
                    return;
                }
                CoverSpec c = ActiveCover();
                c.Mode = CoverMode.Image;
                c.ImagePath = dlg.FileName;
                _uiLoading = true;
                try
                {
                    _cmbCoverMode.SelectedIndex = 1;
                    _txtCoverImage.Text = dlg.FileName;
                }
                finally { _uiLoading = false; }
                CommitCoverChange();
            }
        }

        /// <summary>封面设置变更后的统一收尾：规范化任务、刷新摘要与预览（图片直接加载，取帧异步抽帧）。</summary>
        private void CommitCoverChange()
        {
            EncodeTask t = ActiveTask();
            if (t != null)
            {
                EncodePlanner.NormalizeTask(t);
                RefreshFileUiFromTask();
                RefreshFileNote();
            }
            RefreshCoverPanels();
            RequestCoverPreview();
        }

        /// <summary>刷新封面预览：按最终封面（成片分辨率、拉伸、旋转/裁切后）显示；异步不阻塞界面。</summary>
        private void RequestCoverPreview()
        {
            if (_picCover == null) return;
            int seq = ++_coverFrameSeq;
            CoverSpec c = ActiveCover();
            EncodeTask t = ActiveTask();
            if (c == null || c.Mode == CoverMode.None)
            {
                ClearCoverPreview();
                return;
            }
            if (c.Mode == CoverMode.Image)
            {
                string path = c.ImagePath ?? "";
                if (path.Length == 0 || !File.Exists(path) || !CoverPlanner.IsSupportedImage(path))
                {
                    ClearCoverPreview();
                    return;
                }
                string ff = _ffmpeg;
                EncodeTask snapshot = t != null ? t.Clone() : null;
                var th = new Thread(delegate()
                {
                    byte[] bytes = null;
                    try
                    {
                        if (!string.IsNullOrEmpty(ff) && File.Exists(ff))
                        {
                            bytes = CaptureCoverBytes(ff, snapshot, c);
                        }
                        else
                        {
                            // FFmpeg 未就绪：退回直接读取原图（不拉伸）
                            bytes = File.ReadAllBytes(path);
                        }
                    }
                    catch { bytes = null; }
                    Ui(delegate
                    {
                        if (_formClosing || IsDisposed || Disposing || seq != _coverFrameSeq) return;
                        SetCoverPreview(bytes);
                    });
                });
                th.IsBackground = true;
                th.Start();
                return;
            }
            // 取帧模式：需要源文件与 FFmpeg
            if (t == null || string.IsNullOrEmpty(t.SourcePath) || t.SourceInfo == null || !t.SourceInfo.Probed)
            {
                ClearCoverPreview();
                return;
            }
            string ffmpeg = _ffmpeg;
            if (string.IsNullOrEmpty(ffmpeg) || !File.Exists(ffmpeg))
            {
                ClearCoverPreview();
                return;
            }
            EncodeTask snap = t.Clone();
            var th2 = new Thread(delegate()
            {
                byte[] bytes = null;
                try { bytes = CaptureCoverBytes(ffmpeg, snap, c); }
                catch { bytes = null; }
                Ui(delegate
                {
                    if (_formClosing || IsDisposed || Disposing || seq != _coverFrameSeq) return;
                    SetCoverPreview(bytes);
                });
            });
            th2.IsBackground = true;
            th2.Start();
        }

        /// <summary>运行封面归一化命令并读回预览图（输出到临时文件后读入内存，随即删除临时文件）。</summary>
        private static byte[] CaptureCoverBytes(string ffmpeg, EncodeTask task, CoverSpec c)
        {
            EncodeTask snap = task != null ? task.Clone() : new EncodeTask();
            snap.Cover = c.Clone();
            string tmp = Path.Combine(AppConfig.TempRoot,
                "cover_preview_" + Guid.NewGuid().ToString("N") + (CoverPlanner.CoverIsPng(snap) ? ".png" : ".jpg"));
            try
            {
                try { Directory.CreateDirectory(AppConfig.TempRoot); } catch { }
                List<string> args = CoverPlanner.BuildNormalizeArgs(snap, tmp);
                var err = new List<string>();
                int code = EncodeEngine.RunSimple(ffmpeg, args, 15000, err);
                if (code != 0 || !File.Exists(tmp)) return null;
                byte[] data = File.ReadAllBytes(tmp);
                return data.Length > 0 ? data : null;
            }
            catch { return null; }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }

        private void SetCoverPreview(byte[] bytes)
        {
            if (_picCover == null) return;
            if (bytes == null || bytes.Length == 0) { ClearCoverPreview(); return; }
            try
            {
                using (var ms = new MemoryStream(bytes))
                using (var tmp = new Bitmap(ms))
                {
                    Image old = _coverImage;
                    _coverImage = new Bitmap(tmp);
                    _picCover.Image = _coverImage;
                    if (old != null) { try { old.Dispose(); } catch { } }
                }
            }
            catch { ClearCoverPreview(); }
        }

        private void ClearCoverPreview()
        {
            if (_picCover != null) _picCover.Image = null;
            Image old = _coverImage;
            _coverImage = null;
            if (old != null) { try { old.Dispose(); } catch { } }
        }

        private void BuildConfigTab(Panel p)
        {
            MakeLabel("配置组：", 16, 24, 72, 28, p);
            _cmbProfile = new UiCombo();
            _cmbProfile.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbProfile.Location = new Point(96, 24);
            _cmbProfile.Size = new Size(UiTheme.ComboWidth, 28);
            _cmbProfile.SelectedIndexChanged += delegate { OnProfileSelected(); };
            p.Controls.Add(_cmbProfile);

            // v3.4：四个配置组按钮统一宽 100、间距 6（视觉整齐）
            _btnProfileSaveAs = MakeButton("另存为新配置…", 334, 23, 100, 30, p);
            _btnProfileSaveAs.Click += delegate { OnProfileSaveAs(); };
            _btnProfileSave = MakeButton("保存修改", 440, 23, 100, 30, p);
            _btnProfileSave.Click += delegate { OnProfileSave(); };
            _btnProfileRename = MakeButton("重命名", 546, 23, 100, 30, p);
            _btnProfileRename.Click += delegate { OnProfileRename(); };
            _btnProfileDelete = MakeButton("删除", 652, 23, 100, 30, p);
            _btnProfileDelete.Click += delegate { OnProfileDelete(); };

            _lblConfigInfo = new Label();
            _lblConfigInfo.Location = new Point(16, 76);
            _lblConfigInfo.Size = new Size(820, 330);
            _lblConfigInfo.ForeColor = Color.FromArgb(0x55, 0x55, 0x55);
            p.Controls.Add(_lblConfigInfo);
            _lblConfigInfo.Text =
                "配置组保存：视频（编码格式、硬/软、硬件编码器、分辨率、帧率、目标码率、预设、输出容器、视频旋转、水平/垂直翻转）、\r\n"
                + "　　　　　　音频默认策略、字幕处理方式与 SRT 样式、并发数。\r\n"
                + "不包含：单个任务的源文件/目标文件路径、「覆盖原文件」勾选、视频封面（图片路径/取帧时刻，这些属于具体任务，随队列保存）。\r\n\r\n"
                + "切换配置组只影响之后新加入队列的任务；已在队列里的任务保持各自参数快照。\r\n"
                + "内置「默认」配置不可删除、不可重命名，但可以修改内容。\r\n\r\n"
                + "配置文件位置：\r\n" + _configPath + "\r\n\r\n"
                + "队列下方的「加入 / 保存 / 读取 / 清除」四个按钮分别用于把当前设置加入队列、手工保存 / 读取 / 清除队列；队列文件位置：\r\n"
                + _queuePath + "\r\n\r\n"
                + "配置组里保存的硬件编码器在当前机器不可用时，不阻止切换、不修改配置内容，\r\n"
                + "该配置生效时自动按软件编码执行并在视频页显著提示。";
        }

        private void BuildQueuePanel()
        {
            // 队列：无标题圆角卡片 + 自绘现代表格（v3.1 去掉 ListView 的方形内框与系统表头）
            // 注：InitializeUi 末尾 UiTheme.CompactAllGroups(this, 12) 会把本组子控件上移 12、组高减 12，
            // 这里按「补偿后」的最终位置写：列表自绘整张圆角卡片（CardEdge）铺满 (0,12,382,470)，底部 4 个按钮 y=447 置顶显示（BringToFront）、卡片最终高 470
            var g = MakeGroup("", 890, 8, 382, 482, this);
            UiTheme.SkinGroupPlain(g);
            g.Anchor = AnchorStyles.Top | AnchorStyles.Right;

            _lvQueue = new UiList();
            // v3.3：列表自绘整张圆角卡片（CardEdge）：表头灰块与卡片圆角描边一体，四周无缝隙
            _lvQueue.CardEdge = true;
            _lvQueue.Location = new Point(0, 12);
            _lvQueue.Size = new Size(382, 470);
            _lvQueue.MultiSelect = false;
            _lvQueue.ColumnWidthChanged += delegate
            {
                if (!_uiLoading && _lvQueue.IsHandleCreated) _queueColsCustomized = true;
            };
            _lvQueue.Columns.Add("#", 34);
            _lvQueue.Columns.Add("源文件", 106);
            _lvQueue.Columns.Add("参数摘要", 124);
            _lvQueue.Columns.Add("状态", 92, true);
            _lvQueue.SelectedIndexChanged += delegate { };

            var menu = new ContextMenuStrip();
            var miEdit = new ToolStripMenuItem("编辑");
            var miUp = new ToolStripMenuItem("上移");
            var miDown = new ToolStripMenuItem("下移");
            var miDel = new ToolStripMenuItem("删除");
            miEdit.Click += delegate { OnQueueEdit(); };
            miUp.Click += delegate { OnQueueMove(-1); };
            miDown.Click += delegate { OnQueueMove(1); };
            miDel.Click += delegate { OnQueueDelete(); };
            menu.Items.Add(miEdit);
            menu.Items.Add(miUp);
            menu.Items.Add(miDown);
            menu.Items.Add(miDel);
            _lvQueue.ContextMenuStrip = menu;
            _lvQueue.DoubleClick += delegate { OnQueueEdit(); };
            _lvQueue.AllowDrop = true;
            _lvQueue.DragEnter += delegate(object s, DragEventArgs e)
            {
                if (e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop))
                    e.Effect = DragDropEffects.Copy;
            };
            _lvQueue.DragDrop += delegate(object s, DragEventArgs e) { OnQueueDrop(e); };
            g.Controls.Add(_lvQueue);

            // 队列底部一行四个等宽等间距按钮：加入 / 保存 / 读取 / 清除（v3.2：加入队列移入队列卡片，文案精简）
            _btnAddQueue = MakeQueueButton("加入", 4, g);
            _btnSaveQueue = MakeQueueButton("保存", 98, g);
            _btnLoadQueue = MakeQueueButton("读取", 192, g);
            _btnClearQueue = MakeQueueButton("清除", 286, g);
            _btnAddQueue.Click += delegate { OnAddToQueue(); };
            _btnSaveQueue.Click += delegate { OnSaveQueue(); };
            _btnLoadQueue.Click += delegate { OnLoadQueue(); };
            _btnClearQueue.Click += delegate { OnClearQueue(); };
            UpdateQueueButtons();
        }

        private Button MakeQueueButton(string text, int x, Control parent)
        {
            var b = new Button();
            b.Text = text;
            b.Location = new Point(x, 447);
            b.Size = new Size(88, 30);
            b.TextAlign = ContentAlignment.MiddleCenter;
            parent.Controls.Add(b);
            b.BringToFront();   // 列表（CardEdge 整卡绘制）先加入，按钮必须在顶层否则被卡片盖住
            return b;
        }

        /// <summary>队列按钮按当前状态启用/禁用：加入需已选择源文件；保存需队列非空；执行中或导入中不允许读取/清除。</summary>
        private void UpdateQueueButtons()
        {
            bool busy = _running || _preparing || _editing || _busyIo;
            if (_btnAddQueue != null) _btnAddQueue.Enabled = !_running && !_preparing && !_editing && _pendingFiles.Count > 0;
            if (_btnSaveQueue != null) _btnSaveQueue.Enabled = !_preparing && !_busyIo && _queue.Count > 0;
            if (_btnLoadQueue != null) _btnLoadQueue.Enabled = !busy;
            if (_btnClearQueue != null) _btnClearQueue.Enabled = !busy && _queue.Count > 0;
            if (_btnLoadQueue != null) _btnLoadQueue.Enabled = !busy;
            if (_btnClearQueue != null) _btnClearQueue.Enabled = !busy && _queue.Count > 0;
            // 正在编辑队列任务时不允许开始编码（须先保存或取消编辑）
            if (_btnStart != null) _btnStart.Enabled = !_running && !_preparing && !_editing;
            RefreshOpenOutButton();
        }

        /// <summary>打开输出文件夹：队列至少有一个已完成任务才可用，打开最近完成任务的输出文件夹。</summary>
        private void RefreshOpenOutButton()
        {
            if (_btnOpenOut == null) return;
            string dir = null;
            for (int i = _queue.Count - 1; i >= 0; i--)
            {
                if (_queue[i].State == QueueItemState.Done)
                {
                    EncodeTask t = _queue[i].Task;
                    if (t != null && !string.IsNullOrEmpty(t.EffectiveTargetPath))
                    {
                        try { dir = Path.GetDirectoryName(t.EffectiveTargetPath); } catch { dir = null; }
                    }
                    break;
                }
            }
            _lastDoneDir = string.IsNullOrEmpty(dir) || !Directory.Exists(dir) ? null : dir;
            _btnOpenOut.Enabled = _lastDoneDir != null;
        }

        private void OnOpenOutFolder()
        {
            if (string.IsNullOrEmpty(_lastDoneDir) || !Directory.Exists(_lastDoneDir)) return;
            try { System.Diagnostics.Process.Start("explorer.exe", "\"" + _lastDoneDir + "\""); } catch { }
        }

        private void BuildWorkPanel()
        {
            int w = ClientSize.Width - 16;
            int top = 538;
            int h = ClientSize.Height - top - 8;
            var g = MakeGroup("", 8, top, w, h, this);
            g.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;

            _pgTotal = new UiProgressBar();
            _pgTotal.Location = new Point(14, 10);
            _pgTotal.Size = new Size(w - 28, 26);
            _pgTotal.Minimum = 0;
            _pgTotal.Maximum = 100;
            _pgTotal.TextFont = this.Font;
            _pgTotal.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            g.Controls.Add(_pgTotal);
            _pgTotal.SetText("总进度：0%", null);

            _lblSlots = new Label();
            _lblSlots.Location = new Point(14, 46);
            _lblSlots.Size = new Size(360, h - 46 - 14);
            _lblSlots.Font = _monoFont;
            _lblSlots.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left;
            g.Controls.Add(_lblSlots);

            // 日志区：无边框 RichTextBox 放进自绘圆角浅边框面板（去掉 FixedSingle 的 3D 灰边）
            _logBox = new Panel();
            _logBox.Location = new Point(386, 46);
            _logBox.Size = new Size(w - 386 - 14, h - 46 - 14);
            _logBox.BackColor = Color.White;
            _logBox.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            g.Controls.Add(_logBox);
            UiTheme.MakeInputBox(_logBox);

            _txtLog = new RichTextBox();
            _txtLog.Location = new Point(1, 1);
            _txtLog.Size = new Size(_logBox.Width - 2, _logBox.Height - 2);
            _txtLog.ReadOnly = true;
            _txtLog.BackColor = Color.White;
            _txtLog.BorderStyle = BorderStyle.None;
            _txtLog.WordWrap = false;
            _txtLog.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            _logBox.Controls.Add(_txtLog);

            // 每秒刷新槽位倒计时（即使 FFmpeg 进度回调稀疏，剩余时间也持续递减）
            _slotTimer = new System.Windows.Forms.Timer();
            _slotTimer.Interval = 1000;
            _slotTimer.Tick += delegate { if (_running) UpdateWorkSlots(); };
        }

        /// <summary>公共操作条（位于配置选项卡之外，切换任意选项卡时都可直接操作）：
        /// 提示横幅（左侧自适应）+ 右侧集中按钮组（加入队列 / 并发数 / 开始编码 / 停止编码，
        /// 编辑态在最右追加 保存修改 / 取消编辑），符合右手操作习惯。</summary>
        private Panel _actionBar;
        private Label _lblConc;

        private void BuildActionBar()
        {
            int w = ClientSize.Width - 16;
            var bar = new Panel();
            bar.Location = new Point(8, 488);
            bar.Size = new Size(w, 48);
            bar.BorderStyle = BorderStyle.None;
            bar.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(bar);
            _actionBar = bar;

            _lblConc = new Label();
            _lblConc.Text = "并发数：";
            _lblConc.Size = new Size(64, 29);
            _lblConc.TextAlign = ContentAlignment.MiddleLeft;
            bar.Controls.Add(_lblConc);

            _cmbConcurrency = new UiCombo();
            _cmbConcurrency.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbConcurrency.Size = new Size(64, 28);
            _cmbConcurrency.Items.Add("1");
            _cmbConcurrency.Items.Add("2");
            _cmbConcurrency.Items.Add("3");
            _cmbConcurrency.Items.Add("4");
            _cmbConcurrency.Items.Add("5");
            _cmbConcurrency.SelectedIndexChanged += delegate { OnConcurrencyChanged(); };
            bar.Controls.Add(_cmbConcurrency);

            _btnStart = new Button();
            _btnStart.Text = "开始编码";
            _btnStart.Font = _boldFont;
            _btnStart.Size = new Size(112, 34);
            _btnStart.Click += delegate { OnStartQueue(); };
            bar.Controls.Add(_btnStart);

            _btnStop = new Button();
            _btnStop.Text = "停止编码";
            _btnStop.Size = new Size(112, 34);
            _btnStop.Enabled = false;
            _btnStop.Click += delegate { OnStopQueue(); };
            bar.Controls.Add(_btnStop);

            _btnOpenOut = new Button();
            _btnOpenOut.Text = "打开输出文件夹";
            _btnOpenOut.Size = new Size(128, 32);
            _btnOpenOut.Enabled = false;
            _btnOpenOut.Click += delegate { OnOpenOutFolder(); };
            bar.Controls.Add(_btnOpenOut);

            _btnSaveEdit = new Button();
            _btnSaveEdit.Text = "保存修改";
            _btnSaveEdit.Size = new Size(96, 32);
            _btnSaveEdit.Visible = false;
            _btnSaveEdit.Click += delegate { OnSaveEdit(); };
            bar.Controls.Add(_btnSaveEdit);

            _btnCancelEdit = new Button();
            _btnCancelEdit.Text = "取消编辑";
            _btnCancelEdit.Size = new Size(96, 32);
            _btnCancelEdit.Visible = false;
            _btnCancelEdit.Click += delegate { OnCancelEdit(); };
            bar.Controls.Add(_btnCancelEdit);

            _lblBanner = new Label();
            _lblBanner.Font = _boldFont;
            _lblBanner.TextAlign = ContentAlignment.MiddleLeft;
            _lblBanner.AutoEllipsis = true;
            _lblBanner.ForeColor = Color.FromArgb(0x1F, 0x4E, 0x79);
            bar.Controls.Add(_lblBanner);

            bar.Resize += delegate { LayoutActionBar(); };
            UiTheme.MakeCard(bar);
            LayoutActionBar();
        }

        /// <summary>操作条重排：按钮组整体靠右集中（从右往左），提示横幅占左侧剩余宽度。</summary>
        private void LayoutActionBar()
        {
            if (_actionBar == null || _btnStart == null) return;
            int right = _actionBar.ClientSize.Width - UiDpi.S(_actionBar, 8);
            int gap = UiDpi.S(_actionBar, 8);
            int x = right;
            if (_btnCancelEdit.Visible)
            {
                x -= _btnCancelEdit.Width;
                _btnCancelEdit.Location = new Point(x, UiDpi.S(_actionBar, 7));
                x -= gap;
            }
            if (_btnSaveEdit.Visible)
            {
                x -= _btnSaveEdit.Width;
                _btnSaveEdit.Location = new Point(x, UiDpi.S(_actionBar, 7));
                x -= gap;
            }
            // 右侧按钮组：打开输出文件夹 ← 停止编码 ← 开始编码 ← 并发数
            x -= _btnOpenOut.Width;
            _btnOpenOut.Location = new Point(x, UiDpi.S(_actionBar, 7));
            x -= gap;
            x -= _btnStop.Width;
            _btnStop.Location = new Point(x, UiDpi.S(_actionBar, 6));
            x -= gap;
            x -= _btnStart.Width;
            _btnStart.Location = new Point(x, UiDpi.S(_actionBar, 6));
            x -= UiDpi.S(_actionBar, 14);
            x -= _cmbConcurrency.Width;
            _cmbConcurrency.Location = new Point(x, UiDpi.S(_actionBar, 10));
            x -= UiDpi.S(_actionBar, 4);
            x -= _lblConc.Width;
            _lblConc.Location = new Point(x, UiDpi.S(_actionBar, 9));
            x -= UiDpi.S(_actionBar, 10);
            int bannerX = UiDpi.S(_actionBar, 10);
            int bannerW = x - UiDpi.S(_actionBar, 10) - bannerX;
            if (bannerW < UiDpi.S(_actionBar, 60)) bannerW = UiDpi.S(_actionBar, 60);
            _lblBanner.Location = new Point(bannerX, UiDpi.S(_actionBar, 6));
            _lblBanner.Size = new Size(bannerW, UiDpi.S(_actionBar, 34));
        }

        // ---------- 表头尺寸自适应（保证任何 DPI 下各列表表头文字都完整显示） ----------

        private static int HeaderTextWidth(Font font, string text)
        {
            return TextRenderer.MeasureText(text ?? "", font).Width;
        }

        /// <summary>按当前字体实测表头文字高度设置表头行高，并按实测宽度分配各列（用户拖过列宽后只调表头行高，不再覆盖列宽）。</summary>
        private void LayoutTableHeaders()
        {
            bool prev = _uiLoading;
            _uiLoading = true;
            try
            {
                LayoutTableHeadersCore();
            }
            finally { _uiLoading = prev; }
        }

        /// <summary>表格竖向滚动条可见时返回其宽度，否则返回 0（用于列宽铺满判定）。</summary>
        private static int GridVScrollWidth(DataGridView g)
        {
            if (g == null) return 0;
            for (int i = 0; i < g.Controls.Count; i++)
            {
                VScrollBar vs = g.Controls[i] as VScrollBar;
                if (vs != null && vs.Visible) return vs.Width;
            }
            return 0;
        }

        /// <summary>行数变化后延迟重排表头/列宽（等滚动条状态稳定后再计算，避免多出横向滚动条或右侧留白）。</summary>
        private void ScheduleTableLayout()
        {
            if (IsDisposed || Disposing) return;
            try
            {
                if (IsHandleCreated)
                    BeginInvoke((MethodInvoker)delegate { if (!IsDisposed && !Disposing) LayoutTableHeaders(); });
                else LayoutTableHeaders();
            }
            catch { }
        }

        private void LayoutTableHeadersCore()
        {
            FitGridHeader(_dgvAudio);
            FitGridHeader(_dgvSoft);
            if (_dgvAudio != null && _dgvAudio.Columns.Count >= 7 && !_audioColsCustomized)
            {
                Font hf = _dgvAudio.ColumnHeadersDefaultCellStyle.Font ?? _dgvAudio.Font;
                int avail = _dgvAudio.ClientSize.Width - UiDpi.S(_dgvAudio, 2) - GridVScrollWidth(_dgvAudio);
                int w0 = Math.Max(UiDpi.S(_dgvAudio, 52), HeaderTextWidth(hf, _dgvAudio.Columns[0].HeaderText) + UiDpi.S(_dgvAudio, 18));
                int w2 = Math.Max(UiDpi.S(_dgvAudio, 84), HeaderTextWidth(hf, _dgvAudio.Columns[2].HeaderText) + UiDpi.S(_dgvAudio, 24));
                int w3 = Math.Max(UiDpi.S(_dgvAudio, 92), HeaderTextWidth(hf, _dgvAudio.Columns[3].HeaderText) + UiDpi.S(_dgvAudio, 18));
                int w4 = Math.Max(UiDpi.S(_dgvAudio, 96), HeaderTextWidth(hf, _dgvAudio.Columns[4].HeaderText) + UiDpi.S(_dgvAudio, 18));
                int w5 = Math.Max(UiDpi.S(_dgvAudio, 150), HeaderTextWidth(hf, _dgvAudio.Columns[5].HeaderText) + UiDpi.S(_dgvAudio, 18));
                int remain = avail - (w0 + w2 + w3 + w4 + w5);
                if (remain < UiDpi.S(_dgvAudio, 200)) remain = UiDpi.S(_dgvAudio, 200);
                int w1 = (int)Math.Round(remain * 0.62);
                int w6 = remain - w1;
                _dgvAudio.Columns[0].Width = w0;
                _dgvAudio.Columns[1].Width = w1;
                _dgvAudio.Columns[2].Width = w2;
                _dgvAudio.Columns[3].Width = w3;
                _dgvAudio.Columns[4].Width = w4;
                _dgvAudio.Columns[5].Width = w5;
                _dgvAudio.Columns[6].Width = w6;
            }
            if (_dgvSoft != null && _dgvSoft.Columns.Count >= 5 && !_softColsCustomized)
            {
                Font hf = _dgvSoft.ColumnHeadersDefaultCellStyle.Font ?? _dgvSoft.Font;
                int avail = _dgvSoft.ClientSize.Width - UiDpi.S(_dgvSoft, 2) - GridVScrollWidth(_dgvSoft);
                int w0 = Math.Max(UiDpi.S(_dgvSoft, 56), HeaderTextWidth(hf, _dgvSoft.Columns[0].HeaderText) + UiDpi.S(_dgvSoft, 26));
                int w2 = Math.Max(UiDpi.S(_dgvSoft, 78), HeaderTextWidth(hf, _dgvSoft.Columns[2].HeaderText) + UiDpi.S(_dgvSoft, 26));
                int w3 = Math.Max(UiDpi.S(_dgvSoft, 144), HeaderTextWidth(hf, _dgvSoft.Columns[3].HeaderText) + UiDpi.S(_dgvSoft, 26));
                int remain = avail - (w0 + w2 + w3);
                if (remain < UiDpi.S(_dgvSoft, 180)) remain = UiDpi.S(_dgvSoft, 180);
                int w1 = (int)Math.Round(remain * 0.55);
                int w4 = remain - w1;
                _dgvSoft.Columns[0].Width = w0;
                _dgvSoft.Columns[1].Width = w1;
                _dgvSoft.Columns[2].Width = w2;
                _dgvSoft.Columns[3].Width = w3;
                _dgvSoft.Columns[4].Width = w4;
            }
            LayoutQueueColumns();
        }

        private static void FitGridHeader(DataGridView g)
        {
            if (g == null) return;
            Font hf = g.ColumnHeadersDefaultCellStyle.Font ?? g.Font;
            int h = TextRenderer.MeasureText("测试Ag", hf).Height + UiDpi.S(g, 14);
            g.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
            g.ColumnHeadersHeight = Math.Max(UiDpi.S(g, 32), h);
            g.ColumnHeadersDefaultCellStyle.WrapMode = DataGridViewTriState.False;
        }

        private void LayoutQueueColumns()
        {
            if (_lvQueue == null || _lvQueue.Columns.Count < 4) return;
            if (_queueColsCustomized) return;
            Font f = _lvQueue.Font;
            int avail = _lvQueue.ClientSize.Width / Math.Max(1, _lvQueue.DeviceDpi) * 96 - 6;
            int w0 = Math.Max(36, HeaderTextWidth(f, _lvQueue.Columns[0].Text) + 22);
            // 状态列要能放下「完成 +100.0%」这类带体积变化的结果
            int w3 = Math.Max(104, Math.Max(
                HeaderTextWidth(f, _lvQueue.Columns[3].Text) + 22,
                Math.Max(HeaderTextWidth(f, "完成 +100.0%"), HeaderTextWidth(f, "编码中 100%")) + 20));
            int w2min = HeaderTextWidth(f, _lvQueue.Columns[2].Text) + 30;
            int rest = avail - w0 - w3;
            if (rest < w2min + 70) rest = w2min + 70;
            int w2 = Math.Max(w2min, (int)Math.Round(rest * 0.44));
            int w1 = rest - w2;
            _lvQueue.Columns[0].Width = w0;
            _lvQueue.Columns[1].Width = w1;
            _lvQueue.Columns[2].Width = w2;
            _lvQueue.Columns[3].Width = w3;
            _lvQueue.Invalidate();
        }

        // ======================= 整窗拖放 =======================

        /// <summary>让整个窗体任意位置（含所有子控件）都接受文件/文件夹拖入，统一走 OnQueueDrop。</summary>
        private void EnableWholeWindowDrop()
        {
            AllowDrop = true;
            DragEnter += OnWholeWindowDragEnter;
            DragDrop += OnWholeWindowDragDrop;
            HookDropRecursive(this);
        }

        private void HookDropRecursive(Control root)
        {
            for (int i = 0; i < root.Controls.Count; i++)
            {
                Control c = root.Controls[i];
                // 子控件自己已处理拖放（队列列表）时不再重复挂，避免同一次拖放触发两次导入
                if (c == _lvQueue) continue;
                c.AllowDrop = true;
                c.DragEnter += OnWholeWindowDragEnter;
                c.DragDrop += OnWholeWindowDragDrop;
                HookDropRecursive(c);
            }
        }

        private void OnWholeWindowDragEnter(object s, DragEventArgs e)
        {
            if (e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop))
                e.Effect = DragDropEffects.Copy;
        }

        private void OnWholeWindowDragDrop(object s, DragEventArgs e)
        {
            OnQueueDrop(e);
        }

        // ======================= 初始化与配置 =======================

        private void OnFormLoad()
        {
            _ffmpeg = FfmpegManager.Find();
            try { OutputPlanner.SweepStaleTemp(); } catch { }
            RefreshProfileCombo();
            LoadAllFromSettings();
            LayoutTableHeaders();
            LoadDraftOrEmpty();
            RefreshQueueList();
            UpdateWorkSlots();

            string ffNote = string.IsNullOrEmpty(_ffmpeg)
                ? "未找到 FFmpeg（将在启动页/开始编码时自动下载完整版约 250 MB）"
                : "FFmpeg：" + _ffmpeg;
            AppendLogLine(Color.FromArgb(0x55, 0x55, 0x55), ffNote);
            if (!string.IsNullOrEmpty(_ffmpeg)) StartHardwareProbeAsync();
            if (_pendingCropRequests != null && _pendingCropRequests.Count > 0)
            {
                // 裁切交接：初始定位到「视频」页，锁定「文件」页不响应用户操作
                SetFileTabEnabled(false);
                if (_tabs != null) _tabs.SelectedIndex = 1;
                AcceptCropRequests(_pendingCropRequests);
            }
            else if (_pendingTrimRequests != null && _pendingTrimRequests.Count > 0)
            {
                // 精确交接：初始定位到「视频」页，锁定「文件」页不响应用户操作（参数由视频/音频/字幕页调整）
                SetFileTabEnabled(false);
                if (_tabs != null) _tabs.SelectedIndex = 1;
                AcceptTrimRequests(_pendingTrimRequests);
            }
        }

        /// <summary>
        /// 接收「视频裁切」交接：按当前配置为裁切区域创建任务（不缩放，裁切决定输出分辨率），
        /// 作为未开始任务加入队列，不自动开始。
        /// </summary>
        private void AcceptCropRequests(List<CropRequest> requests)
        {
            if (requests == null || requests.Count == 0) return;
            var reqs = new List<CropRequest>();
            for (int i = 0; i < requests.Count; i++)
                if (requests[i] != null && !string.IsNullOrEmpty(requests[i].SourcePath)) reqs.Add(requests[i].Clone());
            if (reqs.Count == 0) return;
            string ff = EnsureFfmpegForProbe();
            if (string.IsNullOrEmpty(ff) || !File.Exists(ff))
            {
                SetFileTabEnabled(true);
                AppendLogLine(Color.FromArgb(0xC0, 0x30, 0x30), "FFmpeg 未就绪，无法接收裁切区域。");
                MessageBox.Show(this, "FFmpeg 尚未就绪，无法接收裁切区域。", AppConfig.EncodeFeatureName);
                return;
            }
            EncodeSettings settingsSnapshot = _settings.Clone();
            _busyIo = true;
            UpdateQueueButtons();
            _ioStop = false;
            int seq = ++_ioSeq;
            _lblPendingInfo.ForeColor = Color.FromArgb(0x1F, 0x4E, 0x79);
            _lblPendingInfo.Text = "正在读取裁切源文件媒体信息…";
            string probeExe = ff;
            var th = new Thread(delegate()
            {
                var infos = new List<MediaInfo>();
                Exception err = null;
                try
                {
                    for (int i = 0; i < reqs.Count; i++)
                    {
                        if (_ioStop || seq != _ioSeq || _formClosing) break;
                        MediaInfo info = null;
                        try { info = MediaProbe.Probe(probeExe, reqs[i].SourcePath); }
                        catch { info = null; }
                        infos.Add(info);
                    }
                }
                catch (Exception ex) { err = ex; }
                Ui(delegate { OnCropRequestsProbed(seq, reqs, infos, settingsSnapshot, err); });
            });
            th.IsBackground = true;
            th.Start();
        }

        private void OnCropRequestsProbed(int seq, List<CropRequest> reqs, List<MediaInfo> infos,
            EncodeSettings settingsSnapshot, Exception err)
        {
            if (seq != _ioSeq) return;
            _appending = true;
            try
            {
                _busyIo = false;
                UpdateQueueButtons();
                if (_formClosing || IsDisposed || Disposing) return;
                if (err != null)
                {
                    SetFileTabEnabled(true);
                    AppendLogLine(Color.FromArgb(0xC0, 0x30, 0x30), "接收裁切区域失败：" + err.Message);
                    return;
                }
                var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < _queue.Count; i++)
                {
                    string k = EncodePlanner.QueueKey(_queue[i].Task);
                    if (k.Length > 0) keys.Add(k);
                }
                var newItems = new List<QueuedItem>();
                int failedProbe = 0, dupSkipped = 0;
                for (int i = 0; i < reqs.Count; i++)
                {
                    CropRequest r = reqs[i];
                    MediaInfo info = i < infos.Count ? infos[i] : null;
                    if (info == null || !info.Probed) { failedProbe++; continue; }
                    EncodeTask task = EncodePlanner.CreateTask(r.SourcePath, info, settingsSnapshot.Clone());
                    // 裁切任务固定按裁切区域分辨率输出，不做缩放（只改任务快照，不改配置组）
                    task.Settings.ResolutionMode = "original";
                    task.Settings.CustomWidth = 0;
                    task.Settings.CustomHeight = 0;
                    task.CropEnabled = true;
                    task.CropX = r.X; task.CropY = r.Y; task.CropW = r.W; task.CropH = r.H;
                    task.TargetPathManual = true;
                    task.TargetPath = CropPlanner.DefaultTargetPath(r.SourcePath, r.W, r.H,
                        EncodePlanner.ContainerExtension(task.Settings.Container));
                    SubtitleMatcher.AutoAttachSubtitles(task);
                    ApplyRuntimeHardware(task);
                    EncodePlanner.NormalizeTask(task);
                    ApplyRuntimeHardware(task);
                    EncodePlanner.NormalizeTask(task);
                    if (!task.HasCrop || task.SourceInfo == null || !task.SourceInfo.Probed) { failedProbe++; continue; }
                    string key = EncodePlanner.QueueKey(task);
                    if (key.Length == 0 || !keys.Add(key)) { dupSkipped++; continue; }
                    var qi = new QueuedItem();
                    qi.Task = task;
                    qi.State = QueueItemState.NotStarted;
                    qi.Status = "未开始";
                    qi.Progress = 0;
                    newItems.Add(qi);
                }
                if (newItems.Count == 0)
                {
                    SetFileTabEnabled(true);
                    AppendLogLine(Color.FromArgb(0xC0, 0x30, 0x30),
                        "没有可加入队列的裁切区域（媒体信息探测失败、裁切区域无效或已在队列中）。");
                    return;
                }
                int startIdx = _queue.Count;
                _queue.AddRange(newItems);
                AppendRunItems(newItems, startIdx);
                RefreshQueueList();
                UpdateBanner();
                AppendLogLine(Color.FromArgb(0x1F, 0x6F, 0x3F),
                    "已接收裁切区域 " + newItems.Count.ToString(CultureInfo.InvariantCulture) + " 个（未开始，请设置参数后点「开始编码」）");
                _trimEditIndices.Clear();
                for (int ti = 0; ti < newItems.Count; ti++) _trimEditIndices.Add(startIdx + ti);
                BeginTrimEdit(startIdx);
                if (dupSkipped > 0)
                    AppendLogLine(Color.FromArgb(0x66, 0x66, 0x66),
                        "已跳过重复裁切区域：" + dupSkipped.ToString(CultureInfo.InvariantCulture) + " 个");
                if (failedProbe > 0)
                    AppendLogLine(Color.FromArgb(0xB0, 0x50, 0x00),
                        "无法读取媒体信息或裁切区域无效而跳过：" + failedProbe.ToString(CultureInfo.InvariantCulture) + " 个");
            }
            finally { _appending = false; }
        }

        /// <summary>
        /// 接收「视频截取」精确重编码交接的区间：按当前配置为每个区间创建任务（带截取参数与独立目标路径），
        /// 作为未开始任务加入队列，不自动开始。
        /// </summary>
        private void AcceptTrimRequests(List<TrimRequest> requests)
        {
            if (requests == null || requests.Count == 0) return;
            var reqs = new List<TrimRequest>();
            for (int i = 0; i < requests.Count; i++)
            {
                if (requests[i] != null && !string.IsNullOrEmpty(requests[i].SourcePath)) reqs.Add(requests[i]);
            }
            if (reqs.Count == 0) return;
            string ff = EnsureFfmpegForProbe();
            if (string.IsNullOrEmpty(ff) || !File.Exists(ff))
            {
                SetFileTabEnabled(true);
                AppendLogLine(Color.FromArgb(0xC0, 0x30, 0x30), "FFmpeg 未就绪，无法接收截取区间。");
                MessageBox.Show(this, "FFmpeg 尚未就绪，无法接收截取区间。", AppConfig.EncodeFeatureName);
                return;
            }
            EncodeSettings settingsSnapshot = _settings.Clone();
            _busyIo = true;
            UpdateQueueButtons();
            _ioStop = false;
            int seq = ++_ioSeq;
            _lblPendingInfo.ForeColor = Color.FromArgb(0x1F, 0x4E, 0x79);
            _lblPendingInfo.Text = "正在读取截取源文件媒体信息…";

            var th = new Thread(delegate()
            {
                var infos = new List<MediaInfo>();
                Exception err = null;
                try
                {
                    // 同一源文件只探测一次
                    string lastPath = null;
                    MediaInfo lastInfo = null;
                    for (int i = 0; i < reqs.Count; i++)
                    {
                        if (_ioStop || seq != _ioSeq || _formClosing) break;
                        string sp = reqs[i].SourcePath;
                        MediaInfo info;
                        if (lastInfo != null && string.Equals(sp, lastPath, StringComparison.OrdinalIgnoreCase))
                            info = lastInfo;
                        else
                        {
                            try { info = MediaProbe.Probe(ff, sp); }
                            catch { info = null; }
                            lastPath = sp;
                            lastInfo = info;
                        }
                        infos.Add(info);
                    }
                }
                catch (Exception ex) { err = ex; }
                Ui(delegate { OnTrimRequestsProbed(seq, reqs, infos, settingsSnapshot, err); });
            });
            th.IsBackground = true;
            th.Start();
        }

        private void OnTrimRequestsProbed(int seq, List<TrimRequest> reqs, List<MediaInfo> infos,
            EncodeSettings settingsSnapshot, Exception err)
        {
            if (seq != _ioSeq) return;
            _appending = true;
            try
            {
                _busyIo = false;
                UpdateQueueButtons();
                if (_formClosing || IsDisposed || Disposing) return;
                if (err != null)
                {
                    AppendLogLine(Color.FromArgb(0xC0, 0x30, 0x30), "接收截取区间失败：" + err.Message);
                    return;
                }
                var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < _queue.Count; i++)
                {
                    string k = EncodePlanner.QueueKey(_queue[i].Task);
                    if (k.Length > 0) keys.Add(k);
                }
                var newItems = new List<QueuedItem>();
                int failedProbe = 0, dupSkipped = 0;
                for (int i = 0; i < reqs.Count; i++)
                {
                    TrimRequest r = reqs[i];
                    MediaInfo info = i < infos.Count ? infos[i] : null;
                    if (info == null || !info.Probed) { failedProbe++; continue; }
                    EncodeTask task = EncodePlanner.CreateTask(r.SourcePath, info, settingsSnapshot.Clone());
                    double dur = TrimPlanner.DurationFromStartEnd(r.StartSeconds, r.EndSeconds);
                    task.TrimStartSeconds = r.StartSeconds;
                    task.TrimDurationSeconds = dur;
                    // 每个区间独立目标路径：<源目录>\encoded\<原名>_<开始>-<结束>.<容器扩展名>
                    task.TargetPathManual = true;
                    task.TargetPath = TrimPlanner.DefaultTargetPath(r.SourcePath, r.StartSeconds, r.EndSeconds,
                        EncodePlanner.ContainerExtension(task.Settings.Container));
                    SubtitleMatcher.AutoAttachSubtitles(task);
                    ApplyRuntimeHardware(task);
                    EncodePlanner.NormalizeTask(task);
                    ApplyRuntimeHardware(task);
                    EncodePlanner.NormalizeTask(task);
                    if (task.SourceInfo == null || !task.SourceInfo.Probed) { failedProbe++; continue; }
                    string key = EncodePlanner.QueueKey(task);
                    if (key.Length == 0 || !keys.Add(key)) { dupSkipped++; continue; }
                    var qi = new QueuedItem();
                    qi.Task = task;
                    qi.State = QueueItemState.NotStarted;
                    qi.Status = "未开始";
                    qi.Progress = 0;
                    newItems.Add(qi);
                }
                if (newItems.Count == 0)
                {
                    SetFileTabEnabled(true);
                    AppendLogLine(Color.FromArgb(0xC0, 0x30, 0x30), "没有可加入队列的截取区间（媒体信息探测失败或已在队列中）。");
                    return;
                }
                int startIdx = _queue.Count;
                _queue.AddRange(newItems);
                AppendRunItems(newItems, startIdx);
                RefreshQueueList();
                UpdateBanner();
                AppendLogLine(Color.FromArgb(0x1F, 0x6F, 0x3F),
                    "已接收截取区间 " + newItems.Count.ToString(CultureInfo.InvariantCulture) + " 个（未开始，请设置参数后点「开始编码」）");
                // 自动进入首个截取任务的编辑态：视频/音频/字幕页直接作用于该任务（文件页已锁定）
                _trimEditIndices.Clear();
                for (int ti = 0; ti < newItems.Count; ti++) _trimEditIndices.Add(startIdx + ti);
                BeginTrimEdit(startIdx);
                if (dupSkipped > 0)
                    AppendLogLine(Color.FromArgb(0x66, 0x66, 0x66),
                        "已跳过重复区间：" + dupSkipped.ToString(CultureInfo.InvariantCulture) + " 个");
                if (failedProbe > 0)
                    AppendLogLine(Color.FromArgb(0xB0, 0x50, 0x00),
                        "无法读取媒体信息而跳过：" + failedProbe.ToString(CultureInfo.InvariantCulture) + " 个");
            }
            finally { _appending = false; }
        }

        /// <summary>精确交接后自动进入队列首个截取任务的编辑态，视频/音频/字幕页直接编辑该任务；文件页保持锁定。</summary>
        private void BeginTrimEdit(int queueIndex)
        {
            if (queueIndex < 0 || queueIndex >= _queue.Count) return;
            if (_running || _editing) return;
            QueuedItem q = _queue[queueIndex];
            if (q == null || q.Task == null) return;
            _editIndex = queueIndex;
            _editTask = q.Task.Clone();
            _editing = true;
            _trimAutoEdit = true;
            UpdateBanner();
            if (_btnSaveEdit != null) _btnSaveEdit.Visible = true;
            if (_btnCancelEdit != null) _btnCancelEdit.Visible = true;
            LayoutActionBar();
            LoadTaskIntoUi(_editTask, true);
            RefreshQueueList();
            UpdateBanner();
        }

        /// <summary>后台探测硬件编码器（不阻塞界面）；完成前硬件配置不被强制降级为软件。</summary>
        private void StartHardwareProbeAsync()
        {
            string ff = _ffmpeg;
            if (string.IsNullOrEmpty(ff) || !File.Exists(ff))
            {
                _probeGen++;
                _probing = false;
                _probe = null;
                _probeReady = false;
                RefreshHwHint();
                return;
            }
            if (_probeReady && string.Equals(_probeExe, ff, StringComparison.OrdinalIgnoreCase)) return;
            if (_probing && string.Equals(_probingExe, ff, StringComparison.OrdinalIgnoreCase)) return;

            _probing = true;
            _probingExe = ff;
            _probeReady = false;
            int gen = ++_probeGen;
            RefreshHwHint();

            var th = new Thread(delegate()
            {
                // 能力由启动页每天探测一次并写入程序目录 hardware_capability.xml；这里只读，不再现场探测
                GpuCapability cap = null;
                try { cap = GpuCapabilityProbe.GetCached(ff); } catch { }
                HardwareProbe hp;
                try { hp = GpuCapabilityProbe.HardwareFor(cap); }
                catch { hp = new HardwareProbe(); }
                Ui(delegate { OnHardwareProbeDone(gen, ff, hp, cap); });
            });
            th.IsBackground = true;
            th.Start();
        }

        private void OnHardwareProbeDone(int gen, string exe, HardwareProbe hp, GpuCapability cap)
        {
            if (gen != _probeGen) return;
            _probing = false;
            _probe = hp;
            _capability = cap;
            _probeExe = exe;
            _probeReady = true;
            if (!IsDisposed && !Disposing && hp != null)
            {
                AppendLogLine(Color.FromArgb(0x55, 0x55, 0x55),
                    hp.Describe(VideoCodecKind.H264) + "；" + hp.Describe(VideoCodecKind.H265));
            }

            EncodeSettings s = ActiveSettingsForVideo();
            if (_editing && _editTask != null)
            {
                EnsureDefaultHardware(_editTask.Settings);
                ApplyRuntimeHardware(_editTask);
                EncodePlanner.NormalizeTask(_editTask);
                RefreshVideoDerivedUi(_editTask);
                RefreshFileNote();
            }
            else
            {
                EnsureDefaultHardware(_settings);
                if (_draft != null)
                {
                    EnsureDefaultHardware(_draft.Settings);
                    ApplyRuntimeHardware(_draft);
                    EncodePlanner.NormalizeTask(_draft);
                    RefreshVideoDerivedUi(_draft);
                    RefreshFileUiFromTask();
                    RefreshFileNote();
                }
            }
            RebuildHardwareCombo(s.VideoCodec, s.Hardware);
            RebuildDecodeCombo();
            RefreshHwHint();

            if (_pendingStartAfterProbe && !_running && !_preparing && !_formClosing)
            {
                _pendingStartAfterProbe = false;
                OnStartQueue();
            }
        }

        private void RefreshProfileCombo()
        {
            _uiLoading = true;
            try
            {
                _cmbProfile.Items.Clear();
                for (int i = 0; i < _store.Profiles.Count; i++) _cmbProfile.Items.Add(_store.Profiles[i].Name);
                int idx = 0;
                for (int i = 0; i < _store.Profiles.Count; i++)
                    if (_store.Profiles[i].Name == _store.CurrentProfile) { idx = i; break; }
                if (_cmbProfile.Items.Count > 0) _cmbProfile.SelectedIndex = idx;
            }
            finally { _uiLoading = false; }
        }

        private bool SaveStore()
        {
            try { _store.Save(_configPath); return true; }
            catch (Exception ex)
            {
                AppendLogLine(Color.FromArgb(0xC0, 0x30, 0x30), "配置保存失败：" + ex.Message);
                return false;
            }
        }

        private bool SaveStoreOrReport()
        {
            if (SaveStore()) return true;
            MessageBox.Show(this, "配置保存失败（详见下方日志）。本次更改仅在当前窗口内有效，重启后不会保留。",
                AppConfig.EncodeFeatureName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }

        private bool ConfigOperationBlocked()
        {
            if (_running || _preparing)
            {
                MessageBox.Show(this, "队列正在执行中，不能切换或修改配置组。", AppConfig.EncodeFeatureName);
                return true;
            }
            if (_editing)
            {
                MessageBox.Show(this, "正在编辑队列任务，请先保存或取消编辑。", AppConfig.EncodeFeatureName);
                return true;
            }
            return false;
        }

        private void RevertProfileCombo()
        {
            _uiLoading = true;
            try
            {
                for (int i = 0; i < _cmbProfile.Items.Count; i++)
                {
                    if (string.Equals(Convert.ToString(_cmbProfile.Items[i]), _store.CurrentProfile, StringComparison.Ordinal))
                    {
                        _cmbProfile.SelectedIndex = i;
                        break;
                    }
                }
            }
            finally { _uiLoading = false; }
        }

        private void CommitSettingsToProfile()
        {
            EncodeProfile p = _store.Find(_store.CurrentProfile);
            if (p == null) return;
            p.Settings = _settings.Clone();
            _store.CurrentProfile = p.Name;
        }

        // ======================= 视频页/配置同步 =======================

        private EncodeSettings ActiveSettingsForVideo()
        {
            return _editing ? _editTask.Settings : _settings;
        }

        private EncodeTask ActiveTask()
        {
            return _editing ? _editTask : _draft;
        }

        /// <summary>把 _settings 刷新到视频页控件（不触发事件）。</summary>
        private void LoadVideoUiFromSettings(EncodeSettings s)
        {
            _uiLoading = true;
            try
            {
                _cmbCodec.SelectedIndex = s.VideoCodec == VideoCodecKind.Copy ? 2
                    : (s.VideoCodec == VideoCodecKind.H265 ? 1 : 0);
                _cmbHwMode.SelectedIndex = s.UseHardware ? 1 : 0;
                RebuildHardwareCombo(s.VideoCodec, s.Hardware);
                RebuildDecodeCombo();
                _cmbScaleMode.SelectedIndex = s.ScaleMode == ScaleModeKind.Cpu ? 1
                    : (s.ScaleMode == ScaleModeKind.Gpu ? 2 : 0);
                _cmbBitDepth.SelectedIndex = s.BitDepthMode == BitDepthKind.Eight ? 1
                    : (s.BitDepthMode == BitDepthKind.Ten ? 2 : 0);
                _cmbContainer.SelectedIndex = s.Container == EncodeContainer.Mkv ? 1 : 0;
                _cmbRotation.SelectedIndex = RotationToIndex(s.RotationMode);
                _chkFlipH.Checked = s.FlipHorizontal;
                _chkFlipV.Checked = s.FlipVertical;

                int resIdx = 0;
                if (s.ResolutionMode == "1080p") resIdx = 1;
                else if (s.ResolutionMode == "720p") resIdx = 2;
                else if (s.ResolutionMode == "480p") resIdx = 3;
                else if (s.ResolutionMode == "custom") resIdx = 4;
                _cmbResolution.SelectedIndex = resIdx;
                _txtWidth.Text = s.CustomWidth.ToString(CultureInfo.InvariantCulture);
                _txtHeight.Text = s.CustomHeight.ToString(CultureInfo.InvariantCulture);
                bool customRes = resIdx == 4;
                _txtWidth.Enabled = customRes;
                _txtHeight.Enabled = customRes;
                UpdateResolutionDisplay();

                int fpsIdx = 0;
                if (s.Fps > 0)
                {
                    double[] std = StdFpsValues();
                    bool found = false;
                    for (int i = 0; i < std.Length; i++)
                    {
                        if (Math.Abs(std[i] - s.Fps) < 0.001) { fpsIdx = i + 1; found = true; break; }
                    }
                    if (!found) fpsIdx = 6;
                    _txtFps.Text = s.Fps.ToString("0.###", CultureInfo.InvariantCulture);
                }
                else
                {
                    _txtFps.Text = "";
                }
                _cmbFps.SelectedIndex = fpsIdx;
                _txtFps.Enabled = fpsIdx == 6;

                _cmbBitrate.Text = EncodePlanner.KbpsLabel(s.BitrateKbps);
                RebuildPresetCombo(s.UseHardware, s.UseHardware ? s.PresetHardware : s.PresetSoftware);
            }
            finally { _uiLoading = false; }
            RefreshCopyModeUi();
            RefreshHwHint();
        }

        /// <summary>探测完成后补全默认硬件编码器：配置为「未指定(None)」时写入该格式下首个可用编码器，
        /// 避免之后被误判为「当前不可用」而回退软件；已明确配置但不可用的保持配置内容不变（按文档提示回退）。</summary>
        private void EnsureDefaultHardware(EncodeSettings s)
        {
            if (s == null || !_probeReady || _probe == null) return;
            if (s.Hardware != HardwareKind.None) return;
            HardwareKind first = _probe.FirstAvailable(s.VideoCodec);
            if (first != HardwareKind.None) s.Hardware = first;
        }

        private void RebuildHardwareCombo(VideoCodecKind codec, HardwareKind selected)
        {
            bool prev = _uiLoading;
            _uiLoading = true;
            try
            {
                _hwChoices.Clear();
                _cmbHardware.Items.Clear();
                if (_probeReady && _probe != null)
                {
                    List<HardwareKind> avail = _probe.AvailableFor(codec);
                    for (int i = 0; i < avail.Count; i++)
                    {
                        _hwChoices.Add(avail[i]);
                        _cmbHardware.Items.Add(EncodePlanner.HardwareLabel(avail[i]));
                    }
                }
                int sel = -1;
                for (int i = 0; i < _hwChoices.Count; i++)
                    if (_hwChoices[i] == selected) { sel = i; break; }
                if (sel >= 0) _cmbHardware.SelectedIndex = sel;
                else if (_cmbHardware.Items.Count > 0) _cmbHardware.SelectedIndex = 0;
                _cmbHardware.Enabled = _cmbHwMode.SelectedIndex == 1 && _cmbHardware.Items.Count > 0;
            }
            finally { _uiLoading = prev; }
        }

        /// <summary>硬件解码下拉只列出启动页实测通过的解码方式。</summary>
        private void RebuildDecodeCombo()
        {
            if (_cmbDecode == null) return;
            EncodeSettings s = _settings != null ? _settings : new EncodeSettings();
            bool prev = _uiLoading;
            _uiLoading = true;
            try
            {
                _cmbDecode.Items.Clear();
                _cmbDecode.Items.Add("自动（推荐）");
                _cmbDecode.Items.Add("关闭（软件解码）");
                if (_capability != null)
                    for (int i = 0; i < _capability.Decoders.Count; i++)
                        _cmbDecode.Items.Add(_capability.Decoders[i]);
                int sel = 0;
                if (s.DecodeMode == DecodeModeKind.Off) sel = 1;
                else if (s.DecodeMode != DecodeModeKind.Auto)
                {
                    string nm = EncodePlanner.DecodeHwaccelName(s.DecodeMode);
                    int idx = _cmbDecode.Items.IndexOf(nm);
                    if (idx >= 0) sel = idx;
                }
                if (sel >= _cmbDecode.Items.Count) sel = 0;
                _cmbDecode.SelectedIndex = sel;
            }
            finally { _uiLoading = prev; }
        }

        /// <summary>解码/缩放/位深三个下拉的变更：写回当前设置并重算提示与派生界面。</summary>
        private void OnPipelineControlChanged()
        {
            if (_uiLoading) return;
            EncodeSettings s = ActiveSettingsForVideo();
            if (s == null) return;
            int di = _cmbDecode != null ? _cmbDecode.SelectedIndex : 0;
            DecodeModeKind dm = DecodeModeKind.Auto;
            if (di == 1) dm = DecodeModeKind.Off;
            else if (di > 1 && _cmbDecode != null)
                dm = EncodePlanner.DecodeModeFromHwaccel(Convert.ToString(_cmbDecode.Items[di], CultureInfo.InvariantCulture));
            s.DecodeMode = dm;
            int si = _cmbScaleMode != null ? _cmbScaleMode.SelectedIndex : 0;
            s.ScaleMode = si == 1 ? ScaleModeKind.Cpu : (si == 2 ? ScaleModeKind.Gpu : ScaleModeKind.Auto);
            int bi = _cmbBitDepth != null ? _cmbBitDepth.SelectedIndex : 0;
            s.BitDepthMode = bi == 1 ? BitDepthKind.Eight : (bi == 2 ? BitDepthKind.Ten : BitDepthKind.Auto);
            if (_editing && _editTask != null)
            {
                EncodePlanner.NormalizeTask(_editTask);
                RefreshVideoDerivedUi(_editTask);
            }
            else
            {
                _settings.Sanitize();
                if (_draft != null)
                {
                    _draft.Settings = _settings.Clone();
                    EncodePlanner.NormalizeTask(_draft);
                    RefreshVideoDerivedUi(_draft);
                }
            }
            RefreshHwHint();
        }

        private void RebuildPresetCombo(bool hardware, string selected)
        {
            bool prev = _uiLoading;
            _uiLoading = true;
            try
            {
                _cmbPreset.Items.Clear();
                string[] list = hardware ? EncodePlanner.HardwarePresetList() : EncodePlanner.SoftwarePresetList();
                for (int i = 0; i < list.Length; i++) _cmbPreset.Items.Add(list[i]);
                int idx = 0;
                for (int i = 0; i < list.Length; i++) if (list[i] == selected) { idx = i; break; }
                if (_cmbPreset.Items.Count > 0) _cmbPreset.SelectedIndex = idx;
            }
            finally { _uiLoading = prev; }
        }

        private void RefreshHwHint()
        {
            EncodeSettings s = _editing ? _editTask.Settings : _settings;
            if (string.IsNullOrEmpty(_ffmpeg) || !File.Exists(_ffmpeg))
            {
                _lblHwNote.Text = "尚未探测硬件编码器（未找到 FFmpeg）";
                _lblHwNote.ForeColor = Color.FromArgb(0x55, 0x55, 0x55);
                _lblVideoNote.Text = "运行编码需要 FFmpeg；可在启动页等待自动下载或开始编码时自动下载。";
                FitVideoNoteHeight();
                return;
            }
            if (!_probeReady || _probe == null)
            {
                _lblHwNote.Text = "正在后台探测硬件编码器（界面可继续操作）…";
                _lblHwNote.ForeColor = Color.FromArgb(0x55, 0x55, 0x55);
                if (_editing)
                    _lblVideoNote.Text = "正在编辑队列任务：参数修改只影响该任务。";
                else
                    _lblVideoNote.Text = "码率固定单遍 VBR（-b:v / -maxrate / -bufsize 2×）。当前配置组："
                        + _store.CurrentProfile + "；参数修改影响之后新加入队列的任务。";
                FitVideoNoteHeight();
                return;
            }
            _lblHwNote.Text = _probe.Describe(s.VideoCodec);
            if (s.UseHardware)
            {
                if (!_probe.IsAvailable(s.VideoCodec, s.Hardware))
                {
                    string hwName = s.Hardware == HardwareKind.None ? "硬件" : EncodePlanner.HardwareLabel(s.Hardware);
                    _lblHwNote.Text = "硬件编码（" + EncodePlanner.VideoCodecLabel(s.VideoCodec) + " " + hwName
                        + "）当前不可用，本次已回退软件编码执行（配置内容不变）";
                    _lblHwNote.ForeColor = Color.FromArgb(0xC0, 0x30, 0x30);
                }
                else _lblHwNote.ForeColor = Color.FromArgb(0x1F, 0x6F, 0x3F);
            }
            else _lblHwNote.ForeColor = Color.FromArgb(0x55, 0x55, 0x55);

            if (_editing)
                _lblVideoNote.Text = "正在编辑队列任务：参数修改只影响该任务。";
            else
                _lblVideoNote.Text = "码率固定单遍 VBR（-b:v / -maxrate / -bufsize 2×）。当前配置组："
                    + _store.CurrentProfile + "；参数修改影响之后新加入队列的任务。";
            // 界面显示的链路与命令构造共用同一个 PlanGpuPath，避免「显示是 GPU、实际跑 CPU」
            EncodeTask activeForPath = ActiveTask();
            if (activeForPath != null && _lblVideoNote != null)
            {
                GpuPathPlan gp = EncodePlanner.PlanGpuPath(activeForPath, _capability, !s.UseHardware);
                string pix = activeForPath.SourceInfo != null ? activeForPath.SourceInfo.PixFmt : "";
                string mode = s.VideoCodec == VideoCodecKind.Copy ? "不适用（视频流复制）"
                    : (s.BitDepthMode == BitDepthKind.Auto
                        ? "自动按源推荐（当前源 " + (string.IsNullOrEmpty(pix) ? "未知" : pix) + " → "
                            + gp.BitDepth.ToString(CultureInfo.InvariantCulture) + "bit）"
                        : "手动指定 " + gp.BitDepth.ToString(CultureInfo.InvariantCulture) + "bit");
                // 三行固定内容：码率/配置说明、本次链路、位深推荐；位深独立成行不再挤压链路文字
                _lblVideoNote.Text += "\r\n本次：" + gp.Describe;
                if (!string.IsNullOrEmpty(gp.Warning)) _lblVideoNote.Text += "（" + gp.Warning + "）";
                _lblVideoNote.Text += "\r\n位深：" + mode;
            }
            if (activeForPath != null && activeForPath.HasCrop)
                _lblVideoNote.Text += "\r\n裁切任务按裁切区域分辨率输出，不缩放（分辨率设置已禁用）。";
            FitVideoNoteHeight();
        }

        private void LoadAllFromSettings()
        {
            LoadVideoUiFromSettings(_settings);
            LoadSubtitleStyleUi(_settings.SubtitleStyle);
            _cmbSubMode.SelectedIndex = SubModeToIndex(_settings.DefaultSubtitleMode);
            _uiLoading = true;
            try
            {
                int cidx = _settings.Concurrency - 1;
                if (cidx < 0) cidx = 0;
                if (cidx > 4) cidx = 4;
                _cmbConcurrency.SelectedIndex = cidx;
            }
            finally { _uiLoading = false; }
            _concurrency = _settings.Concurrency;
            LoadAudioGrid(ActiveTask());
            UpdateWorkSlots();
        }

        private static int SubModeToIndex(SubtitleMode m)
        {
            if (m == SubtitleMode.Burn) return 1;
            if (m == SubtitleMode.Soft) return 2;
            return 0;
        }

        private static SubtitleMode IndexToSubMode(int idx)
        {
            if (idx == 1) return SubtitleMode.Burn;
            if (idx == 2) return SubtitleMode.Soft;
            return SubtitleMode.None;
        }

        private void LoadSubtitleStyleUi(SubtitleStyle st)
        {
            if (st == null) return;
            _uiLoading = true;
            try
            {
                _txtFont.Text = st.FontName;
                _numFontSize.Value = Math.Min(_numFontSize.Maximum, Math.Max(_numFontSize.Minimum, st.FontSize));
                _numOutlineW.Value = Math.Min(_numOutlineW.Maximum, Math.Max(_numOutlineW.Minimum, (decimal)st.OutlineWidth));
                _numShadow.Value = Math.Min(_numShadow.Maximum, Math.Max(_numShadow.Minimum, (decimal)st.Shadow));
                _numMarginL.Value = Math.Min(_numMarginL.Maximum, Math.Max(_numMarginL.Minimum, st.MarginL));
                _numMarginR.Value = Math.Min(_numMarginR.Maximum, Math.Max(_numMarginR.Minimum, st.MarginR));
                _numMarginV.Value = Math.Min(_numMarginV.Maximum, Math.Max(_numMarginV.Minimum, st.MarginV));
                int[] vals = AlignValues();
                int idx = 7;
                for (int i = 0; i < vals.Length; i++) if (vals[i] == st.Alignment) { idx = i; break; }
                _cmbAlign.SelectedIndex = idx;
                _btnPrimaryColor.BackColor = Color.FromArgb(st.PrimaryColor);
                _btnPrimaryColor.Text = EncodePlanner.ColorHex(st.PrimaryColor);
                _btnPrimaryColor.ForeColor = Brightness(st.PrimaryColor) > 140 ? Color.Black : Color.White;
                _btnOutlineColor.BackColor = Color.FromArgb(st.OutlineColor);
                _btnOutlineColor.Text = EncodePlanner.ColorHex(st.OutlineColor);
                _btnOutlineColor.ForeColor = Brightness(st.OutlineColor) > 140 ? Color.Black : Color.White;
            }
            finally { _uiLoading = false; }
        }

        private static int Brightness(int rgb)
        {
            int r = (rgb >> 16) & 0xFF, g = (rgb >> 8) & 0xFF, b = rgb & 0xFF;
            return (r * 299 + g * 587 + b * 114) / 1000;
        }

        /// <summary>视频流复制模式下禁用一切「需要重编码/重渲染」的参数控件。</summary>
        private void RefreshCopyModeUi()
        {
            bool copy = _cmbCodec != null && _cmbCodec.SelectedIndex == 2;
            EncodeTask active = ActiveTask();
            bool hasCrop = active != null && active.HasCrop;
            var list = new List<Control>();
            list.Add(_cmbHwMode);
            list.Add(_cmbResolution); list.Add(_chkLockAspect);
            list.Add(_cmbFps); list.Add(_cmbBitrate); list.Add(_cmbPreset);
            list.Add(_cmbDecode); list.Add(_cmbScaleMode); list.Add(_cmbBitDepth);
            for (int i = 0; i < list.Count; i++)
                if (list[i] != null) list[i].Enabled = !copy && !(hasCrop && (list[i] == _cmbResolution || list[i] == _chkLockAspect));
            // 硬件编码器下拉另由 RebuildHardwareCombo 管理「有可用项才启用」，copy 时强制禁用
            if (_cmbHardware != null)
                _cmbHardware.Enabled = !copy && _cmbHwMode != null
                    && _cmbHwMode.SelectedIndex == 1 && _cmbHardware.Items.Count > 0;
            if (_txtWidth != null) _txtWidth.Enabled = !copy && !hasCrop && _cmbResolution.SelectedIndex == 4;
            if (_txtHeight != null) _txtHeight.Enabled = !copy && !hasCrop && _cmbResolution.SelectedIndex == 4;
            if (_txtFps != null) _txtFps.Enabled = !copy && _cmbFps.SelectedIndex == 6;
        }

        private void OnVideoControlChanged()
        {
            if (_uiLoading) return;
            EncodeSettings s = ActiveSettingsForVideo();
            // 编码格式
            s.VideoCodec = _cmbCodec.SelectedIndex == 2 ? VideoCodecKind.Copy
                : (_cmbCodec.SelectedIndex == 1 ? VideoCodecKind.H265 : VideoCodecKind.H264);
            // 旋转/翻转必须重编码：与裁切一致，选 copy 时自动改为 H.265
            ForceH265ForVideoTransformIfNeeded(s);
            s.UseHardware = _cmbHwMode.SelectedIndex == 1;

            // 硬件列表按新格式重建，并记录选择
            bool prev = _uiLoading;
            _uiLoading = true;
            HardwareKind curHw = _cmbHardware.SelectedIndex >= 0 && _cmbHardware.SelectedIndex < _hwChoices.Count
                ? _hwChoices[_cmbHardware.SelectedIndex] : HardwareKind.None;
            RebuildHardwareCombo(s.VideoCodec, curHw);
            if (_cmbHardware.SelectedIndex >= 0 && _cmbHardware.SelectedIndex < _hwChoices.Count)
                s.Hardware = _hwChoices[_cmbHardware.SelectedIndex];
            _uiLoading = prev;

            // 分辨率
            int ri = _cmbResolution.SelectedIndex;
            if (ri == 1) s.ResolutionMode = "1080p";
            else if (ri == 2) s.ResolutionMode = "720p";
            else if (ri == 3) s.ResolutionMode = "480p";
            else if (ri == 4) s.ResolutionMode = "custom";
            else s.ResolutionMode = "original";
            bool customRes = ri == 4;
            _txtWidth.Enabled = customRes;
            _txtHeight.Enabled = customRes;
            if (customRes)
            {
                int w, h;
                if (int.TryParse(_txtWidth.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out w) && w > 0)
                    s.CustomWidth = w;
                if (int.TryParse(_txtHeight.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out h) && h > 0)
                    s.CustomHeight = h;
            }
            UpdateResolutionDisplay();

            // 帧率
            int fi = _cmbFps.SelectedIndex;
            if (fi == 0) s.Fps = 0;
            else if (fi >= 1 && fi <= 5)
            {
                int[] std = StdFpsIntValues();
                s.Fps = std[fi - 1];
            }
            else
            {
                double fv;
                if (double.TryParse(_txtFps.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out fv)
                    && fv > 0 && fv <= 240)
                    s.Fps = fv;
                else if (s.Fps <= 0) _txtFps.Text = "";
            }
            _txtFps.Enabled = fi == 6;

            // 预设按当前硬软模式重建
            string curPreset = s.UseHardware ? s.PresetHardware : s.PresetSoftware;
            if (_cmbPreset.Items.Count > 0)
            {
                string picked = _cmbPreset.SelectedItem as string;
                if (!string.IsNullOrEmpty(picked)) curPreset = picked;
            }
            if (_cmbPreset.Items.Count == 0
                || ((s.UseHardware ? EncodePlanner.IsSoftwarePreset(curPreset) : EncodePlanner.IsHardwarePreset(curPreset))))
            {
                RebuildPresetCombo(s.UseHardware, s.UseHardware ? s.PresetHardware : s.PresetSoftware);
            }
            else
            {
                string picked = _cmbPreset.SelectedItem as string;
                if (s.UseHardware) s.PresetHardware = picked;
                else s.PresetSoftware = picked;
            }

            s.Sanitize();
            RefreshCopyModeUi();
            AfterActiveSettingsChanged(true);
            RefreshCopyModeUi();
        }

        private static int RotationToIndex(RotationKind r)
        {
            if (r == RotationKind.Right90) return 1;
            if (r == RotationKind.Right180) return 2;
            if (r == RotationKind.Left90) return 3;
            if (r == RotationKind.Left180) return 4;
            return 0;
        }

        private static RotationKind RotationFromIndex(int idx)
        {
            if (idx == 1) return RotationKind.Right90;
            if (idx == 2) return RotationKind.Right180;
            if (idx == 3) return RotationKind.Left90;
            if (idx == 4) return RotationKind.Left180;
            return RotationKind.None;
        }

        /// <summary>旋转/翻转需要重编码：copy 时自动改为 H.265 并同步下拉，与裁切一致。</summary>
        private void ForceH265ForVideoTransformIfNeeded(EncodeSettings s)
        {
            if (s == null || s.VideoCodec != VideoCodecKind.Copy) return;
            bool rot = s.RotationMode != RotationKind.None;
            bool flip = s.FlipHorizontal || s.FlipVertical;
            if (!rot && !flip) return;
            s.VideoCodec = VideoCodecKind.H265;
            bool prev = _uiLoading;
            _uiLoading = true;
            try { _cmbCodec.SelectedIndex = 1; }
            finally { _uiLoading = prev; }
            string what = rot && flip ? "视频旋转/翻转" : (rot ? "视频旋转" : "视频翻转");
            AppendLogLine(Color.FromArgb(0xB0, 0x50, 0x00), "已启用" + what + "，视频编码由复制改为 H.265 重编码");
        }

        private void OnRotationChanged()
        {
            if (_uiLoading) return;
            EncodeSettings s = ActiveSettingsForVideo();
            if (s == null) return;
            s.RotationMode = RotationFromIndex(_cmbRotation.SelectedIndex);
            ForceH265ForVideoTransformIfNeeded(s);
            UpdateResolutionDisplay();
            s.Sanitize();
            RefreshCopyModeUi();
            AfterActiveSettingsChanged(true);
            RefreshCopyModeUi();
        }

        private void OnFlipChanged()
        {
            if (_uiLoading) return;
            EncodeSettings s = ActiveSettingsForVideo();
            if (s == null) return;
            s.FlipHorizontal = _chkFlipH.Checked;
            s.FlipVertical = _chkFlipV.Checked;
            ForceH265ForVideoTransformIfNeeded(s);
            s.Sanitize();
            RefreshCopyModeUi();
            AfterActiveSettingsChanged(true);
            RefreshCopyModeUi();
        }

        /// <summary>分辨率预设（1080p/720p/480p）与「原始分辨率」下，按源分辨率换算宽/高显示到输入框（自定义模式保留用户输入；无源时按 16:9 标准值显示）。</summary>
        private void UpdateResolutionDisplay()
        {
            if (_txtWidth == null || _txtHeight == null || _cmbResolution == null) return;
            int ri = _cmbResolution.SelectedIndex;
            EncodeTask t = ActiveTask();
            int srcW = t != null && t.SourceInfo != null ? t.SourceInfo.Width : 0;
            int srcH = t != null && t.SourceInfo != null ? t.SourceInfo.Height : 0;
            if (ri == 0)
            {
                if (srcW > 0 && srcH > 0)
                {
                    _txtWidth.Text = srcW.ToString(CultureInfo.InvariantCulture);
                    _txtHeight.Text = srcH.ToString(CultureInfo.InvariantCulture);
                }
                return;
            }
            if (ri < 1 || ri > 3) return;
            int n = ri == 1 ? 1080 : (ri == 2 ? 720 : 480);
            // 旋转 90°/270° 交换源宽高（缩放发生在旋转之后，与 EncodePlanner.BuildScaleFilter 一致）
            int rotIdx = _cmbRotation != null ? _cmbRotation.SelectedIndex : 0;
            if (rotIdx == 1 || rotIdx == 3) { int tmp = srcW; srcW = srcH; srcH = tmp; }
            int w, h;
            if (srcW > 0 && srcH > 0)
            {
                if (srcW >= srcH) { h = n; w = (int)Math.Round(srcW * (double)n / srcH); }
                else { w = n; h = (int)Math.Round(srcH * (double)n / srcW); }
            }
            else { w = n * 16 / 9; h = n; }
            if ((w & 1) != 0) w++;
            if ((h & 1) != 0) h++;
            _txtWidth.Text = w.ToString(CultureInfo.InvariantCulture);
            _txtHeight.Text = h.ToString(CultureInfo.InvariantCulture);
        }

        private void OnDimensionEdited(bool widthChanged)
        {
            if (_uiLoading || _editing && _cmbResolution.SelectedIndex != 4) return;
            if (_cmbResolution.SelectedIndex != 4) return;
            EncodeSettings s = ActiveSettingsForVideo();
            EncodeTask t = ActiveTask();
            int w, h;
            bool okW = int.TryParse(_txtWidth.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out w) && w > 0;
            bool okH = int.TryParse(_txtHeight.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out h) && h > 0;
            int srcW = t != null && t.SourceInfo != null ? t.SourceInfo.Width : 0;
            int srcH = t != null && t.SourceInfo != null ? t.SourceInfo.Height : 0;
            _uiLoading = true;
            try
            {
                if (widthChanged && okW)
                {
                    s.CustomWidth = w;
                    if (_chkLockAspect.Checked && srcW > 0 && srcH > 0)
                    {
                        int nh = (int)Math.Round(w * (double)srcH / srcW);
                        if ((nh & 1) != 0) nh++;
                        if (nh < 2) nh = 2;
                        s.CustomHeight = nh;
                        _txtHeight.Text = nh.ToString(CultureInfo.InvariantCulture);
                    }
                }
                else if (!widthChanged && okH)
                {
                    s.CustomHeight = h;
                    if (_chkLockAspect.Checked && srcW > 0 && srcH > 0)
                    {
                        int nw = (int)Math.Round(h * (double)srcW / srcH);
                        if ((nw & 1) != 0) nw++;
                        if (nw < 2) nw = 2;
                        s.CustomWidth = nw;
                        _txtWidth.Text = nw.ToString(CultureInfo.InvariantCulture);
                    }
                }
                if (okW) s.CustomWidth = Math.Max(2, s.CustomWidth);
                if (okH) s.CustomHeight = Math.Max(2, s.CustomHeight);
            }
            finally { _uiLoading = false; }
            AfterActiveSettingsChanged(true);
        }

        private void OnFpsCustomEdited()
        {
            if (_uiLoading || _cmbFps.SelectedIndex != 6) return;
            EncodeSettings s = ActiveSettingsForVideo();
            double fv;
            if (double.TryParse(_txtFps.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out fv)
                && fv > 0 && fv <= 240)
            {
                s.Fps = fv;
                _txtFps.Text = fv.ToString("0.###", CultureInfo.InvariantCulture);
                AfterActiveSettingsChanged(true);
            }
            else
            {
                _uiLoading = true;
                _txtFps.Text = s.Fps > 0 ? s.Fps.ToString("0.###", CultureInfo.InvariantCulture) : "";
                _uiLoading = false;
            }
        }

        private void OnBitrateEdited()
        {
            if (_uiLoading) return;
            EncodeSettings s = ActiveSettingsForVideo();
            int kb;
            if (EncodePlanner.TryParseKbps(_cmbBitrate.Text, out kb))
            {
                s.BitrateKbps = kb;
                string label = EncodePlanner.KbpsLabel(kb);
                if (!string.Equals(_cmbBitrate.Text, label, StringComparison.Ordinal))
                {
                    _uiLoading = true;
                    try { _cmbBitrate.Text = label; }
                    finally { _uiLoading = false; }
                }
                AfterActiveSettingsChanged(false);
            }
            else
            {
                _uiLoading = true;
                try { _cmbBitrate.Text = EncodePlanner.KbpsLabel(s.BitrateKbps); }
                finally { _uiLoading = false; }
            }
        }

        private void OnContainerChanged()
        {
            if (_uiLoading) return;
            EncodeSettings s = ActiveSettingsForVideo();
            EncodeTask t = ActiveTask();
            if (t != null)
            {
                string reason;
                if (EncodePlanner.IsContainerLocked(t, out reason))
                {
                    _uiLoading = true;
                    _cmbContainer.SelectedIndex = 1;
                    _uiLoading = false;
                    return;
                }
            }
            bool toMkv = _cmbContainer.SelectedIndex == 1;
            s.Container = toMkv ? EncodeContainer.Mkv : EncodeContainer.Mp4;
            if (t != null && !toMkv) t.AutoSwitchedToMkv = false;
            if (t != null && t.Settings != s) { t.Settings.Container = s.Container; if (!toMkv) t.AutoSwitchedToMkv = false; }
            AfterActiveSettingsChanged(true);
        }

        /// <summary>视频/字幕全局参数改动后的统一收尾。</summary>
        private void AfterActiveSettingsChanged(bool rebuildAudioAndSubUi)
        {
            if (_editing)
            {
                ApplyRuntimeHardware(_editTask);
                EncodePlanner.NormalizeTask(_editTask);
                RefreshVideoDerivedUi(_editTask);
                if (rebuildAudioAndSubUi)
                {
                    RefreshAudioGridValues();
                    RefreshSoftGridValues();
                }
            }
            else
            {
                _settings.Sanitize();
                if (_draft != null)
                {
                    _draft.Settings = _settings.Clone();
                    ApplyUniformAudioToTracks(_draft, _settings.DefaultAudioCodec, _settings.DefaultAudioBitrateKbps, _settings.DefaultAudioSampleRateHz);
                    ApplyRuntimeHardware(_draft);
                    EncodePlanner.NormalizeTask(_draft);
                    RefreshVideoDerivedUi(_draft);
                    RefreshFileUiFromTask();
                    RefreshAudioGridValues();
                    RefreshSoftGridValues();
                    RefreshSubtitleUiFromTask();
                }
                else
                {
                    RefreshVideoDerivedUi(null);
                }
            }
            RefreshHwHint();
            RefreshFileNote();
            // 输出分辨率/旋转/裁切变化会影响封面的目标尺寸：刷新封面页提示与预览
            RefreshCoverPanels();
            RequestCoverPreview();
        }

        private void ApplyRuntimeHardware(EncodeTask t)
        {
            if (t == null || t.Settings == null || !t.Settings.UseHardware) return;
            string note = "";
            if (_probeReady && _probe != null)
            {
                if (!_probe.IsAvailable(t.Settings.VideoCodec, t.Settings.Hardware))
                {
                    // 未指定具体编码器（None）时自动采用首个可用项，不误降级软件
                    if (t.Settings.Hardware == HardwareKind.None)
                    {
                        HardwareKind first = _probe.FirstAvailable(t.Settings.VideoCodec);
                        if (first != HardwareKind.None) t.Settings.Hardware = first;
                    }
                    if (!_probe.IsAvailable(t.Settings.VideoCodec, t.Settings.Hardware))
                    {
                        string hwName = t.Settings.Hardware == HardwareKind.None ? "硬件" : EncodePlanner.HardwareLabel(t.Settings.Hardware);
                        note = "硬件编码（" + EncodePlanner.VideoCodecLabel(t.Settings.VideoCodec) + " " + hwName + "）当前不可用，本次按软件编码执行";
                        t.Settings.UseHardware = false;
                    }
                }
            }
            else if (_probing && string.Equals(_probingExe, _ffmpeg, StringComparison.OrdinalIgnoreCase))
            {
                // 探测尚未完成：保持硬件设置不变，避免误降级；开始编码前会等待探测结果
                t.HardwareNote = "";
                return;
            }
            else
            {
                note = "未探测硬件编码器，本次按软件编码执行";
                t.Settings.UseHardware = false;
            }
            t.HardwareNote = note;
        }

        private void RefreshVideoDerivedUi(EncodeTask active)
        {
            // 容器下拉与锁定态、旋转下拉、翻转勾选
            EncodeSettings s = active != null ? active.Settings : _settings;
            _uiLoading = true;
            try
            {
                _cmbContainer.SelectedIndex = s.Container == EncodeContainer.Mkv ? 1 : 0;
                _cmbRotation.SelectedIndex = RotationToIndex(s.RotationMode);
                _chkFlipH.Checked = s.FlipHorizontal;
                _chkFlipV.Checked = s.FlipVertical;
                bool locked = false;
                if (active != null)
                {
                    string reason;
                    locked = EncodePlanner.IsContainerLocked(active, out reason);
                }
                _cmbContainer.Enabled = !locked;
            }
            finally { _uiLoading = false; }
            if (active != null) _lblContainerNote.Text = active.ContainerNote ?? "";
            else _lblContainerNote.Text = "";
            if (_tipContainerNote != null) _tipContainerNote.SetToolTip(_lblContainerNote, _lblContainerNote.Text);
            if (!_editing && _draft != null)
            {
                // 草稿的容器可能被自动锁定，回写显示
                _uiLoading = true;
                _cmbContainer.SelectedIndex = _draft.Settings.Container == EncodeContainer.Mkv ? 1 : 0;
                _uiLoading = false;
            }
            // 每次载入新文件都重算 GPU 链路/自动位深提示（与容器提示同步刷新）
            RefreshHwHint();
        }

        private void RefreshFileNote()
        {
            if (_lblFileNote == null) return;
            _lblFileNote.ForeColor = Color.FromArgb(0xB0, 0x50, 0x00);
            EncodeTask t = ActiveTask();
            if (_editing && _editTask != null)
            {
                _lblFileNote.Text = BuildFileNote(_editTask);
            }
            else if (_draft != null) _lblFileNote.Text = BuildFileNote(_draft);
            else _lblFileNote.Text = "";
        }

        private static string BuildFileNote(EncodeTask t)
        {
            var parts = new List<string>();
            if (!string.IsNullOrEmpty(t.ContainerNote)) parts.Add(t.ContainerNote);
            if (!string.IsNullOrEmpty(t.NormalizeWarning)) parts.Add(t.NormalizeWarning);
            return string.Join(" ｜ ", parts.ToArray());
        }

        // ======================= 文件页 =======================

        private string EnsureFfmpegForProbe()
        {
            if (!string.IsNullOrEmpty(_ffmpeg) && File.Exists(_ffmpeg))
            {
                if (!_probeReady && !_probing) StartHardwareProbeAsync();
                return _ffmpeg;
            }
            string found = FfmpegManager.Find();
            if (!string.IsNullOrEmpty(found))
            {
                _ffmpeg = found;
                if (!_probeReady || !string.Equals(_probeExe, found, StringComparison.OrdinalIgnoreCase))
                    StartHardwareProbeAsync();
            }
            return _ffmpeg;
        }

        private void OnPickFiles()
        {
            if (_editing) { MessageBox.Show(this, "正在编辑队列任务，请先保存或取消编辑。", AppConfig.EncodeFeatureName); return; }
            if (_busyIo) { MessageBox.Show(this, "正在读取媒体信息或扫描文件夹，请稍候。", AppConfig.EncodeFeatureName); return; }
            using (var dlg = new OpenFileDialog())
            {
                dlg.Title = "选择要重编码的视频文件（可多选）";
                dlg.Multiselect = true;
                dlg.CheckFileExists = true;
                var exts = new List<string>();
                var filterParts = new List<string>();
                for (int i = 0; i < AppConfig.VideoExt.Length; i++) exts.Add("*" + AppConfig.VideoExt[i]);
                filterParts.Add("所有支持的视频|" + string.Join(";", exts.ToArray()));
                for (int i = 0; i < AppConfig.VideoExt.Length; i++)
                {
                    string e = AppConfig.VideoExt[i];
                    filterParts.Add(e.TrimStart('.').ToUpperInvariant() + " 视频 (*" + e + ")|*" + e);
                }
                filterParts.Add("所有文件|*.*");
                dlg.Filter = string.Join("|", filterParts.ToArray());
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                var files = new List<string>();
                int skippedOut = 0;
                for (int i = 0; i < dlg.FileNames.Length; i++)
                {
                    string p = dlg.FileNames[i];
                    if (EncodePlanner.IsInEncodeOutDir(p)) { skippedOut++; continue; }
                    files.Add(p);
                }
                if (skippedOut > 0)
                    AppendLogLine(Color.FromArgb(0x66, 0x66, 0x66),
                        "已忽略位于 encoded 输出文件夹内的文件：" + skippedOut.ToString(CultureInfo.InvariantCulture) + " 个");
                if (files.Count == 0)
                {
                    MessageBox.Show(this, "所选文件均位于 encoded 输出文件夹内，没有可加入的视频。", AppConfig.EncodeFeatureName);
                    return;
                }
                StartPreviewProbe(files);
            }
        }

        private void OnPickFolder()
        {
            if (_editing) { MessageBox.Show(this, "正在编辑队列任务，请先保存或取消编辑。", AppConfig.EncodeFeatureName); return; }
            if (_busyIo) { MessageBox.Show(this, "正在读取媒体信息或扫描文件夹，请稍候。", AppConfig.EncodeFeatureName); return; }
            // 起始位置：上次所选文件夹的上级文件夹（仅本次运行内记忆；未选过则用默认根节点）
            string initial = null;
            try { initial = InputScanner.ParentFolderForPicker(_lastPickedFolder); } catch { }
            string picked;
            try { picked = NativeDialog.PickFolder("选择包含要重编码视频的文件夹", initial, Handle); }
            catch (Exception ex)
            {
                MessageBox.Show(this, "打开文件夹选择框失败：" + ex.Message, AppConfig.EncodeFeatureName);
                return;
            }
            if (string.IsNullOrEmpty(picked)) return;
            _lastPickedFolder = picked;
            StartFolderScan(picked, _chkSubDir.Checked);
        }

        /// <summary>后台扫描文件夹（只跳过当前目录下直接的 encoded 输出子目录；祖先同名目录不误排除）。</summary>
        private void StartFolderScan(string folder, bool includeSub)
        {
            string ff = EnsureFfmpegForProbe();
            if (string.IsNullOrEmpty(ff))
            {
                MessageBox.Show(this, "FFmpeg 尚未就绪，无法扫描并读取媒体信息。请等待 FFmpeg 下载完成或重试。",
                    AppConfig.EncodeFeatureName);
                return;
            }
            if (_busyIo) return;
            _busyIo = true;
            _ioStop = false;
            int seq = ++_ioSeq;
            _lblPendingInfo.ForeColor = Color.FromArgb(0x1F, 0x4E, 0x79);
            _lblPendingInfo.Text = "正在扫描文件夹…";

            var paths = new List<string>();
            paths.Add(folder);
            var th = new Thread(delegate()
            {
                ScanResult sr = null;
                Exception err = null;
                int dirCount = 0;
                DateTime lastUi = DateTime.MinValue;
                try
                {
                    sr = InputScanner.Expand(paths, includeSub,
                        delegate(string dir)
                        {
                            if (_ioStop || seq != _ioSeq || _formClosing) return;
                            dirCount++;
                            DateTime now = DateTime.Now;
                            if (dirCount % 40 == 0 || (now - lastUi).TotalMilliseconds >= 150)
                            {
                                lastUi = now;
                                int dc = dirCount;
                                string dn = dir;
                                Ui(delegate
                                {
                                    if (seq == _ioSeq && !_formClosing && !IsDisposed)
                                    {
                                        _lblPendingInfo.ForeColor = Color.FromArgb(0x1F, 0x4E, 0x79);
                                        _lblPendingInfo.Text = "正在扫描（已遍历 " + dc.ToString(CultureInfo.InvariantCulture) + " 个文件夹）：" + dn;
                                    }
                                });
                            }
                        },
                        delegate { return _ioStop || seq != _ioSeq || _formClosing; },
                        AppConfig.EncodeOutSubDir);
                }
                catch (Exception ex) { err = ex; }
                Ui(delegate { OnFolderScanDone(seq, sr, err); });
            });
            th.IsBackground = true;
            th.Start();
        }

        private void OnFolderScanDone(int seq, ScanResult sr, Exception err)
        {
            if (seq != _ioSeq) return;
            _busyIo = false;
            if (_formClosing || IsDisposed || Disposing) return;
            if (err != null)
            {
                _lblPendingInfo.ForeColor = Color.FromArgb(0xC0, 0x30, 0x30);
                _lblPendingInfo.Text = "扫描文件夹失败";
                MessageBox.Show(this, "扫描文件夹失败：" + err.Message, AppConfig.EncodeFeatureName);
                return;
            }
            var files = new List<string>();
            int skippedOut = 0;
            if (sr != null)
            {
                for (int i = 0; i < sr.Files.Count; i++)
                {
                    string f = sr.Files[i];
                    if (EncodePlanner.IsInEncodeOutDir(f)) { skippedOut++; continue; }
                    files.Add(f);
                }
            }
            if (skippedOut > 0)
                AppendLogLine(Color.FromArgb(0x66, 0x66, 0x66),
                    "已忽略位于 encoded 输出文件夹内的文件：" + skippedOut.ToString(CultureInfo.InvariantCulture) + " 个");
            if (files.Count == 0)
            {
                _lblPendingInfo.ForeColor = Color.FromArgb(0xC0, 0x30, 0x30);
                _lblPendingInfo.Text = "所选文件夹内没有找到视频文件";
                MessageBox.Show(this, "所选文件夹内没有找到视频文件。", AppConfig.EncodeFeatureName);
                return;
            }
            StartPreviewProbe(files);
        }

        /// <summary>后台探测第一个待选文件的媒体信息（不阻塞 UI）；失败则明确提示且不载入待选列表。</summary>
        private void StartPreviewProbe(List<string> files)
        {
            if (_editing)
            {
                MessageBox.Show(this, "正在编辑队列任务，请先保存或取消编辑。", AppConfig.EncodeFeatureName);
                return;
            }
            if (_busyIo) return;
            var clean = new List<string>();
            for (int i = 0; i < files.Count; i++) if (!string.IsNullOrEmpty(files[i])) clean.Add(files[i]);
            if (clean.Count == 0) { ClearPreview(); return; }

            string ff = EnsureFfmpegForProbe();
            if (string.IsNullOrEmpty(ff))
            {
                MessageBox.Show(this, "FFmpeg 尚未就绪，无法读取媒体信息。请等待下载完成或点击重试。",
                    AppConfig.EncodeFeatureName);
                return;
            }

            _busyIo = true;
            _ioStop = false;
            int seq = ++_ioSeq;
            _pendingFiles.Clear();
            for (int i = 0; i < clean.Count; i++) _pendingFiles.Add(clean[i]);
            UpdateQueueButtons();   // 待选文件已就绪 → 「加入」可用
            _lblPendingInfo.ForeColor = Color.FromArgb(0x1F, 0x4E, 0x79);
            _lblPendingInfo.Text = clean.Count > 1
                ? "正在读取媒体信息（1/" + clean.Count.ToString(CultureInfo.InvariantCulture) + "）…"
                : "正在读取媒体信息…";

            string first = clean[0];
            string probeExe = ff;
            var th = new Thread(delegate()
            {
                MediaInfo info = null;
                Exception err = null;
                try { info = MediaProbe.Probe(probeExe, first); }
                catch (Exception ex) { err = ex; }
                Ui(delegate { OnPreviewProbed(seq, clean, info, err); });
            });
            th.IsBackground = true;
            th.Start();
        }

        private void OnPreviewProbed(int seq, List<string> files, MediaInfo info, Exception err)
        {
            if (seq != _ioSeq) return;
            _busyIo = false;
            if (_formClosing || IsDisposed || Disposing) return;

            if (err != null || info == null || !info.Probed)
            {
                string why = err != null ? err.Message
                    : (info != null && !string.IsNullOrEmpty(info.ProbeError) ? info.ProbeError : "无法读取媒体信息");
                _pendingFiles.Clear();
                ClearPreview();
                _lblPendingInfo.ForeColor = Color.FromArgb(0xC0, 0x30, 0x30);
                _lblPendingInfo.Text = "无法读取媒体信息：" + why;
                AppendLogLine(Color.FromArgb(0xC0, 0x30, 0x30), "预览失败（未载入待选列表）：" + why);
                MessageBox.Show(this, "无法读取媒体信息，未载入待选列表：\r\n" + why
                    + "\r\n\r\nFFmpeg 未就绪或文件损坏时无法确认音轨/字幕信息，为避免丢失音轨/字幕不会加入队列。",
                    AppConfig.EncodeFeatureName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (_editing) { _pendingFiles.Clear(); return; }

            string first = files[0];
            _previewInfo = info;
            _draft = EncodePlanner.CreateTask(first, info, _settings);
            ApplyUiTaskPrefs(_draft);
            _draft.Cover = _coverDraft.Clone();
            ApplyUniformAudioToTracks(_draft, _settings.DefaultAudioCodec, _settings.DefaultAudioBitrateKbps, _settings.DefaultAudioSampleRateHz);
            int autoSubDraft = SubtitleMatcher.AutoAttachSubtitles(_draft);
            ApplyRuntimeHardware(_draft);
            EncodePlanner.NormalizeTask(_draft);
            _draft.TargetPathManual = false;
            ApplyRuntimeHardware(_draft);
            EncodePlanner.NormalizeTask(_draft);
            LoadDraftIntoUi();
            if (autoSubDraft > 0)
                AppendLogLine(Color.FromArgb(0x1F, 0x6F, 0x3F),
                    "已自动匹配同文件夹字幕 " + autoSubDraft.ToString(CultureInfo.InvariantCulture) + " 个（"
                    + (_draft.Settings.DefaultSubtitleMode == SubtitleMode.Soft ? "MKV 软字幕" : "烧录") + "）");
        }

        private void ClearPreview()
        {
            _pendingFiles.Clear();
            _previewInfo = null;
            _draft = null;
            _uiLoading = true;
            try
            {
                _txtSource.Text = "";
                _txtTarget.Text = "";
                _txtMediaInfo.Text = "";
                _lblPendingInfo.Text = "尚未选择文件";
                _lblPendingInfo.ForeColor = Color.FromArgb(0x66, 0x66, 0x66);
                _chkOverwrite.Checked = UiPrefs.EncodeOverwrite;
                _chkSkipExists.Checked = UiPrefs.EncodeSkipExists;
                _cmbSubMode.SelectedIndex = SubModeToIndex(_settings.DefaultSubtitleMode);
                _lblFileNote.Text = "";
            }
            finally { _uiLoading = false; }
            _dgvAudio.Rows.Clear();
            _dgvSoft.Rows.Clear();
            _lblAudioHint.Text = "请先在「文件」页选择源文件，再设置音轨（每个任务独立）。";
            LoadUniformAudioUi(_settings);
            RefreshSubModePanels();
            LoadVideoUiFromSettings(_settings);
            // 清空预览后按全局配置重算容器提示/锁定态，避免残留上一个文件的提示
            RefreshVideoDerivedUi(null);
            RefreshHwHint();
            LoadCoverUiFromTask(null);
            UpdateQueueButtons();   // 待选文件已清空 → 「加入」不可用
        }

        private void LoadDraftOrEmpty()
        {
            if (_editing && _editTask != null)
            {
                LoadTaskIntoUi(_editTask, true);
                return;
            }
            if (_draft != null)
            {
                LoadDraftIntoUi();
            }
            else
            {
                ClearPreview();
            }
        }

        private void LoadDraftIntoUi()
        {
            if (_draft == null) { ClearPreview(); return; }
            LoadTaskIntoUi(_draft, false);
            if (_pendingFiles.Count > 1)
            {
                _lblPendingInfo.Text = "已选 " + _pendingFiles.Count.ToString(CultureInfo.InvariantCulture)
                    + " 个视频（预览第 1 个：" + Path.GetFileName(_pendingFiles[0]) + "）";
                _lblPendingInfo.ForeColor = Color.FromArgb(0x1F, 0x4E, 0x79);
            }
            else
            {
                _lblPendingInfo.Text = "已选 1 个视频：" + Path.GetFileName(_draft.SourcePath);
                _lblPendingInfo.ForeColor = Color.FromArgb(0x1F, 0x4E, 0x79);
            }
        }

        /// <summary>把任务显示到各选项卡（编辑队列任务或草稿）。</summary>
        private void LoadTaskIntoUi(EncodeTask t, bool editing)
        {
            _uiLoading = true;
            try
            {
                _txtSource.Text = t.SourcePath;
                _txtTarget.Text = t.EffectiveTargetPath;
                _chkOverwrite.Checked = t.Overwrite;
                _chkSkipExists.Checked = t.SkipIfExists;
                _txtMediaInfo.Text = t.SourceInfo != null ? t.SourceInfo.Describe() : "";
                if (!editing) _lblPendingInfo.Text = "已选文件：" + (Path.GetFileName(t.SourcePath) ?? "");
            }
            finally { _uiLoading = false; }

            LoadVideoUiFromSettings(t.Settings);
            // 按当前任务重算容器提示/锁定态与下拉使能（每次载入新文件都必须刷新，避免沿用上一个文件的提示）
            RefreshVideoDerivedUi(t);
            RefreshFileUiFromTask();
            LoadAudioGrid(t);
            LoadSubtitleUiFromTask(t);
            LoadCoverUiFromTask(t);
            RefreshFileNote();
            RefreshHwHint();
            _chkOverwrite.Enabled = true;
        }

        private void RefreshFileUiFromTask()
        {
            EncodeTask t = ActiveTask();
            if (t == null) return;
            _uiLoading = true;
            try
            {
                if (!_txtTarget.Focused) _txtTarget.Text = t.EffectiveTargetPath;
                _chkOverwrite.Checked = t.Overwrite;
                _chkSkipExists.Checked = t.SkipIfExists;
            }
            finally { _uiLoading = false; }
        }

        private void OnTargetEdited()
        {
            if (_uiLoading) return;
            EncodeTask t = ActiveTask();
            if (t == null) return;
            string txt = _txtTarget.Text.Trim();
            if (txt.Length == 0)
            {
                t.TargetPathManual = false;
                EncodePlanner.NormalizeTask(t);
                RefreshFileUiFromTask();
                RefreshFileNote();
                return;
            }
            string normalized;
            string verr;
            if (!EncodePlanner.TryValidateTargetPath(txt, out normalized, out verr))
            {
                // 非法路径：不抛异常，提示并恢复上一有效目标路径
                AppendLogLine(Color.FromArgb(0xB0, 0x50, 0x00), "目标路径无效：" + verr + "，已恢复原值。");
                RefreshFileUiFromTask();
                RefreshFileNote();
                _lblFileNote.ForeColor = Color.FromArgb(0xC0, 0x30, 0x30);
                _lblFileNote.Text = "目标路径无效（" + verr + "），已恢复上一有效路径。";
                return;
            }
            t.TargetPathManual = true;
            t.TargetPath = normalized;
            EncodePlanner.NormalizeTask(t);
            RefreshFileUiFromTask();
            RefreshFileNote();
        }

        /// <summary>浏览指定输出文件的位置与文件名（SaveFileDialog，确认后走 OnTargetEdited 校验与规范化）。</summary>
        private void OnBrowseTarget()
        {
            using (var dlg = new SaveFileDialog())
            {
                dlg.Title = "指定输出文件";
                dlg.OverwritePrompt = false;
                dlg.CheckFileExists = false;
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
                _txtTarget.Text = dlg.FileName;
                OnTargetEdited();
            }
        }

        private void OnOverwriteChanged()
        {
            if (_uiLoading) return;
            UiPrefs.EncodeOverwrite = _chkOverwrite.Checked;
            UiPrefs.Save();
            EncodeTask t = ActiveTask();
            if (t == null) return;
            t.Overwrite = _chkOverwrite.Checked;
            EncodePlanner.NormalizeTask(t);
            RefreshFileUiFromTask();
            RefreshFileNote();
        }

        private void OnSkipExistsChanged()
        {
            if (_uiLoading) return;
            UiPrefs.EncodeSkipExists = _chkSkipExists.Checked;
            UiPrefs.Save();
            EncodeTask t = ActiveTask();
            if (t == null) return;
            t.SkipIfExists = _chkSkipExists.Checked;
        }

        /// <summary>把已记住的「覆盖原文件 / 目标已存在时跳过」偏好套用到新创建的任务（新建草稿、批量、拖入）。</summary>
        private static void ApplyUiTaskPrefs(EncodeTask t)
        {
            if (t == null) return;
            t.Overwrite = UiPrefs.EncodeOverwrite;
            t.SkipIfExists = UiPrefs.EncodeSkipExists;
        }

        private void OnAddToQueue()
        {
            // 运行中允许继续加队列（自动续跑）；FFmpeg 下载/准备中仍禁止
            if (_preparing) { MessageBox.Show(this, "正在准备 FFmpeg，请稍候。", AppConfig.EncodeFeatureName); return; }
            if (_editing) { MessageBox.Show(this, "正在编辑队列任务，请先保存或取消编辑。", AppConfig.EncodeFeatureName); return; }
            if (_busyIo) { MessageBox.Show(this, "正在读取媒体信息或扫描文件夹，请稍候。", AppConfig.EncodeFeatureName); return; }
            if (_pendingFiles.Count == 0)
            {
                MessageBox.Show(this, "请先选择要重编码的视频文件。", AppConfig.EncodeFeatureName);
                return;
            }
            // 确保当前输入生效
            CommitActiveEditsBeforeQueue();
            string ff = EnsureFfmpegForProbe();
            if (string.IsNullOrEmpty(ff) || !File.Exists(ff))
            {
                MessageBox.Show(this, "FFmpeg 尚未就绪，无法读取媒体信息，未加入队列。", AppConfig.EncodeFeatureName);
                return;
            }

            // 不允许同一源文件重复入队（与已有队列查重 + 本批内查重，路径规范化大小写不敏感）
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < _queue.Count; i++)
            {
                string k = EncodePlanner.QueueKey(_queue[i].Task);
                if (k.Length > 0) keys.Add(k);
            }
            var toAdd = new List<string>();
            int dupSkipped = 0;
            for (int i = 0; i < _pendingFiles.Count; i++)
            {
                string file = _pendingFiles[i];
                string k = EncodePlanner.SourceKey(file);
                if (k.Length == 0 || keys.Contains(k)) { dupSkipped++; continue; }
                keys.Add(k);
                toAdd.Add(file);
            }
            if (toAdd.Count == 0)
            {
                AppendLogLine(Color.FromArgb(0xB0, 0x50, 0x00), "所选源文件均已在队列中，未重复加入。");
                MessageBox.Show(this, "所选源文件均已在队列中（同一源文件不允许重复入队）。", AppConfig.EncodeFeatureName);
                return;
            }

            EncodeSettings settingsSnapshot = _settings.Clone();
            EncodeTask draftSnapshot = _draft != null ? _draft.Clone() : null;
            string probeExe = ff;
            _busyIo = true;
            UpdateQueueButtons();
            _ioStop = false;
            int seq = ++_ioSeq;
            _lblPendingInfo.ForeColor = Color.FromArgb(0x1F, 0x4E, 0x79);
            _lblPendingInfo.Text = "正在读取媒体信息 1/" + toAdd.Count.ToString(CultureInfo.InvariantCulture) + "…";

            var th = new Thread(delegate()
            {
                var okPaths = new List<string>();
                var okInfos = new List<MediaInfo>();
                int failedProbe = 0;
                Exception err = null;
                try
                {
                    for (int i = 0; i < toAdd.Count; i++)
                    {
                        if (_ioStop || seq != _ioSeq || _formClosing) break;
                        string file = toAdd[i];
                        bool useDraft = i == 0 && draftSnapshot != null
                            && draftSnapshot.SourceInfo != null && draftSnapshot.SourceInfo.Probed
                            && string.Equals(draftSnapshot.SourcePath, file, StringComparison.OrdinalIgnoreCase);
                        if (useDraft)
                        {
                            okPaths.Add(file);
                            okInfos.Add(null);
                        }
                        else
                        {
                            MediaInfo info = null;
                            try { info = MediaProbe.Probe(probeExe, file); }
                            catch { info = null; }
                            if (info == null || !info.Probed) { failedProbe++; }
                            else
                            {
                                okPaths.Add(file);
                                okInfos.Add(info);
                            }
                        }
                        int done = i + 1;
                        Ui(delegate
                        {
                            if (seq == _ioSeq && !_formClosing && !IsDisposed)
                                _lblPendingInfo.Text = "正在读取媒体信息 " + done.ToString(CultureInfo.InvariantCulture)
                                    + "/" + toAdd.Count.ToString(CultureInfo.InvariantCulture) + "…";
                        });
                    }
                }
                catch (Exception ex) { err = ex; }
                Ui(delegate
                {
                    OnQueueAddProbed(seq, okPaths, okInfos, draftSnapshot, settingsSnapshot,
                        failedProbe, dupSkipped, err);
                });
            });
            th.IsBackground = true;
            th.Start();
        }

        /// <summary>入队结果落地窗口：期间禁止动态队列误判「队列取空」提前收尾。</summary>
        private void OnQueueAddProbed(int seq, List<string> paths, List<MediaInfo> infos,
            EncodeTask draftSnapshot, EncodeSettings settingsSnapshot,
            int failedProbe, int dupSkipped, Exception err)
        {
            if (seq != _ioSeq) return;
            _appending = true;
            try
            {
                OnQueueAddProbedCore(seq, paths, infos, draftSnapshot, settingsSnapshot,
                    failedProbe, dupSkipped, err);
            }
            finally { _appending = false; }
        }

        private void OnQueueAddProbedCore(int seq, List<string> paths, List<MediaInfo> infos,
            EncodeTask draftSnapshot, EncodeSettings settingsSnapshot,
            int failedProbe, int dupSkipped, Exception err)
        {
            _busyIo = false;
            UpdateQueueButtons();
            if (_formClosing || IsDisposed || Disposing) return;
            if (err != null)
            {
                _lblPendingInfo.ForeColor = Color.FromArgb(0xC0, 0x30, 0x30);
                _lblPendingInfo.Text = "读取媒体信息失败";
                MessageBox.Show(this, "读取媒体信息失败，未加入队列：" + err.Message, AppConfig.EncodeFeatureName);
                return;
            }
            if (paths.Count == 0)
            {
                AppendLogLine(Color.FromArgb(0xC0, 0x30, 0x30),
                    "无法读取媒体信息，未加入队列：" + failedProbe.ToString(CultureInfo.InvariantCulture) + " 个文件");
                AppendLogLine(Color.FromArgb(0x66, 0x66, 0x66),
                    "FFmpeg 未就绪或文件损坏时无法确认音轨/字幕，为避免丢失不会入队。");
                MessageBox.Show(this, "无法读取所选文件的媒体信息，未加入队列（避免丢失音轨/字幕）。",
                    AppConfig.EncodeFeatureName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            try
            {
                var newItems = new List<QueuedItem>();
                int autoSubCount = 0;
                int unifiedCount = 0;
                for (int i = 0; i < paths.Count; i++)
                {
                    string file = paths[i];
                    MediaInfo info = infos[i];
                    EncodeTask task;
                    if (info == null && draftSnapshot != null
                        && string.Equals(draftSnapshot.SourcePath, file, StringComparison.OrdinalIgnoreCase))
                    {
                        task = draftSnapshot.Clone();
                    }
                    else
                    {
                        if (info == null || !info.Probed) continue;
                        task = EncodePlanner.CreateTask(file, info, settingsSnapshot.Clone());
                        ApplyUiTaskPrefs(task);
                        if (draftSnapshot != null)
                        {
                            // 批量：按预览文件上的音轨/字幕设置统一套用（按轨位、字幕按所选模式+各文件同目录候选）
                            EncodePlanner.ApplyBatchTemplate(draftSnapshot, task);
                            unifiedCount++;
                        }
                        else autoSubCount += SubtitleMatcher.AutoAttachSubtitles(task);
                    }
                    if (task.SourceInfo == null || !task.SourceInfo.Probed) continue;
                    ApplyRuntimeHardware(task);
                    EncodePlanner.NormalizeTask(task);
                    ApplyRuntimeHardware(task);
                    EncodePlanner.NormalizeTask(task);
                    var qi = new QueuedItem();
                    qi.Task = task;
                    qi.State = QueueItemState.NotStarted;
                    qi.Status = "未开始";
                    qi.Progress = 0;
                    newItems.Add(qi);
                }
                if (newItems.Count == 0)
                {
                    MessageBox.Show(this, "没有可加入队列的有效任务（媒体信息探测失败）。", AppConfig.EncodeFeatureName);
                    return;
                }
                int startIdx = _queue.Count;
                _queue.AddRange(newItems);
                AppendRunItems(newItems, startIdx);
                ClearPreview();
                RefreshQueueList();
                AppendLogLine(Color.FromArgb(0x1F, 0x6F, 0x3F),
                    "已加入队列：" + newItems.Count.ToString(CultureInfo.InvariantCulture) + " 个视频");
                if (autoSubCount > 0)
                    AppendLogLine(Color.FromArgb(0x1F, 0x6F, 0x3F),
                        "已自动匹配同文件夹字幕 " + autoSubCount.ToString(CultureInfo.InvariantCulture) + " 个");
                if (unifiedCount > 0)
                    AppendLogLine(Color.FromArgb(0x1F, 0x6F, 0x3F),
                        "已按预览设置统一音轨/字幕：" + unifiedCount.ToString(CultureInfo.InvariantCulture) + " 个视频");
                if (dupSkipped > 0)
                    AppendLogLine(Color.FromArgb(0x66, 0x66, 0x66),
                        "已跳过重复源文件：" + dupSkipped.ToString(CultureInfo.InvariantCulture) + " 个");
                if (failedProbe > 0)
                    AppendLogLine(Color.FromArgb(0xB0, 0x50, 0x00),
                        "无法读取媒体信息而跳过：" + failedProbe.ToString(CultureInfo.InvariantCulture) + " 个");
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "加入队列失败：" + ex.Message, AppConfig.EncodeFeatureName);
            }
        }

        private void CommitActiveEditsBeforeQueue()
        {
            // 触发一次失焦校验
            try { Validate(); } catch { }
        }

        // ======================= 音频页 =======================

        private List<AudioTrackPlan> ActiveAudioTracks()
        {
            EncodeTask t = ActiveTask();
            if (t == null)
            {
                if (!_editing && _draft == null) return null;
            }
            return t != null ? t.AudioTracks : null;
        }

        private void LoadAudioGrid(EncodeTask t)
        {
            _uiLoading = true;
            try
            {
                _dgvAudio.Rows.Clear();
                if (t == null)
                {
                    _lblAudioHint.Text = "请先在「文件」页选择源文件，再设置音轨（每个任务独立）。";
                    return;
                }
                _lblAudioHint.Text = _editing
                    ? "正在编辑队列任务 #" + (_editIndex + 1).ToString(CultureInfo.InvariantCulture) + " 的音轨；修改只影响该任务。"
                    : (_pendingFiles.Count > 1
                        ? "预览文件的音轨；入队时按此快照统一套用到本批所有文件（按轨位，多出的音轨默认保留）。"
                        : "当前预览文件的音轨；入队时按此快照。");
                for (int i = 0; i < t.AudioTracks.Count; i++)
                {
                    AudioTrackPlan a = t.AudioTracks[i];
                    _dgvAudio.Rows.Add(new object[] {
                        a.Keep,
                        a.DisplayName,
                        EncodePlanner.AudioSourceCodecLabel(a.SourceCodec),
                        EncodePlanner.AudioSourceBitrateLabel(a.SourceBitRate),
                        EncodePlanner.AudioSourceSampleRateLabel(a.SourceSampleRate),
                        a.OffsetSeconds.ToString("0.###", CultureInfo.InvariantCulture),
                        a.Note
                    });
                }
            }
            finally { _uiLoading = false; }
            LoadUniformAudioUi(t != null ? t.Settings : _settings);
        }

        /// <summary>把统一音频设置（编码/码率/采样率）显示到音频页设置行，不触发事件。</summary>
        private void LoadUniformAudioUi(EncodeSettings s)
        {
            if (s == null) return;
            _uiLoading = true;
            try
            {
                _cmbAudioCodec.SelectedIndex = s.DefaultAudioCodec == AudioCodecKind.Aac ? 1
                    : (s.DefaultAudioCodec == AudioCodecKind.Mp3 ? 2 : 0);
                _cmbAudioBitrate.Text = s.DefaultAudioBitrateKbps.ToString(CultureInfo.InvariantCulture);
                _cmbAudioSampleRate.Text = EncodePlanner.SampleRateLabel(s.DefaultAudioSampleRateHz);
            }
            finally { _uiLoading = false; }
            UpdateUniformAudioEnable();
        }

        /// <summary>统一音频设置：选择 copy 时码率与采样率不可编辑（置灰），切回 AAC/MP3 恢复。</summary>
        private void UpdateUniformAudioEnable()
        {
            if (_cmbAudioCodec == null || _cmbAudioBitrate == null || _cmbAudioSampleRate == null) return;
            bool copy = _cmbAudioCodec.SelectedIndex <= 0;
            _cmbAudioBitrate.Enabled = !copy;
            _cmbAudioSampleRate.Enabled = !copy;
        }

        private void RefreshAudioGridValues()
        {
            EncodeTask t = ActiveTask();
            if (t == null) return;
            if (_dgvAudio.Rows.Count != t.AudioTracks.Count) { LoadAudioGrid(t); return; }
            bool prev = _uiLoading;
            _uiLoading = true;
            try
            {
                for (int i = 0; i < t.AudioTracks.Count; i++)
                {
                    AudioTrackPlan a = t.AudioTracks[i];
                    DataGridViewRow r = _dgvAudio.Rows[i];
                    if (Convert.ToBoolean(r.Cells[0].Value) != a.Keep) r.Cells[0].Value = a.Keep;
                    string sc = EncodePlanner.AudioSourceCodecLabel(a.SourceCodec);
                    if (Convert.ToString(r.Cells[2].Value) != sc) r.Cells[2].Value = sc;
                    string sb = EncodePlanner.AudioSourceBitrateLabel(a.SourceBitRate);
                    if (Convert.ToString(r.Cells[3].Value) != sb) r.Cells[3].Value = sb;
                    string ss = EncodePlanner.AudioSourceSampleRateLabel(a.SourceSampleRate);
                    if (Convert.ToString(r.Cells[4].Value) != ss) r.Cells[4].Value = ss;
                    string off = a.OffsetSeconds.ToString("0.###", CultureInfo.InvariantCulture);
                    if (Convert.ToString(r.Cells[5].Value) != off) r.Cells[5].Value = off;
                    if (Convert.ToString(r.Cells[6].Value) != a.Note) r.Cells[6].Value = a.Note;
                }
            }
            finally { _uiLoading = prev; }
        }

        /// <summary>表格编辑事件里禁止直接重建/重置行（会触发 DataGridView.SetCurrentCellAddressCore 可重入异常）。
        /// 状态同步完成后，延迟到消息循环空闲时再刷新单元格显示。</summary>
        private void RefreshGridAfterEdit()
        {
            Ui(delegate
            {
                if (IsDisposed || Disposing) return;
                EncodeTask cur = ActiveTask();
                if (cur == null) return;
                if (_dgvAudio != null)
                {
                    if (_dgvAudio.Rows.Count != cur.AudioTracks.Count) LoadAudioGrid(cur);
                    else RefreshAudioGridValues();
                }
                if (_dgvSoft != null)
                {
                    if (_dgvSoft.Rows.Count != cur.SoftSubtitles.Count) LoadSoftGrid(cur);
                    else LoadSoftGridValues(cur);
                }
            });
        }

        private void OnAudioGridChanged()
        {
            if (_uiLoading) return;
            EncodeTask t = ActiveTask();
            if (t == null) return;
            bool bad = false;
            string badNote = "";
            for (int i = 0; i < t.AudioTracks.Count && i < _dgvAudio.Rows.Count; i++)
            {
                AudioTrackPlan a = t.AudioTracks[i];
                DataGridViewRow r = _dgvAudio.Rows[i];
                try { a.Keep = Convert.ToBoolean(r.Cells[0].Value); } catch { }
                double off;
                if (double.TryParse(Convert.ToString(r.Cells[5].Value).Trim(), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out off) && Math.Abs(off) <= 36000)
                    a.OffsetSeconds = off;
                else { bad = true; badNote = "提前/延后时间无效（秒，如 0.5 或 -1）"; }
            }
            if (bad)
            {
                _lblAudioHint.Text = badNote + "，已恢复原值。";
                _lblAudioHint.ForeColor = Color.FromArgb(0xC0, 0x30, 0x30);
            }
            else
            {
                _lblAudioHint.Text = "音轨编码统一采用上方设置；表格只读显示原始编码/码率/采样率供核对。";
                _lblAudioHint.ForeColor = Color.FromArgb(0x66, 0x66, 0x66);
            }
            ApplyRuntimeHardware(t);
            EncodePlanner.NormalizeTask(t);
            RefreshVideoDerivedUi(t);
            RefreshGridAfterEdit();
            RefreshFileUiFromTask();
            RefreshFileNote();
            RefreshHwHint();
            if (!_editing && _draft != null) RefreshSubModePanels();
        }

        /// <summary>统一音频设置行变更：写入配置（_settings）+ 当前任务（草稿/编辑任务）的全部音轨。</summary>
        private void OnUniformAudioChanged()
        {
            if (_uiLoading) return;
            UpdateUniformAudioEnable();
            AudioCodecKind codec = AudioCodecKind.Copy;
            if (_cmbAudioCodec.SelectedIndex == 1) codec = AudioCodecKind.Aac;
            else if (_cmbAudioCodec.SelectedIndex == 2) codec = AudioCodecKind.Mp3;
            int kb = _settings.DefaultAudioBitrateKbps > 0 ? _settings.DefaultAudioBitrateKbps : 192;
            string bt = _cmbAudioBitrate.Text.Trim();
            if (bt.Length > 0 && !EncodePlanner.TryParseKbps(bt, out kb))
            {
                // 非法码率：恢复原值，避免脏值进入配置
                _uiLoading = true;
                try { _cmbAudioBitrate.Text = _settings.DefaultAudioBitrateKbps.ToString(CultureInfo.InvariantCulture); }
                finally { _uiLoading = false; }
                if (_lblAudioUniformNote != null)
                {
                    _lblAudioUniformNote.ForeColor = Color.FromArgb(0xC0, 0x30, 0x30);
                    _lblAudioUniformNote.Text = "码率无效（应为 kbps 数字，如 192；或 256k / 2M），已恢复原值";
                }
                return;
            }
            int sr = _settings.DefaultAudioSampleRateHz;
            string st = _cmbAudioSampleRate.Text.Trim();
            if (!EncodePlanner.TryParseSampleRate(st, out sr))
            {
                _uiLoading = true;
                try { _cmbAudioSampleRate.Text = EncodePlanner.SampleRateLabel(_settings.DefaultAudioSampleRateHz); }
                finally { _uiLoading = false; }
                if (_lblAudioUniformNote != null)
                {
                    _lblAudioUniformNote.ForeColor = Color.FromArgb(0xC0, 0x30, 0x30);
                    _lblAudioUniformNote.Text = "采样率无效（Hz，如 48000；原始=保持原样），已恢复原值";
                }
                return;
            }
            if (_lblAudioUniformNote != null)
            {
                _lblAudioUniformNote.ForeColor = Color.FromArgb(0x66, 0x66, 0x66);
                _lblAudioUniformNote.Text = "所有音轨统一采用此编码设置（保存到配置组）";
            }
            // 写入配置（配置组保存的音频设置来源）
            _settings.DefaultAudioCodec = codec;
            _settings.DefaultAudioBitrateKbps = kb;
            _settings.DefaultAudioSampleRateHz = sr;
            EncodeTask t = ActiveTask();
            if (t != null)
            {
                t.Settings.DefaultAudioCodec = codec;
                t.Settings.DefaultAudioBitrateKbps = kb;
                t.Settings.DefaultAudioSampleRateHz = sr;
                ApplyUniformAudioToTracks(t, codec, kb, sr);
                ApplyRuntimeHardware(t);
                EncodePlanner.NormalizeTask(t);
                RefreshVideoDerivedUi(t);
                RefreshGridAfterEdit();
                RefreshFileUiFromTask();
                RefreshFileNote();
                RefreshHwHint();
                if (!_editing && _draft != null) RefreshSubModePanels();
            }
        }

        private static void ApplyUniformAudioToTracks(EncodeTask t, AudioCodecKind codec, int kb, int sr)
        {
            if (t == null || t.AudioTracks == null) return;
            for (int i = 0; i < t.AudioTracks.Count; i++)
            {
                AudioTrackPlan a = t.AudioTracks[i];
                a.Codec = codec;
                a.BitrateKbps = kb;
                a.SampleRateHz = sr;
            }
        }

        private void OnAddExternalAudio()
        {
            if (_preparing) { MessageBox.Show(this, "正在准备 FFmpeg，请稍候。", AppConfig.EncodeFeatureName); return; }
            if (_busyIo) { MessageBox.Show(this, "正在读取媒体信息或扫描文件夹，请稍候。", AppConfig.EncodeFeatureName); return; }
            EncodeTask t = ActiveTask();
            if (t == null) { MessageBox.Show(this, "请先在「文件」页选择一个源文件。", AppConfig.EncodeFeatureName); return; }
            using (var dlg = new OpenFileDialog())
            {
                dlg.Title = "选择外部音轨文件（可多选）";
                dlg.Multiselect = true;
                dlg.Filter = "音频文件|*.mp3;*.aac;*.m4a;*.wav;*.flac;*.ogg;*.opus;*.wma;*.ac3;*.eac3;*.dts;*.mka;*.mp2;*.aiff|所有文件|*.*";
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                string[] names = dlg.FileNames;
                if (names == null || names.Length == 0) return;
                string ff = EnsureFfmpegForProbe();
                if (string.IsNullOrEmpty(ff) || !File.Exists(ff))
                {
                    MessageBox.Show(this, "FFmpeg 尚未就绪，无法读取外部音轨信息，未添加。", AppConfig.EncodeFeatureName);
                    return;
                }
                EncodeSettings settingsSnapshot = _settings.Clone();
                _busyIo = true;
                _ioStop = false;
                int seq = ++_ioSeq;
                _lblAudioHint.ForeColor = Color.FromArgb(0x1F, 0x4E, 0x79);
                _lblAudioHint.Text = "正在读取外部音轨信息…";
                var th = new Thread(delegate()
                {
                    var infos = new List<MediaInfo>();
                    for (int i = 0; i < names.Length; i++)
                    {
                        if (_ioStop || seq != _ioSeq || _formClosing) break;
                        MediaInfo info = null;
                        try { info = MediaProbe.Probe(ff, names[i]); }
                        catch { info = null; }
                        infos.Add(info);
                    }
                    Ui(delegate { OnExternalAudioProbed(seq, t, names, infos, settingsSnapshot); });
                });
                th.IsBackground = true;
                th.Start();
            }
        }

        private void OnExternalAudioProbed(int seq, EncodeTask target, string[] names,
            List<MediaInfo> infos, EncodeSettings settingsSnapshot)
        {
            if (seq != _ioSeq) return;
            _busyIo = false;
            if (_formClosing || IsDisposed || Disposing) return;
            if (ActiveTask() != target)
            {
                AppendLogLine(Color.FromArgb(0xB0, 0x50, 0x00), "当前任务已切换，外部音轨未添加。");
                RefreshAudioGridValues();
                return;
            }
            int unread = 0;
            for (int i = 0; i < names.Length && i < infos.Count; i++)
            {
                string path = names[i];
                MediaInfo info = infos[i];
                string codec = "";
                int ch = 0;
                int srcRate = 0;
                if (info != null && info.Audio != null && info.Audio.Count > 0)
                {
                    codec = info.Audio[0].Codec;
                    ch = info.Audio[0].Channels;
                    srcRate = info.Audio[0].SampleRate;
                }
                else unread++;
                var a = new AudioTrackPlan();
                a.IsExternal = true;
                a.ExternalPath = path;
                a.SourceCodec = codec;
                a.SourceBitRate = (info != null && info.Audio != null && info.Audio.Count > 0) ? info.Audio[0].BitRate : 0;
                a.SourceSampleRate = srcRate;
                a.DisplayName = "外部：" + Path.GetFileName(path)
                    + (codec.Length > 0 ? " · " + codec : "")
                    + (ch > 0 ? " · " + ch.ToString(CultureInfo.InvariantCulture) + "ch" : "");
                a.Keep = true;
                a.Codec = settingsSnapshot.DefaultAudioCodec;
                a.BitrateKbps = settingsSnapshot.DefaultAudioBitrateKbps;
                a.SampleRateHz = settingsSnapshot.DefaultAudioSampleRateHz;
                target.AudioTracks.Add(a);
            }
            if (unread > 0)
                AppendLogLine(Color.FromArgb(0xB0, 0x50, 0x00),
                    "有 " + unread.ToString(CultureInfo.InvariantCulture) + " 个外部音轨未能读取编码信息（请确认文件有效）。");
            ApplyRuntimeHardware(target);
            EncodePlanner.NormalizeTask(target);
            RefreshVideoDerivedUi(target);
            LoadAudioGrid(target);
            RefreshFileUiFromTask();
            RefreshFileNote();
            RefreshHwHint();
            RefreshSubModePanels();
        }

        private void OnRemoveAudio()
        {
            EncodeTask t = ActiveTask();
            if (t == null || _dgvAudio.CurrentRow == null) return;
            int idx = _dgvAudio.CurrentRow.Index;
            if (idx < 0 || idx >= t.AudioTracks.Count) return;
            if (t.AudioTracks[idx].IsExternal) t.AudioTracks.RemoveAt(idx);
            else t.AudioTracks[idx].Keep = false;
            EncodePlanner.NormalizeTask(t);
            RefreshVideoDerivedUi(t);
            LoadAudioGrid(t);
            RefreshFileUiFromTask();
            RefreshFileNote();
        }

        // ======================= 字幕页 =======================

        private void LoadSubtitleUiFromTask(EncodeTask t)
        {
            _uiLoading = true;
            try
            {
                _cmbSubMode.SelectedIndex = SubModeToIndex(t.Settings.DefaultSubtitleMode);
                _cmbBurnSource.SelectedIndex = t.BurnSourceKind == SubKind.Embedded ? 1 : 0;
                _txtBurnFile.Text = t.BurnExternalPath ?? "";
                _txtBurnDelay.Text = t.BurnOffsetSeconds.ToString("0.###", CultureInfo.InvariantCulture);
                _txtBurnDelay.Enabled = true;
                _btnPickBurnFile.Enabled = t.BurnSourceKind == SubKind.External;
                _txtBurnFile.Enabled = t.BurnSourceKind == SubKind.External;
                _cmbBurnEmbedded.Enabled = t.BurnSourceKind == SubKind.Embedded;
                _burnEmbIndices.Clear();
                _cmbBurnEmbedded.Items.Clear();
                if (t.SourceInfo != null)
                {
                    for (int i = 0; i < t.SourceInfo.Subtitles.Count; i++)
                    {
                        SubtitleStreamInfo si = t.SourceInfo.Subtitles[i];
                        string label = si.Describe();
                        if (!EncodePlanner.IsTextSubtitleCodec(si.Codec)) label += "（位图，不支持烧录）";
                        _burnEmbIndices.Add(i);
                        _cmbBurnEmbedded.Items.Add(label);
                    }
                }
                int sel = -1;
                for (int i = 0; i < _burnEmbIndices.Count; i++)
                    if (_burnEmbIndices[i] == t.BurnEmbeddedIndex) { sel = i; break; }
                if (sel >= 0) _cmbBurnEmbedded.SelectedIndex = sel;
                else if (_cmbBurnEmbedded.Items.Count > 0) _cmbBurnEmbedded.SelectedIndex = 0;
                LoadSubtitleStyleUi(t.Settings.SubtitleStyle);
            }
            finally { _uiLoading = false; }
            RefreshSubModePanels();
            LoadSoftGrid(t);
        }

        private void RefreshSubtitleUiFromTask()
        {
            EncodeTask t = ActiveTask();
            if (t == null) return;
            bool prev = _uiLoading;
            _uiLoading = true;
            try
            {
                int want = SubModeToIndex(t.Settings.DefaultSubtitleMode);
                if (_cmbSubMode.SelectedIndex != want) _cmbSubMode.SelectedIndex = want;
            }
            finally { _uiLoading = prev; }
            RefreshSubModePanels();
        }

        private readonly Dictionary<string, string> _mksCodecCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>.mks 内第 0 条字幕轨编码（带缓存，避免 UI 刷新时重复起 ffprobe）。</summary>
        private string MksSubtitleCodec(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            string c;
            if (_mksCodecCache.TryGetValue(path, out c)) return c;
            c = EncodePlanner.ProbeFirstSubtitleCodec(path);
            _mksCodecCache[path] = c ?? "";
            return c ?? "";
        }

        private bool IsAssSubtitlePath(string path)
        {
            string ext = "";
            try { ext = Path.GetExtension(path ?? "").ToLowerInvariant(); } catch { }
            if (ext == ".ass" || ext == ".ssa") return true;
            if (ext == ".mks")
            {
                string c = MksSubtitleCodec(path);
                return c == "ass" || c == "ssa";
            }
            return false;
        }

        /// <summary>当前烧录对象是否为 ASS/SSA（外部字幕看扩展名；内嵌轨看选中轨编码）。</summary>
        private bool ActiveBurnIsAss()
        {
            EncodeTask t = ActiveTask();
            if (t == null || t.Settings == null || t.Settings.DefaultSubtitleMode != SubtitleMode.Burn) return false;
            if (t.BurnSourceKind == SubKind.External) return IsAssSubtitlePath(t.BurnExternalPath);
            string codec = "";
            if (t.SourceInfo != null && t.BurnEmbeddedIndex >= 0 && t.BurnEmbeddedIndex < t.SourceInfo.Subtitles.Count)
                codec = t.SourceInfo.Subtitles[t.BurnEmbeddedIndex].Codec ?? "";
            codec = codec.ToLowerInvariant();
            return codec == "ass" || codec == "ssa";
        }

        /// <summary>当前烧录对象是否为 SRT 格式（仅 SRT 才显示 SRT 样式参数区）。</summary>
        private bool ActiveBurnIsSrt()
        {
            EncodeTask t = ActiveTask();
            if (t == null) return true;   // 尚未选择文件/任务：先按 SRT 显示样式区
            if (t.Settings == null || t.Settings.DefaultSubtitleMode != SubtitleMode.Burn) return false;
            if (t.BurnSourceKind == SubKind.External)
            {
                string ext = "";
                try { ext = Path.GetExtension(t.BurnExternalPath ?? "").ToLowerInvariant(); } catch { }
                if (ext.Length == 0) return true;   // 尚未选择字幕文件：先显示样式区，选定后按格式判定
                if (ext == ".srt") return true;
                if (ext == ".mks")
                {
                    string mc = MksSubtitleCodec(t.BurnExternalPath).ToLowerInvariant();
                    return mc == "subrip" || mc == "srt";
                }
                return false;
            }
            string codec = "";
            if (t.SourceInfo != null && t.BurnEmbeddedIndex >= 0 && t.BurnEmbeddedIndex < t.SourceInfo.Subtitles.Count)
                codec = t.SourceInfo.Subtitles[t.BurnEmbeddedIndex].Codec ?? "";
            codec = codec.ToLowerInvariant();
            if (codec.Length == 0) return true;     // 未选中内嵌轨：先显示样式区
            return codec == "subrip" || codec == "srt";
        }

        private void RefreshSubModePanels()
        {
            EncodeTask t = ActiveTask();
            SubtitleMode mode = t != null ? t.Settings.DefaultSubtitleMode
                : IndexToSubMode(_cmbSubMode.SelectedIndex);
            _grpBurn.Visible = mode == SubtitleMode.Burn;
            _grpSoft.Visible = mode == SubtitleMode.Soft;
            bool ass = mode == SubtitleMode.Burn && ActiveBurnIsAss();
            // v3.2：SRT 样式参数区仅在字幕格式为 SRT 时显示；其它格式使用文件自带样式
            bool srt = mode == SubtitleMode.Burn && ActiveBurnIsSrt();
            if (_pnlSrtStyle != null) _pnlSrtStyle.Visible = srt;
            if (_lblAssNote != null) _lblAssNote.Visible = mode == SubtitleMode.Burn && !srt;
            // 非 SRT 不需要 SRT 样式区，分组收短，避免下方留大片空白（按逻辑像素换算，避免高 DPI 下比 SRT 面板还矮而盖掉底边）
            _grpBurn.Height = _grpBurn.LogicalToDeviceUnits(srt ? 356 : 184);
            if (mode == SubtitleMode.Burn)
            {
                _lblSubNote.Text = srt
                    ? "烧录会把字幕画进画面（需要重编码）；SRT 使用下方样式参数。"
                    : (ass
                        ? "烧录会把字幕画进画面（需要重编码）；当前 ASS/SSA 使用文件自带样式。"
                        : "烧录会把字幕画进画面（需要重编码）；当前格式不是 SRT，使用文件自带样式。");
                _lblSubNote.ForeColor = Color.FromArgb(0x55, 0x55, 0x55);
            }
            else if (mode == SubtitleMode.Soft)
            {
                _lblSubNote.Text = "软字幕仅 MKV，可封装多条；选择后将自动切换容器为 MKV 并锁定。";
                _lblSubNote.ForeColor = Color.FromArgb(0xB0, 0x50, 0x00);
            }
            else
            {
                _lblSubNote.Text = "不处理字幕（硬字幕如已压在画面中无法去除）。";
                _lblSubNote.ForeColor = Color.FromArgb(0x55, 0x55, 0x55);
            }
        }

        private void OnSubModeChanged()
        {
            if (_uiLoading) return;
            // 视频流复制不重新编码，烧录（需重渲染）不可用
            if (_cmbSubMode.SelectedIndex == 1 && ActiveSettingsForVideo() != null
                && ActiveSettingsForVideo().VideoCodec == VideoCodecKind.Copy)
            {
                _uiLoading = true;
                _cmbSubMode.SelectedIndex = SubModeToIndex(ActiveSettingsForVideo().DefaultSubtitleMode);
                _uiLoading = false;
                MessageBox.Show(this, "视频流复制不重新编码，不能烧录字幕；可选「不处理」或「MKV 软字幕」。",
                    AppConfig.EncodeFeatureName);
                return;
            }
            SubtitleMode mode = IndexToSubMode(_cmbSubMode.SelectedIndex);
            if (_editing)
            {
                _editTask.Settings.DefaultSubtitleMode = mode;
                ApplyRuntimeHardware(_editTask);
                EncodePlanner.NormalizeTask(_editTask);
                RefreshVideoDerivedUi(_editTask);
                LoadSubtitleUiFromTask(_editTask);
                RefreshFileNote();
            }
            else
            {
                _settings.DefaultSubtitleMode = mode;
                if (_draft != null)
                {
                    _draft.Settings.DefaultSubtitleMode = mode;
                    ApplyRuntimeHardware(_draft);
                    EncodePlanner.NormalizeTask(_draft);
                    RefreshVideoDerivedUi(_draft);
                    RefreshFileUiFromTask();
                    LoadSubtitleUiFromTask(_draft);
                    RefreshFileNote();
                }
                else
                {
                    RefreshSubModePanels();
                }
            }
            RefreshHwHint();
        }

        private void OnBurnSourceChanged()
        {
            if (_uiLoading) return;
            EncodeTask t = ActiveTask();
            if (t == null) return;
            t.BurnSourceKind = _cmbBurnSource.SelectedIndex == 1 ? SubKind.Embedded : SubKind.External;
            _btnPickBurnFile.Enabled = t.BurnSourceKind == SubKind.External;
            _txtBurnFile.Enabled = t.BurnSourceKind == SubKind.External;
            _cmbBurnEmbedded.Enabled = t.BurnSourceKind == SubKind.Embedded;
            if (t.BurnSourceKind == SubKind.Embedded && t.BurnEmbeddedIndex < 0 && _burnEmbIndices.Count > 0)
                t.BurnEmbeddedIndex = _burnEmbIndices[0];
            OnTaskSubtitleChanged();
        }

        private void OnBurnEmbeddedChanged()
        {
            if (_uiLoading) return;
            EncodeTask t = ActiveTask();
            if (t == null) return;
            int i = _cmbBurnEmbedded.SelectedIndex;
            if (i >= 0 && i < _burnEmbIndices.Count) t.BurnEmbeddedIndex = _burnEmbIndices[i];
            OnTaskSubtitleChanged();
        }

        private void OnPickBurnFile()
        {
            EncodeTask t = ActiveTask();
            if (t == null) return;
            using (var dlg = new OpenFileDialog())
            {
                dlg.Title = "选择要烧录的字幕文件";
                dlg.Filter = AppConfig.SubtitleFileFilter;
                dlg.CheckFileExists = true;
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                t.BurnSourceKind = SubKind.External;
                t.BurnExternalPath = dlg.FileName;
                if (EncodePlanner.IsMksSubtitlePath(dlg.FileName))
                {
                    string mc = MksSubtitleCodec(dlg.FileName);
                    if (mc.Length > 0 && !EncodePlanner.IsTextSubtitleCodec(mc))
                    {
                        MessageBox.Show(this, "所选 .mks 内为位图字幕（" + mc + "），不支持烧录，仅可用于 MKV 软封装。",
                            AppConfig.EncodeFeatureName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                }
                _uiLoading = true;
                try
                {
                    _cmbBurnSource.SelectedIndex = 0;
                    _txtBurnFile.Text = dlg.FileName;
                }
                finally { _uiLoading = false; }
                OnTaskSubtitleChanged();
            }
        }

        private void OnBurnDelayEdited()
        {
            if (_uiLoading) return;
            EncodeTask t = ActiveTask();
            if (t == null) return;
            double d;
            if (double.TryParse(_txtBurnDelay.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out d)
                && Math.Abs(d) <= 36000)
            {
                t.BurnOffsetSeconds = d;
                _uiLoading = true; _txtBurnDelay.Text = d.ToString("0.###", CultureInfo.InvariantCulture); _uiLoading = false;
                OnTaskSubtitleChanged();
            }
            else
            {
                _uiLoading = true;
                _txtBurnDelay.Text = t.BurnOffsetSeconds.ToString("0.###", CultureInfo.InvariantCulture);
                _uiLoading = false;
                _lblSubNote.Text = "字幕提前/延后时间无效（秒，如 1.5 或 -0.5），已恢复原值。";
                _lblSubNote.ForeColor = Color.FromArgb(0xC0, 0x30, 0x30);
            }
        }

        private void OnPickColor(bool primary)
        {
            EncodeSettings s = ActiveSettingsForVideo();
            int cur = primary ? s.SubtitleStyle.PrimaryColor : s.SubtitleStyle.OutlineColor;
            using (var dlg = new ColorDialog())
            {
                dlg.Color = Color.FromArgb(cur);
                dlg.FullOpen = true;
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                int rgb = (dlg.Color.R << 16) | (dlg.Color.G << 8) | dlg.Color.B;
                if (primary) s.SubtitleStyle.PrimaryColor = rgb;
                else s.SubtitleStyle.OutlineColor = rgb;
                LoadSubtitleStyleUi(s.SubtitleStyle);
                if (!_editing) { _settings.SubtitleStyle = s.SubtitleStyle.Clone(); if (_draft != null) _draft.Settings.SubtitleStyle = s.SubtitleStyle.Clone(); }
                OnTaskSubtitleChanged();
            }
        }

        private void OnSubtitleStyleChanged()
        {
            if (_uiLoading) return;
            EncodeSettings s = ActiveSettingsForVideo();
            SubtitleStyle st = s.SubtitleStyle;
            if (st == null) { st = new SubtitleStyle(); s.SubtitleStyle = st; }
            if (_txtFont.Text.Trim().Length > 0) st.FontName = _txtFont.Text.Trim();
            st.FontSize = (int)_numFontSize.Value;
            st.OutlineWidth = (double)_numOutlineW.Value;
            st.Shadow = (double)_numShadow.Value;
            st.MarginL = (int)_numMarginL.Value;
            st.MarginR = (int)_numMarginR.Value;
            st.MarginV = (int)_numMarginV.Value;
            int[] vals = AlignValues();
            int ai = _cmbAlign.SelectedIndex;
            if (ai >= 0 && ai < vals.Length) st.Alignment = vals[ai];
            if (!_editing) { _settings.SubtitleStyle = st.Clone(); if (_draft != null) _draft.Settings.SubtitleStyle = st.Clone(); }
            OnTaskSubtitleChanged();
        }

        private void OnTaskSubtitleChanged()
        {
            EncodeTask t = ActiveTask();
            if (t == null) { RefreshSubModePanels(); return; }
            ApplyRuntimeHardware(t);
            EncodePlanner.NormalizeTask(t);
            RefreshVideoDerivedUi(t);
            RefreshFileUiFromTask();
            RefreshFileNote();
            int sm = SubModeToIndex(t.Settings.DefaultSubtitleMode);
            _uiLoading = true;
            if (_cmbSubMode.SelectedIndex != sm) _cmbSubMode.SelectedIndex = sm;
            _uiLoading = false;
            RefreshSubModePanels();
            if (!_editing && _draft != null) LoadSoftGridValues(_draft);
            else RefreshSoftGridValues();
        }

        private void LoadSoftGrid(EncodeTask t)
        {
            _uiLoading = true;
            try
            {
                _dgvSoft.Rows.Clear();
                if (t == null) return;
                for (int i = 0; i < t.SoftSubtitles.Count; i++)
                {
                    SubtitleTrackPlan sp = t.SoftSubtitles[i];
                    _dgvSoft.Rows.Add(new object[] {
                        sp.Keep, sp.DisplayName, sp.SourceCodec,
                        sp.OffsetSeconds.ToString("0.###", CultureInfo.InvariantCulture), sp.Note
                    });
                }
            }
            finally { _uiLoading = false; }
            LoadSoftTrackSettings();
        }

        private void LoadSoftGridValues(EncodeTask t)
        {
            if (_dgvSoft.Rows.Count != t.SoftSubtitles.Count) { LoadSoftGrid(t); return; }
            bool prev = _uiLoading;
            _uiLoading = true;
            try
            {
                for (int i = 0; i < t.SoftSubtitles.Count; i++)
                {
                    if (Convert.ToBoolean(_dgvSoft.Rows[i].Cells[0].Value) != t.SoftSubtitles[i].Keep)
                        _dgvSoft.Rows[i].Cells[0].Value = t.SoftSubtitles[i].Keep;
                    string off = t.SoftSubtitles[i].OffsetSeconds.ToString("0.###", CultureInfo.InvariantCulture);
                    if (Convert.ToString(_dgvSoft.Rows[i].Cells[3].Value) != off)
                        _dgvSoft.Rows[i].Cells[3].Value = off;
                    if (Convert.ToString(_dgvSoft.Rows[i].Cells[4].Value) != t.SoftSubtitles[i].Note)
                        _dgvSoft.Rows[i].Cells[4].Value = t.SoftSubtitles[i].Note;
                }
            }
            finally { _uiLoading = prev; }
        }

        private void RefreshSoftGridValues()
        {
            EncodeTask t = ActiveTask();
            if (t != null) LoadSoftGridValues(t);
        }

        /// <summary>把字幕列表当前选中轨道的逐轨设置载入设置行（无选中/无任务时禁用）。</summary>
        private void LoadSoftTrackSettings()
        {
            if (_chkSubDefault == null || _txtSubName == null) return;
            int idx = _dgvSoft.CurrentCell != null ? _dgvSoft.CurrentCell.RowIndex : -1;
            EncodeTask t = ActiveTask();
            bool ok = t != null && t.SoftSubtitles != null && idx >= 0 && idx < t.SoftSubtitles.Count;
            SubtitleTrackPlan sp = ok ? t.SoftSubtitles[idx] : null;
            bool prev = _uiLoading;
            _uiLoading = true;
            try
            {
                _chkSubDefault.Enabled = ok;
                _chkSubForced.Enabled = ok;
                _txtSubName.Enabled = ok;
                _txtSubLang.Enabled = ok;
                _chkSubDefault.Checked = sp != null && sp.DefaultFlag;
                _chkSubForced.Checked = sp != null && sp.ForcedFlag;
                _txtSubName.Text = sp != null ? sp.TrackName : "";
                _txtSubLang.Text = sp != null ? sp.Language : "";
            }
            finally { _uiLoading = prev; }
        }

        /// <summary>把设置行当前值写回选中的字幕轨道。</summary>
        private void OnSoftTrackSettingChanged()
        {
            if (_uiLoading) return;
            int idx = _dgvSoft.CurrentCell != null ? _dgvSoft.CurrentCell.RowIndex : -1;
            EncodeTask t = ActiveTask();
            if (t == null || t.SoftSubtitles == null || idx < 0 || idx >= t.SoftSubtitles.Count) return;
            SubtitleTrackPlan sp = t.SoftSubtitles[idx];
            sp.DefaultFlag = _chkSubDefault.Checked;
            sp.ForcedFlag = _chkSubForced.Checked;
            sp.TrackName = _txtSubName.Text.Trim();
            sp.Language = _txtSubLang.Text.Trim().ToLowerInvariant();
        }

        private void OnSoftGridChanged()
        {
            if (_uiLoading) return;
            EncodeTask t = ActiveTask();
            if (t == null) return;
            bool bad = false;
            for (int i = 0; i < t.SoftSubtitles.Count && i < _dgvSoft.Rows.Count; i++)
            {
                SubtitleTrackPlan sp = t.SoftSubtitles[i];
                try { sp.Keep = Convert.ToBoolean(_dgvSoft.Rows[i].Cells[0].Value); } catch { }
                double off;
                if (double.TryParse(Convert.ToString(_dgvSoft.Rows[i].Cells[3].Value).Trim(), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out off) && Math.Abs(off) <= 36000)
                    sp.OffsetSeconds = off;
                else bad = true;
            }
            if (bad) _lblSubNote.Text = "软字幕提前/延后时间无效（秒），已恢复原值。";
            ApplyRuntimeHardware(t);
            EncodePlanner.NormalizeTask(t);
            RefreshVideoDerivedUi(t);
            RefreshGridAfterEdit();
            RefreshFileUiFromTask();
            RefreshFileNote();
            RefreshSubModePanels();
        }

        private void OnAddSoftSubtitle()
        {
            EncodeTask t = ActiveTask();
            if (t == null) { MessageBox.Show(this, "请先在「文件」页选择一个源文件。", AppConfig.EncodeFeatureName); return; }
            using (var dlg = new OpenFileDialog())
            {
                dlg.Title = "选择要封装的字幕文件（可多选）";
                dlg.Multiselect = true;
                dlg.Filter = AppConfig.SubtitleFileFilter;
                dlg.CheckFileExists = true;
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                for (int i = 0; i < dlg.FileNames.Length; i++)
                {
                    string path = dlg.FileNames[i];
                    var sp = new SubtitleTrackPlan();
                    sp.IsExternal = true;
                    sp.ExternalPath = path;
                    string ext = Path.GetExtension(path).ToLowerInvariant();
                    sp.SourceCodec = SubtitleMatcher.SubtitleCodecFromExt(ext);
                    sp.DisplayName = "外部：" + Path.GetFileName(path);
                    sp.Keep = true;
                    sp.OffsetSeconds = 0;
                    t.SoftSubtitles.Add(sp);
                }
            }
            ApplyRuntimeHardware(t);
            EncodePlanner.NormalizeTask(t);
            RefreshVideoDerivedUi(t);
            LoadSubtitleUiFromTask(t);
            RefreshFileNote();
        }

        private void OnRemoveSoftSubtitle()
        {
            EncodeTask t = ActiveTask();
            if (t == null || _dgvSoft.CurrentRow == null) return;
            int idx = _dgvSoft.CurrentRow.Index;
            if (idx < 0 || idx >= t.SoftSubtitles.Count) return;
            if (t.SoftSubtitles[idx].IsExternal) t.SoftSubtitles.RemoveAt(idx);
            else t.SoftSubtitles[idx].Keep = false;
            EncodePlanner.NormalizeTask(t);
            RefreshVideoDerivedUi(t);
            LoadSubtitleUiFromTask(t);
            RefreshFileNote();
        }

        // ======================= 配置页 =======================

        private void OnProfileSelected()
        {
            if (_uiLoading) return;
            if (_cmbProfile.SelectedItem == null) return;
            string targetName = Convert.ToString(_cmbProfile.SelectedItem);
            if (targetName == _store.CurrentProfile) return;
            if (_running || _preparing)
            {
                RevertProfileCombo();
                AppendLogLine(Color.FromArgb(0xB0, 0x50, 0x00), "队列运行中不能切换配置组。");
                return;
            }
            if (_editing)
            {
                RevertProfileCombo();
                AppendLogLine(Color.FromArgb(0xB0, 0x50, 0x00), "正在编辑队列任务，不能切换配置组。");
                return;
            }
            // 切换前自动保存当前配置
            CommitSettingsToProfile();
            EncodeProfile np = _store.Find(targetName);
            if (np == null) return;
            _store.CurrentProfile = targetName;
            _settings = np.Settings.Clone();
            _settings.Sanitize();
            _concurrency = _settings.Concurrency;
            LoadAllFromSettings();
            if (_draft != null)
            {
                _draft.Settings = _settings.Clone();
                ApplyUniformAudioToTracks(_draft, _settings.DefaultAudioCodec, _settings.DefaultAudioBitrateKbps, _settings.DefaultAudioSampleRateHz);
                ApplyRuntimeHardware(_draft);
                EncodePlanner.NormalizeTask(_draft);
                RefreshVideoDerivedUi(_draft);
                RefreshFileUiFromTask();
                RefreshFileNote();
            }
            RefreshHwHint();
            SaveStore();
            AppendLogLine(Color.FromArgb(0x55, 0x55, 0x55), "已切换配置组：" + targetName);
        }

        private string PromptText(string title, string initial)
        {
            using (var f = new Form())
            {
                f.Text = title;
                f.FormBorderStyle = FormBorderStyle.FixedDialog;
                f.StartPosition = FormStartPosition.CenterParent;
                f.ClientSize = new Size(360, 116);
                f.MaximizeBox = false;
                f.MinimizeBox = false;
                f.ShowInTaskbar = false;
                var tb = new TextBox();
                tb.Location = new Point(14, 20);
                tb.Size = new Size(332, 24);
                tb.Text = initial ?? "";
                f.Controls.Add(tb);
                var ok = new Button();
                ok.Text = "确定";
                ok.DialogResult = DialogResult.OK;
                ok.Location = new Point(184, 68);
                ok.Size = new Size(76, 28);
                f.Controls.Add(ok);
                var cancel = new Button();
                cancel.Text = "取消";
                cancel.DialogResult = DialogResult.Cancel;
                cancel.Location = new Point(270, 68);
                cancel.Size = new Size(76, 28);
                f.Controls.Add(cancel);
                f.AcceptButton = ok;
                f.CancelButton = cancel;
                UiDpi.Apply(f);
                if (f.ShowDialog(this) != DialogResult.OK) return null;
                string s = tb.Text.Trim();
                return s.Length > 0 ? s : null;
            }
        }

        private void OnProfileSave()
        {
            if (ConfigOperationBlocked()) return;
            EncodeSettings s = _settings;
            s.Sanitize();
            CommitSettingsToProfile();
            if (!SaveStoreOrReport()) return;
            AppendLogLine(Color.FromArgb(0x1F, 0x6F, 0x3F), "配置组「" + _store.CurrentProfile + "」已保存。");
        }

        private void OnProfileSaveAs()
        {
            if (ConfigOperationBlocked()) return;
            string name = PromptText("另存为新配置", _store.CurrentProfile == "默认" ? "新配置" : _store.CurrentProfile + " 副本");
            if (string.IsNullOrEmpty(name)) return;
            string oldCurrent = _store.CurrentProfile;
            EncodeProfile exist = _store.Find(name);
            EncodeProfile added = null;
            EncodeSettings oldExistSettings = exist != null ? exist.Settings.Clone() : null;
            if (exist != null)
            {
                if (MessageBox.Show(this, "配置组「" + name + "」已存在，是否覆盖？", AppConfig.EncodeFeatureName,
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                exist.Settings = _settings.Clone();
            }
            else
            {
                added = new EncodeProfile();
                added.Name = name;
                added.Settings = _settings.Clone();
                _store.Profiles.Add(added);
            }
            _store.CurrentProfile = name;
            if (!SaveStoreOrReport())
            {
                if (added != null) _store.Profiles.Remove(added);
                else if (exist != null) exist.Settings = oldExistSettings;
                _store.CurrentProfile = oldCurrent;
                RefreshProfileCombo();
                return;
            }
            RefreshProfileCombo();
            AppendLogLine(Color.FromArgb(0x1F, 0x6F, 0x3F), "已保存配置组：" + name);
        }

        private void OnProfileRename()
        {
            if (ConfigOperationBlocked()) return;
            if (_store.CurrentProfile == "默认")
            {
                MessageBox.Show(this, "内置「默认」配置不可重命名。", AppConfig.EncodeFeatureName);
                return;
            }
            string name = PromptText("重命名配置", _store.CurrentProfile);
            if (string.IsNullOrEmpty(name)) return;
            if (name == _store.CurrentProfile) return;
            if (_store.Find(name) != null)
            {
                MessageBox.Show(this, "已存在同名配置组。", AppConfig.EncodeFeatureName);
                return;
            }
            EncodeProfile p = _store.Find(_store.CurrentProfile);
            if (p == null) return;
            string oldName = p.Name;
            p.Name = name;
            p.Settings = _settings.Clone();
            _store.CurrentProfile = name;
            if (!SaveStoreOrReport())
            {
                p.Name = oldName;
                _store.CurrentProfile = oldName;
                RefreshProfileCombo();
                return;
            }
            RefreshProfileCombo();
            AppendLogLine(Color.FromArgb(0x55, 0x55, 0x55), "配置已重命名为：" + name);
        }

        private void OnProfileDelete()
        {
            if (ConfigOperationBlocked()) return;
            if (_store.CurrentProfile == "默认")
            {
                MessageBox.Show(this, "内置「默认」配置不可删除。", AppConfig.EncodeFeatureName);
                return;
            }
            if (MessageBox.Show(this, "确定删除配置组「" + _store.CurrentProfile + "」吗？", AppConfig.EncodeFeatureName,
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            EncodeProfile removed = null;
            int removedAt = -1;
            for (int i = 0; i < _store.Profiles.Count; i++)
            {
                if (_store.Profiles[i].Name == _store.CurrentProfile)
                {
                    removed = _store.Profiles[i];
                    removedAt = i;
                    _store.Profiles.RemoveAt(i);
                    break;
                }
            }
            string oldCurrent = _store.CurrentProfile;
            _store.CurrentProfile = "默认";
            if (!SaveStoreOrReport())
            {
                if (removed != null && removedAt >= 0 && removedAt <= _store.Profiles.Count)
                    _store.Profiles.Insert(removedAt, removed);
                _store.CurrentProfile = oldCurrent;
                RefreshProfileCombo();
                return;
            }
            EncodeProfile d = _store.Find("默认");
            if (d != null)
            {
                _settings = d.Settings.Clone();
                _settings.Sanitize();
                _concurrency = _settings.Concurrency;
                LoadAllFromSettings();
            }
            RefreshProfileCombo();
            if (_draft != null)
            {
                _draft.Settings = _settings.Clone();
                ApplyUniformAudioToTracks(_draft, _settings.DefaultAudioCodec, _settings.DefaultAudioBitrateKbps, _settings.DefaultAudioSampleRateHz);
                ApplyRuntimeHardware(_draft);
                EncodePlanner.NormalizeTask(_draft);
                RefreshVideoDerivedUi(_draft);
                RefreshFileUiFromTask();
                RefreshFileNote();
            }
            RefreshHwHint();
            AppendLogLine(Color.FromArgb(0x55, 0x55, 0x55), "已删除配置组，已切回「默认」。");
        }

        private void OnConcurrencyChanged()
        {
            if (_uiLoading) return;
            int v = _cmbConcurrency.SelectedIndex + 1;
            if (_preparing)
            {
                _uiLoading = true;
                _cmbConcurrency.SelectedIndex = Math.Min(4, Math.Max(0, _concurrency - 1));
                _uiLoading = false;
                return;
            }
            if (_running)
            {
                // 动态队列支持运行中调整并发：只改活跃许可数，不动正在执行的任务
                _runConcurrency = Math.Min(5, Math.Max(1, v));
                AppendLogLine(Color.FromArgb(0x1F, 0x6F, 0x3F),
                    "运行中并发数已调整为 " + _runConcurrency.ToString(CultureInfo.InvariantCulture));
            }
            _concurrency = v;
            _settings.Concurrency = v;
            _uiLoading = true;
            _cmbConcurrency.SelectedIndex = Math.Min(4, Math.Max(0, v - 1));
            _uiLoading = false;
            // 并发数改动立即反映到工作展示区的槽位数量
            UpdateWorkSlots();
        }

        // ======================= 队列 =======================
        // ---------------- 队列手工保存 / 读取 / 清除（queue.xml） ----------------

        private List<QueueSnapshotItem> SnapshotQueue()
        {
            var list = new List<QueueSnapshotItem>();
            for (int i = 0; i < _queue.Count; i++)
            {
                var it = new QueueSnapshotItem();
                it.State = _queue[i].State;
                it.Progress = _queue[i].Progress;
                it.DoneSuffix = _queue[i].DoneSuffix;
                it.Task = _queue[i].Task != null ? _queue[i].Task.Clone() : null;
                list.Add(it);
            }
            return list;
        }

        private int CountUnfinished()
        {
            int n = 0;
            for (int i = 0; i < _queue.Count; i++)
                if (_queue[i].State != QueueItemState.Done && _queue[i].State != QueueItemState.Skipped) n++;
            return n;
        }

        private void OnSaveQueue()
        {
            if (_preparing || _busyIo)
            {
                MessageBox.Show(this, "正在准备 FFmpeg 或读取媒体信息，请稍候再保存队列。", AppConfig.EncodeFeatureName);
                return;
            }
            if (_queue.Count == 0)
            {
                MessageBox.Show(this, "队列为空，无需保存。", AppConfig.EncodeFeatureName);
                return;
            }
            try
            {
                QueueXml.Save(_queuePath, SnapshotQueue(), AppConfig.AppVer);
                int n = _queue.Count;
                int un = CountUnfinished();
                AppendLogLine(Color.FromArgb(0x1F, 0x6F, 0x3F),
                    "已保存队列：" + n.ToString(CultureInfo.InvariantCulture) + " 个任务（未完成 "
                    + un.ToString(CultureInfo.InvariantCulture) + " 个）→ " + _queuePath);
                MessageBox.Show(this,
                    "已保存队列：" + n.ToString(CultureInfo.InvariantCulture) + " 个任务（未完成 "
                    + un.ToString(CultureInfo.InvariantCulture) + " 个）。\r\n位置：" + _queuePath,
                    AppConfig.EncodeFeatureName);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "保存队列失败：" + ex.Message, AppConfig.EncodeFeatureName);
            }
        }

        private void OnLoadQueue()
        {
            if (_running || _preparing || _editing || _busyIo)
            {
                MessageBox.Show(this, "队列正在执行、编辑或导入中，不能读取队列。", AppConfig.EncodeFeatureName);
                return;
            }
            if (!File.Exists(_queuePath))
            {
                MessageBox.Show(this, "队列文件不存在：" + _queuePath, AppConfig.EncodeFeatureName);
                return;
            }
            if (_queue.Count > 0)
            {
                if (MessageBox.Show(this,
                    "读取队列将替换当前队列的 " + _queue.Count.ToString(CultureInfo.InvariantCulture)
                    + " 个任务，确定继续吗？", AppConfig.EncodeFeatureName,
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            }
            int bad = 0;
            List<QueueSnapshotItem> items;
            try { items = QueueXml.Load(_queuePath, out bad); }
            catch
            {
                MessageBox.Show(this, "队列文件损坏或格式不正确，读取失败。", AppConfig.EncodeFeatureName);
                return;
            }
            if (items.Count == 0)
            {
                MessageBox.Show(this, "队列文件里没有可恢复的任务（跳过失效/损坏 "
                    + bad.ToString(CultureInfo.InvariantCulture) + " 个）。", AppConfig.EncodeFeatureName);
                return;
            }
            _queue.Clear();
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int dup = 0;
            for (int i = 0; i < items.Count; i++)
            {
                QueueSnapshotItem it = items[i];
                string k = EncodePlanner.QueueKey(it.Task);
                if (k.Length == 0 || !keys.Add(k)) { dup++; continue; }
                EncodeTask t = it.Task;
                t.Capability = _capability;
                t.Settings.Sanitize();
                EncodePlanner.NormalizeTask(t);
                var qi = new QueuedItem();
                qi.Task = t;
                qi.State = it.State;
                qi.Progress = it.Progress;
                qi.DoneSuffix = it.DoneSuffix ?? "";
                qi.Status = StateStatusText(qi.State, qi.Progress, qi.DoneSuffix);
                _queue.Add(qi);
            }
            if (_trimFileLocked) SetFileTabEnabled(true);
            RefreshQueueList();
            UpdateBanner();
            int n = _queue.Count;
            int un = CountUnfinished();
            string msg = "已读取队列：" + n.ToString(CultureInfo.InvariantCulture) + " 个任务（未完成 "
                + un.ToString(CultureInfo.InvariantCulture) + " 个）";
            int skip = bad + dup;
            if (skip > 0) msg += "，跳过失效/重复 " + skip.ToString(CultureInfo.InvariantCulture) + " 个";
            AppendLogLine(Color.FromArgb(0x1F, 0x6F, 0x3F), msg + " ← " + _queuePath);
            MessageBox.Show(this, msg + "。", AppConfig.EncodeFeatureName);
        }

        private void OnClearQueue()
        {
            if (_running || _preparing || _editing || _busyIo)
            {
                MessageBox.Show(this, "队列中有执行中任务或正在导入，不能清除队列。", AppConfig.EncodeFeatureName);
                return;
            }
            if (_queue.Count == 0) return;
            int n = _queue.Count;
            if (MessageBox.Show(this,
                "确定清空当前队列的 " + n.ToString(CultureInfo.InvariantCulture)
                + " 个任务吗？（队列文件保留，可用「读取队列」恢复）",
                AppConfig.EncodeFeatureName, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            _queue.Clear();
            if (_trimFileLocked) SetFileTabEnabled(true);
            RefreshQueueList();
            UpdateBanner();
            AppendLogLine(Color.FromArgb(0xB0, 0x50, 0x00),
                "已清空队列：" + n.ToString(CultureInfo.InvariantCulture) + " 个任务（队列文件保留）");
        }


        /// <summary>队列项悬停详细提示（多行：路径、输出、参数摘要、音轨/字幕、容器提示、状态）。</summary>
        private string BuildQueueTooltip(QueuedItem q, int index)
        {
            if (q == null || q.Task == null) return "";
            EncodeTask t = q.Task;
            var sb = new StringBuilder();
            sb.Append("队列 #").Append((index + 1).ToString(CultureInfo.InvariantCulture)).Append("　状态：").Append(q.Status ?? "");
            sb.Append("\r\n源文件：").Append(t.SourcePath ?? "");
            if (t.HasTrim)
                sb.Append("\r\n截取：").Append(TrimPlanner.FormatTime(t.TrimStartSeconds)).Append(" – ")
                    .Append(TrimPlanner.FormatTime(t.TrimStartSeconds + t.TrimDurationSeconds))
                    .Append("（时长 ").Append(TrimPlanner.FormatTime(t.TrimDurationSeconds)).Append("）");
            if (t.HasCrop)
                sb.Append("\r\n裁切：").Append(t.CropW.ToString(CultureInfo.InvariantCulture)).Append("×")
                    .Append(t.CropH.ToString(CultureInfo.InvariantCulture)).Append(" @ (")
                    .Append(t.CropX.ToString(CultureInfo.InvariantCulture)).Append(",")
                    .Append(t.CropY.ToString(CultureInfo.InvariantCulture)).Append(")（按裁切分辨率输出，不缩放）");
            if (t.HasRotation)
                sb.Append("\r\n旋转：").Append(EncodePlanner.RotationLabel(t.Settings.RotationMode));
            if (t.HasFlip)
                sb.Append("\r\n翻转：").Append(EncodePlanner.FlipLabel(t.Settings.FlipHorizontal, t.Settings.FlipVertical));
            if (t.HasCover)
            {
                string cs = CoverPlanner.Summary(t);
                if (cs.Length > 0) sb.Append("\r\n").Append(cs);
                string cerr = CoverPlanner.Validate(t);
                if (cerr.Length > 0) sb.Append("（" ).Append(cerr).Append("）");
            }
            sb.Append("\r\n输出：").Append(t.EffectiveTargetPath ?? "");
            sb.Append("\r\n参数：").Append(EncodePlanner.TaskSummaryLine(t));
            if (t.Settings != null)
            {
                string hw = t.Settings.UseHardware ? EncodePlanner.HardwareLabel(t.Settings.Hardware) : "软件";
                string preset = t.Settings.UseHardware ? t.Settings.PresetHardware : t.Settings.PresetSoftware;
                sb.Append("\r\n编码：").Append(EncodePlanner.VideoCodecLabel(t.Settings.VideoCodec)).Append(" · ").Append(hw)
                    .Append(" · 预设 ").Append(preset ?? "")
                    .Append(" · ").Append(EncodePlanner.ResolutionLabel(t.Settings.ResolutionMode));
                if (t.Settings.Fps > 0) sb.Append(" · ").Append(t.Settings.Fps.ToString("0.###", CultureInfo.InvariantCulture)).Append(" fps");
                sb.Append(" · ").Append(EncodePlanner.KbpsLabel(t.Settings.BitrateKbps));
            }
            int audio = EncodePlanner.KeptAudioCount(t);
            sb.Append("\r\n音轨：保留 ").Append(audio.ToString(CultureInfo.InvariantCulture)).Append(" 条");
            if (t.AudioTracks != null && t.AudioTracks.Count > 0)
            {
                sb.Append("（源共 ").Append(t.AudioTracks.Count.ToString(CultureInfo.InvariantCulture)).Append(" 条");
                for (int i = 0; i < t.AudioTracks.Count; i++)
                {
                    AudioTrackPlan a = t.AudioTracks[i];
                    if (a.Keep && Math.Abs(a.OffsetSeconds) > 0.0005)
                        sb.Append("；").Append(a.DisplayName ?? ("音轨" + (i + 1).ToString(CultureInfo.InvariantCulture)))
                            .Append(" 偏移 ").Append(a.OffsetSeconds.ToString("0.###", CultureInfo.InvariantCulture)).Append("s");
                }
                sb.Append("）");
            }
            sb.Append("\r\n字幕：").Append(EncodePlanner.SubtitleModeLabel(t.Settings != null ? t.Settings.DefaultSubtitleMode : SubtitleMode.None));
            if (t.Settings != null && t.Settings.DefaultSubtitleMode == SubtitleMode.Burn)
            {
                if (t.BurnSourceKind == SubKind.External)
                {
                    if (!string.IsNullOrEmpty(t.BurnExternalPath)) sb.Append(" · ").Append(Path.GetFileName(t.BurnExternalPath));
                }
                else if (t.BurnEmbeddedIndex >= 0) sb.Append(" · 内嵌轨 ").Append((t.BurnEmbeddedIndex + 1).ToString(CultureInfo.InvariantCulture));
            }
            if (!string.IsNullOrEmpty(t.ContainerNote)) sb.Append("\r\n提示：").Append(t.ContainerNote);
            if (!string.IsNullOrEmpty(t.NormalizeWarning)) sb.Append("\r\n警告：").Append(t.NormalizeWarning);
            if (!string.IsNullOrEmpty(t.HardwareNote)) sb.Append("\r\n硬件：").Append(t.HardwareNote);
            // 实际链路与位深（与命令构造共用 PlanGpuPath）
            GpuPathPlan gp = EncodePlanner.PlanGpuPath(t, _capability,
                t.Settings == null || !t.Settings.UseHardware);
            sb.Append("\r\n链路：").Append(gp.Describe);
            if (!string.IsNullOrEmpty(gp.Warning)) sb.Append("\r\n降级：").Append(gp.Warning);
            // 源文件原始编码信息（容器/时长/大小/总码率/视频/音频轨/字幕轨）
            if (t.SourceInfo != null && t.SourceInfo.Probed)
            {
                string orig = (t.SourceInfo.Describe() ?? "").Replace("\r\n", "\n").TrimEnd('\n').Replace("\n", "\r\n");
                if (orig.Length > 0) sb.Append("\r\n\r\n【原始编码信息】\r\n").Append(orig);
            }
            return sb.ToString();
        }

        private void RefreshQueueList()
        {
            if (_lvQueue == null) return;
            bool prevLoading = _uiLoading;
            _uiLoading = true;
            try { LayoutQueueColumns(); }
            finally { _uiLoading = prevLoading; }
            int sel = _lvQueue.SelectedIndex;
            _lvQueue.ClearRows();
            for (int i = 0; i < _queue.Count; i++)
            {
                QueuedItem q = _queue[i];
                string[] cells = new string[4];
                cells[0] = (i + 1).ToString(CultureInfo.InvariantCulture);
                cells[1] = Path.GetFileName(q.Task.SourcePath);
                cells[2] = EncodePlanner.TaskSummaryLine(q.Task);
                cells[3] = q.Status;
                _lvQueue.AddRow(cells, BuildQueueTooltip(q, i));
            }
            if (sel >= 0 && sel < _queue.Count) _lvQueue.SetSelected(sel, true);
            UpdateQueueButtons();
        }

        private static string StateStatusText(QueueItemState state, int progress, string doneSuffix)
        {
            if (state == QueueItemState.Encoding)
                return "编码中 " + progress.ToString(CultureInfo.InvariantCulture) + "%";
            if (state == QueueItemState.Done)
                return "完成" + (string.IsNullOrEmpty(doneSuffix) ? "" : " " + doneSuffix);
            if (state == QueueItemState.Failed) return "失败";
            if (state == QueueItemState.Skipped) return "跳过：已存在";
            if (state == QueueItemState.Stopped) return "已停止";
            return "未开始";
        }

        /// <summary>状态迁移唯一入口：标记位 + 显示文本 + 列表/tooltip 刷新。</summary>
        private void SetQueueState(int qi, QueueItemState state, int progress, string doneSuffix)
        {
            if (qi < 0 || qi >= _queue.Count) return;
            QueuedItem it = _queue[qi];
            it.State = state;
            it.Progress = progress;
            if (doneSuffix != null) it.DoneSuffix = doneSuffix;
            it.Status = StateStatusText(state, progress, it.DoneSuffix);
            UpdateQueueRowStatus(qi);
            RefreshOpenOutButton();
        }

        private void UpdateQueueRowStatus(int idx)
        {
            Ui(delegate
            {
                if (idx < 0 || idx >= _queue.Count) return;
                if (idx >= _lvQueue.RowCount) { RefreshQueueList(); return; }
                string s = _queue[idx].Status;
                _lvQueue.SetCell(idx, 3, s);
                _lvQueue.SetTip(idx, BuildQueueTooltip(_queue[idx], idx));
            });
        }

        private int SelectedQueueIndex()
        {
            return _lvQueue.SelectedIndex;
        }

        private string EditBannerText()
        {
            if (!_editing || _editIndex < 0) return "";
            string fn = "";
            try { fn = _editTask != null ? Path.GetFileName(_editTask.SourcePath) : ""; } catch { }
            return "正在编辑队列任务 #" + (_editIndex + 1).ToString(CultureInfo.InvariantCulture) + "："
                + fn + "（修改只影响该任务）";
        }

        /// <summary>统一刷新操作条提示：编辑提示不会被停止/下载提示覆盖丢失。</summary>
        private void UpdateBanner()
        {
            UpdateQueueButtons();
            if (_lblBanner == null) return;
            if (_stoppingUi)
            {
                _lblBanner.Text = _editing ? EditBannerText() : "正在停止运行中的任务…";
            }
            else if (_preparing)
            {
                _lblBanner.Text = _editing ? EditBannerText() : "正在后台准备 FFmpeg（约 250 MB），完成后自动开始…";
            }
            else if (_editing)
            {
                _lblBanner.Text = EditBannerText();
            }
            else _lblBanner.Text = "";
        }

        private void OnQueueEdit()
        {
            if (_preparing) { MessageBox.Show(this, "正在准备 FFmpeg，请稍候。", AppConfig.EncodeFeatureName); return; }
            if (_busyIo) { MessageBox.Show(this, "正在读取媒体信息或扫描文件夹，请稍候。", AppConfig.EncodeFeatureName); return; }
            int idx = SelectedQueueIndex();
            if (idx < 0 || idx >= _queue.Count) return;
            if (_running)
            {
                // 运行中只允许编辑「未开始」的任务；正在编码/已完成的任务不可编辑
                QueueItemState qs = _queue[idx].State;
                if (qs == QueueItemState.Encoding)
                {
                    MessageBox.Show(this, "该任务正在编码中，不能编辑。", AppConfig.EncodeFeatureName);
                    return;
                }
                if (qs != QueueItemState.NotStarted)
                {
                    MessageBox.Show(this, "运行中只能编辑排队中（未开始）的任务。", AppConfig.EncodeFeatureName);
                    return;
                }
            }
            if (_editing) { MessageBox.Show(this, "正在编辑另一个任务，请先保存或取消当前编辑。", AppConfig.EncodeFeatureName); return; }
            _trimEditIndices.Remove(idx);
            _trimAutoEdit = false;
            _editIndex = idx;
            _editTask = _queue[idx].Task.Clone();
            _editing = true;
            UpdateBanner();
            _btnSaveEdit.Visible = true;
            _btnCancelEdit.Visible = true;
            LayoutActionBar();
            _tabs.SelectedIndex = 0;
            LoadTaskIntoUi(_editTask, true);
            RefreshCoverPanels();
        }

        private void OnSaveEdit()
        {
            if (!_editing || _editTask == null) return;
            ApplyRuntimeHardware(_editTask);
            EncodePlanner.NormalizeTask(_editTask);
            string coverErr = CoverPlanner.Validate(_editTask);
            if (coverErr.Length > 0)
            {
                MessageBox.Show(this, "封面设置不可用：" + coverErr + "\r\n请修改封面设置后再保存。",
                    AppConfig.EncodeFeatureName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            RunItem targetRun = null;
            bool encodingNow = false;
            if (_running)
            {
                lock (_taskGate)
                {
                    if (_editIndex >= 0 && _editIndex < _queue.Count)
                    {
                        if (_runItems != null)
                        {
                            for (int i = 0; i < _runItems.Count; i++)
                            {
                                if (_runItems[i].QueueIndex == _editIndex) { targetRun = _runItems[i]; break; }
                            }
                        }
                    }
                }
                encodingNow = _editIndex >= 0 && _editIndex < _queue.Count
                    && _queue[_editIndex].State == QueueItemState.Encoding;
                if (encodingNow || (targetRun != null && targetRun.Claimed))
                {
                    MessageBox.Show(this, "该任务已开始编码，无法保存修改。", AppConfig.EncodeFeatureName);
                    return;
                }
            }

            // 运行中：新增覆盖原文件需要再次确认
            bool oldOverwrite = _editIndex >= 0 && _editIndex < _queue.Count
                && _queue[_editIndex].Task.Overwrite && !_queue[_editIndex].Task.OverwriteDowngraded;
            bool newOverwrite = _editTask.Overwrite && !_editTask.OverwriteDowngraded;
            if (_running && newOverwrite && !oldOverwrite)
            {
                if (MessageBox.Show(this,
                    "修改后的任务将覆盖原文件（成功后直接替换，不可恢复）。\r\n"
                    + "程序会先写临时文件、确认成功后才替换；失败或停止时原文件不动。\r\n\r\n确定保存修改吗？",
                    AppConfig.EncodeFeatureName, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                    return;
            }

            bool rejected = false;
            string rejectMsg = "";
            bool skipNow = false;
            lock (_taskGate)
            {
                if (_editIndex >= 0 && _editIndex < _queue.Count)
                {
                    // 再次检查是否已被工作线程开始执行
                    targetRun = null;
                    if (_running && _runItems != null)
                    {
                        for (int i = 0; i < _runItems.Count; i++)
                        {
                            if (_runItems[i].QueueIndex == _editIndex) { targetRun = _runItems[i]; break; }
                        }
                    }
                    bool encoding = _queue[_editIndex].State == QueueItemState.Encoding;
                    if (_running && (encoding || (targetRun != null && targetRun.Claimed)))
                    {
                        rejected = true;
                        rejectMsg = "该任务已开始编码，无法保存修改。";
                    }
                    else
                    {
                        if (_running)
                        {
                            // 运行中重做安全检查：占用集合（其他队列任务目标）+ 覆盖冲突 + 跳过已存在
                            var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            var reservedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            for (int i = 0; i < _queue.Count; i++)
                            {
                                if (i == _editIndex) continue;
                                EncodeTask other = _queue[i].Task;
                                if (other == null) continue;
                                string tk = !string.IsNullOrEmpty(other.EffectiveTargetPath)
                                    ? other.EffectiveTargetPath : other.TargetPath;
                                if (!string.IsNullOrEmpty(tk))
                                {
                                    reserved.Add(tk);
                                    reservedKeys.Add(EncodePlanner.SourceKey(tk));
                                }
                                if (other.Overwrite && !other.OverwriteDowngraded && !string.IsNullOrEmpty(other.SourcePath))
                                {
                                    reserved.Add(other.SourcePath);
                                    reservedKeys.Add(EncodePlanner.SourceKey(other.SourcePath));
                                }
                            }
                            // 运行快照中已解析的目标（可能带 _1 冲突避让后缀）同样必须占用
                            if (_runItems != null)
                            {
                                for (int i = 0; i < _runItems.Count; i++)
                                {
                                    RunItem otherRun = _runItems[i];
                                    if (otherRun == null || otherRun.QueueIndex == _editIndex) continue;
                                    string tk2 = otherRun.Task != null ? otherRun.Task.EffectiveTargetPath : null;
                                    if (!string.IsNullOrEmpty(tk2))
                                    {
                                        reserved.Add(tk2);
                                        reservedKeys.Add(EncodePlanner.SourceKey(tk2));
                                    }
                                }
                            }

                            if (newOverwrite)
                            {
                                string target = _editTask.SourcePath;
                                if (reservedKeys.Contains(EncodePlanner.SourceKey(target)))
                                {
                                    rejected = true;
                                    rejectMsg = "修改后的覆盖目标与其他任务输出冲突，无法保存。";
                                }
                                else
                                {
                                    _editTask.TargetPath = target;
                                    _editTask.EffectiveTargetPath = target;
                                }
                            }
                            else
                            {
                                string desired = _editTask.EffectiveTargetPath;
                                if (_editTask.SkipIfExists && File.Exists(desired))
                                {
                                    skipNow = true;
                                }
                                else
                                {
                                    string resolved = EncodePlanner.ResolveRunTarget(_editTask, reserved);
                                    _editTask.TargetPath = resolved;
                                    _editTask.EffectiveTargetPath = resolved;
                                }
                            }
                        }
                        if (!rejected)
                        {
                            if (skipNow)
                            {
                                _queue[_editIndex].Task = _editTask.Clone();
                                SetQueueState(_editIndex, QueueItemState.Skipped, 0, "");
                                if (targetRun != null) targetRun.Task = _editTask.Clone();
                            }
                            else
                            {
                                EncodeTask saved = _editTask.Clone();
                                _queue[_editIndex].Task = saved;
                                SetQueueState(_editIndex, QueueItemState.NotStarted, 0, "");
                                if (targetRun != null) targetRun.Task = saved.Clone();
                            }
                        }
                    }
                }
            }
            if (rejected)
            {
                MessageBox.Show(this, rejectMsg.Length > 0 ? rejectMsg : "该任务已开始编码，无法保存修改。", AppConfig.EncodeFeatureName);
                return;
            }
            if (skipNow)
                AppendLogLine(Color.FromArgb(0xB0, 0x50, 0x00), "排队任务修改后目标已存在，已标记为跳过。");
            ExitEditMode(true);
            AdvanceTrimEdit();
            RefreshQueueList();
        }

        private void OnCancelEdit()
        {
            _trimEditIndices.Clear();
            ExitEditMode(false);
            // 取消编辑后仍保持「文件」页锁定（队列里还有截取任务）
            if (_trimFileLocked && _tabs != null) _tabs.SelectedIndex = 1;
        }

        /// <summary>保存完一个截取任务后，自动进入下一个未保存的截取任务编辑态（仍停留在视频页）。</summary>
        private void AdvanceTrimEdit()
        {
            if (_trimEditIndices.Count == 0) return;
            int cur = _trimEditIndices[0];
            _trimEditIndices.RemoveAt(0);
            while (_trimEditIndices.Count > 0)
            {
                int next = _trimEditIndices[0];
                if (next >= 0 && next < _queue.Count && _queue[next] != null && _queue[next].Task != null
                    && _queue[next].Task.HasTrim)
                {
                    BeginTrimEdit(next);
                    if (_tabs != null) _tabs.SelectedIndex = 1;
                    return;
                }
                _trimEditIndices.RemoveAt(0);
            }
            if (_trimFileLocked && _tabs != null) _tabs.SelectedIndex = 1;
        }

        private void ExitEditMode(bool reload)
        {
            _editing = false;
            _trimAutoEdit = false;
            _editIndex = -1;
            _editTask = null;
            UpdateBanner();
            _btnSaveEdit.Visible = false;
            _btnCancelEdit.Visible = false;
            LayoutActionBar();
            LoadAllFromSettings();
            if (_draft != null) LoadDraftIntoUi(); else ClearPreview();
        }

        private void OnQueueMove(int delta)
        {
            if (_running || _preparing) { MessageBox.Show(this, "队列正在执行中，不能调整顺序。", AppConfig.EncodeFeatureName); return; }
            if (_editing) { MessageBox.Show(this, "正在编辑任务，请先保存或取消编辑。", AppConfig.EncodeFeatureName); return; }
            int idx = SelectedQueueIndex();
            int ni = idx + delta;
            if (idx < 0 || ni < 0 || ni >= _queue.Count) return;
            QueuedItem tmp = _queue[idx];
            _queue[idx] = _queue[ni];
            _queue[ni] = tmp;
            RefreshQueueList();
            if (ni < _lvQueue.RowCount) _lvQueue.SetSelected(ni, true);
        }

        private void OnQueueDelete()
        {
            if (_running || _preparing) { MessageBox.Show(this, "队列正在执行中，不能删除任务。", AppConfig.EncodeFeatureName); return; }
            int idx = SelectedQueueIndex();
            if (idx < 0 || idx >= _queue.Count) return;
            if (_editing && _editIndex == idx)
            {
                ExitEditMode(false);
            }
            _queue.RemoveAt(idx);
            if (_editing && _editIndex > idx) _editIndex--;
            if (_trimFileLocked && !QueueHasTrimTask()) SetFileTabEnabled(true);
            RefreshQueueList();
        }

        /// <summary>队列里是否还有截取任务（有则「文件」页保持锁定）。</summary>
        private bool QueueHasTrimTask()
        {
            for (int i = 0; i < _queue.Count; i++)
            {
                EncodeTask t = _queue[i].Task;
                if (t != null && t.HasTrim) return true;
            }
            return false;
        }

        // ======================= 执行 =======================

        /// <summary>把文件/文件夹直接拖进队列区：后台扫描 + 探测媒体信息，按当前参数快照入队。</summary>
        private void OnQueueDrop(DragEventArgs e)
        {
            // 运行中允许拖入文件自动续跑；FFmpeg 下载/准备中仍禁止
            if (_preparing) { MessageBox.Show(this, "正在准备 FFmpeg，请稍候。", AppConfig.EncodeFeatureName); return; }
            if (_editing) { MessageBox.Show(this, "正在编辑队列任务，请先保存或取消编辑。", AppConfig.EncodeFeatureName); return; }
            if (_busyIo) { MessageBox.Show(this, "正在读取媒体信息或扫描文件夹，请稍候。", AppConfig.EncodeFeatureName); return; }
            if (e.Data == null || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            string[] paths = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (paths == null || paths.Length == 0) return;
            string ff = EnsureFfmpegForProbe();
            if (string.IsNullOrEmpty(ff) || !File.Exists(ff))
            {
                MessageBox.Show(this, "FFmpeg 尚未就绪，无法读取媒体信息，未加入队列。", AppConfig.EncodeFeatureName);
                return;
            }
            StartDropImport(paths, _chkSubDir.Checked, ff);
        }

        private void StartDropImport(string[] paths, bool includeSub, string ff)
        {
            EncodeSettings settingsSnapshot = _settings.Clone();
            _busyIo = true;
            UpdateQueueButtons();
            _ioStop = false;
            int seq = ++_ioSeq;
            _lblPendingInfo.ForeColor = Color.FromArgb(0x1F, 0x4E, 0x79);
            _lblPendingInfo.Text = "正在扫描拖入内容…";

            var th = new Thread(delegate()
            {
                var okPaths = new List<string>();
                var okInfos = new List<MediaInfo>();
                int failedProbe = 0, skippedDup = 0, skippedOut = 0;
                Exception err = null;
                try
                {
                    var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < _queue.Count; i++)
                    {
                        string k = EncodePlanner.QueueKey(_queue[i].Task);
                        if (k.Length > 0) keys.Add(k);
                    }
                    var files = new List<string>();
                    for (int i = 0; i < paths.Length; i++)
                    {
                        if (_ioStop || seq != _ioSeq || _formClosing) break;
                        string p = paths[i];
                        if (Directory.Exists(p))
                        {
                            var one = new List<string>();
                            one.Add(p);
                            int dirCount = 0;
                            DateTime lastUi = DateTime.MinValue;
                            ScanResult sr = InputScanner.Expand(one, includeSub,
                                delegate(string dir)
                                {
                                    if (_ioStop || seq != _ioSeq || _formClosing) return;
                                    dirCount++;
                                    DateTime now = DateTime.Now;
                                    if (dirCount % 40 == 0 || (now - lastUi).TotalMilliseconds >= 150)
                                    {
                                        lastUi = now;
                                        int dc = dirCount;
                                        string dn = dir;
                                        Ui(delegate
                                        {
                                            if (seq == _ioSeq && !_formClosing && !IsDisposed)
                                                _lblPendingInfo.Text = "正在扫描（已遍历 " + dc.ToString(CultureInfo.InvariantCulture) + " 个文件夹）：" + dn;
                                        });
                                    }
                                },
                                delegate { return _ioStop || seq != _ioSeq || _formClosing; },
                                AppConfig.EncodeOutSubDir);
                            for (int k = 0; k < sr.Files.Count; k++)
                            {
                                string f = sr.Files[k];
                                if (EncodePlanner.IsInEncodeOutDir(f)) { skippedOut++; continue; }
                                files.Add(f);
                            }
                        }
                        else if (File.Exists(p))
                        {
                            if (!AppConfig.IsVideoExt(p) || EncodePlanner.IsInEncodeOutDir(p)) { skippedOut++; continue; }
                            files.Add(p);
                        }
                    }

                    var unique = new List<string>();
                    for (int i = 0; i < files.Count; i++)
                    {
                        if (_ioStop || seq != _ioSeq || _formClosing) break;
                        string key = EncodePlanner.SourceKey(files[i]);
                        if (key.Length == 0 || keys.Contains(key)) { skippedDup++; continue; }
                        keys.Add(key);
                        unique.Add(files[i]);
                    }
                    for (int i = 0; i < unique.Count; i++)
                    {
                        if (_ioStop || seq != _ioSeq || _formClosing) break;
                        string file = unique[i];
                        MediaInfo info = null;
                        try { info = MediaProbe.Probe(ff, file); }
                        catch { info = null; }
                        if (info == null || !info.Probed) failedProbe++;
                        else { okPaths.Add(file); okInfos.Add(info); }
                        int done = i + 1;
                        Ui(delegate
                        {
                            if (seq == _ioSeq && !_formClosing && !IsDisposed)
                                _lblPendingInfo.Text = "正在读取媒体信息 " + done.ToString(CultureInfo.InvariantCulture)
                                    + "/" + unique.Count.ToString(CultureInfo.InvariantCulture) + "…";
                        });
                    }
                }
                catch (Exception ex) { err = ex; }
                Ui(delegate
                {
                    OnDropImportDone(seq, okPaths, okInfos, settingsSnapshot,
                        failedProbe, skippedDup, skippedOut, err);
                });
            });
            th.IsBackground = true;
            th.Start();
        }

        private void OnDropImportDone(int seq, List<string> paths, List<MediaInfo> infos,
            EncodeSettings settingsSnapshot, int failedProbe, int skippedDup, int skippedOut, Exception err)
        {
            if (seq != _ioSeq) return;
            _appending = true;
            try
            {
                OnDropImportDoneCore(seq, paths, infos, settingsSnapshot, failedProbe, skippedDup, skippedOut, err);
            }
            finally { _appending = false; }
        }

        private void OnDropImportDoneCore(int seq, List<string> paths, List<MediaInfo> infos,
            EncodeSettings settingsSnapshot, int failedProbe, int skippedDup, int skippedOut, Exception err)
        {
            _busyIo = false;
            UpdateQueueButtons();
            if (_formClosing || IsDisposed || Disposing) return;
            if (err != null)
            {
                MessageBox.Show(this, "拖入加入队列失败：" + err.Message, AppConfig.EncodeFeatureName);
                return;
            }
            if (paths.Count == 0)
            {
                AppendLogLine(Color.FromArgb(0xB0, 0x50, 0x00), "拖入内容没有可加入队列的视频（重复/输出文件夹内文件/媒体信息读取失败）。");
                MessageBox.Show(this, "拖入的内容里没有可加入队列的视频。", AppConfig.EncodeFeatureName);
                return;
            }
            try
            {
                var newItems = new List<QueuedItem>();
                int autoSubDrop = 0;
                for (int i = 0; i < paths.Count; i++)
                {
                    MediaInfo info = infos[i];
                    if (info == null || !info.Probed) continue;
                    EncodeTask task = EncodePlanner.CreateTask(paths[i], info, settingsSnapshot.Clone());
                    ApplyUiTaskPrefs(task);
                    autoSubDrop += SubtitleMatcher.AutoAttachSubtitles(task);
                    ApplyRuntimeHardware(task);
                    EncodePlanner.NormalizeTask(task);
                    ApplyRuntimeHardware(task);
                    EncodePlanner.NormalizeTask(task);
                    if (task.SourceInfo == null || !task.SourceInfo.Probed) continue;
                    var qi = new QueuedItem();
                    qi.Task = task;
                    qi.State = QueueItemState.NotStarted;
                    qi.Status = "未开始";
                    qi.Progress = 0;
                    newItems.Add(qi);
                }
                if (newItems.Count == 0)
                {
                    MessageBox.Show(this, "拖入内容没有可加入队列的有效视频。", AppConfig.EncodeFeatureName);
                    return;
                }
                int startIdx = _queue.Count;
                _queue.AddRange(newItems);
                AppendRunItems(newItems, startIdx);
                ClearPreview();
                RefreshQueueList();
                AppendLogLine(Color.FromArgb(0x1F, 0x6F, 0x3F),
                    "拖入加入队列：" + newItems.Count.ToString(CultureInfo.InvariantCulture) + " 个视频");
                if (autoSubDrop > 0)
                    AppendLogLine(Color.FromArgb(0x1F, 0x6F, 0x3F),
                        "已自动匹配同文件夹字幕 " + autoSubDrop.ToString(CultureInfo.InvariantCulture) + " 个");
                if (skippedDup > 0)
                    AppendLogLine(Color.FromArgb(0x66, 0x66, 0x66),
                        "已跳过重复源文件：" + skippedDup.ToString(CultureInfo.InvariantCulture) + " 个");
                if (skippedOut > 0)
                    AppendLogLine(Color.FromArgb(0x66, 0x66, 0x66),
                        "已忽略输出文件夹/非视频文件：" + skippedOut.ToString(CultureInfo.InvariantCulture) + " 个");
                if (failedProbe > 0)
                    AppendLogLine(Color.FromArgb(0xB0, 0x50, 0x00),
                        "无法读取媒体信息而跳过：" + failedProbe.ToString(CultureInfo.InvariantCulture) + " 个");
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "拖入加入队列失败：" + ex.Message, AppConfig.EncodeFeatureName);
            }
        }

        private bool AnyRunnableUsesHardware(List<int> runnable)
        {
            for (int i = 0; i < runnable.Count; i++)
            {
                int qi = runnable[i];
                if (qi >= 0 && qi < _queue.Count && _queue[qi].Task != null
                    && _queue[qi].Task.Settings != null && _queue[qi].Task.Settings.UseHardware
                    && _queue[qi].Task.Settings.VideoCodec != VideoCodecKind.Copy)
                    return true;
            }
            return false;
        }

        private bool ProbeReadyForCurrentFfmpeg()
        {
            return _probeReady && _probe != null && !string.IsNullOrEmpty(_ffmpeg)
                && string.Equals(_probeExe, _ffmpeg, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>缺 FFmpeg 时在后台下载（不阻塞 UI，可停止取消），完成后自动继续开始队列。</summary>
        private void StartFfmpegPreparation()
        {
            if (_preparing) return;
            _preparing = true;
            _stopRequested = false;
            _stoppingUi = false;
            _btnStart.Enabled = false;
            _btnStop.Enabled = true;
            UpdateBanner();
            AppendLogLine(Color.FromArgb(0x55, 0x55, 0x55),
                "未找到 FFmpeg，后台开始下载完整版（约 250 MB）…");

            var th = new Thread(delegate()
            {
                string installed = null;
                Exception err = null;
                bool canceled = false;
                try
                {
                    installed = FfmpegManager.Install(delegate(string m)
                    {
                        Ui(delegate
                        {
                            if (_preparing && !_stoppingUi && !IsDisposed && !Disposing)
                                _lblBanner.Text = "正在下载 FFmpeg：" + (m ?? "");
                        });
                    }, delegate { return _stopRequested || _formClosing; });
                }
                catch (OperationCanceledException) { canceled = true; }
                catch (Exception ex) { err = ex; }
                Ui(delegate { FinishFfmpegPreparation(installed, err, canceled); });
            });
            th.IsBackground = true;
            th.Start();
        }

        private void FinishFfmpegPreparation(string installed, Exception err, bool canceled)
        {
            if (!_preparing) return;
            _preparing = false;
            _btnStop.Enabled = false;
            _btnStart.Enabled = true;
            if (canceled || _stopRequested || _formClosing)
            {
                _stopRequested = false;
                _stoppingUi = false;
                UpdateBanner();
                AppendLogLine(Color.FromArgb(0xB0, 0x50, 0x00), "已取消 FFmpeg 下载。");
                return;
            }
            _stoppingUi = false;
            string ff = FfmpegManager.Find();
            if (string.IsNullOrEmpty(ff) && !string.IsNullOrEmpty(installed) && File.Exists(installed)) ff = installed;
            if (string.IsNullOrEmpty(ff) || !File.Exists(ff))
            {
                UpdateBanner();
                string em = err != null ? err.Message : "未知错误";
                AppendLogLine(Color.FromArgb(0xC0, 0x30, 0x30), "FFmpeg 下载失败：" + em);
                MessageBox.Show(this, "FFmpeg 下载失败，无法开始编码：\r\n" + em,
                    AppConfig.EncodeFeatureName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            _ffmpeg = ff;
            UpdateBanner();
            AppendLogLine(Color.FromArgb(0x1F, 0x6F, 0x3F), "FFmpeg 已就绪：" + ff);
            if (!ProbeReadyForCurrentFfmpeg()) StartHardwareProbeAsync();
            OnStartQueue();
        }

        private void OnStartQueue()
        {
            if (_running || _preparing) return;
            if (_busyIo) { MessageBox.Show(this, "正在读取媒体信息或扫描文件夹，请稍候再开始。", AppConfig.EncodeFeatureName); return; }
            if (_editing)
            {
                if (_trimAutoEdit)
                {
                    // 精确交接自动进入的编辑态：点开始编码时先自动保存当前任务（并结束编辑）
                    _trimEditIndices.Clear();
                    OnSaveEdit();
                    if (_editing) return;
                }
                else
                {
                    MessageBox.Show(this, "正在编辑队列任务，请先保存或取消编辑。", AppConfig.EncodeFeatureName);
                    return;
                }
            }
            if (_queue.Count == 0)
            {
                MessageBox.Show(this, "队列为空，请先在「文件」页选择视频并加入队列。", AppConfig.EncodeFeatureName);
                return;
            }
            // 可执行：未开始 / 已停止 / 失败（完成和跳过的不重复跑）——按状态标记位判断，不解析文本
            var runnable = new List<int>();
            for (int i = 0; i < _queue.Count; i++)
            {
                QueueItemState qs = _queue[i].State;
                if (qs == QueueItemState.Done || qs == QueueItemState.Skipped) continue;
                runnable.Add(i);
            }
            if (runnable.Count == 0)
            {
                MessageBox.Show(this, "队列里没有待执行的任务（可右键编辑或重新加入队列）。", AppConfig.EncodeFeatureName);
                return;
            }

            // 启动前校验：所有可执行任务都必须有成功的媒体探测结果（避免静默丢失音轨/字幕）
            int unprobed = 0;
            for (int i = 0; i < runnable.Count; i++)
            {
                EncodeTask tk = _queue[runnable[i]].Task;
                if (tk == null || tk.SourceInfo == null || !tk.SourceInfo.Probed) unprobed++;
            }
            if (unprobed > 0)
            {
                MessageBox.Show(this, "有 " + unprobed.ToString(CultureInfo.InvariantCulture)
                    + " 个任务缺少媒体信息（未成功读取音轨/字幕），无法开始。请删除后重新加入队列。",
                    AppConfig.EncodeFeatureName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            // 封面校验：可执行任务中封面参数无效（图片不存在/格式不支持）时拦截，不启动编码
            int coverBad = 0;
            string coverBadReason = "";
            for (int i = 0; i < runnable.Count; i++)
            {
                EncodeTask tk = _queue[runnable[i]].Task;
                string cerr = CoverPlanner.Validate(tk);
                if (cerr.Length > 0)
                {
                    coverBad++;
                    if (coverBadReason.Length == 0) coverBadReason = cerr;
                }
            }
            if (coverBad > 0)
            {
                MessageBox.Show(this, "有 " + coverBad.ToString(CultureInfo.InvariantCulture)
                    + " 个任务的封面设置不可用（" + coverBadReason + "），无法开始。\r\n请右键编辑对应任务修改封面，或移除封面后再开始。",
                    AppConfig.EncodeFeatureName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            // 覆盖确认（只给条数汇总）
            int overwriteCount = 0;
            for (int i = 0; i < runnable.Count; i++)
            {
                EncodeTask tk = _queue[runnable[i]].Task;
                if (tk.Overwrite && !tk.OverwriteDowngraded) overwriteCount++;
            }
            if (overwriteCount > 0)
            {
                if (MessageBox.Show(this,
                    "本次有 " + overwriteCount.ToString(CultureInfo.InvariantCulture) + " 个任务将覆盖原文件（成功后直接替换，不可恢复）。\r\n"
                    + "程序会先写临时文件、确认成功后才替换；失败或停止时原文件不动。\r\n\r\n确定继续吗？",
                    AppConfig.EncodeFeatureName, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                    return;
            }

            // 保存配置（失败会记录日志，不误报成功）
            CommitSettingsToProfile();
            SaveStore();

            // FFmpeg 就绪：缺失则后台下载（不阻塞 UI）
            string ff = FfmpegManager.Find();
            if (string.IsNullOrEmpty(ff) || !File.Exists(ff))
            {
                StartFfmpegPreparation();
                return;
            }
            _ffmpeg = ff;

            // 若任务使用硬件编码而硬件探测未完成：后台探测完成后自动继续，避免未探测误降级
            if (AnyRunnableUsesHardware(runnable) && !ProbeReadyForCurrentFfmpeg())
            {
                _pendingStartAfterProbe = true;
                StartHardwareProbeAsync();
                AppendLogLine(Color.FromArgb(0x55, 0x55, 0x55), "正在后台探测硬件编码器，完成后自动开始…");
                if (_lblBanner != null) _lblBanner.Text = "正在探测硬件编码器，完成后自动开始…";
                return;
            }

            // 准备运行任务：解析冲突目标、跳过已存在
            var runItems = new List<RunItem>();
            var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int skipped = 0;
            for (int i = 0; i < runnable.Count; i++)
            {
                int qi = runnable[i];
                QueuedItem item = _queue[qi];
                EncodeTask task = item.Task.Clone();
                task.Capability = _capability;
                if (task.SourceInfo == null || !task.SourceInfo.Probed) { unprobed++; continue; }
                ApplyRuntimeHardware(task);
                EncodePlanner.NormalizeTask(task);
                ApplyRuntimeHardware(task);
                EncodePlanner.NormalizeTask(task);
                bool useOverwrite = task.Overwrite && !task.OverwriteDowngraded;
                string desired = task.EffectiveTargetPath;
                if (!useOverwrite && task.SkipIfExists && File.Exists(desired))
                {
                    item.State = QueueItemState.Skipped;
                    item.Status = "跳过：已存在";
                    item.Progress = 0;
                    skipped++;
                    continue;
                }
                string resolved = EncodePlanner.ResolveRunTarget(task, reserved);
                task.EffectiveTargetPath = resolved;
                task.TargetPath = resolved;
                var ri = new RunItem();
                ri.QueueIndex = qi;
                ri.Task = task;
                runItems.Add(ri);
            }
            RefreshQueueList();
            if (unprobed > 0)
            {
                MessageBox.Show(this, "有任务缺少有效的媒体信息，无法开始。", AppConfig.EncodeFeatureName);
                return;
            }
            if (runItems.Count == 0)
            {
                UpdateBanner();
                MessageBox.Show(this, "没有需要执行的任务（全部因目标已存在被跳过）。", AppConfig.EncodeFeatureName);
                return;
            }

            _runItems = runItems;
            _runTotal = runItems.Count;
            _runOk = _runFail = _runSkip = _runStop = _runSkipRun = 0;
            _runSkip = skipped;
            _runProgress = new List<int>();
            for (int i = 0; i < _runTotal; i++) _runProgress.Add(0);
            _runReserved = reserved;
            _appending = false;
            _runConcurrency = _concurrency;
            _slots.Reset();
            _stopRequested = false;
            _stoppingUi = false;
            _running = true;
            if (_slotTimer != null) _slotTimer.Start();
            _btnStart.Enabled = false;
            _btnStop.Enabled = true;
            _pgTotal.Value = 0;
            SetOverallCaption(0);
            UpdateBanner();
            UpdateWorkSlots();

            // 每次运行使用独立的新日志文件（先关闭可能残留的旧日志句柄）
            if (Log.IsReady) { try { Log.Close(); } catch { } }
            Log.Open();
            _ownsLog = true;
            Log.Info(string.Format(CultureInfo.InvariantCulture, "===== {0} v{1} · {2} 开始 =====",
                AppConfig.AppName, AppConfig.AppVer, AppConfig.EncodeFeatureName));
            Log.Info("日志文件：" + Log.FilePath);
            Log.Info(string.Format(CultureInfo.InvariantCulture,
                "待执行 {0} 个任务　并发数 {1}　容器自动锁定：多音轨/多字幕 → MKV",
                runItems.Count, _runConcurrency));
            Log.Info("FFmpeg：" + ff);
            AppendLogLine(Color.FromArgb(0x55, 0x55, 0x55), "开始：待执行 " + runItems.Count.ToString(CultureInfo.InvariantCulture)
                + " 个任务，并发数 " + _runConcurrency.ToString(CultureInfo.InvariantCulture));

            var th = new Thread(delegate()
            {
                Exception fatal = null;
                try
                {
                    try { OutputPlanner.SweepStaleTemp(); } catch { }
                    // 动态队列：运行中追加的任务会被空闲 worker 立即领取；队列取空自动收尾
                    DynamicBatchRunner.Run(5,
                        delegate { return _runConcurrency; },
                        delegate { return AcquireRunItem(); },
                        delegate { return _stopRequested; },
                        delegate { return CanFinishRun(); },
                        delegate(int idx) { RunOneItem(idx); });
                }
                catch (Exception ex) { fatal = ex; }

                // 日志收尾不依赖 UI 窗体是否还在：后台线程写汇总并关闭日志
                string head = BuildRunHead(fatal);
                try
                {
                    if (fatal != null) Log.Err("内部错误：" + fatal.ToString());
                    Log.Info("===== " + head + " =====");
                    Log.Info("日志结束：" + Log.FilePath);
                }
                catch { }
                finally
                {
                    if (_ownsLog)
                    {
                        try { Log.Close(); } catch { }
                        _ownsLog = false;
                    }
                }
                Ui(delegate { FinishRunUi(fatal, head); });
            });
            th.IsBackground = true;
            th.Start();
        }

        private void OnStopQueue()
        {
            if (_preparing)
            {
                _stopRequested = true;
                _stoppingUi = true;
                _btnStop.Enabled = false;
                UpdateBanner();
                AppendLogLine(Color.FromArgb(0xB0, 0x50, 0x00), "用户点击停止：正在取消 FFmpeg 下载…");
                return;
            }
            if (!_running) return;
            _stopRequested = true;
            _stoppingUi = true;
            _btnStop.Enabled = false;
            UpdateBanner();
            AppendLogLine(Color.FromArgb(0xB0, 0x50, 0x00), "用户点击停止：正在中止运行中的 FFmpeg 进程…");
            Log.Warn("用户请求停止：中止运行中的 FFmpeg 进程");
        }

        private void UpdateWorkSlots()
        {
            if (_lblSlots == null) return;
            var sb = new StringBuilder();
            int n = _running ? _runConcurrency : _concurrency;
            if (n < 1) n = 1;
            if (n > 5) n = 5;
            if (n > _slots.Capacity) n = _slots.Capacity;
            SlotInfo[] states = _slots.SnapshotSlots(n, DateTime.UtcNow);
            for (int i = 0; i < n; i++)
            {
                if (i > 0) sb.Append("\r\n");
                sb.Append(EtaEstimator.FormatSlotLine(i + 1, i < states.Length ? states[i] : null));
            }
            _lblSlots.Text = sb.ToString();
        }

        /// <summary>领取下一个未领取的运行项（动态队列的工作项来源，_taskGate 内原子化）。</summary>
        private int? AcquireRunItem()
        {
            lock (_taskGate)
            {
                if (_runItems == null) return null;
                for (int i = 0; i < _runItems.Count; i++)
                {
                    RunItem ri = _runItems[i];
                    if (ri != null && !ri.Claimed)
                    {
                        ri.Claimed = true;
                        return i;
                    }
                }
                return null;
            }
        }

        /// <summary>队列取空且没有追加中的导入时允许本轮自动收尾。</summary>
        private bool CanFinishRun()
        {
            lock (_taskGate)
            {
                return !_busyIo && !_appending;
            }
        }

        /// <summary>运行中把新入队任务追加进运行列表：立即被空闲 worker 领取（自动续跑）。</summary>
        private void AppendRunItems(List<QueuedItem> items, int startQueueIndex)
        {
            if (!_running || items == null || items.Count == 0) return;
            lock (_taskGate)
            {
                if (_runItems == null) return;
                for (int i = 0; i < items.Count; i++)
                {
                    EncodeTask t = items[i].Task.Clone();
                    t.Capability = _capability;
                    ApplyRuntimeHardware(t);
                    EncodePlanner.NormalizeTask(t);
                    string resolved = EncodePlanner.ResolveRunTarget(t, _runReserved);
                    t.EffectiveTargetPath = resolved;
                    t.TargetPath = resolved;
                    var ri = new RunItem();
                    ri.QueueIndex = startQueueIndex + i;
                    ri.Task = t;
                    _runItems.Add(ri);
                }
                int newTotal = _runItems.Count;
                lock (_runGate)
                {
                    while (_runProgress != null && _runProgress.Count < newTotal) _runProgress.Add(0);
                    _runTotal = newTotal;
                }
            }
            AppendLogLine(Color.FromArgb(0x1F, 0x6F, 0x3F),
                "运行中追加 " + items.Count.ToString(CultureInfo.InvariantCulture) + " 个任务，自动续跑");
            UpdateBanner();
        }

        private void RunOneItem(int idx)
        {
            int slot = -1;
            int qi = -1;
            try
            {
                RunItem ri;
                EncodeTask task = null;
                bool skip = false;
                lock (_taskGate)
                {
                    ri = _runItems != null && idx >= 0 && idx < _runItems.Count ? _runItems[idx] : null;
                    if (ri == null) return;
                    qi = ri.QueueIndex;
                    if (qi >= 0 && qi < _queue.Count && _queue[qi].State == QueueItemState.Skipped) skip = true;
                    else
                    {
                        ri.Claimed = true;
                        task = ri.Task;
                    }
                }
                if (skip)
                {
                    lock (_runGate) { _runSkipRun++; }
                    Log.Warn("跳过：目标已存在（运行中编辑后满足跳过条件） #" + (qi + 1).ToString(CultureInfo.InvariantCulture));
                    SetQueueState(qi, QueueItemState.Skipped, 0, "");
                    return;
                }
                if (task == null) return;

                string name = "";
                try { name = Path.GetFileName(task.SourcePath); } catch { name = task.SourcePath; }
                string tag = "[" + (idx + 1).ToString(CultureInfo.InvariantCulture) + "/"
                    + _runTotal.ToString(CultureInfo.InvariantCulture) + "]";
                slot = _slots.Acquire(tag + " " + name);
                int lastPct = 0;

                string head = "──── " + tag + " " + name + " ────";
                SetQueueState(qi, QueueItemState.Encoding, 0, "");
                Ui(delegate
                {
                    if (slot >= 0) _slots.Update(slot, tag + " " + name, 0);
                    UpdateWorkSlots();
                    AppendLogLine(Color.FromArgb(0x22, 0x22, 0x22), head);
                    AppendLogLine(Color.FromArgb(0x66, 0x66, 0x66), "    " + EncodePlanner.TaskSummaryLine(task));
                    AppendLogLine(Color.FromArgb(0x66, 0x66, 0x66), "    源：" + task.SourcePath);
                    bool ow = task.Overwrite && !task.OverwriteDowngraded;
                    AppendLogLine(Color.FromArgb(0x66, 0x66, 0x66), "    " + (ow ? "覆盖：" : "输出：") + task.EffectiveTargetPath);
                });
                Log.Step(head);
                Log.Info("源文件：" + task.SourcePath);
                Log.Info((task.Overwrite && !task.OverwriteDowngraded ? "输出（覆盖原文件）：" : "输出：") + task.EffectiveTargetPath);
                Log.Info("参数：" + EncodePlanner.TaskSummaryLine(task));
                if (!string.IsNullOrEmpty(task.NormalizeWarning)) Log.Warn("提示：" + task.NormalizeWarning);

                long srcBytes = 0;
                try { var sfi = new FileInfo(task.SourcePath); if (sfi.Exists) srcBytes = sfi.Length; } catch { }

                var result = EncodeEngine.EncodeTask(_ffmpeg, task,
                    delegate(string line)
                    {
                        if (line == null) return;
                        Log.Ff(string.Format(CultureInfo.InvariantCulture, "[{0}/{1}] {2}",
                            (idx + 1), _runTotal, line));
                    },
                    delegate(int pct)
                    {
                        lock (_runGate) { if (_runProgress != null && idx < _runProgress.Count) _runProgress[idx] = pct; }
                        if (slot >= 0)
                        {
                            // 硬件回退重试会让进度从 0 重来，重置计时起点避免倒计时失真
                            if (pct < lastPct) _slots.Restart(slot);
                            lastPct = pct;
                            _slots.Update(slot, tag + " " + name, pct);
                        }
                        SetQueueState(qi, QueueItemState.Encoding, pct, "");
                        Ui(delegate
                        {
                            UpdateWorkSlots();
                            UpdateOverallProgress();
                        });
                    },
                    delegate(string note)
                    {
                        if (string.IsNullOrEmpty(note)) return;
                        Log.Warn("  " + note);
                        Ui(delegate { AppendLogLine(Color.FromArgb(0xB0, 0x50, 0x00), "    " + note); });
                    },
                    delegate { return _stopRequested; },
                    null);

                if (result.ExitCode == 0)
                {
                    long outBytes = 0;
                    double mb = 0;
                    try
                    {
                        var ofi = new FileInfo(result.OutputPath);
                        if (ofi.Exists)
                        {
                            outBytes = ofi.Length;
                            mb = Math.Round(outBytes / 1048576.0, 1);
                        }
                    }
                    catch { }
                    string deltaText = EncodePlanner.SizeDeltaText(srcBytes, outBytes);
                    string deltaShort = EncodePlanner.SizeDeltaShort(srcBytes, outBytes);
                    string statusSuffix = deltaShort.Length > 0 ? deltaShort : "";
                    string tail = string.Format(CultureInfo.InvariantCulture,
                        "完成：退出码 0，用时 {0:N1} 秒，{1} MB{2} → {3}{4}",
                        result.Seconds, mb, deltaText.Length > 0 ? "（" + deltaText + "）" : "",
                        result.OutputPath, result.HardwareFallback ? "（硬件失败已回退软件）" : "");
                    Log.Ok(tail);
                    Log.Info(string.Format(CultureInfo.InvariantCulture,
                        "体积对比：源 {0} 字节 → 输出 {1} 字节{2}",
                        srcBytes, outBytes, deltaText.Length > 0 ? "（" + deltaText + "）" : ""));
                    lock (_runGate) { _runOk++; }
                    SetQueueState(qi, QueueItemState.Done, 100, statusSuffix);
                    Ui(delegate { AppendLogLine(Color.FromArgb(0x1F, 0x6F, 0x3F), tail); });
                }
                else if (result.ExitCode == EncodeEngine.StoppedExitCode)
                {
                    string tail = string.Format(CultureInfo.InvariantCulture, "结果：已停止（用时 {0:N1} 秒），不计入失败，未完成的输出已清理",
                        result.Seconds);
                    Log.Warn(tail);
                    lock (_runGate) { _runStop++; }
                    // 仅「已开始被停止」标记为 Stopped；未开始的任务仍保持「未开始」
                    SetQueueState(qi, QueueItemState.Stopped, 0, "");
                    Ui(delegate { AppendLogLine(Color.FromArgb(0xB0, 0x50, 0x00), tail); });
                }
                else
                {
                    FailureKind kind = FailureClassifier.Classify(result.Lines, result.ExitCode);
                    string reason = FailureClassifier.Describe(kind);
                    string tail = string.Format(CultureInfo.InvariantCulture,
                        "结果：失败（退出码 {0}，用时 {1:N1} 秒，原因：{2} / {3}）",
                        result.ExitCode, result.Seconds, reason, kind.ToString());
                    Log.Err(tail);
                    lock (_runGate) { _runFail++; }
                    SetQueueState(qi, QueueItemState.Failed, 0, "");
                    Ui(delegate
                    {
                        AppendLogLine(Color.FromArgb(0xC0, 0x30, 0x30), tail);
                        if (!string.IsNullOrEmpty(result.Error))
                            AppendLogLine(Color.FromArgb(0xC0, 0x30, 0x30), "    " + result.Error);
                    });
                }
            }
            catch (Exception ex)
            {
                try { Log.Err("内部错误：" + ex.ToString()); } catch { }
                lock (_runGate) { _runFail++; }
                string msg = ex.Message;
                SetQueueState(qi, QueueItemState.Failed, 0, "");
                Ui(delegate
                {
                    if (qi >= 0 && qi < _queue.Count) _queue[qi].Status = "失败：内部错误";
                    AppendLogLine(Color.FromArgb(0xC0, 0x30, 0x30), "结果：失败（内部错误：" + msg + "）");
                });
            }
            finally
            {
                if (slot >= 0)
                {
                    _slots.Release(slot);
                    Ui(delegate { UpdateWorkSlots(); });
                }
            }
        }

        private void UpdateOverallProgress()
        {
            int sum = 0, n = 0;
            lock (_runGate)
            {
                if (_runProgress == null) return;
                n = _runProgress.Count;
                for (int i = 0; i < _runProgress.Count; i++) sum += _runProgress[i];
            }
            if (n <= 0) return;
            int pct = Math.Min(100, Math.Max(0, sum / n));
            try { _pgTotal.Value = pct; } catch { }
            SetOverallCaption(pct);
        }

        private void SetOverallCaption(int pct)
        {
            if (_pgTotal == null) return;
            int p = Math.Min(100, Math.Max(0, pct));
            _pgTotal.SetText("总进度：" + p.ToString(CultureInfo.InvariantCulture) + "%", null);
        }

        private string BuildRunHead(Exception fatal)
        {
            int ok, fail, stop, skip, skipRun, total;
            lock (_runGate)
            {
                ok = _runOk; fail = _runFail; stop = _runStop; skip = _runSkip; skipRun = _runSkipRun; total = _runTotal;
            }
            int pending = 0;
            if (_stopRequested) pending = Math.Max(0, total - ok - fail - stop - skipRun);
            int skipTotal = skip + skipRun;
            string head = _stopRequested
                ? ("已停止：成功 " + ok + " · 失败 " + fail + " · 跳过 " + skipTotal + (pending > 0 ? " · 未处理 " + pending : ""))
                : ("处理结束：成功 " + ok + " · 失败 " + fail + " · 跳过 " + skipTotal + (stop > 0 ? " · 停止 " + stop : ""));
            if (fatal != null) head += "（内部错误：" + fatal.Message + "）";
            return head;
        }

        private void FinishRunUi(Exception fatal, string head)
        {
            _running = false;
            if (_slotTimer != null) _slotTimer.Stop();
            _preparing = false;
            _stoppingUi = false;
            _btnStart.Enabled = true;
            _btnStop.Enabled = false;
            _slots.Reset();
            UpdateWorkSlots();
            UpdateBanner();
            if (!_stopRequested && fatal == null)
            {
                lock (_runGate) { if (_runProgress != null) for (int i = 0; i < _runProgress.Count; i++) _runProgress[i] = 100; }
                try { _pgTotal.Value = 100; } catch { }
                SetOverallCaption(100);
            }
            else if (_stopRequested) SetOverallCaption(0);
            // 停止时未开始的任务保持「未开始」（标记位 NotStarted），可再次点击开始重新执行
            AppendLogLine(_stopRequested ? Color.FromArgb(0xB0, 0x50, 0x00) : Color.FromArgb(0x1F, 0x4E, 0x79), head);
            if (fatal != null)
            {
                MessageBox.Show(this, "执行过程发生内部错误：" + fatal.Message, AppConfig.EncodeFeatureName,
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            RefreshQueueList();
            try { OutputPlanner.CleanupTempRoot(); } catch { }
        }

        // ======================= 展示区/日志 =======================

        private void Ui(Action a)
        {
            if (a == null) return;
            if (IsDisposed || Disposing || !IsHandleCreated) return;
            try { BeginInvoke(a); } catch { }
        }

        private void AppendLogLine(Color color, string text)
        {
            Log.Ui(color, text);
            if (_txtLog == null || _txtLog.IsDisposed) return;
            if (InvokeRequired)
            {
                Ui(delegate { AppendLogLine(color, text); });
                return;
            }
            int start = _txtLog.TextLength;
            _txtLog.SelectionStart = start;
            _txtLog.SelectionLength = 0;
            _txtLog.SelectionColor = color;
            _txtLog.AppendText(text + "\r\n");
            _txtLog.SelectionColor = _txtLog.ForeColor;
            try { SendMessage(_txtLog.Handle, 0x0115 /*WM_VSCROLL*/, (IntPtr)7 /*SB_BOTTOM*/, IntPtr.Zero); } catch { }
        }

        // ======================= 关闭 =======================

        private void OnFormClosingHandler(object sender, FormClosingEventArgs e)
        {
            if (_running || _preparing)
            {
                string msg = _preparing
                    ? "FFmpeg 正在准备中，请等待准备完成或先点击「停止编码」停止任务，再关闭窗口。"
                    : "队列任务正在运行中，请先点击「停止编码」停止任务，待停止完成后再关闭窗口。";
                MessageBox.Show(this, msg, AppConfig.EncodeFeatureName,
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                e.Cancel = true;
                return;
            }
            if (_editing)
            {
                if (MessageBox.Show(this, "正在编辑队列任务，关闭窗口将放弃未保存的修改。确定关闭吗？",
                    AppConfig.EncodeFeatureName, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                {
                    e.Cancel = true;
                    return;
                }
            }
            _formClosing = true;
            _ioStop = true;
            _pendingStartAfterProbe = false;
            ClearCoverPreview();
            if (_tipContainerNote != null) { try { _tipContainerNote.Dispose(); } catch { } _tipContainerNote = null; }
            try
            {
                CommitSettingsToProfile();
                if (!SaveStore())
                {
                    MessageBox.Show(this, "关闭时保存配置失败（详见日志）。", AppConfig.EncodeFeatureName,
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
            catch { }
            if (_ownsLog)
            {
                try { Log.Close(); } catch { }
                _ownsLog = false;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _formClosing = true;
                _ioStop = true;
                if (_slotTimer != null) { _slotTimer.Stop(); _slotTimer.Dispose(); _slotTimer = null; }
                if (_boldFont != null) { _boldFont.Dispose(); _boldFont = null; }
                if (_monoFont != null) { _monoFont.Dispose(); _monoFont = null; }
            }
            base.Dispose(disposing);
        }
    }
}
