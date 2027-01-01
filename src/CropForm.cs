using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;

using FormNewUI;

namespace FixVideoTimeLine
{
    /// <summary>视频裁切窗口：画面区域选区设定 + 交接到视频重编码窗口（不直接执行编码）。</summary>
    internal class CropForm : Form
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        private UiText _txtSource;
        private Button _btnPickSource;
        private Label _lblMedia;
        private Font _boldFont;
        private ToolTip _tip;
        private UiCropBox _picCrop;
        private PictureBox _picResult;
        private UiTrackBar _track;
        private Label _lblTime;
        private Label _lblHint;
        private UiText _txtX, _txtY, _txtW, _txtH;
        private UiCombo _cmbAspect;
        private Button _btnDetect, _btnReset, _btnHandoff;
        private Label _lblStatus;
        private RichTextBox _txtLog;
        private Panel _logBox;

        private string _sourcePath = "";
        private string _ffmpeg = "";
        private MediaInfo _mediaInfo;
        private double _duration;
        private int _srcW, _srcH;
        private Bitmap _frameBmp;
        private int _frameW, _frameH;
        private int _cropX, _cropY, _cropW, _cropH;
        private double _currentTime;
        private int _frameSeq, _detectSeq;
        private bool _detecting, _formClosing, _uiLoading;

        private readonly List<string> _aspectLabels = new List<string>();

