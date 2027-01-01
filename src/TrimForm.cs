using System;
using System.Collections.Generic;
using System.Diagnostics;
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
    /// <summary>
    /// 视频截取窗口（v2.5 新增）：时间区间截取。
    /// 预览与定位（进度条松手显示精确帧 + 设为起点/终点 + 前/后关键帧 + 开始/结束关键帧预览图）
    /// → 时间设置与区间列表（同源多区间）→ 无损复制直接执行 / 精确重编码交接视频重编码窗口。
    /// </summary>
    internal class TrimForm : Form
    {
        private class TrimJob
        {
            public int Index;
            public TrimRange Range;
            public string Source = "";
            public string Target = "";
            public double ActualStart;
            public int Progress;
        }

        // ---------------- 状态 ----------------
        private string _ffmpeg = "";
        private string _sourcePath = "";
        private MediaInfo _mediaInfo;
        private double _duration;
        private List<double> _keyframes;
        private bool _keyframesLoaded;
        private double _currentTime;
        private bool _uiLoading;
        private readonly List<TrimRange> _ranges = new List<TrimRange>();
        private readonly List<string> _rangeStatus = new List<string>();

        private int _mainSeq;
        private int _startSeq;
        private int _endSeq;
        private double _lastStartPreviewT = -1;
        private double _lastEndPreviewT = -1;
        private int _boundaryFocus;              // 0=无，1=最近点了设为起点，2=最近点了设为终点（前/后X秒时刷新对应侧关键帧预览）

        private volatile bool _running;
        private volatile bool _stopRequested;
        private volatile bool _formClosing;
        private volatile bool _ownsLog;
        private int _concurrency = 2;
        private int _runConcurrency = 2;

        private readonly object _runGate = new object();
        private int _runOk, _runFail, _runStop, _runTotal;
        private List<TrimJob> _jobs;
        private List<int> _jobProgress;
        private HashSet<string> _jobReserved;

        // ---------------- 控件 ----------------
        private UiText _txtSource;
        private Button _btnPickSource;
        private Label _lblMedia;
        private PictureBox _picPreview;
        private Label _lblTime;
        private Button _btnSetStart, _btnSetEnd;
        private Label _lblKeyInfo;
        private PictureBox _picStartPrev, _picEndPrev;
        private Label _lblStartCap, _lblEndCap;
        private Label _lblHint;
        private UiTrackBar _track;
        private Button _btnPrevFrame, _btnNextFrame;
        private readonly List<Button> _seekButtons = new List<Button>();
        private System.Windows.Forms.Timer _previewDebounce;
        private Button _btnStartMinus, _btnStartPlus, _btnEndMinus, _btnEndPlus;
        private UiCombo _cmbStep;
        private UiText _txtStart, _txtEnd, _txtDur;
        private Label _lblTimeErr;
        private Button _btnAddRange, _btnDelRange, _btnClearRanges;
        private RadioButton _rbCopy, _rbExact;
        private UiList _lvRanges;
        private Button _btnRun, _btnStop, _btnOpenOut;
        private string _lastOkTarget;
        private Font _boldFont;
        private Label _lblConc;
        private UiCombo _cmbConcurrency;
        private UiProgressBar _pgTotal;
        private Label _lblSlots;
        private readonly string[] _slotTexts = new string[] { "空闲", "空闲", "空闲", "空闲", "空闲" };
        private Label _lblStatus;
        private RichTextBox _txtLog;
        private Panel _logBox;
        private Font _monoFont;
        private Font _logUiFont;
        private Font _timeFont;

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        public TrimForm()
        {
            Icon = AppIcon.Load();
            InitializeUi();
            Load += delegate { OnFormLoad(); };
            FormClosing += OnFormClosingHandler;
        }

        private void OnFormLoad()
        {
            _ffmpeg = FfmpegManager.Find();
            if (string.IsNullOrEmpty(_ffmpeg))
            {
                SetStatus("未找到 FFmpeg（将在启动页自动下载完整版）", Color.FromArgb(0xB0, 0x50, 0x00));
            }
            else
            {
                SetStatus("请选择要截取的视频文件", Color.FromArgb(0x55, 0x55, 0x55));
            }
            UpdateModeUi();
            UpdateRunButtons();
        }

        // ======================= 界面 =======================

        private void InitializeUi()
        {
            UiPrefs.EnsureLoaded();
            Text = AppConfig.TrimFeatureName + "  v" + AppConfig.AppVer;
            ClientSize = new Size(1200, 770);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Microsoft YaHei UI", 9f);
            _monoFont = new Font("Consolas", 9f);
            _logUiFont = new Font("Microsoft YaHei UI", 9f);
            _timeFont = new Font("Microsoft YaHei UI", 12f, FontStyle.Bold);

            // 开始/结束时间文本变化时防抖刷新对应的关键帧预览（避免逐键触发抽帧）
            _previewDebounce = new System.Windows.Forms.Timer();
            _previewDebounce.Interval = 180;
            _previewDebounce.Tick += delegate { OnBoundaryPreviewDebounce(); };

            BuildSourceGroup();
            BuildPreviewGroup();
            BuildRangeGroup();
            BuildWorkGroup();
            EnableWholeWindowDrop();
            // 卡片式分组：子控件整体下移让出卡片内标题区（须在 UiDpi 之前，逻辑像素）
            UiTheme.CompactAllGroups(this, 12);
            UiTheme.SkinAllGroupsAsCards(this);
            UiDpi.Apply(this);
            // Win11 浅色外观：窗体底色 + 圆角卡片分组 + 圆角按钮/复选单选自绘 + DWM 圆角与 Mica
            UiTheme.Apply(this);
            UiTheme.MakePrimary(_btnRun);
            UiTheme.NormalizePanelBacks(this);
            UiTheme.SkinRecursive(this);
            LayoutRunButtons();
        }

        /// <summary>整个窗体任意位置（含所有子控件）都接受文件拖入并打开。</summary>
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
            if (e.Data == null || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            string[] items = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (items == null || items.Length == 0) return;
            string pick = null;
            for (int i = 0; i < items.Length; i++)
            {
                if (!string.IsNullOrEmpty(items[i]) && File.Exists(items[i]) && AppConfig.IsVideoExt(items[i]))
                {
                    pick = items[i];
                    break;
                }
            }
            if (pick == null) return;
            if (_running) { MessageBox.Show(this, "正在截取中，请先停止。", AppConfig.TrimFeatureName); return; }
            if (_ranges.Count > 0)
            {
                if (MessageBox.Show(this, "更换源文件将清空当前 " + _ranges.Count.ToString(CultureInfo.InvariantCulture)
                    + " 个截取区间，确定继续吗？", AppConfig.TrimFeatureName,
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            }
            LoadSource(pick, true);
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

        /// <summary>执行区按钮行靠右排列：… 并发数：[下拉]   [主操作][停止]（按组内当前客户区宽度右对齐，右端留 14 逻辑像素边距）。</summary>
        private void LayoutRunButtons()
        {
            if (_btnRun == null || _btnStop == null) return;
            Control g = _btnRun.Parent;
            if (g == null) return;
            int pad = g.LogicalToDeviceUnits(14);
            int gap = g.LogicalToDeviceUnits(10);
            int right = g.ClientSize.Width - pad;
            int y = _btnRun.Top;
            _btnOpenOut.Location = new Point(right - _btnOpenOut.Width, y);
            _btnStop.Location = new Point(_btnOpenOut.Left - gap - _btnStop.Width, y);
            _btnRun.Location = new Point(_btnStop.Left - gap - _btnRun.Width, y);
            if (_lblConc != null && _cmbConcurrency != null)
            {
                int sep = g.LogicalToDeviceUnits(14);
                _cmbConcurrency.Location = new Point(_btnRun.Left - sep - _cmbConcurrency.Width, _cmbConcurrency.Top);
                _lblConc.Location = new Point(_cmbConcurrency.Left - g.LogicalToDeviceUnits(4) - _lblConc.Width, _lblConc.Top);
            }
        }

        private void BuildSourceGroup()
        {
            var g = MakeGroup("", 8, 8, 1184, 76);   // 内容到 y68，去掉底部空白行
            MakeLabel("源文件：", 14, 22, 64, 24, g);
            _txtSource = MakeText(78, 21, 964, 26, g);
            _txtSource.ReadOnly = true;
            _btnPickSource = MakeButton("选择文件…", 1052, 18, 118, 32, g);
            _btnPickSource.Click += delegate { OnPickSource(); };
            _lblMedia = MakeLabel("尚未选择文件", 14, 48, 1160, 20, g);
            _lblMedia.ForeColor = Color.FromArgb(0x55, 0x55, 0x55);
            _lblMedia.AutoEllipsis = true;
            _lblMedia.UseMnemonic = false;
        }

        private void BuildPreviewGroup()
        {
            // 预览与定位：左主预览 + 进度条；右侧区间列表（5 列）+ 列表下方 删除/清空；进度条下方左为关键帧预览图、右为起点/终点设置区（v3.18 与旧布局互换）
            var g = MakeGroup("", 8, 74, 1184, 448);

            _picPreview = new PictureBox();
            _picPreview.Location = new Point(14, 24);
            _picPreview.Size = new Size(600, 236);
            _picPreview.BorderStyle = BorderStyle.FixedSingle;
            _picPreview.BackColor = Color.Black;
            _picPreview.SizeMode = PictureBoxSizeMode.Zoom;
            g.Controls.Add(_picPreview);

            // 右侧：区间列表（5 列，自绘现代表格）+ 列表下方 删除/清空 按钮（右对齐到列表右缘）；添加区间移到时间参数行步长下拉右侧
            _lvRanges = new UiList();
            _lvRanges.ShowFrame = true;
            _lvRanges.Location = new Point(628, 24);
            _lvRanges.Size = new Size(542, 220);
            _lvRanges.MultiSelect = true;
            _lvRanges.Columns.Add("序号", 50);
            _lvRanges.Columns.Add("开始", 118);
            _lvRanges.Columns.Add("结束", 118);
            _lvRanges.Columns.Add("时长", 104);
            _lvRanges.Columns.Add("状态", 120, true);
            _lvRanges.SelectedIndexChanged += delegate
            {
                if (_uiLoading) return;
                UpdateRunButtons();   // 选中变化即时刷新「删除选中」可用性（取消选中时也要禁用）
                if (_lvRanges.SelectedIndices.Count == 0) return;
                int idx = _lvRanges.SelectedIndices[0];
                if (idx < 0 || idx >= _ranges.Count) return;
                TrimRange r = _ranges[idx];
                _uiLoading = true;
                try
                {
                    _txtStart.Text = TrimPlanner.FormatTime(r.StartSeconds);
                    _txtEnd.Text = TrimPlanner.FormatTime(r.EndSeconds);
                    _txtDur.Text = TrimPlanner.FormatTime(r.Duration);
                }
                finally { _uiLoading = false; }
                _lblTimeErr.Text = "";
                RefreshBoundaryPreviews();
                UpdateTrackOverlay();
            };
            g.Controls.Add(_lvRanges);

            // 列表下方按钮右对齐到列表右缘（628+542=1170）；「添加区间」移到时间参数行、步长下拉右侧
            _btnDelRange = MakeButton("删除选中", 948, 248, 108, 32, g);
            _btnDelRange.Click += delegate { OnDeleteSelectedRange(); };
            _btnClearRanges = MakeButton("清空区间", 1062, 248, 108, 32, g);
            _btnClearRanges.Click += delegate { OnClearRanges(); };

            _track = new UiTrackBar();
            _track.Location = new Point(14, 284);
            _track.Size = new Size(1156, 30);
            _track.Minimum = 0;
            _track.Maximum = 1000;
            _track.ValueChanged += delegate
            {
                if (_uiLoading) return;
                SetCurrentTime(ValueToTime(_track.Value), false);
            };
            _track.DragEnded += delegate
            {
                if (_uiLoading) return;
                SetCurrentTime(ValueToTime(_track.Value), true);
            };
            g.Controls.Add(_track);

            // ---- 主预览区下方：左为关键帧预览图（v3.18 与旧布局互换），右为起点/终点设置区 ----
            _lblTime = MakeLabel("00:00:00.000 / 00:00:00.000", 436, 318, 320, 28, g);
            _lblTime.Font = _timeFont;
            _lblTime.ForeColor = Color.FromArgb(0x22, 0x22, 0x22);

            _btnSetStart = MakeButton("设为起点", 436, 348, 94, 30, g);
            _btnSetStart.Click += delegate { OnSetStartOrEnd(true); };
            _btnSetEnd = MakeButton("设为终点", 534, 348, 94, 30, g);
            _btnSetEnd.Click += delegate { OnSetStartOrEnd(false); };
            _btnPrevFrame = MakeButton("前一帧", 632, 348, 70, 30, g);
            _btnPrevFrame.Click += delegate { OnStepFrame(-1); };
            _btnNextFrame = MakeButton("后一帧", 706, 348, 70, 30, g);
            _btnNextFrame.Click += delegate { OnStepFrame(1); };

            // 关键帧信息（3 行）在按钮行右侧
            _lblKeyInfo = MakeLabel("", 782, 318, 384, 62, g);
            _lblKeyInfo.ForeColor = Color.FromArgb(0x33, 0x33, 0x33);
            _lblKeyInfo.UseMnemonic = false;

            // 快速定位：第一行往前（更早）0.1/0.5/1/2/5/10/30 秒，第二行往后（更晚）同档秒数
            double[] seekSecs = SeekSeconds();
            string[] seekLabels = SeekLabels();
            for (int i = 0; i < seekSecs.Length; i++)
            {
                int bx = 436 + i * 105;
                double back = -seekSecs[i];
                Button bBack = MakeButton("前" + seekLabels[i] + "秒", bx, 382, 100, 28, g);
                bBack.Click += delegate { OnSeekRelative(back); };
                _seekButtons.Add(bBack);
                double fwd = seekSecs[i];
                Button bFwd = MakeButton("后" + seekLabels[i] + "秒", bx, 412, 100, 28, g);
                bFwd.Click += delegate { OnSeekRelative(fwd); };
                _seekButtons.Add(bFwd);
            }

            _picStartPrev = new PictureBox();
            _picStartPrev.Location = new Point(14, 318);
            _picStartPrev.Size = new Size(200, 104);
            _picStartPrev.BorderStyle = BorderStyle.None;
            _picStartPrev.BackColor = Color.FromArgb(0xF0, 0xF0, 0xF0);
            _picStartPrev.SizeMode = PictureBoxSizeMode.Zoom;
            _picStartPrev.Paint += delegate(object s, PaintEventArgs pe)
            {
                using (var pen = new Pen(Color.FromArgb(0xC8, 0xC8, 0xC8)))
                    pe.Graphics.DrawRectangle(pen, 0, 0, _picStartPrev.Width - 1, _picStartPrev.Height - 1);
            };
            g.Controls.Add(_picStartPrev);
            _lblStartCap = MakeLabel("开始关键帧：--", 14, 424, 200, 20, g);
            _lblStartCap.ForeColor = Color.FromArgb(0x55, 0x55, 0x55);

            _picEndPrev = new PictureBox();
            _picEndPrev.Location = new Point(222, 318);
            _picEndPrev.Size = new Size(200, 104);
            _picEndPrev.BorderStyle = BorderStyle.None;
            _picEndPrev.BackColor = Color.FromArgb(0xF0, 0xF0, 0xF0);
            _picEndPrev.SizeMode = PictureBoxSizeMode.Zoom;
            _picEndPrev.Paint += delegate(object s, PaintEventArgs pe)
            {
                using (var pen = new Pen(Color.FromArgb(0xC8, 0xC8, 0xC8)))
                    pe.Graphics.DrawRectangle(pen, 0, 0, _picEndPrev.Width - 1, _picEndPrev.Height - 1);
            };
            g.Controls.Add(_picEndPrev);
            _lblEndCap = MakeLabel("结束关键帧：--", 222, 424, 200, 20, g);
            _lblEndCap.ForeColor = Color.FromArgb(0x55, 0x55, 0x55);

        }

        private void BuildRangeGroup()
        {
            // 截取区间：开始/结束/时长输入（带 −/+ 微调）+ 步长 + 模式选择 + 模式说明
            var g = MakeGroup("", 8, 512, 1184, 104);

            MakeLabel("开始：", 14, 20, 46, 24, g);
            _txtStart = MakeText(62, 18, 120, 28, g);
            _txtStart.TextChanged += delegate { OnTimeBoxTextChanged(); };
            _txtStart.Leave += delegate { OnTimeBoxLeave(0); };
            _btnStartMinus = MakeButton("−", 188, 18, 30, 28, g);
            _btnStartMinus.Click += delegate { OnNudge(true, -1); };
            _btnStartPlus = MakeButton("+", 220, 18, 30, 28, g);
            _btnStartPlus.Click += delegate { OnNudge(true, 1); };

            MakeLabel("结束：", 258, 20, 46, 24, g);
            _txtEnd = MakeText(306, 18, 120, 28, g);
            _txtEnd.TextChanged += delegate { OnTimeBoxTextChanged(); };
            _txtEnd.Leave += delegate { OnTimeBoxLeave(1); };
            _btnEndMinus = MakeButton("−", 432, 18, 30, 28, g);
            _btnEndMinus.Click += delegate { OnNudge(false, -1); };
            _btnEndPlus = MakeButton("+", 464, 18, 30, 28, g);
            _btnEndPlus.Click += delegate { OnNudge(false, 1); };

            MakeLabel("时长：", 502, 20, 46, 24, g);
            _txtDur = MakeText(550, 18, 120, 28, g);
            _txtDur.Leave += delegate { OnTimeBoxLeave(2); };

            MakeLabel("步长：", 682, 20, 46, 24, g);
            _cmbStep = new UiCombo();
            _cmbStep.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbStep.Location = new Point(730, 18);
            _cmbStep.Size = new Size(UiTheme.ComboWidth, 28);
            _cmbStep.Items.Add("0.01s");
            _cmbStep.Items.Add("0.05s");
            _cmbStep.Items.Add("0.1s");
            _cmbStep.Items.Add("1s");
            _cmbStep.Items.Add("2s");
            _cmbStep.Items.Add("5s");
            _cmbStep.SelectedIndex = UiPrefs.TrimStepIndex >= 0 && UiPrefs.TrimStepIndex <= 5 ? UiPrefs.TrimStepIndex : 2;
            _cmbStep.SelectedIndexChanged += delegate
            {
                if (_cmbStep.SelectedIndex < 0) return;
                UiPrefs.TrimStepIndex = _cmbStep.SelectedIndex;
                UiPrefs.Save();
            };
            g.Controls.Add(_cmbStep);

            // 添加区间：移到时间参数行、步长下拉右侧（900..1008）
            _btnAddRange = MakeButton("添加区间", 900, 16, 108, 32, g);
            _btnAddRange.Click += delegate { OnAddRange(); };

            // 校验提示移到模式单选行右侧（原在步长下拉右侧，位置让给添加区间）
            _lblTimeErr = MakeLabel("", 560, 51, 610, 24, g);
            _lblTimeErr.ForeColor = Color.FromArgb(0xC0, 0x30, 0x30);
            _lblTimeErr.UseMnemonic = false;
            _lblTimeErr.AutoEllipsis = true;

            _rbCopy = new RadioButton();
            _rbCopy.Text = "无损复制（保持源容器）";
            _rbCopy.Location = new Point(14, 50);
            _rbCopy.Size = new Size(220, 26);
            _rbCopy.Checked = !UiPrefs.TrimExactMode;
            _rbCopy.CheckedChanged += delegate
            {
                if (!_rbCopy.Checked) return;
                UiPrefs.TrimExactMode = false;
                UiPrefs.Save();
                UpdateModeUi();
            };
            g.Controls.Add(_rbCopy);

            _rbExact = new RadioButton();
            _rbExact.Text = "精确重编码（交接视频重编码窗口）";
            _rbExact.Location = new Point(246, 50);
            _rbExact.Size = new Size(300, 26);
            _rbExact.Checked = UiPrefs.TrimExactMode;
            _rbExact.CheckedChanged += delegate
            {
                if (!_rbExact.Checked) return;
                UiPrefs.TrimExactMode = true;
                UiPrefs.Save();
                UpdateModeUi();
            };
            g.Controls.Add(_rbExact);

            // 模式说明：紧随模式单选，只说明当前所选模式
            _lblHint = MakeLabel("", 14, 78, 1156, 22, g);
            _lblHint.ForeColor = Color.FromArgb(0x77, 0x77, 0x77);
            _lblHint.UseMnemonic = false;
        }

        private void BuildWorkGroup()
        {
            var g = MakeGroup("", 8, 606, 1184, 160);

            // 操作按钮统一风格：按钮靠右集中、主操作加粗（与重编码窗口操作条一致）
            _boldFont = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
            _btnRun = MakeButton("开始无损截取", 14, 20, 150, 34, g);
            _btnRun.Font = _boldFont;
            _btnRun.Click += delegate { OnRun(); };
            _btnStop = MakeButton("停止", 176, 20, 110, 34, g);
            _btnStop.Click += delegate { OnStop(); };
            _btnStop.Enabled = false;
            _btnOpenOut = MakeButton("打开输出文件夹", 296, 20, 128, 34, g);
            _btnOpenOut.Enabled = false;
            _btnOpenOut.Click += delegate { OnOpenOutFolder(); };

            // 并发数放在按钮行、靠右按钮组的左侧（与重编码窗口操作条一致）
            _lblConc = MakeLabel("并发数：", 14, 25, 64, 24, g);   // v3.4：FitScale 缩小后 54 宽会被裁成「并发」，加宽到 64
            _cmbConcurrency = new UiCombo();
            _cmbConcurrency.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbConcurrency.Location = new Point(70, 23);
            _cmbConcurrency.Size = new Size(64, 26);
            for (int i = 1; i <= 5; i++) _cmbConcurrency.Items.Add(i.ToString(CultureInfo.InvariantCulture));
            int savedConc = UiPrefs.TrimConcurrency < 1 ? 1 : (UiPrefs.TrimConcurrency > 5 ? 5 : UiPrefs.TrimConcurrency);
            _cmbConcurrency.SelectedIndex = savedConc - 1;
            _concurrency = savedConc;
            _cmbConcurrency.SelectedIndexChanged += delegate
            {
                if (_cmbConcurrency.SelectedIndex < 0) return;
                _concurrency = _cmbConcurrency.SelectedIndex + 1;
                UiPrefs.TrimConcurrency = _concurrency;
                UiPrefs.Save();
                if (_running) _runConcurrency = _concurrency;
                UpdateWorkSlots();
            };
            g.Controls.Add(_cmbConcurrency);

            g.Resize += delegate { LayoutRunButtons(); };

            _pgTotal = new UiProgressBar();
            _pgTotal.Location = new Point(14, 58);
            _pgTotal.Size = new Size(1156, 26);
            _pgTotal.Minimum = 0;
            _pgTotal.Maximum = 100;
            _pgTotal.TextFont = Font;
            g.Controls.Add(_pgTotal);
            LayoutRunButtons();

            // 进程槽位（参考重编码窗体设计）：左侧多行显示每个并发槽的实时进度，日志区在其右侧
            _lblSlots = new Label();
            _lblSlots.Location = new Point(14, 88);
            _lblSlots.Size = new Size(360, 70);
            _lblSlots.Font = _monoFont;   // 与重编码窗进程槽位一致（Consolas 9f）
            _lblSlots.ForeColor = Color.FromArgb(0x44, 0x44, 0x44);
            // 仅 Top|Left：T|B 锚定在 GroupBox 内经 CompactGroup+DPI 缩放后底部距离为负，
            // 布局引擎会把标签推到卡片顶外（实测 Y=-88）导致槽位文字不可见
            _lblSlots.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            g.Controls.Add(_lblSlots);
            UpdateWorkSlots();

            // 日志区（含状态行）：状态文字放进圆角框内顶部，框外不再有游离文字
            _logBox = new Panel();
            _logBox.Location = new Point(386, 88);
            _logBox.Size = new Size(784, 70);
            _logBox.BackColor = Color.White;
            g.Controls.Add(_logBox);
            UiTheme.MakeInputBox(_logBox);

            _lblStatus = MakeLabel("", 10, 4, 764, 18, _logBox);
            _lblStatus.ForeColor = Color.FromArgb(0x55, 0x55, 0x55);
            _lblStatus.UseMnemonic = false;
            _lblStatus.AutoEllipsis = true;
            _lblStatus.BackColor = Color.White;

            _txtLog = new RichTextBox();
            _txtLog.Location = new Point(2, 24);
            _txtLog.Size = new Size(_logBox.Width - 4, _logBox.Height - 26);
            _txtLog.ReadOnly = true;
            _txtLog.BackColor = Color.White;
            _txtLog.BorderStyle = BorderStyle.None;
            _txtLog.WordWrap = false;
            _txtLog.Font = _logUiFont;   // 工作日志区字体全程序统一（与重编码页一致：雅黑 9f）
            _txtLog.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            _logBox.Controls.Add(_txtLog);
        }

        // ======================= 源文件 / 媒体信息 / 关键帧 =======================

        private void OnPickSource()
        {
            if (_running) { MessageBox.Show(this, "正在截取中，请先停止。", AppConfig.TrimFeatureName); return; }
            if (_ranges.Count > 0)
            {
                if (MessageBox.Show(this, "更换源文件将清空当前 " + _ranges.Count.ToString(CultureInfo.InvariantCulture)
                    + " 个截取区间，确定继续吗？", AppConfig.TrimFeatureName,
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            }
            using (var dlg = new OpenFileDialog())
            {
                dlg.Title = "选择要截取的视频文件";
                dlg.Multiselect = false;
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
                LoadSource(dlg.FileName, true);
            }
        }

        private void LoadSource(string path, bool resetRanges)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
            if (string.IsNullOrEmpty(_ffmpeg) || !File.Exists(_ffmpeg))
            {
                _ffmpeg = FfmpegManager.Find();
                if (string.IsNullOrEmpty(_ffmpeg))
                {
                    MessageBox.Show(this, "FFmpeg 尚未就绪，无法读取媒体信息。", AppConfig.TrimFeatureName);
                    return;
                }
            }
            _sourcePath = path;
            _txtSource.Text = path;
            _mediaInfo = null;
            _duration = 0;
            _keyframes = null;
            _keyframesLoaded = false;
            _currentTime = 0;
            if (resetRanges)
            {
                _ranges.Clear();
                _rangeStatus.Clear();
                RefreshRangeList();
            }
            _uiLoading = true;
            try
            {
                _track.Value = 0;
                _txtStart.Text = "";
                _txtEnd.Text = "";
                _txtDur.Text = "";
            }
            finally { _uiLoading = false; }
            _lblTimeErr.Text = "";
            _lblTime.Text = "00:00:00.000 / 00:00:00.000";
            _lblKeyInfo.Text = "";
            _lblMedia.Text = "正在读取媒体信息…";
            _lblMedia.ForeColor = Color.FromArgb(0x1F, 0x4E, 0x79);
            ClearPicture(_picPreview);
            ClearPicture(_picStartPrev);
            ClearPicture(_picEndPrev);
            _lblStartCap.Text = "开始关键帧：--";
            _lblEndCap.Text = "结束关键帧：--";
            _startSeq++; _endSeq++; _mainSeq++;
            _lastStartPreviewT = -1;
            _lastEndPreviewT = -1;
            _boundaryFocus = 0;

            string src = path;
            var th = new Thread(delegate()
            {
                MediaInfo info = null;
                try { info = MediaProbe.Probe(_ffmpeg, src); }
                catch { info = null; }
                Ui(delegate { OnSourceProbed(src, info); });
            });
            th.IsBackground = true;
            th.Start();
        }

        private void OnSourceProbed(string src, MediaInfo info)
        {
            if (_formClosing || IsDisposed || Disposing) return;
            if (!string.Equals(src, _sourcePath, StringComparison.OrdinalIgnoreCase)) return;
            if (info == null || !info.Probed)
            {
                _lblMedia.Text = "无法读取媒体信息（文件可能损坏或 FFmpeg 不可用）";
                _lblMedia.ForeColor = Color.FromArgb(0xC0, 0x30, 0x30);
                SetStatus("无法读取媒体信息，无法截取", Color.FromArgb(0xC0, 0x30, 0x30));
                return;
            }
            _mediaInfo = info;
            _duration = info.DurationSeconds > 0 ? info.DurationSeconds : 0;
            _lblMedia.ForeColor = Color.FromArgb(0x55, 0x55, 0x55);
            _lblMedia.Text = BuildMediaSummary(info);
            _uiLoading = true;
            try { _track.Value = 0; }
            finally { _uiLoading = false; }
            _txtStart.Text = TrimPlanner.FormatTime(0);
            if (_duration > 0) _txtEnd.Text = TrimPlanner.FormatTime(_duration);
            _txtDur.Text = _duration > 0 ? TrimPlanner.FormatTime(_duration) : "";
            _lblTimeErr.Text = "";
            SetCurrentTime(0, true);
            StartKeyframeLoad(src);
            RefreshBoundaryPreviews();
            UpdateTrackOverlay();
            SetStatus("已载入：" + Path.GetFileName(src) + "（时长 " + TrimPlanner.FormatTime(_duration) + "）",
                Color.FromArgb(0x1F, 0x6F, 0x3F));
            UpdateRunButtons();
        }

        private static string BuildMediaSummary(MediaInfo m)
        {
            var parts = new List<string>();
            parts.Add("时长 " + TrimPlanner.FormatTime(m.DurationSeconds));
            if (m.Width > 0 && m.Height > 0) parts.Add(m.Width.ToString(CultureInfo.InvariantCulture) + "×" + m.Height.ToString(CultureInfo.InvariantCulture));
            if (m.Fps > 0) parts.Add(m.Fps.ToString("0.###", CultureInfo.InvariantCulture) + " fps");
            if (!string.IsNullOrEmpty(m.VideoCodec)) parts.Add(m.VideoCodec);
            if (!string.IsNullOrEmpty(m.FormatLongName)) parts.Add(m.FormatLongName);
            if (m.SizeBytes > 0) parts.Add((m.SizeBytes / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture) + " MB");
            return string.Join(" · ", parts.ToArray());
        }

        private void StartKeyframeLoad(string src)
        {
            string ffprobe = "";
            try { ffprobe = Path.Combine(Path.GetDirectoryName(_ffmpeg), "ffprobe.exe"); }
            catch { }
            if (string.IsNullOrEmpty(ffprobe) || !File.Exists(ffprobe))
            {
                _keyframesLoaded = true;
                _keyframes = null;
                UpdateKeyInfo();
                return;
            }
            var th = new Thread(delegate()
            {
                string text = "";
                bool ok = false;
                try
                {
                    var args = new List<string>();
                    args.Add("-v"); args.Add("error");
                    args.Add("-select_streams"); args.Add("v:0");
                    args.Add("-skip_frame"); args.Add("nokey");
                    args.Add("-show_entries"); args.Add("frame=pts_time");
                    args.Add("-of"); args.Add("csv=p=0");
                    args.Add(src);
                    int exit;
                    text = RunProcessCapture(ffprobe, FixEngine.ArgString(args), 30000, out exit);
                    ok = exit == 0;
                }
                catch { ok = false; }
                List<double> keys = ok ? TrimPlanner.ParseKeyframes(text) : null;
                Ui(delegate { OnKeyframesLoaded(src, keys); });
            });
            th.IsBackground = true;
            th.Start();
        }

        private void OnKeyframesLoaded(string src, List<double> keys)
        {
            if (_formClosing || IsDisposed || Disposing) return;
            if (!string.Equals(src, _sourcePath, StringComparison.OrdinalIgnoreCase)) return;
            _keyframes = (keys != null && keys.Count > 0) ? keys : null;
            _keyframesLoaded = true;
            UpdateKeyInfo();
            RefreshRangeList();
            _lastStartPreviewT = -1;
            _lastEndPreviewT = -1;
            RefreshBoundaryPreviews();
        }

        private static string RunProcessCapture(string exe, string args, int timeoutMs, out int exitCode)
        {
            exitCode = -1;
            // 注意：必须异步读 stdout/stderr（同步 ReadToEnd 与 stderr 管道约 4KB 缓冲区互相等待会死锁）
            var psi = new ProcessStartInfo();
            psi.FileName = exe;
            psi.Arguments = args;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;
            var outBuf = new StringBuilder();
            var errBuf = new StringBuilder();
            var gate = new object();
            using (var p = new Process())
            {
                p.StartInfo = psi;
                p.OutputDataReceived += delegate(object s, DataReceivedEventArgs e)
                {
                    if (e.Data == null) return;
                    lock (gate) { outBuf.Append(e.Data).Append('\n'); }
                };
                p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
                {
                    if (e.Data == null) return;
                    lock (gate) { errBuf.Append(e.Data).Append('\n'); }
                };
                try
                {
                    p.Start();
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    if (!p.WaitForExit(timeoutMs))
                    {
                        try { p.Kill(); } catch { }
                        exitCode = -2;
                    }
                    else
                    {
                        try { exitCode = p.ExitCode; } catch { exitCode = -1; }
                    }
                    try { p.WaitForExit(); } catch { }
                }
                catch
                {
                    exitCode = -1;
                }
                lock (gate) { return outBuf.ToString(); }
            }
        }

        // ======================= 预览与定位 =======================

        private double ValueToTime(int v)
        {
            if (_duration <= 0) return 0;
            if (v <= 0) return 0;
            if (v >= 1000) return _duration;
            return _duration * v / 1000.0;
        }

        private int TimeToValue(double t)
        {
            if (_duration <= 0) return 0;
            if (t <= 0) return 0;
            if (t >= _duration) return 1000;
            int v = (int)Math.Round(t / _duration * 1000.0);
            if (v < 0) v = 0;
            if (v > 1000) v = 1000;
            return v;
        }

        private void SetCurrentTime(double t, bool requestPreview)
        {
            if (_duration > 0)
            {
                if (t < 0) t = 0;
                if (t > _duration) t = _duration;
            }
            else t = 0;
            _currentTime = t;
            _lblTime.Text = TrimPlanner.FormatTime(t) + " / " + TrimPlanner.FormatTime(_duration);
            UpdateKeyInfo();
            if (requestPreview) RequestMainPreview(t);
        }

        private void UpdateKeyInfo()
        {
            if (_duration <= 0)
            {
                _lblKeyInfo.Text = "";
                return;
            }
            if (!_keyframesLoaded)
            {
                _lblKeyInfo.Text = "当前：" + TrimPlanner.FormatTime(_currentTime) + "\r\n关键帧信息读取中…";
                return;
            }
            if (_keyframes == null || _keyframes.Count == 0)
            {
                _lblKeyInfo.Text = "当前：" + TrimPlanner.FormatTime(_currentTime)
                    + "\r\n关键帧信息不可用（缺少 ffprobe 或读取失败）";
                return;
            }
            KeyframeInfo k = TrimPlanner.FindNearestKeyframes(_keyframes, _currentTime);
            string prev = k.HasPrev
                ? TrimPlanner.FormatTime(k.Prev) + "（" + Signed(k.Prev - _currentTime) + " 秒）"
                : "无";
            string next = k.HasNext
                ? TrimPlanner.FormatTime(k.Next) + "（" + Signed(k.Next - _currentTime) + " 秒）"
                : "无";
            _lblKeyInfo.Text = "当前：" + TrimPlanner.FormatTime(_currentTime)
                + "\r\n前关键帧：" + prev
                + "\r\n后关键帧：" + next;
        }

        private static string Signed(double v)
        {
            string s = Math.Abs(v).ToString("0.###", CultureInfo.InvariantCulture);
            if (v > 0.0005) return "+" + s;
            if (v < -0.0005) return "-" + s;
            return "0";
        }

        private double StepSeconds()
        {
            if (_cmbStep == null || _cmbStep.SelectedIndex < 0) return 0.1;
            int i = _cmbStep.SelectedIndex;
            if (i == 0) return 0.01;
            if (i == 1) return 0.05;
            if (i == 2) return 0.1;
            if (i == 3) return 1.0;
            if (i == 4) return 2.0;
            return 5.0;
        }

        /// <summary>
        /// 开始/结束时间按步长微调：进度条、主预览、当前时间与前后关键帧同步到新时间点；
        /// 右侧开始/结束关键帧预览同步实时刷新。
        /// </summary>
        private void OnNudge(bool isStart, int dir)
        {
            if (_duration <= 0 || _running) return;
            UiText box = isStart ? _txtStart : _txtEnd;
            double t;
            if (!TrimPlanner.TryParseTime(box.Text, out t)) t = 0;
            t += dir * StepSeconds();
            if (t < 0) t = 0;
            if (t > _duration) t = _duration;
            t = Math.Round(t, 3);
            _uiLoading = true;
            try { box.Text = TrimPlanner.FormatTime(t); }
            finally { _uiLoading = false; }
            SyncTimeBoxes(isStart ? 0 : 1, true);
            MovePreviewTo(t);
        }

        /// <summary>开始/结束时间框文本变化（仅在用户输入时触发，程序赋值由 _uiLoading 屏蔽）：防抖刷新关键帧预览。</summary>
        private void OnTimeBoxTextChanged()
        {
            if (_uiLoading || _duration <= 0 || _running) return;
            if (_previewDebounce == null) return;
            _previewDebounce.Stop();
            _previewDebounce.Start();
        }

        private void OnBoundaryPreviewDebounce()
        {
            if (_previewDebounce != null) _previewDebounce.Stop();
            if (_formClosing || IsDisposed || Disposing) return;
            if (_running || _duration <= 0) return;
            RefreshBoundaryPreviews();
        }

        /// <summary>把进度条、主预览、当前时间与前后关键帧定位到时间点 t（不改变开始/结束关键帧预览）。</summary>
        private void MovePreviewTo(double t)
        {
            if (_duration > 0)
            {
                if (t < 0) t = 0;
                if (t > _duration) t = _duration;
            }
            else t = 0;
            _uiLoading = true;
            try { _track.Value = TimeToValue(t); }
            finally { _uiLoading = false; }
            SetCurrentTime(t, true);
            UpdateTrackOverlay();
        }

        /// <summary>按源帧率步进一帧并显示精确帧（当前时间、进度条、主预览同步）。</summary>
        private void OnStepFrame(int delta)
        {
            if (_duration <= 0) return;
            double fps = (_mediaInfo != null && _mediaInfo.Fps > 0) ? _mediaInfo.Fps : 25.0;
            double step = 1.0 / fps;
            double t = _currentTime + delta * step;
            if (t < 0) t = 0;
            if (t > _duration) t = _duration;
            t = Math.Round(t, 3);
            MovePreviewTo(t);
        }

        /// <summary>快速定位档位（秒）：0.1 / 0.5 / 1 / 2 / 5 / 10 / 30。</summary>
        private static double[] SeekSeconds()
        {
            double[] a = new double[7];
            a[0] = 0.1; a[1] = 0.5; a[2] = 1; a[3] = 2; a[4] = 5; a[5] = 10; a[6] = 30;
            return a;
        }

        private static string[] SeekLabels()
        {
            string[] a = new string[7];
            a[0] = "0.1"; a[1] = "0.5"; a[2] = "1"; a[3] = "2"; a[4] = "5"; a[5] = "10"; a[6] = "30";
            return a;
        }

        /// <summary>按秒数相对移动当前预览位置（前为负=更早、后为正=更晚），同步进度条、主预览、当前时间与关键帧信息。</summary>
        private void OnSeekRelative(double deltaSeconds)
        {
            if (_duration <= 0) return;
            MovePreviewTo(TrimPlanner.SeekTime(_currentTime, deltaSeconds, _duration));
            // 最近一次「设为起点/终点」后，前移/后移同时刷新对应侧关键帧预览图（不改变开始/结束时间值）
            if (_boundaryFocus == 1) RefreshBoundaryPreviewAt(true, _currentTime);
            else if (_boundaryFocus == 2) RefreshBoundaryPreviewAt(false, _currentTime);
        }

        /// <summary>把已添加区间色带与当前开始/结束标记刷新到进度条上。</summary>
        private void UpdateTrackOverlay()
        {
            if (_track == null) return;
            double s, e;
            bool okS = TrimPlanner.TryParseTime(_txtStart.Text, out s);
            bool okE = TrimPlanner.TryParseTime(_txtEnd.Text, out e);
            List<UiTrackSpan> spans = new List<UiTrackSpan>(_ranges.Count);
            for (int i = 0; i < _ranges.Count; i++)
            {
                TrimRange r = _ranges[i];
                if (r != null) spans.Add(new UiTrackSpan(r.StartSeconds, r.EndSeconds));
            }
            _track.SetOverlay(spans, _duration, okS ? s : -1, okE ? e : -1);
        }

        /// <summary>开始/结束预览图取关键帧：优先 ≤ 时间点的前关键帧，没有则取后关键帧；无关键帧信息时取该时间点画面。</summary>
        private void RefreshBoundaryPreviews()
        {
            RefreshBoundaryPreview(true);
            RefreshBoundaryPreview(false);
        }


        private void RefreshBoundaryPreview(bool isStart)
        {
            if (string.IsNullOrEmpty(_sourcePath) || _duration <= 0) return;
            UiText box = isStart ? _txtStart : _txtEnd;
            double t;
            if (!TrimPlanner.TryParseTime(box.Text, out t))
            {
                Label cap0 = isStart ? _lblStartCap : _lblEndCap;
                PictureBox pic0 = isStart ? _picStartPrev : _picEndPrev;
                cap0.Text = (isStart ? "开始关键帧：" : "结束关键帧：") + "--";
                ClearPicture(pic0);
                return;
            }
            RefreshBoundaryPreviewAt(isStart, t);
        }

        /// <summary>按给定时间点 t 刷新开始/结束关键帧预览：开始取 ≤t 的前关键帧（没有则后关键帧），结束取 ≥t 的后关键帧（没有则前关键帧）。</summary>
        private void RefreshBoundaryPreviewAt(bool isStart, double t)
        {
            if (string.IsNullOrEmpty(_sourcePath) || _duration <= 0) return;
            PictureBox pic = isStart ? _picStartPrev : _picEndPrev;
            Label cap = isStart ? _lblStartCap : _lblEndCap;
            if (t < 0) t = 0;
            if (t > _duration) t = _duration;
            double shot = t;
            string text;
            if (_keyframesLoaded && _keyframes != null && _keyframes.Count > 0)
            {
                KeyframeInfo k = TrimPlanner.FindNearestKeyframes(_keyframes, t);
                if (isStart)
                {
                    if (k.HasPrev) shot = k.Prev;
                    else if (k.HasNext) shot = k.Next;
                }
                else
                {
                    if (k.HasNext) shot = k.Next;
                    else if (k.HasPrev) shot = k.Prev;
                }
                text = (isStart ? "开始关键帧：" : "结束关键帧：") + TrimPlanner.FormatTime(shot);
            }
            else
            {
                // 关键帧信息尚未读取完成（或不可用）：先清空，等读取完成后按关键帧刷新
                cap.Text = (isStart ? "开始关键帧：" : "结束关键帧：") + (_keyframesLoaded ? "不可用" : "读取中…");
                if (_keyframesLoaded)
                {
                    double lastT0 = isStart ? _lastStartPreviewT : _lastEndPreviewT;
                    if (Math.Abs(lastT0 - t) < 0.0005 && pic.Image != null) return;
                    if (isStart) _lastStartPreviewT = t; else _lastEndPreviewT = t;
                    int seq0 = isStart ? ++_startSeq : ++_endSeq;
                    string src0 = _sourcePath;
                    RequestFrame(src0, t, 198, isStart ? "s" : "e", seq0, delegate(byte[] bytes)
                    {
                        if (isStart) { if (seq0 != _startSeq) return; } else { if (seq0 != _endSeq) return; }
                        LoadPicture(pic, bytes);
                    });
                }
                else ClearPicture(pic);
                return;
            }
            cap.Text = text;
            double lastT = isStart ? _lastStartPreviewT : _lastEndPreviewT;
            if (Math.Abs(lastT - shot) < 0.0005 && pic.Image != null)
            {
                // 同一关键帧已显示，无需重复抽帧
                return;
            }
            if (isStart) _lastStartPreviewT = shot; else _lastEndPreviewT = shot;
            int seq = isStart ? ++_startSeq : ++_endSeq;
            string src = _sourcePath;
            RequestFrame(src, shot, 198, isStart ? "s" : "e", seq, delegate(byte[] bytes)
            {
                if (isStart) { if (seq != _startSeq) return; } else { if (seq != _endSeq) return; }
                LoadPicture(pic, bytes);
            });
        }

        private void RequestMainPreview(double t)
        {
            if (string.IsNullOrEmpty(_sourcePath) || _duration <= 0) return;
            int seq = ++_mainSeq;
            string src = _sourcePath;
            RequestFrame(src, t, 600, "m", seq, delegate(byte[] bytes)
            {
                if (seq != _mainSeq) return;
                LoadPicture(_picPreview, bytes);
            });
        }

        /// <summary>
        /// 后台抽一帧到内存（ffmpeg -f image2pipe -c:v mjpeg - 输出到 stdout，不写任何文件），
        /// 完成后在 UI 线程回调（回调内自行检查序号是否过期）。
        /// </summary>
        private void RequestFrame(string src, double t, int width, string tag, int seq, Action<byte[]> onDone)
        {
            string ff = _ffmpeg;
            if (string.IsNullOrEmpty(ff) || !File.Exists(ff)) return;
            var th = new Thread(delegate()
            {
                byte[] bytes = null;
                try
                {
                    var args = new List<string>();
                    args.Add("-hide_banner");
                    args.Add("-nostdin");
                    args.Add("-loglevel"); args.Add("error");
                    args.Add("-y");
                    args.Add("-ss"); args.Add(TrimPlanner.SecondsArg(t));
                    args.Add("-i"); args.Add(src);
                    args.Add("-frames:v"); args.Add("1");
                    args.Add("-vf"); args.Add("scale=" + width.ToString(CultureInfo.InvariantCulture) + ":-2");
                    args.Add("-q:v"); args.Add("3");
                    args.Add("-f"); args.Add("image2pipe");
                    args.Add("-c:v"); args.Add("mjpeg");
                    args.Add("-");
                    bytes = CaptureFrameToMemory(ff, args, 20000);
                }
                catch { bytes = null; }
                Ui(delegate
                {
                    if (_formClosing || IsDisposed || Disposing) return;
                    if (bytes == null || bytes.Length == 0) return;
                    onDone(bytes);
                });
            });
            th.IsBackground = true;
            th.Start();
        }

        /// <summary>
        /// 运行 ffmpeg 把一帧 JPEG 输出到 stdout 并读入内存；不写磁盘、不生成临时文件。
        /// stdout/stderr 均异步读取，避免管道缓冲区满导致死锁；超时或失败返回 null。
        /// </summary>
        private static byte[] CaptureFrameToMemory(string ffmpegExe, List<string> args, int timeoutMs)
        {
            var psi = new ProcessStartInfo();
            psi.FileName = ffmpegExe;
            psi.Arguments = FixEngine.ArgString(args);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.RedirectStandardInput = false;
            var outMs = new MemoryStream();
            var gate = new object();
            using (var p = new Process())
            {
                p.StartInfo = psi;
                p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e) { /* 丢弃 stderr，避免管道阻塞 */ };
                try
                {
                    p.Start();
                    p.BeginErrorReadLine();
                    // stdout 二进制：单独线程读取到内存流
                    Thread reader = new Thread(delegate()
                    {
                        try
                        {
                            byte[] buf = new byte[16384];
                            Stream st = p.StandardOutput.BaseStream;
                            int n;
                            while ((n = st.Read(buf, 0, buf.Length)) > 0)
                            {
                                lock (gate) { outMs.Write(buf, 0, n); }
                            }
                        }
                        catch { }
                    });
                    reader.IsBackground = true;
                    reader.Start();
                    bool exited = p.WaitForExit(timeoutMs);
                    if (!exited)
                    {
                        try { p.Kill(); } catch { }
                        try { p.WaitForExit(3000); } catch { }
                    }
                    try { reader.Join(3000); } catch { }
                    int exit = -1;
                    if (exited) { try { exit = p.ExitCode; } catch { exit = -1; } }
                    lock (gate)
                    {
                        if (exit == 0 && outMs.Length > 0) return outMs.ToArray();
                        return null;
                    }
                }
                catch
                {
                    return null;
                }
            }
        }

        private static void ClearPicture(PictureBox pic)
        {
            if (pic == null) return;
            Image old = pic.Image;
            pic.Image = null;
            if (old != null) { try { old.Dispose(); } catch { } }
        }

        /// <summary>从内存字节载入图片（复制为独立位图后释放流，不占用任何文件）。</summary>
        private void LoadPicture(PictureBox pic, byte[] bytes)
        {
            if (pic == null || bytes == null || bytes.Length == 0) return;
            try
            {
                using (var ms = new MemoryStream(bytes))
                using (var tmp = new Bitmap(ms))
                {
                    Image old = pic.Image;
                    pic.Image = new Bitmap(tmp);
                    if (old != null) { try { old.Dispose(); } catch { } }
                }
            }
            catch { }
        }

        private void OnSetStartOrEnd(bool isStart)
        {
            if (_duration <= 0) return;
            if (!_running && _lvRanges.SelectedIndices.Count > 0)
            {
                int idx = _lvRanges.SelectedIndices[0];
                if (idx >= 0 && idx < _ranges.Count)
                {
                    TrimRange r = _ranges[idx];
                    if (isStart)
                    {
                        if (_currentTime >= r.EndSeconds - 0.0005)
                        {
                            _lblTimeErr.Text = "起点必须早于该区间结束时间（" + TrimPlanner.FormatTime(r.EndSeconds) + "）";
                            return;
                        }
                        r.StartSeconds = _currentTime;
                    }
                    else
                    {
                        if (_currentTime <= r.StartSeconds + 0.0005)
                        {
                            _lblTimeErr.Text = "终点必须晚于该区间开始时间（" + TrimPlanner.FormatTime(r.StartSeconds) + "）";
                            return;
                        }
                        r.EndSeconds = _currentTime;
                    }
                    _lblTimeErr.Text = "";
                    _boundaryFocus = isStart ? 1 : 2;
                    _uiLoading = true;
                    try
                    {
                        _txtStart.Text = TrimPlanner.FormatTime(r.StartSeconds);
                        _txtEnd.Text = TrimPlanner.FormatTime(r.EndSeconds);
                        _txtDur.Text = TrimPlanner.FormatTime(r.Duration);
                    }
                    finally { _uiLoading = false; }
                    SetRangeStatus(idx, "已修改");
                    RefreshRangeList();
                    RefreshBoundaryPreviews();
                    return;
                }
            }
            string text = TrimPlanner.FormatTime(_currentTime);
            _uiLoading = true;
            try
            {
                if (isStart) _txtStart.Text = text;
                else _txtEnd.Text = text;
            }
            finally { _uiLoading = false; }
            _boundaryFocus = isStart ? 1 : 2;
            SyncTimeBoxes(isStart ? 0 : 1, true);
        }


        // ======================= 时间框联动 =======================

        /// <summary>edited=0 改了开始，1 改了结束，2 改了时长；按另外两个值补全第三个并校验。</summary>
        private void OnTimeBoxLeave(int edited)
        {
            if (_duration <= 0) return;
            if (_running) return;
            SyncTimeBoxes(edited);
        }

        private void SyncTimeBoxes(int edited, bool refreshBoundaryPreviews = true)
        {
            double start, end, dur;
            bool okS = TrimPlanner.TryParseTime(_txtStart.Text, out start);
            bool okE = TrimPlanner.TryParseTime(_txtEnd.Text, out end);
            bool okD = TrimPlanner.TryParseTime(_txtDur.Text, out dur);
            _uiLoading = true;
            try
            {
                if (edited == 0)
                {
                    if (okS && okE)
                    {
                        double d = TrimPlanner.DurationFromStartEnd(start, end);
                        _txtDur.Text = TrimPlanner.FormatTime(d);
                        okD = true; dur = d;
                    }
                    else if (okS && okD)
                    {
                        end = TrimPlanner.EndFromStartDuration(start, dur);
                        _txtEnd.Text = TrimPlanner.FormatTime(end);
                        okE = true;
                    }
                }
                else if (edited == 1)
                {
                    if (okS && okE)
                    {
                        double d = TrimPlanner.DurationFromStartEnd(start, end);
                        _txtDur.Text = TrimPlanner.FormatTime(d);
                        okD = true; dur = d;
                    }
                    else if (okE && okD)
                    {
                        start = end - dur;
                        if (start < 0) start = 0;
                        _txtStart.Text = TrimPlanner.FormatTime(start);
                        okS = true;
                    }
                }
                else
                {
                    if (okS && okD)
                    {
                        end = TrimPlanner.EndFromStartDuration(start, dur);
                        _txtEnd.Text = TrimPlanner.FormatTime(end);
                        okE = true;
                    }
                    else if (okE && okD)
                    {
                        start = end - dur;
                        if (start < 0) start = 0;
                        _txtStart.Text = TrimPlanner.FormatTime(start);
                        okS = true;
                    }
                }
            }
            finally { _uiLoading = false; }

            if (!okS) { _lblTimeErr.Text = "开始时间格式无效（如 00:01:05 或 65.5）"; if (refreshBoundaryPreviews) RefreshBoundaryPreviews(); UpdateTrackOverlay(); return; }
            if (!okE) { _lblTimeErr.Text = "结束时间格式无效（如 00:01:10 或 70）"; if (refreshBoundaryPreviews) RefreshBoundaryPreviews(); UpdateTrackOverlay(); return; }
            if (!okD) { _lblTimeErr.Text = "时长格式无效"; if (refreshBoundaryPreviews) RefreshBoundaryPreviews(); UpdateTrackOverlay(); return; }
            if (!okS || !okE)
            {
                if (refreshBoundaryPreviews) RefreshBoundaryPreviews();
                UpdateTrackOverlay();
                return;
            }
            string err;
            if (!TrimPlanner.ValidateRange(start, end, _duration, out err))
            {
                _lblTimeErr.Text = err;
            }
            else _lblTimeErr.Text = "";
            if (refreshBoundaryPreviews) RefreshBoundaryPreviews();
            UpdateTrackOverlay();
        }

        // ======================= 区间列表 =======================

        private void OnAddRange()
        {
            if (_running) return;
            if (string.IsNullOrEmpty(_sourcePath) || _duration <= 0)
            {
                MessageBox.Show(this, "请先选择源视频文件。", AppConfig.TrimFeatureName);
                return;
            }
            SyncTimeBoxes(0);
            double start, end;
            if (!TrimPlanner.TryParseTime(_txtStart.Text, out start)
                || !TrimPlanner.TryParseTime(_txtEnd.Text, out end))
            {
                MessageBox.Show(this, "开始/结束时间格式无效。", AppConfig.TrimFeatureName);
                return;
            }
            string err;
            if (!TrimPlanner.ValidateRange(start, end, _duration, out err))
            {
                _lblTimeErr.Text = err;
                MessageBox.Show(this, err + "。", AppConfig.TrimFeatureName);
                return;
            }
            var r = new TrimRange();
            r.StartSeconds = start;
            r.EndSeconds = end;
            _ranges.Add(r);
            _rangeStatus.Add("未开始");
            _lblTimeErr.Text = "";
            RefreshRangeList();
            UpdateRunButtons();
            AppendLogLine(Color.FromArgb(0x55, 0x55, 0x55),
                "已添加区间 " + _ranges.Count.ToString(CultureInfo.InvariantCulture) + "："
                + TrimPlanner.FormatTime(start) + " – " + TrimPlanner.FormatTime(end));
        }

        private void OnDeleteSelectedRange()
        {
            if (_running) return;
            if (_lvRanges.SelectedIndices.Count == 0)
            {
                MessageBox.Show(this, "请先在列表中选中要删除的区间。", AppConfig.TrimFeatureName);
                return;
            }
            var idxs = new List<int>();
            for (int i = 0; i < _lvRanges.SelectedIndices.Count; i++) idxs.Add(_lvRanges.SelectedIndices[i]);
            idxs.Sort();
            for (int i = idxs.Count - 1; i >= 0; i--)
            {
                int idx = idxs[i];
                if (idx >= 0 && idx < _ranges.Count)
                {
                    _ranges.RemoveAt(idx);
                    _rangeStatus.RemoveAt(idx);
                }
            }
            RefreshRangeList();
            UpdateRunButtons();
        }

        private void OnClearRanges()
        {
            if (_running) return;
            if (_ranges.Count == 0) return;
            if (MessageBox.Show(this, "确定清空当前 " + _ranges.Count.ToString(CultureInfo.InvariantCulture)
                + " 个截取区间吗？", AppConfig.TrimFeatureName,
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            _ranges.Clear();
            _rangeStatus.Clear();
            RefreshRangeList();
            UpdateRunButtons();
        }

        /// <summary>无损复制的实际起点：≤ 开始时间的最近关键帧；无关键帧信息时即开始时间。</summary>
        private double ActualCopyStart(double start)
        {
            if (_keyframes != null && _keyframes.Count > 0)
            {
                KeyframeInfo k = TrimPlanner.FindNearestKeyframes(_keyframes, start);
                if (k.HasPrev) return k.Prev;
            }
            return start;
        }

        private string OutputNameFor(double start, double end)
        {
            string ext = "";
            try { ext = Path.GetExtension(_sourcePath); } catch { }
            if (string.IsNullOrEmpty(ext)) ext = ".mp4";
            string p = TrimPlanner.DefaultTargetPath(_sourcePath, start, end, ext);
            try { return Path.GetFileName(p); } catch { return p; }
        }

        private void RefreshRangeList()
        {
            if (_lvRanges == null) return;
            var selected = new List<int>();
            for (int i = 0; i < _lvRanges.SelectedIndices.Count; i++) selected.Add(_lvRanges.SelectedIndices[i]);
            _uiLoading = true;
            try
            {
                _lvRanges.ClearRows();
                for (int i = 0; i < _ranges.Count; i++)
                {
                    TrimRange r = _ranges[i];
                    string[] cells = new string[5];
                    cells[0] = (i + 1).ToString(CultureInfo.InvariantCulture);
                    cells[1] = TrimPlanner.FormatTime(r.StartSeconds);
                    cells[2] = TrimPlanner.FormatTime(r.EndSeconds);
                    cells[3] = TrimPlanner.FormatTime(r.Duration);
                    cells[4] = i < _rangeStatus.Count ? _rangeStatus[i] : "";
                    double actual = ActualCopyStart(r.StartSeconds);
                    string actualText = TrimPlanner.FormatTime(actual);
                    double back = r.StartSeconds - actual;
                    if (back > 0.001) actualText += "（早 " + back.ToString("0.###", CultureInfo.InvariantCulture) + "s）";
                    string tip = "开始 " + TrimPlanner.FormatTime(r.StartSeconds)
                        + "　结束 " + TrimPlanner.FormatTime(r.EndSeconds)
                        + "　时长 " + TrimPlanner.FormatTime(r.Duration)
                        + "\r\n无损实际起点 " + actualText
                        + "\r\n输出文件名 " + OutputNameFor(r.StartSeconds, r.EndSeconds);
                    _lvRanges.AddRow(cells, tip);
                }
                for (int i = 0; i < selected.Count; i++)
                {
                    int idx = selected[i];
                    if (idx >= 0 && idx < _lvRanges.RowCount) _lvRanges.SetSelected(idx, true);
                }
            }
            finally { _uiLoading = false; }
            UpdateTrackOverlay();
        }

        private void SetRangeStatus(int idx, string status)
        {
            if (idx < 0 || idx >= _ranges.Count) return;
            while (_rangeStatus.Count <= idx) _rangeStatus.Add("");
            _rangeStatus[idx] = status;
            if (_lvRanges != null && idx < _lvRanges.RowCount)
            {
                _lvRanges.SetCell(idx, 4, status);
            }
        }

        // ======================= 模式 / 按钮 =======================

        private void UpdateModeUi()
        {
            bool copy = _rbCopy == null || _rbCopy.Checked;
            if (_btnRun != null) _btnRun.Text = copy ? "开始无损截取" : "交接并打开重编码窗口";
            if (_lblHint != null)
            {
                _lblHint.Text = copy
                    ? "无损复制：不重新编码、保持源容器；开始回退到前关键帧（实际起点），结束按开始后时长截断；点击「开始无损截取」直接执行。"
                    : "精确重编码：帧级精确；点击「交接并打开重编码窗口」把区间交给视频重编码窗口，按当前编码配置入队（不自动开始）。";
            }
            UpdateRunButtons();
        }

        /// <summary>刷新进程槽位显示（空闲/截取中 xx%），与重编码窗体槽位展示同风格。</summary>
        private void UpdateWorkSlots()
        {
            if (_lblSlots == null) return;
            int n = _running ? _runConcurrency : _concurrency;
            if (n < 1) n = 1;
            if (n > _slotTexts.Length) n = _slotTexts.Length;
            var sb = new System.Text.StringBuilder();
            lock (_runGate)
            {
                for (int i = 0; i < n; i++)
                {
                    if (i > 0) sb.Append("\r\n");
                    sb.Append("进程 ").Append(i + 1).Append("：").Append(_slotTexts[i]);
                }
            }
            _lblSlots.Text = sb.ToString();
        }

        private int AcquireSlot()
        {
            lock (_runGate)
            {
                for (int i = 0; i < _slotTexts.Length; i++)
                    if (_slotTexts[i] == "空闲") { _slotTexts[i] = "截取中 0%"; return i; }
            }
            return -1;
        }

        private void ReleaseSlot(int slot)
        {
            if (slot < 0) return;
            lock (_runGate) { _slotTexts[slot] = "空闲"; }
            Ui(delegate { UpdateWorkSlots(); });
        }

        /// <summary>打开最近一次成功无损截取的输出文件夹并选中文件。</summary>
        private void OnOpenOutFolder()
        {
            string t = _lastOkTarget;
            if (string.IsNullOrEmpty(t) || !File.Exists(t)) return;
            try { System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + t + "\""); } catch { }
        }

        private void UpdateRunButtons()
        {
            bool idle = !_running;
            bool hasSrc = !string.IsNullOrEmpty(_sourcePath) && _duration > 0;
            if (_btnPickSource != null) _btnPickSource.Enabled = idle;
            if (_btnAddRange != null) _btnAddRange.Enabled = idle && hasSrc;
            if (_btnDelRange != null) _btnDelRange.Enabled = idle && _ranges.Count > 0 && _lvRanges.SelectedIndex >= 0;
            if (_btnClearRanges != null) _btnClearRanges.Enabled = idle && _ranges.Count > 0;
            if (_btnRun != null) _btnRun.Enabled = idle && hasSrc;
            if (_btnStop != null) _btnStop.Enabled = _running;
            if (_cmbConcurrency != null) _cmbConcurrency.Enabled = idle;
            if (_rbCopy != null) _rbCopy.Enabled = idle;
            if (_rbExact != null) _rbExact.Enabled = idle;
            if (_btnSetStart != null) _btnSetStart.Enabled = hasSrc;
            if (_btnSetEnd != null) _btnSetEnd.Enabled = hasSrc;
            if (_btnPrevFrame != null) _btnPrevFrame.Enabled = hasSrc;
            if (_btnNextFrame != null) _btnNextFrame.Enabled = hasSrc;
            for (int i = 0; i < _seekButtons.Count; i++)
                if (_seekButtons[i] != null) _seekButtons[i].Enabled = hasSrc;
            if (_btnStartMinus != null) _btnStartMinus.Enabled = hasSrc && idle;
            if (_btnStartPlus != null) _btnStartPlus.Enabled = hasSrc && idle;
            if (_btnEndMinus != null) _btnEndMinus.Enabled = hasSrc && idle;
            if (_btnEndPlus != null) _btnEndPlus.Enabled = hasSrc && idle;
            if (_cmbStep != null) _cmbStep.Enabled = idle;
        }

        private void SetProgressCaption(string text)
        {
            if (_pgTotal != null) _pgTotal.SetText(text, null);
        }

        private void SetStatus(string text, Color color)
        {
            if (_lblStatus == null) return;
            _lblStatus.ForeColor = color;
            _lblStatus.Text = text ?? "";
        }

        // ======================= 执行 =======================

        private void OnRun()
        {
            if (_running) return;
            if (string.IsNullOrEmpty(_sourcePath) || _duration <= 0)
            {
                MessageBox.Show(this, "请先选择源视频文件。", AppConfig.TrimFeatureName);
                return;
            }
            // 未添加区间时：直接用当前 开始/结束 输入框的值作为一次性区间执行（不加入区间列表）
            List<TrimRange> runRanges = new List<TrimRange>(_ranges);
            if (runRanges.Count == 0)
            {
                double st, en;
                if (!TrimPlanner.TryParseTime(_txtStart.Text, out st) || !TrimPlanner.TryParseTime(_txtEnd.Text, out en))
                {
                    MessageBox.Show(this, "开始/结束时间无效，请先设置有效的截取区间（或点「添加区间」）。", AppConfig.TrimFeatureName);
                    return;
                }
                string verr;
                if (!TrimPlanner.ValidateRange(st, en, _duration, out verr))
                {
                    MessageBox.Show(this, "截取区间无效：" + verr, AppConfig.TrimFeatureName);
                    return;
                }
                var r0 = new TrimRange();
                r0.StartSeconds = st;
                r0.EndSeconds = en;
                runRanges.Add(r0);
            }
            // 执行前重新校验全部区间
            for (int i = 0; i < runRanges.Count; i++)
            {
                string err;
                if (!TrimPlanner.ValidateRange(runRanges[i].StartSeconds, runRanges[i].EndSeconds, _duration, out err))
                {
                    MessageBox.Show(this, "第 " + (i + 1).ToString(CultureInfo.InvariantCulture) + " 个区间无效：" + err,
                        AppConfig.TrimFeatureName);
                    return;
                }
            }
            if (_rbExact != null && _rbExact.Checked)
            {
                HandoffToEncode(runRanges);
                return;
            }
            StartCopyRun(runRanges);
        }

        /// <summary>精确重编码：把区间交给视频重编码窗口（作为未开始任务入队，不自动开始）；本窗口隐藏，编码窗口关闭后回来。</summary>
        private void HandoffToEncode(List<TrimRange> ranges)
        {
            var reqs = new List<TrimRequest>();
            for (int i = 0; i < ranges.Count; i++)
            {
                var r = new TrimRequest();
                r.SourcePath = _sourcePath;
                r.StartSeconds = ranges[i].StartSeconds;
                r.EndSeconds = ranges[i].EndSeconds;
                reqs.Add(r);
            }
            try
            {
                var f = new EncodeForm(reqs);
                f.FormClosed += delegate
                {
                    if (!IsDisposed && !Disposing) Show();
                };
                Hide();
                f.Show();
                for (int i = 0; i < _ranges.Count; i++) SetRangeStatus(i, "已交接");
                AppendLogLine(Color.FromArgb(0x1F, 0x6F, 0x3F),
                    "已交接 " + reqs.Count.ToString(CultureInfo.InvariantCulture) + " 个区间到「视频重编码」窗口（未开始，请设置参数后开始编码）");
                SetStatus("已交接 " + reqs.Count.ToString(CultureInfo.InvariantCulture) + " 个区间到视频重编码窗口",
                    Color.FromArgb(0x1F, 0x6F, 0x3F));
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "打开视频重编码窗口失败：" + ex.Message, AppConfig.TrimFeatureName);
            }
        }

        private void StartCopyRun(List<TrimRange> ranges)
        {
            string ff = _ffmpeg;
            if (string.IsNullOrEmpty(ff) || !File.Exists(ff))
            {
                ff = FfmpegManager.Find();
                if (string.IsNullOrEmpty(ff))
                {
                    MessageBox.Show(this, "FFmpeg 尚未就绪，无法截取。", AppConfig.TrimFeatureName);
                    return;
                }
                _ffmpeg = ff;
            }
            string ext = "";
            try { ext = Path.GetExtension(_sourcePath); } catch { }
            if (string.IsNullOrEmpty(ext)) ext = ".mp4";
            var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var jobs = new List<TrimJob>();
            for (int i = 0; i < ranges.Count; i++)
            {
                TrimRange r = ranges[i];
                var j = new TrimJob();
                j.Index = i;
                j.Range = r;
                j.Source = _sourcePath;
                j.ActualStart = ActualCopyStart(r.StartSeconds);
                j.Target = TrimPlanner.ResolveTarget(
                    TrimPlanner.DefaultTargetPath(_sourcePath, r.StartSeconds, r.EndSeconds, ext), reserved);
                j.Progress = 0;
                jobs.Add(j);
                SetRangeStatus(i, "未开始");
            }
            _jobs = jobs;
            _jobReserved = reserved;
            _jobProgress = new List<int>();
            for (int i = 0; i < jobs.Count; i++) _jobProgress.Add(0);
            _runTotal = jobs.Count;
            _runOk = _runFail = _runStop = 0;
            _runConcurrency = _concurrency;
            _stopRequested = false;
            _lastOkTarget = null;
            _btnOpenOut.Enabled = false;
            _running = true;
            _pgTotal.Value = 0;
            SetProgressCaption("总进度：0%");
            UpdateRunButtons();
            SetStatus("正在截取 0 / " + jobs.Count.ToString(CultureInfo.InvariantCulture), Color.FromArgb(0x1F, 0x4E, 0x79));

            if (Log.IsReady) { try { Log.Close(); } catch { } }
            Log.Open();
            _ownsLog = true;
            Log.Info(string.Format(CultureInfo.InvariantCulture, "===== {0} v{1} · {2}（无损复制）开始 =====",
                AppConfig.AppName, AppConfig.AppVer, AppConfig.TrimFeatureName));
            Log.Info("日志文件：" + Log.FilePath);
            Log.Info(string.Format(CultureInfo.InvariantCulture, "源文件：{0}　区间 {1} 个　并发数 {2}",
                _sourcePath, jobs.Count, _runConcurrency));
            Log.Info("FFmpeg：" + ff);
            AppendLogLine(Color.FromArgb(0x55, 0x55, 0x55), "开始无损截取：" + jobs.Count.ToString(CultureInfo.InvariantCulture)
                + " 个区间，并发数 " + _runConcurrency.ToString(CultureInfo.InvariantCulture));

            var th = new Thread(delegate()
            {
                Exception fatal = null;
                try
                {
                    EncodeBatchRunner.Run(jobs.Count, _runConcurrency,
                        delegate { return _stopRequested; },
                        delegate(int idx) { RunCopyJob(idx); });
                }
                catch (Exception ex) { fatal = ex; }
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

        private void RunCopyJob(int idx)
        {
            TrimJob job = idx >= 0 && idx < _jobs.Count ? _jobs[idx] : null;
            if (job == null) return;
            string name = "";
            try { name = Path.GetFileName(job.Source); } catch { name = job.Source; }
            int slot = AcquireSlot();
            Ui(delegate { UpdateWorkSlots(); });
            string tag = "[" + (idx + 1).ToString(CultureInfo.InvariantCulture) + "/"
                + _runTotal.ToString(CultureInfo.InvariantCulture) + "]";
            string head = "──── " + tag + " " + name + " "
                + TrimPlanner.FormatTime(job.Range.StartSeconds) + "–" + TrimPlanner.FormatTime(job.Range.EndSeconds)
                + " ────";
            SetRangeStatusUi(job.Index, "截取中 0%");
            Ui(delegate
            {
                AppendLogLine(Color.FromArgb(0x22, 0x22, 0x22), head);
                AppendLogLine(Color.FromArgb(0x66, 0x66, 0x66),
                    "    无损复制（-c copy）· 实际起点 " + TrimPlanner.FormatTime(job.ActualStart)
                    + (job.Range.StartSeconds - job.ActualStart > 0.001
                        ? "（早 " + (job.Range.StartSeconds - job.ActualStart).ToString("0.###", CultureInfo.InvariantCulture) + "s）" : ""));
                AppendLogLine(Color.FromArgb(0x66, 0x66, 0x66), "    输出：" + job.Target);
            });
            Log.Step(head);
            Log.Info("区间：" + TrimPlanner.FormatTime(job.Range.StartSeconds) + " – " + TrimPlanner.FormatTime(job.Range.EndSeconds)
                + "　实际起点：" + TrimPlanner.FormatTime(job.ActualStart));
            Log.Info("输出：" + job.Target);

            long srcBytes = 0;
            try { var sfi = new FileInfo(job.Source); if (sfi.Exists) srcBytes = sfi.Length; } catch { }

            EncodeResult result = EncodeEngine.CopyTrim(_ffmpeg, job.Source, job.Target,
                job.Range.StartSeconds, job.Range.EndSeconds,
                delegate(string line)
                {
                    if (line == null) return;
                    Log.Ff(string.Format(CultureInfo.InvariantCulture, "{0} {1}", tag, line));
                },
                delegate(int pct)
                {
                    job.Progress = pct;
                    lock (_runGate)
                    {
                        if (_jobProgress != null && idx < _jobProgress.Count) _jobProgress[idx] = pct;
                        if (slot >= 0) _slotTexts[slot] = "截取中 " + pct.ToString(CultureInfo.InvariantCulture) + "% " + name;
                    }
                    SetRangeStatusUi(job.Index, "截取中 " + pct.ToString(CultureInfo.InvariantCulture) + "%");
                    Ui(delegate { UpdateOverallProgress(); UpdateWorkSlots(); });
                },
                delegate { return _stopRequested; },
                null);

            if (result.ExitCode == 0)
            {
                long outBytes = 0;
                try { var ofi = new FileInfo(result.OutputPath); if (ofi.Exists) outBytes = ofi.Length; } catch { }
                string tail = string.Format(CultureInfo.InvariantCulture, "完成：用时 {0:N1} 秒，{1} MB{2} → {3}",
                    result.Seconds, Math.Round(outBytes / 1048576.0, 1),
                    outBytes > 0 && srcBytes > 0 ? "（源 " + Math.Round(srcBytes / 1048576.0, 1).ToString(CultureInfo.InvariantCulture) + " MB）" : "",
                    result.OutputPath);
                Log.Ok(tail);
                lock (_runGate) { _runOk++; _lastOkTarget = result.OutputPath; }
                job.Progress = 100;
                lock (_runGate) { if (_jobProgress != null && idx < _jobProgress.Count) _jobProgress[idx] = 100; }
                SetRangeStatusUi(job.Index, "完成");
                Ui(delegate { AppendLogLine(Color.FromArgb(0x1F, 0x6F, 0x3F), tail); });
            }
            else if (result.ExitCode == EncodeEngine.StoppedExitCode)
            {
                string tail = string.Format(CultureInfo.InvariantCulture, "结果：已停止（用时 {0:N1} 秒），未完成的输出已清理", result.Seconds);
                Log.Warn(tail);
                lock (_runGate) { _runStop++; }
                SetRangeStatusUi(job.Index, "已停止");
                Ui(delegate { AppendLogLine(Color.FromArgb(0xB0, 0x50, 0x00), tail); });
            }
            else
            {
                FailureKind kind = FailureClassifier.Classify(result.Lines, result.ExitCode);
                string tail = string.Format(CultureInfo.InvariantCulture, "结果：失败（退出码 {0}，用时 {1:N1} 秒，原因：{2} / {3}）",
                    result.ExitCode, result.Seconds, FailureClassifier.Describe(kind), kind.ToString());
                Log.Err(tail);
                lock (_runGate) { _runFail++; }
                SetRangeStatusUi(job.Index, "失败");
                Ui(delegate
                {
                    AppendLogLine(Color.FromArgb(0xC0, 0x30, 0x30), tail);
                    if (!string.IsNullOrEmpty(result.Error))
                        AppendLogLine(Color.FromArgb(0xC0, 0x30, 0x30), "    " + result.Error);
                });
            }
        }

        private void SetRangeStatusUi(int rangeIndex, string status)
        {
            if (IsDisposed || Disposing) return;
            if (InvokeRequired) { Ui(delegate { SetRangeStatusUi(rangeIndex, status); }); return; }
            SetRangeStatus(rangeIndex, status);
        }

        private void UpdateOverallProgress()
        {
            int sum = 0, n = 0;
            lock (_runGate)
            {
                if (_jobProgress == null) return;
                n = _jobProgress.Count;
                for (int i = 0; i < _jobProgress.Count; i++) sum += _jobProgress[i];
            }
            if (n <= 0) return;
            int pct = Math.Min(100, Math.Max(0, sum / n));
            try { _pgTotal.Value = pct; } catch { }
            SetProgressCaption("总进度：" + pct.ToString(CultureInfo.InvariantCulture) + "%");
            int ok, fail;
            lock (_runGate) { ok = _runOk; fail = _runFail; }
            SetStatus("正在截取：完成 " + ok.ToString(CultureInfo.InvariantCulture) + " / 共 "
                + _runTotal.ToString(CultureInfo.InvariantCulture)
                + (fail > 0 ? "，失败 " + fail.ToString(CultureInfo.InvariantCulture) : ""),
                Color.FromArgb(0x1F, 0x4E, 0x79));
        }

        private void OnStop()
        {
            if (!_running) return;
            _stopRequested = true;
            _btnStop.Enabled = false;
            AppendLogLine(Color.FromArgb(0xB0, 0x50, 0x00), "用户点击停止：正在中止运行中的 FFmpeg 进程…");
            Log.Warn("用户请求停止：中止运行中的 FFmpeg 进程");
        }

        private string BuildRunHead(Exception fatal)
        {
            int ok, fail, stop, total;
            lock (_runGate)
            {
                ok = _runOk; fail = _runFail; stop = _runStop; total = _runTotal;
            }
            int pending = 0;
            if (_stopRequested) pending = Math.Max(0, total - ok - fail - stop);
            string head = _stopRequested
                ? ("已停止：成功 " + ok + " · 失败 " + fail + (pending > 0 ? " · 未处理 " + pending : ""))
                : ("处理结束：成功 " + ok + " · 失败 " + fail + (stop > 0 ? " · 停止 " + stop : ""));
            if (fatal != null) head += "（内部错误：" + fatal.Message + "）";
            return head;
        }

        private void FinishRunUi(Exception fatal, string head)
        {
            _running = false;
            _btnStop.Enabled = false;
            UpdateRunButtons();
            if (!_stopRequested && fatal == null)
            {
                lock (_runGate) { if (_jobProgress != null) for (int i = 0; i < _jobProgress.Count; i++) _jobProgress[i] = 100; }
                try { _pgTotal.Value = 100; } catch { }
                SetProgressCaption("总进度：100%");
            }
            else if (_stopRequested) SetProgressCaption("已停止");
            int ok, fail;
            lock (_runGate) { ok = _runOk; fail = _runFail; }
            if (ok > 0 && !string.IsNullOrEmpty(_lastOkTarget)) _btnOpenOut.Enabled = true;
            SetStatus(head + "（输出文件夹：" + Path.Combine(Path.GetDirectoryName(_sourcePath) ?? ".", AppConfig.TrimOutSubDir) + "）",
                _stopRequested ? Color.FromArgb(0xB0, 0x50, 0x00) : Color.FromArgb(0x1F, 0x6F, 0x3F));
            AppendLogLine(_stopRequested ? Color.FromArgb(0xB0, 0x50, 0x00) : Color.FromArgb(0x1F, 0x4E, 0x79), head);
            if (fatal != null)
            {
                MessageBox.Show(this, "执行过程发生内部错误：" + fatal.Message, AppConfig.TrimFeatureName,
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        // ======================= 日志/关闭 =======================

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
            try { SendMessage(_txtLog.Handle, 0x0115, (IntPtr)7, IntPtr.Zero); } catch { }
        }

        private void OnFormClosingHandler(object sender, FormClosingEventArgs e)
        {
            if (_running)
            {
                MessageBox.Show(this, "截取任务正在运行中，请先点击「停止」停止任务，待停止完成后再关闭窗口。", AppConfig.TrimFeatureName,
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                e.Cancel = true;
                return;
            }
            _formClosing = true;
            if (_previewDebounce != null) { try { _previewDebounce.Stop(); _previewDebounce.Dispose(); } catch { } _previewDebounce = null; }
            _mainSeq++; _startSeq++; _endSeq++;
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
                _mainSeq++; _startSeq++; _endSeq++;
                try { OutputPlanner.CleanupTempRoot(); } catch { }
                if (_monoFont != null) { _monoFont.Dispose(); _monoFont = null; }
                if (_logUiFont != null) { _logUiFont.Dispose(); _logUiFont = null; }
                if (_timeFont != null) { _timeFont.Dispose(); _timeFont = null; }
                if (_boldFont != null) { _boldFont.Dispose(); _boldFont = null; }
            }
            base.Dispose(disposing);
        }
    }
}
