using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace FixVideoTimeLine
{
    /// <summary>视频裁切窗口：画面区域选区设定 + 交接到视频重编码窗口（不直接执行编码）。</summary>
    internal class CropForm : Form
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        private TextBox _txtSource;
        private Button _btnPickSource;
        private Label _lblMedia;
        private Font _boldFont;
        private ToolTip _tip;
        private CropSelectBox _picCrop;
        private PictureBox _picResult;
        private TrimTrackBar _track;
        private Label _lblTime;
        private Label _lblHint;
        private TextBox _txtX, _txtY, _txtW, _txtH;
        private ComboBox _cmbAspect;
        private Button _btnDetect, _btnReset, _btnHandoff;
        private Label _lblStatus;
        private RichTextBox _txtLog;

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
            ClientSize = new Size(1200, 750);
            BackColor = Color.FromArgb(0xF7, 0xF7, 0xF7);
            Font = new Font("Microsoft YaHei UI", 9f);
            InitializeUi();
            DpiScaling.Apply(this);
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

        private static TextBox MakeText(int x, int y, int w, int h, Control parent)
        {
            var t = new TextBox();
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
            var gSrc = MakeGroup("源文件", 8, 8, 1184, 108);
            MakeLabel("源文件：", 14, 24, 64, 24, gSrc);
            _txtSource = MakeText(78, 20, 964, 26, gSrc);
            _txtSource.ReadOnly = true;
            _btnPickSource = MakeButton("选择文件…", 1052, 18, 118, 32, gSrc);
            _btnPickSource.Click += delegate { OnPickSource(); };
            _lblMedia = MakeLabel("尚未选择文件", 14, 48, 1160, 40, gSrc);
            _lblMedia.ForeColor = Color.FromArgb(0x55, 0x55, 0x55);
            _tip = new ToolTip();
            _tip.AutoPopDelay = 20000;
            _tip.InitialDelay = 300;
            _tip.ShowAlways = true;

            var gCrop = MakeGroup("裁切区域", 8, 120, 1184, 462);
            _picCrop = new CropSelectBox();
            _picCrop.Location = new Point(14, 24);
            _picCrop.Size = new Size(560, 315);
            _picCrop.BackColor = Color.Black;
            _picCrop.SelectionChanged += delegate { OnSelectionChanged(); };
            gCrop.Controls.Add(_picCrop);

            _picResult = new PictureBox();
            _picResult.Location = new Point(610, 24);
            _picResult.Size = new Size(560, 315);
            _picResult.BorderStyle = BorderStyle.None;
            _picResult.BackColor = Color.FromArgb(0xF0, 0xF0, 0xF0);
            _picResult.SizeMode = PictureBoxSizeMode.Zoom;
            _picResult.Paint += delegate(object s, PaintEventArgs pe)
            {
                using (var pen = new Pen(Color.FromArgb(0xC8, 0xC8, 0xC8)))
                    pe.Graphics.DrawRectangle(pen, 0, 0, _picResult.Width - 1, _picResult.Height - 1);
            };
            gCrop.Controls.Add(_picResult);
            MakeLabel("原画面（拖动框选）", 14, 340, 180, 18, gCrop).ForeColor = Color.FromArgb(0x66, 0x66, 0x66);
            MakeLabel("裁切结果预览", 610, 340, 180, 18, gCrop).ForeColor = Color.FromArgb(0x66, 0x66, 0x66);

            _track = new TrimTrackBar();
            _track.Location = new Point(14, 362);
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
            _lblTime = MakeLabel("00:00:00.000 / 00:00:00.000", 974, 362, 196, 24, gCrop);
            _lblTime.ForeColor = Color.FromArgb(0x22, 0x22, 0x22);
            _lblTime.TextAlign = ContentAlignment.MiddleLeft;

            MakeLabel("X：", 14, 396, 30, 30, gCrop).TextAlign = ContentAlignment.MiddleLeft;
            _txtX = MakeText(44, 396, 76, 28, gCrop);
            MakeLabel("Y：", 128, 396, 30, 30, gCrop).TextAlign = ContentAlignment.MiddleLeft;
            _txtY = MakeText(158, 396, 76, 28, gCrop);
            MakeLabel("宽：", 242, 396, 30, 30, gCrop).TextAlign = ContentAlignment.MiddleLeft;
            _txtW = MakeText(272, 396, 76, 28, gCrop);
            MakeLabel("高：", 356, 396, 30, 30, gCrop).TextAlign = ContentAlignment.MiddleLeft;
            _txtH = MakeText(386, 396, 76, 28, gCrop);
            TextBox[] boxes = new TextBox[] { _txtX, _txtY, _txtW, _txtH };
            for (int i = 0; i < boxes.Length; i++)
                boxes[i].Leave += delegate { OnNumberLeave(); };

            MakeLabel("比例：", 472, 396, 40, 30, gCrop).TextAlign = ContentAlignment.MiddleLeft;
            _cmbAspect = new ComboBox();
            _cmbAspect.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbAspect.Location = new Point(512, 396);
            _cmbAspect.Size = new Size(110, 28);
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

            _btnDetect = MakeButton("自动检测黑边", 632, 396, 136, 30, gCrop);
            _btnDetect.Click += delegate { OnDetectBlackBars(); };
            _btnReset = MakeButton("重置全画面", 778, 396, 110, 30, gCrop);
            _btnReset.Click += delegate { OnResetFull(); };
            _lblHint = MakeLabel("宽高自动取偶、越界钳制；裁切决定输出分辨率（不缩放）。", 14, 432, 1156, 24, gCrop);
            _lblHint.ForeColor = Color.FromArgb(0x77, 0x77, 0x77);
            _lblHint.TextAlign = ContentAlignment.MiddleLeft;

            var gRun = MakeGroup("交接", 8, 586, 1184, 156);
            // 操作按钮统一风格：按钮靠右集中、主操作加粗（与重编码窗口操作条一致）
            _boldFont = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
            _btnHandoff = MakeButton("交接并打开重编码窗口", 14, 20, 240, 34, gRun);
            _btnHandoff.Font = _boldFont;
            _btnHandoff.Click += delegate { HandoffToEncode(); };
            gRun.Resize += delegate { LayoutRunButtons(); };
            _lblStatus = MakeLabel("请先选择源文件", 14, 24, 900, 28, gRun);
            _lblStatus.ForeColor = Color.FromArgb(0x55, 0x55, 0x55);
            _txtLog = new RichTextBox();
            _txtLog.Location = new Point(14, 64);
            _txtLog.Size = new Size(1156, 80);
            _txtLog.ReadOnly = true;
            _txtLog.BorderStyle = BorderStyle.FixedSingle;
            _txtLog.BackColor = Color.White;
            _txtLog.Font = new Font("Microsoft YaHei UI", 8.5f);
            _txtLog.ScrollBars = RichTextBoxScrollBars.Vertical;
            gRun.Controls.Add(_txtLog);
            LayoutRunButtons();

            _btnHandoff.Enabled = false;
            _btnDetect.Enabled = false;
            _btnReset.Enabled = false;
            _cmbAspect.Enabled = false;
            _track.Enabled = false;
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

    /// <summary>原画面选区控件：Zoom 显示源帧、半透明遮罩、裁切框与 8 手柄；鼠标拖拽框选/移动/缩放。</summary>
    internal class CropSelectBox : Control
    {
        private Bitmap _frame;
        private int _srcW, _srcH;
        private int _sx, _sy, _sw, _sh;
        private double _aspect;
        private bool _dragging;
        private int _dragMode;   // 0=新框 1=移动 2=缩放
        private int _dragCorner; // bit0=1 锚点在左, bit1=1 锚点在上（ResizeWithAspect 用）
        private int _dragEdge;   // 0=角 1=上 2=右 3=下 4=左
        private int _downX, _downY;
        private int _startX, _startY, _startW, _startH;

        public event Action SelectionChanged;

        public CropSelectBox()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint
                | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        public Bitmap Frame
        {
            get { return _frame; }
            set { _frame = value; Invalidate(); }
        }

        public double Aspect { get { return _aspect; } set { _aspect = value; Invalidate(); } }
        public int SelX { get { return _sx; } }
        public int SelY { get { return _sy; } }
        public int SelW { get { return _sw; } }
        public int SelH { get { return _sh; } }

        public void SetSourceSize(int w, int h) { _srcW = w; _srcH = h; Invalidate(); }

        public void SetSelection(int x, int y, int w, int h)
        {
            _sx = x; _sy = y; _sw = w; _sh = h;
            Invalidate();
        }

        private Rectangle Disp
        {
            get
            {
                int iw = _frame != null ? _frame.Width : _srcW;
                int ih = _frame != null ? _frame.Height : _srcH;
                return CropPlanner.ImageDisplayRect(iw, ih, Width, Height);
            }
        }

        private int[] HandlePoints(Rectangle sel)
        {
            int[] p = new int[16];
            int x1 = sel.X, y1 = sel.Y, x2 = sel.Right, y2 = sel.Bottom;
            int mx = (x1 + x2) / 2, my = (y1 + y2) / 2;
            p[0] = x1; p[1] = y1; p[2] = mx; p[3] = y1;
            p[4] = x2; p[5] = y1; p[6] = x2; p[7] = my;
            p[8] = x2; p[9] = y2; p[10] = mx; p[11] = y2;
            p[12] = x1; p[13] = y2; p[14] = x1; p[15] = my;
            return p;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            Rectangle d = Disp;
            if (_frame != null) g.DrawImage(_frame, d);
            if (d.Width <= 0 || d.Height <= 0) return;
            int iw = _frame != null ? _frame.Width : _srcW;
            int ih = _frame != null ? _frame.Height : _srcH;
            int cx, cy, cx2, cy2;
            CropPlanner.ImageToControl(_sx, _sy, d, iw, ih, out cx, out cy);
            CropPlanner.ImageToControl(_sx + _sw, _sy + _sh, d, iw, ih, out cx2, out cy2);
            Rectangle sel = new Rectangle(cx, cy, Math.Max(1, cx2 - cx), Math.Max(1, cy2 - cy));
            using (var mask = new SolidBrush(Color.FromArgb(140, 0, 0, 0)))
            {
                g.FillRectangle(mask, d.X, d.Y, d.Width, Math.Max(0, sel.Top - d.Top));
                g.FillRectangle(mask, d.X, sel.Bottom, d.Width, Math.Max(0, d.Bottom - sel.Bottom));
                g.FillRectangle(mask, d.X, sel.Top, Math.Max(0, sel.Left - d.Left), sel.Height);
                g.FillRectangle(mask, sel.Right, sel.Top, Math.Max(0, d.Right - sel.Right), sel.Height);
            }
            using (var pen = new Pen(Color.FromArgb(0x40, 0xC0, 0xFF), DpiScaling.Sf(this, 2.0)))
                g.DrawRectangle(pen, sel);
            int[] hp = HandlePoints(sel);
            int hs = DpiScaling.S(this, 6);
            int hoff = hs / 2;
            for (int i = 0; i < hp.Length; i += 2)
            {
                using (var fill = new SolidBrush(Color.White))
                using (var border = new Pen(Color.FromArgb(0x1F, 0x6E, 0x9E)))
                {
                    g.FillRectangle(fill, hp[i] - hoff, hp[i + 1] - hoff, hs, hs);
                    g.DrawRectangle(border, hp[i] - hoff, hp[i + 1] - hoff, hs, hs);
                }
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left || _srcW <= 0 || _srcH <= 0) return;
            Rectangle d = Disp;
            if (d.Width <= 0 || d.Height <= 0) return;
            int iw = _frame != null ? _frame.Width : _srcW;
            int ih = _frame != null ? _frame.Height : _srcH;
            int cx, cy, cx2, cy2;
            CropPlanner.ImageToControl(_sx, _sy, d, iw, ih, out cx, out cy);
            CropPlanner.ImageToControl(_sx + _sw, _sy + _sh, d, iw, ih, out cx2, out cy2);
            Rectangle sel = new Rectangle(cx, cy, Math.Max(1, cx2 - cx), Math.Max(1, cy2 - cy));
            int[] hp = HandlePoints(sel);
            int hit = -1;
            for (int i = 0; i < hp.Length; i += 2)
            {
                if (Math.Abs(e.X - hp[i]) <= DpiScaling.S(this, 7)
                    && Math.Abs(e.Y - hp[i + 1]) <= DpiScaling.S(this, 7)) { hit = i / 2; break; }
            }
            _downX = e.X; _downY = e.Y;
            _startX = _sx; _startY = _sy; _startW = _sw; _startH = _sh;
            _dragEdge = 0;
            if (hit >= 0)
            {
                _dragMode = 2;
                // 角命中 0/2/4/6 对应锚点 0/1/3/2；边中点命中 1/3/5/7 按相邻角锚点处理
                if (hit == 0) _dragCorner = 0;
                else if (hit == 1) { _dragCorner = 1; _dragEdge = 1; }
                else if (hit == 2) _dragCorner = 1;
                else if (hit == 3) { _dragCorner = 1; _dragEdge = 2; }
                else if (hit == 4) _dragCorner = 3;
                else if (hit == 5) { _dragCorner = 2; _dragEdge = 3; }
                else if (hit == 6) _dragCorner = 2;
                else if (hit == 7) { _dragCorner = 2; _dragEdge = 4; }
            }
            else if (sel.Contains(e.X, e.Y)) _dragMode = 1;
            else
            {
                _dragMode = 0;
                int ix, iy;
                CropPlanner.ControlToImage(e.X, e.Y, d, iw, ih, out ix, out iy);
                _startX = ix; _startY = iy; _startW = 0; _startH = 0;
                if (_aspect > 0)
                {
                    int sx2, sy2, sw2, sh2;
                    CropPlanner.ConstrainAspect(_srcW, _srcH, _aspect, ix, iy, 2, 2, false,
                        out sx2, out sy2, out sw2, out sh2);
                    SetSelection(sx2, sy2, sw2, sh2);
                }
                else SetSelection(ix, iy, 2, 2);
            }
            _dragging = true;
            Capture = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!_dragging || _srcW <= 0 || _srcH <= 0) return;
            Rectangle d = Disp;
            int iw = _frame != null ? _frame.Width : _srcW;
            int ih = _frame != null ? _frame.Height : _srcH;
            int mx, my;
            CropPlanner.ControlToImage(e.X, e.Y, d, iw, ih, out mx, out my);
            int ox, oy, ow, oh;
            if (_dragMode == 1)
            {
                int dx, dy;
                CropPlanner.ControlToImage(_downX, _downY, d, iw, ih, out dx, out dy);
                ox = _startX + (mx - dx); oy = _startY + (my - dy);
                if (ox < 0) ox = 0; if (oy < 0) oy = 0;
                if (ox + _startW > _srcW) ox = _srcW - _startW;
                if (oy + _startH > _srcH) oy = _srcH - _startH;
                CropPlanner.NormalizeCrop(_srcW, _srcH, ox, oy, _startW, _startH, out ox, out oy, out ow, out oh);
            }
            else if (_aspect > 0 && _dragMode == 2 && _dragEdge > 0)
            {
                // 锁定比例下拖单条边界：对边固定、另一维以中线对称等比伸缩
                CropPlanner.ResizeEdgeWithAspect(_srcW, _srcH, _aspect,
                    _startX, _startY, _startW, _startH, _dragEdge, mx, my, out ox, out oy, out ow, out oh);
            }
            else if (_aspect > 0 && _dragMode == 2)
            {
                CropPlanner.ResizeWithAspect(_srcW, _srcH, _aspect,
                    _startX, _startY, _startW, _startH, _dragCorner, mx, my, out ox, out oy, out ow, out oh);
            }
            else if (_aspect > 0 && _dragMode == 0)
            {
                int corner = (mx >= _startX ? 1 : 0) | (my >= _startY ? 2 : 0);
                CropPlanner.ResizeWithAspect(_srcW, _srcH, _aspect,
                    _startX, _startY, 0, 0, corner, mx, my, out ox, out oy, out ow, out oh);
            }
            else if (_dragMode == 0 || _dragMode == 2)
            {
                if (_dragMode == 2 && _dragEdge > 0)
                {
                    int x = _startX, y = _startY, w = _startW, h = _startH;
                    if (_dragEdge == 1) { y = Math.Min(my, _startY + _startH - 2); h = _startY + _startH - y; }
                    else if (_dragEdge == 2) { w = Math.Max(2, mx - _startX); }
                    else if (_dragEdge == 3) { h = Math.Max(2, my - _startY); }
                    else if (_dragEdge == 4) { x = Math.Min(mx, _startX + _startW - 2); w = _startX + _startW - x; }
                    CropPlanner.NormalizeCrop(_srcW, _srcH, x, y, w, h, out ox, out oy, out ow, out oh);
                }
                else
                {
                    int ax = _dragMode == 0 ? _startX : ((_dragCorner & 1) != 0 ? _startX : _startX + _startW);
                    int ay = _dragMode == 0 ? _startY : ((_dragCorner & 2) != 0 ? _startY : _startY + _startH);
                    int x = Math.Min(ax, mx), y = Math.Min(ay, my);
                    int w = Math.Abs(mx - ax), h = Math.Abs(my - ay);
                    CropPlanner.NormalizeCrop(_srcW, _srcH, x, y, w, h, out ox, out oy, out ow, out oh);
                }
            }
            else return;
            SetSelection(ox, oy, ow, oh);
            if (SelectionChanged != null) SelectionChanged();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (_dragging) { _dragging = false; Capture = false; }
        }
    }
}