        public CropForm()
        {
            Icon = AppIcon.Load();
            Text = AppConfig.CropFeatureName;
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            ClientSize = new Size(1200, 724);
            Font = new Font("Microsoft YaHei UI", 9f);
            InitializeUi();
            // 卡片式分组：子控件整体下移让出卡片内标题区（须在 UiDpi 之前，逻辑像素）
            UiTheme.SkinAllGroupsAsCards(this);
            UiDpi.Apply(this);
            // Win11 浅色外观：窗体底色 + 圆角卡片分组 + 圆角按钮/复选单选自绘 + DWM 圆角与 Mica
            UiTheme.Apply(this);
            UiTheme.MakePrimary(_btnHandoff);
            UiTheme.NormalizePanelBacks(this);
            UiTheme.SkinRecursive(this);
            LayoutRunButtons();
            FormClosing += OnFormClosingHandler;
            Load += delegate { OnFormLoad(); };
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

        private static UiText MakeText(int x, int y, int w, int h, Control parent)
        {
            var t = new UiText();
            t.Location = new Point(x, y);
            t.Size = new Size(w, h);
            parent.Controls.Add(t);
            return t;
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
            var gSrc = MakeGroup("", 8, 8, 1184, 104);
            MakeLabel("源文件：", 14, 15, 64, 26, gSrc).TextAlign = ContentAlignment.MiddleLeft;
            _txtSource = MakeText(78, 15, 964, 26, gSrc);
            _txtSource.ReadOnly = true;
            _btnPickSource = MakeButton("选择文件…", 1052, 12, 118, 32, gSrc);
            _btnPickSource.Click += delegate { OnPickSource(); };
            _lblMedia = MakeLabel("尚未选择文件", 14, 46, 1160, 44, gSrc);
            _lblMedia.ForeColor = Color.FromArgb(0x55, 0x55, 0x55);
            _tip = new ToolTip();
            _tip.AutoPopDelay = 20000;
            _tip.InitialDelay = 300;
            _tip.ShowAlways = true;

            var gCrop = MakeGroup("", 8, 116, 1184, 450);
            _picCrop = new UiCropBox();
            _picCrop.Location = new Point(14, 6);
            _picCrop.Size = new Size(560, 315);
            _picCrop.BackColor = Color.Black;
            _picCrop.SelectionChanged += delegate { OnSelectionChanged(); };
            gCrop.Controls.Add(_picCrop);

            _picResult = new PictureBox();
            _picResult.Location = new Point(610, 6);
            _picResult.Size = new Size(560, 315);
            _picResult.BorderStyle = BorderStyle.None;
            _picResult.BackColor = Color.FromArgb(0xF7, 0xF7, 0xF7);
            _picResult.SizeMode = PictureBoxSizeMode.Zoom;
            _picResult.Paint += delegate(object s, PaintEventArgs pe)
            {
                using (var pen = new Pen(Color.FromArgb(0xC8, 0xC8, 0xC8)))
                    pe.Graphics.DrawRectangle(pen, 0, 0, _picResult.Width - 1, _picResult.Height - 1);
            };
            gCrop.Controls.Add(_picResult);
            MakeLabel("原画面（拖动框选）", 14, 322, 180, 18, gCrop).ForeColor = Color.FromArgb(0x66, 0x66, 0x66);
            MakeLabel("裁切结果预览", 610, 322, 180, 18, gCrop).ForeColor = Color.FromArgb(0x66, 0x66, 0x66);

            _track = new UiTrackBar();
            _track.Location = new Point(14, 344);
            _track.Size = new Size(950, 24);
            _track.Minimum = 0;
            _track.Maximum = 1000;
            _track.ValueChanged += delegate
            {
                if (_uiLoading) return;
                _currentTime = ValueToTime(_track.Value);
                UpdateTimeLabel();
            };
            _track.DragEnded += delegate
            {
                if (_duration <= 0 || string.IsNullOrEmpty(_sourcePath)) return;
                RequestFrame(_sourcePath, _currentTime, ++_frameSeq);
            };
            gCrop.Controls.Add(_track);
            _lblTime = MakeLabel("00:00:00.000 / 00:00:00.000", 974, 344, 196, 24, gCrop);
            _lblTime.ForeColor = Color.FromArgb(0x22, 0x22, 0x22);
            _lblTime.TextAlign = ContentAlignment.MiddleLeft;

            MakeLabel("X：", 14, 379, 30, 28, gCrop).TextAlign = ContentAlignment.MiddleLeft;
            _txtX = MakeText(44, 379, 76, 28, gCrop);
            MakeLabel("Y：", 128, 379, 30, 28, gCrop).TextAlign = ContentAlignment.MiddleLeft;
            _txtY = MakeText(158, 379, 76, 28, gCrop);
            MakeLabel("宽：", 242, 379, 30, 28, gCrop).TextAlign = ContentAlignment.MiddleLeft;
            _txtW = MakeText(272, 379, 76, 28, gCrop);
            MakeLabel("高：", 356, 379, 30, 28, gCrop).TextAlign = ContentAlignment.MiddleLeft;
            _txtH = MakeText(386, 379, 76, 28, gCrop);
            UiText[] boxes = new UiText[] { _txtX, _txtY, _txtW, _txtH };
            for (int i = 0; i < boxes.Length; i++)
                boxes[i].Leave += delegate { OnNumberLeave(); };

            MakeLabel("比例：", 472, 379, 50, 28, gCrop).TextAlign = ContentAlignment.MiddleLeft;
            _cmbAspect = new UiCombo();
            _cmbAspect.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbAspect.Location = new Point(526, 379);
            _cmbAspect.Size = new Size(UiTheme.ComboWidth, 28);
            _aspectLabels.Add("原画幅");
            _aspectLabels.Add("16:9");
            _aspectLabels.Add("9:16");
            _aspectLabels.Add("4:3");
            _aspectLabels.Add("3:4");
            _aspectLabels.Add("1:1");
            _aspectLabels.Add("21:9");
            for (int i = 0; i < _aspectLabels.Count; i++) _cmbAspect.Items.Add(_aspectLabels[i]);
            _cmbAspect.SelectedIndex = 0;
            _cmbAspect.SelectedIndexChanged += delegate { OnAspectChanged(); };
            gCrop.Controls.Add(_cmbAspect);

            _btnDetect = MakeButton("自动检测黑边", 698, 378, 120, 30, gCrop);
            _btnDetect.Click += delegate { OnDetectBlackBars(); };
            _btnReset = MakeButton("重置全画面", 828, 378, 120, 30, gCrop);
            _btnReset.Click += delegate { OnResetFull(); };
            _lblHint = MakeLabel("宽高自动取偶、越界钳制；裁切决定输出分辨率（不缩放）。", 14, 414, 1156, 24, gCrop);
            _lblHint.ForeColor = Color.FromArgb(0x77, 0x77, 0x77);
            _lblHint.TextAlign = ContentAlignment.MiddleLeft;

            var gRun = MakeGroup("", 8, 574, 1184, 140);
            // 操作按钮统一风格：按钮靠右集中、主操作加粗（与重编码窗口操作条一致）
            _boldFont = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
            // 交接按钮独占一行（靠右），日志区移到按钮下方并减少高度
            _btnHandoff = MakeButton("交接并打开重编码窗口", 902, 6, 240, 34, gRun);
            _btnHandoff.Font = _boldFont;
            _btnHandoff.Click += delegate { HandoffToEncode(); };
            gRun.Resize += delegate { LayoutRunButtons(); };

            _logBox = new Panel();
            _logBox.Location = new Point(14, 48);
            _logBox.Size = new Size(1156, 84);
            _logBox.BackColor = Color.White;
            gRun.Controls.Add(_logBox);
            UiTheme.MakeInputBox(_logBox);

            _lblStatus = MakeLabel("请先选择源文件", 10, 4, 1136, 18, _logBox);
            _lblStatus.TextAlign = ContentAlignment.MiddleLeft;
            _lblStatus.ForeColor = Color.FromArgb(0x55, 0x55, 0x55);
            _lblStatus.BackColor = Color.White;
            _lblStatus.AutoEllipsis = true;

            _txtLog = new RichTextBox();
            _txtLog.Location = new Point(2, 22);
            _txtLog.Size = new Size(_logBox.Width - 4, _logBox.Height - 24);
            _txtLog.ReadOnly = true;
            _txtLog.BackColor = Color.White;
            _txtLog.BorderStyle = BorderStyle.None;
            _txtLog.Font = new Font("Microsoft YaHei UI", 9f);   // 工作日志区字体全程序统一（与重编码页一致）
            _txtLog.ScrollBars = RichTextBoxScrollBars.Vertical;
            _txtLog.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            _logBox.Controls.Add(_txtLog);
            LayoutRunButtons();

            _btnHandoff.Enabled = false;
            _btnDetect.Enabled = false;
            _btnReset.Enabled = false;
            _cmbAspect.Enabled = false;
            _track.Enabled = false;

            // 整窗拖拽打开视频文件（与其他窗体一致）：取第一个受支持的扩展名
            AllowDrop = true;
            DragEnter += delegate(object s, DragEventArgs e)
            {
                if (e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop))
                    e.Effect = DragDropEffects.Copy;
            };
            DragDrop += delegate(object s, DragEventArgs e)
            {
                if (_detecting || e.Data == null) return;
                var files = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (files == null || files.Length == 0) return;
                for (int i = 0; i < files.Length; i++)
                {
                    string ext = "";
                    try { ext = Path.GetExtension(files[i]).ToLowerInvariant(); } catch { }
                    for (int k = 0; k < AppConfig.VideoExt.Length; k++)
                    {
                        if (string.Equals(ext, AppConfig.VideoExt[k], StringComparison.OrdinalIgnoreCase))
                        {
                            LoadSource(files[i]);
                            return;
                        }
                    }
                }
            };
        }

        /// <summary>交接区主按钮靠右（按组内当前客户区宽度右对齐，右端留 14 逻辑像素边距）。</summary>
        private void LayoutRunButtons()
        {
            if (_btnHandoff == null) return;
            Control g = _btnHandoff.Parent;
            if (g == null) return;
            int right = g.ClientSize.Width - g.LogicalToDeviceUnits(14);
            _btnHandoff.Location = new Point(right - _btnHandoff.Width, _btnHandoff.Top);
        }

        private void OnFormLoad()
        {
            Log.Open();
            Log.Info("===== " + AppConfig.CropFeatureName + " v" + AppConfig.AppVer + " 打开 =====");
            _ffmpeg = FindFfmpeg();
            AppendLogLine(Color.FromArgb(0x55, 0x55, 0x55),
                string.IsNullOrEmpty(_ffmpeg) ? "未找到 FFmpeg（将在启动页/开始编码时自动下载）" : "FFmpeg：" + _ffmpeg);
            UpdateButtons();
        }

        private static string FindFfmpeg()
        {
            string a = Path.Combine(AppConfig.FfmpegDir, "ffmpeg.exe");
            string b = Path.Combine(AppConfig.Root, "ffmpeg.exe");
            if (File.Exists(a)) return a;
            if (File.Exists(b)) return b;
            return "";
        }

        private void AppendLogLine(Color c, string text)
        {
            Log.Ui(c, text);
            if (_txtLog == null || _formClosing) return;
            try
            {
                _txtLog.SelectionStart = _txtLog.TextLength;
                _txtLog.SelectionColor = c;
                _txtLog.AppendText(DateTime.Now.ToString("HH:mm:ss", Inv) + "  " + text + "\r\n");
                _txtLog.ScrollToCaret();
            }
            catch { }
        }

        private void SetStatus(string text, Color c)
        {
            if (_lblStatus == null) return;
            _lblStatus.Text = text;
            _lblStatus.ForeColor = c;
        }

        private void UpdateTimeLabel()
        {
            if (_lblTime != null)
                _lblTime.Text = TrimPlanner.FormatTime(_currentTime) + " / " + TrimPlanner.FormatTime(_duration);
        }

        private double ValueToTime(int value)
        {
            return _duration > 0 ? _duration * value / 1000.0 : 0;
        }

        private int TimeToValue(double t)
        {
            if (_duration <= 0) return 0;
            int v = (int)Math.Round(t / _duration * 1000.0);
            if (v < 0) v = 0;
            if (v > 1000) v = 1000;
            return v;
        }

        private void UpdateButtons()
        {
            bool hasSrc = !string.IsNullOrEmpty(_sourcePath) && _srcW > 0 && _srcH > 0;
            bool enabled = hasSrc && !_detecting;
            _btnDetect.Enabled = enabled;
            _btnReset.Enabled = enabled;
            _cmbAspect.Enabled = enabled;
            _track.Enabled = hasSrc;
            bool cropActive = hasSrc && !CropPlanner.IsFullFrame(_srcW, _srcH, _cropX, _cropY, _cropW, _cropH);
            _btnHandoff.Enabled = cropActive && !_detecting;
            if (!hasSrc) SetStatus("请先选择源文件", Color.FromArgb(0x55, 0x55, 0x55));
            else if (_detecting) SetStatus("正在检测黑边…", Color.FromArgb(0xB0, 0x50, 0x00));
            else if (!cropActive) SetStatus("当前为全画面（未修改裁切区域），请调整选区后再交接", Color.FromArgb(0xB0, 0x50, 0x00));
            else SetStatus("裁切区域：" + _cropW.ToString(Inv) + "×" + _cropH.ToString(Inv)
                + " @ (" + _cropX.ToString(Inv) + "," + _cropY.ToString(Inv) + ")", Color.FromArgb(0x1F, 0x6F, 0x3F));
        }

        private void OnPickSource()
        {
            if (_detecting) return;
            using (var dlg = new OpenFileDialog())
            {
                dlg.Title = "选择要裁切的视频文件";
                dlg.CheckFileExists = true;
                var exts = new List<string>();
                for (int i = 0; i < AppConfig.VideoExt.Length; i++) exts.Add("*" + AppConfig.VideoExt[i]);
                dlg.Filter = "所有支持的视频|" + string.Join(";", exts.ToArray()) + "|所有文件|*.*";
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                LoadSource(dlg.FileName);
            }
        }

        private void LoadSource(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
            _frameSeq++;
            _detectSeq++;
            _detecting = false;
            ClearFrame();
            _sourcePath = path;
            _txtSource.Text = path;
            _lblMedia.Text = "正在读取媒体信息…";
            if (_tip != null) _tip.SetToolTip(_lblMedia, "");
            _mediaInfo = null;
            _duration = 0;
            _srcW = 0; _srcH = 0;
            _cropX = 0; _cropY = 0; _cropW = 0; _cropH = 0;
            _cmbAspect.SelectedIndex = 0;
            _uiLoading = true;
            try { _track.Value = 0; }
            finally { _uiLoading = false; }
            _currentTime = 0;
            UpdateTimeLabel();
            UpdateButtons();

            string ff = _ffmpeg;
            int seq = ++_frameSeq;
            var th = new Thread(delegate()
            {
                MediaInfo info = null;
                try
                {
                    if (!string.IsNullOrEmpty(ff) && File.Exists(ff))
                        info = MediaProbe.Probe(ff, path);
                    else
                    {
                        long len = new FileInfo(path).Length;
                        info = new MediaInfo();
                        info.Probed = true;
                        info.SizeBytes = len;
                    }
                }
                catch { info = null; }
                Ui(delegate { OnSourceProbed(seq, info); });
            });
            th.IsBackground = true;
            th.Start();
        }

        private void OnSourceProbed(int seq, MediaInfo info)
        {
            if (seq != _frameSeq || _formClosing) return;
            if (info == null || !info.Probed)
            {
                _lblMedia.Text = "无法读取媒体信息：" + (info != null ? info.ProbeError : "未知错误");
                if (_tip != null) _tip.SetToolTip(_lblMedia, "");
                _lblMedia.ForeColor = Color.FromArgb(0xC0, 0x30, 0x30);
                AppendLogLine(Color.FromArgb(0xC0, 0x30, 0x30), "无法读取媒体信息，未载入裁切区域");
                UpdateButtons();
                return;
            }
            _mediaInfo = info;
            _duration = info.DurationSeconds;
            _srcW = info.Width;
            _srcH = info.Height;
            _cropX = 0; _cropY = 0; _cropW = _srcW; _cropH = _srcH;
            _uiLoading = true;
            try { _cmbAspect.SelectedIndex = 0; }
            finally { _uiLoading = false; }
            _picCrop.Aspect = 0;
            _lblMedia.Text = BuildMediaSummary(info);
            _lblMedia.ForeColor = Color.FromArgb(0x55, 0x55, 0x55);
            if (_tip != null) _tip.SetToolTip(_lblMedia, info.Describe());
            UpdateTimeLabel();
            _picCrop.SetSourceSize(_srcW, _srcH);
            SetSelection(_cropX, _cropY, _cropW, _cropH, false);
            UpdateButtons();
            if (_srcW > 0 && _srcH > 0)
                RequestFrame(_sourcePath, 0, ++_frameSeq);
        }

        /// <summary>源文件信息两行摘要（容器 + 时长/大小/码率/视频）：完整多行信息更长，超出标签高度会被截断；
        /// 完整明细在悬停提示中给出。</summary>
        private static string BuildMediaSummary(MediaInfo info)
        {
            string fmt = string.IsNullOrEmpty(info.FormatName) ? "未知" : info.FormatName;
            if (!string.IsNullOrEmpty(info.FormatLongName) && !string.Equals(info.FormatLongName, info.FormatName, StringComparison.OrdinalIgnoreCase))
                fmt = info.FormatLongName + "（" + fmt + "）";
            string line2 = string.Format(Inv,
                "时长：{0:hh\\:mm\\:ss\\.fff}　大小：{1:N1} MB　总码率：{2}　视频：{3} · {4}×{5} · {6:0.###} fps",
                TimeSpan.FromSeconds(Math.Max(0, info.DurationSeconds)), info.SizeBytes / 1048576.0,
                MediaInfo.FormatBitrate(info.BitRate),
                string.IsNullOrEmpty(info.VideoCodec) ? "无" : info.VideoCodec,
                info.Width, info.Height, info.Fps);
            return "容器格式：" + fmt + "\r\n" + line2;
        }

        private void ClearFrame()
        {
            if (_frameBmp != null) { try { _frameBmp.Dispose(); } catch { } _frameBmp = null; }
            _frameW = 0; _frameH = 0;
            _picCrop.Frame = null;
            SetResultImage(null);
        }

        private void SetResultImage(Image img)
        {
            Image old = _picResult.Image;
            _picResult.Image = img;
            if (old != null) { try { old.Dispose(); } catch { } }
        }

        /// <summary>后台抽一帧原分辨率 JPEG 到内存（stdout 管道，不写硬盘）。</summary>
        private void RequestFrame(string src, double t, int seq)
        {
            string ff = _ffmpeg;
            if (string.IsNullOrEmpty(ff) || !File.Exists(ff)) return;
            var args = new List<string>();
            args.Add("-hide_banner"); args.Add("-nostdin"); args.Add("-loglevel"); args.Add("error");
            args.Add("-y");
            args.Add("-ss"); args.Add(TrimPlanner.SecondsArg(t));
            args.Add("-i"); args.Add(src);
            args.Add("-frames:v"); args.Add("1");
            args.Add("-f"); args.Add("image2pipe"); args.Add("-c:v"); args.Add("mjpeg"); args.Add("-");
            var th = new Thread(delegate()
            {
                byte[] bytes = CaptureFrameToMemory(ff, args, 20000);
                Ui(delegate
                {
                    if (_formClosing || seq != _frameSeq || bytes == null || bytes.Length == 0) return;
                    try
                    {
                        // 先复制为不依赖 MemoryStream 的独立位图：new Bitmap(Stream) 在流释放后会失效，
                        // 后续重绘/裁剪会抛「GDI+ 中发生一般性错误」
                        Bitmap bmp;
                        using (var ms = new MemoryStream(bytes))
                        using (var tmp = new Bitmap(ms))
                        {
                            bmp = new Bitmap(tmp);
                        }
                        if (_frameBmp != null) { try { _frameBmp.Dispose(); } catch { } }
                        _frameBmp = bmp;
                        _frameW = bmp.Width; _frameH = bmp.Height;
                        if (_srcW <= 0 || _srcH <= 0) { _srcW = _frameW; _srcH = _frameH; }
                        _picCrop.Frame = _frameBmp;
                        RefreshResultPreview();
                        UpdateButtons();
                    }
                    catch { }
                });
            });
            th.IsBackground = true;
            th.Start();
        }

        private static byte[] CaptureFrameToMemory(string ffmpegExe, List<string> args, int timeoutMs)
        {
            var psi = new System.Diagnostics.ProcessStartInfo();
            psi.FileName = ffmpegExe;
            psi.Arguments = FixEngine.ArgString(args);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            var outMs = new MemoryStream();
            var gate = new object();
            using (var p = new System.Diagnostics.Process())
            {
                p.StartInfo = psi;
                p.ErrorDataReceived += delegate(object s, System.Diagnostics.DataReceivedEventArgs e) { };
                try
                {
                    p.Start();
                    p.BeginErrorReadLine();
                    Thread reader = new Thread(delegate()
                    {
                        try
                        {
                            byte[] buf = new byte[16384];
                            Stream st = p.StandardOutput.BaseStream;
                            int n;
                            while ((n = st.Read(buf, 0, buf.Length)) > 0) { lock (gate) { outMs.Write(buf, 0, n); } }
                        }
                        catch { }
                    });
                    reader.IsBackground = true;
                    reader.Start();
                    bool exited = p.WaitForExit(timeoutMs);
                    if (!exited) { try { p.Kill(); } catch { } }
                    try { reader.Join(3000); } catch { }
                    int exit = -1;
                    if (exited) { try { exit = p.ExitCode; } catch { exit = -1; } }
                    lock (gate) { return exit == 0 && outMs.Length > 0 ? outMs.ToArray() : null; }
                }
                catch { return null; }
            }
        }

        private void SetSelection(int x, int y, int w, int h, bool syncBoxes)
        {
            if (_srcW > 0 && _srcH > 0)
                CropPlanner.NormalizeCrop(_srcW, _srcH, x, y, w, h, out _cropX, out _cropY, out _cropW, out _cropH);
            else { _cropX = x; _cropY = y; _cropW = w; _cropH = h; }
            _picCrop.SetSelection(_cropX, _cropY, _cropW, _cropH);
            if (syncBoxes)
            {
                _uiLoading = true;
                try
                {
                    _txtX.Text = _cropX.ToString(Inv);
                    _txtY.Text = _cropY.ToString(Inv);
                    _txtW.Text = _cropW.ToString(Inv);
                    _txtH.Text = _cropH.ToString(Inv);
                }
                finally { _uiLoading = false; }
            }
            RefreshResultPreview();
            UpdateButtons();
        }

        /// <summary>选区控件拖动后回调：同步数值框与右侧裁切结果预览。</summary>
        private void OnSelectionChanged()
        {
            SetSelection(_picCrop.SelX, _picCrop.SelY, _picCrop.SelW, _picCrop.SelH, true);
        }

        private void RefreshResultPreview()
        {
            if (_frameBmp == null || _cropW <= 0 || _cropH <= 0) { SetResultImage(null); return; }
            int x = _cropX, y = _cropY, w = _cropW, h = _cropH;
            if (x < 0) x = 0; if (y < 0) y = 0;
            if (x + w > _frameBmp.Width) x = _frameBmp.Width - w;
            if (y + h > _frameBmp.Height) y = _frameBmp.Height - h;
            if (x < 0) x = 0; if (y < 0) y = 0;
            if (w <= 0 || h <= 0 || x + w > _frameBmp.Width || y + h > _frameBmp.Height) { SetResultImage(null); return; }
            try
            {
                Bitmap cropped = _frameBmp.Clone(new Rectangle(x, y, w, h), PixelFormat.Format32bppArgb);
                SetResultImage(cropped);
            }
            catch { SetResultImage(null); }
        }

        private void OnNumberLeave()
        {
            if (_uiLoading || _srcW <= 0 || _srcH <= 0) return;
            int x, y, w, h;
            if (!int.TryParse(_txtX.Text.Trim(), NumberStyles.Integer, Inv, out x)
                || !int.TryParse(_txtY.Text.Trim(), NumberStyles.Integer, Inv, out y)
                || !int.TryParse(_txtW.Text.Trim(), NumberStyles.Integer, Inv, out w)
                || !int.TryParse(_txtH.Text.Trim(), NumberStyles.Integer, Inv, out h))
            {
                SetSelection(_cropX, _cropY, _cropW, _cropH, true);
                SetStatus("坐标 / 宽高必须为整数", Color.FromArgb(0xC0, 0x30, 0x30));
                return;
            }
            double aspect = CropPlanner.AspectOfIndex(_cmbAspect.SelectedIndex);
            if (aspect > 0)
            {
                bool wChanged = w != _cropW;
                bool hChanged = h != _cropH;
                if (wChanged || hChanged)
                {
                    // 改高时以高为基准联动宽；改宽或宽高同时改时以宽为基准联动高
                    bool byHeight = hChanged && !wChanged;
                    CropPlanner.ConstrainAspect(_srcW, _srcH, aspect, x, y, w, h, byHeight,
                        out x, out y, out w, out h);
                }
                else
                {
                    // 只改位置：保持锁定尺寸，仅钳制位置
                    w = _cropW; h = _cropH;
                    CropPlanner.NormalizeCrop(_srcW, _srcH, x, y, w, h, out x, out y, out w, out h);
                }
            }
            SetSelection(x, y, w, h, true);
        }

        private void OnAspectChanged()
        {
            if (_uiLoading || _srcW <= 0 || _srcH <= 0) return;
            double aspect = CropPlanner.AspectOfIndex(_cmbAspect.SelectedIndex);
            if (aspect <= 0)
            {
                // 切回「原画幅」：仅解除比例锁定，不改动当前选区
                _picCrop.Aspect = 0;
                return;
            }
            _picCrop.Aspect = aspect;
            int ox, oy, ow, oh;
            CropPlanner.FitAspect(_srcW, _srcH,
                _cropX + _cropW / 2.0, _cropY + _cropH / 2.0, aspect, out ox, out oy, out ow, out oh);
            SetSelection(ox, oy, ow, oh, true);
        }

        private void OnResetFull()
        {
            if (_srcW <= 0 || _srcH <= 0) return;
            _uiLoading = true;
            try { _cmbAspect.SelectedIndex = 0; }
            finally { _uiLoading = false; }
            _picCrop.Aspect = 0;
            SetSelection(0, 0, _srcW, _srcH, true);
        }

        private void OnDetectBlackBars()
        {
            if (_detecting || string.IsNullOrEmpty(_sourcePath) || _srcW <= 0 || _srcH <= 0) return;
            string ff = _ffmpeg;
            if (string.IsNullOrEmpty(ff) || !File.Exists(ff))
            {
                MessageBox.Show(this, "FFmpeg 尚未就绪，无法检测黑边。", AppConfig.CropFeatureName);
                return;
            }
            _detecting = true;
            int seq = ++_detectSeq;
            UpdateButtons();
            string srcPath = _sourcePath;
            int srcW = _srcW, srcH = _srcH;
            var th = new Thread(delegate()
            {
                string stderr = DetectBlackBarsText(ff, srcPath, out seq);
                Ui(delegate
                {
                    if (_formClosing || seq != _detectSeq) return;
                    _detecting = false;
                    int w, h, x, y;
                    bool ok = CropPlanner.TryParseCropDetect(stderr, out w, out h, out x, out y);
                    if (!ok || CropPlanner.IsFullFrame(srcW, srcH, x, y, w, h))
                    {
                        AppendLogLine(Color.FromArgb(0xB0, 0x50, 0x00), "未检测到黑边，保持当前选区");
                        SetStatus("未检测到黑边，保持当前选区", Color.FromArgb(0xB0, 0x50, 0x00));
                        UpdateButtons();
                        return;
                    }
                    int ox, oy, ow, oh;
                    CropPlanner.NormalizeCrop(srcW, srcH, x, y, w, h, out ox, out oy, out ow, out oh);
                    if (CropPlanner.IsFullFrame(srcW, srcH, ox, oy, ow, oh))
                    {
                        AppendLogLine(Color.FromArgb(0xB0, 0x50, 0x00), "未检测到黑边，保持当前选区");
                        SetStatus("未检测到黑边，保持当前选区", Color.FromArgb(0xB0, 0x50, 0x00));
                        UpdateButtons();
                        return;
                    }
                    _uiLoading = true;
                    try { _cmbAspect.SelectedIndex = 0; }
                    finally { _uiLoading = false; }
                    _picCrop.Aspect = 0;
                    SetSelection(ox, oy, ow, oh, true);
                    AppendLogLine(Color.FromArgb(0x1F, 0x6F, 0x3F),
                        "自动检测黑边：" + ow.ToString(Inv) + "×" + oh.ToString(Inv)
                        + " @ (" + ox.ToString(Inv) + "," + oy.ToString(Inv) + ")");
                    UpdateButtons();
                });
            });
            th.IsBackground = true;
            th.Start();
        }

        /// <summary>运行前 30 秒 cropdetect（默认 info 级别，stderr 异步读取）；返回 stderr 文本。</summary>
        private string DetectBlackBarsText(string ffmpegExe, string src, out int seqOut)
        {
            seqOut = _detectSeq;
            var psi = new System.Diagnostics.ProcessStartInfo();
            psi.FileName = ffmpegExe;
            var a = new List<string>();
            a.Add("-hide_banner"); a.Add("-nostdin");
            a.Add("-t"); a.Add("30");
            a.Add("-i"); a.Add(src);
            a.Add("-vf"); a.Add("cropdetect=24:2:0");
            a.Add("-f"); a.Add("null"); a.Add("-");
            psi.Arguments = FixEngine.ArgString(a);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardErrorEncoding = Encoding.UTF8;
            var errBuf = new StringBuilder();
            var gate = new object();
            using (var p = new System.Diagnostics.Process())
            {
                p.StartInfo = psi;
                p.OutputDataReceived += delegate(object s, System.Diagnostics.DataReceivedEventArgs e) { };
                p.ErrorDataReceived += delegate(object s, System.Diagnostics.DataReceivedEventArgs e)
                {
                    if (e.Data == null) return;
                    lock (gate) { errBuf.Append(e.Data).Append('\n'); }
                };
                try
                {
                    p.Start();
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    bool exited = p.WaitForExit(120000);
                    if (!exited)
                    {
                        try { p.Kill(); } catch { }
                        try { p.WaitForExit(3000); } catch { }
                    }
                    try { p.WaitForExit(); } catch { }
                    lock (gate) { return errBuf.ToString(); }
                }
                catch { return ""; }
            }
        }

        private void HandoffToEncode()
        {
            if (_detecting) return;
            if (string.IsNullOrEmpty(_sourcePath) || _srcW <= 0 || _srcH <= 0)
            {
                MessageBox.Show(this, "请先选择源文件。", AppConfig.CropFeatureName);
                return;
            }
            if (CropPlanner.IsFullFrame(_srcW, _srcH, _cropX, _cropY, _cropW, _cropH))
            {
                MessageBox.Show(this, "当前为全画面（未修改裁切区域），请先调整选区。", AppConfig.CropFeatureName);
                return;
            }
            var reqs = new List<CropRequest>();
            var r = new CropRequest();
            r.SourcePath = _sourcePath;
            r.X = _cropX; r.Y = _cropY; r.W = _cropW; r.H = _cropH;
            reqs.Add(r);
            try
            {
                var f = new EncodeForm(reqs);
                f.FormClosed += delegate
                {
                    if (!IsDisposed && !Disposing) Show();
                };
                Hide();
                f.Show();
                AppendLogLine(Color.FromArgb(0x1F, 0x6F, 0x3F),
                    "已交接 1 个裁切区域到「视频重编码」窗口（未开始，请设置参数后点「开始编码」）");
                SetStatus("已交接 1 个裁切区域到视频重编码窗口", Color.FromArgb(0x1F, 0x6F, 0x3F));
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "打开视频重编码窗口失败：" + ex.Message, AppConfig.CropFeatureName);
            }
        }

        private void Ui(Action act)
        {
            try { if (!IsDisposed && !Disposing) BeginInvoke(act); }
            catch { }
        }

        private void OnFormClosingHandler(object sender, FormClosingEventArgs e)
        {
            _formClosing = true;
            _frameSeq++;
            _detectSeq++;
            ClearFrame();
            try { Log.Close(); } catch { }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _formClosing = true;
                _frameSeq++;
                _detectSeq++;
                if (_frameBmp != null) { try { _frameBmp.Dispose(); } catch { } _frameBmp = null; }
                if (_boldFont != null) { _boldFont.Dispose(); _boldFont = null; }
            }
            base.Dispose(disposing);
        }
    }
}
