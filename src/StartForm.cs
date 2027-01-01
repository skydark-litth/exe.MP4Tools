using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;

using FormNewUI;

namespace FixVideoTimeLine
{
    /// <summary>
    /// 启动页（软件主界面）：左侧功能按钮列表，右侧显示所选功能的说明，
    /// 右下角「启动」打开对应的二级功能窗口（关闭后回到启动页）。
    /// 改布局前注意：说明文字必须用固定尺寸 + 自动换行（AutoSize=false），
    /// 不要用 AutoSize=true 的长标签，否则会冲出窗口边界。
    /// </summary>
    internal class StartForm : Form
    {
        private class FeatureItem
        {
            public string Name;
            public string Tag;              // 说明卡片标题下的胶囊标签（一句话卖点）
            public UiTileIconPainter Icon;
            public string Desc;
            public Func<Form> CreateForm;
        }

        private readonly List<FeatureItem> _features = new List<FeatureItem>();
        private readonly List<Button> _featureButtons = new List<Button>();
        private int _selected;
        private bool _opening;

        private Font _uiFont;
        private Font _uiFontBold;
        private Font _titleFont;
        private Font _btnFont;
        private Font _itemFont;
        private Font _itemFontBold;
        private Font _descFont;

        private Label _lblName;
        private Label _lblDesc;
        private Label _lblTag;
        private Label _lblFuncTitle;
        private Panel _cardFunc;
        private Panel _cardDesc;
        private Button _btnStart;
        private Button _btnDownloadFf;
        private Panel _statusBar;
        private Label _lblStatus;
        private Label _lblStatusNext;      // 向上滚动动画中的「下一行」
        private Color _statusColor = Color.FromArgb(0x5C, 0x5C, 0x5C);
        private System.Windows.Forms.Timer _statusTimer;

        // ---- 状态区轮播：每条状态独占一行，按文字长度停留后向上滚动显示下一行（不拼接、不横向滚动） ----
        private sealed class StatusItem
        {
            public string Text;
            public Color Color;
            public DateTime Until;         // 当前显示行的停留截止时刻
        }

        private readonly List<StatusItem> _statusQueue = new List<StatusItem>();
        private int _statusIndex;                              // 当前显示行下标
        private int _pendingNextIndex = -1;                    // 动画结束后要显示的行下标
        private DateTime _statusAnimStart = DateTime.MinValue; // 向上滚动动画开始时刻
        private int _statusBaseTop = -1;                       // 状态行基准 Top（DPI 缩放后实测）
        private int _statusLineH = -1;                         // 状态行高（DPI 缩放后实测）
        private const int StatusAnimMs = 260;                  // 上滚动画时长
        private const int StatusQueueMax = 8;                  // 轮播队列上限
        private bool _ffCanRetry;
        private volatile bool _ffStop;
        private bool _ffBusy;
        private bool _ffReady;
        private GpuCapability _capability;
        private bool _capBusy;
        private bool _closeAfterCancel;

        public StartForm()
        {
            Icon = AppIcon.Load();
            InitializeUi();
            Shown += delegate
            {
                Log.Info("===== " + AppConfig.AppName + " v" + AppConfig.AppVer + " · 启动页 启动 =====");
                StartExpiredCleanup();
                CheckFfmpegFirst();
            };
            FormClosing += delegate(object s, FormClosingEventArgs e)
            {
                if (_ffBusy)
                {
                    // 下载中关闭：先取消并等待后台完成清理（分段/临时文件）后再真正关闭
                    _ffStop = true;
                    _closeAfterCancel = true;
                    SetStatus("正在取消下载并清理临时文件…", UiTheme.Warn);
                    e.Cancel = true;
                    return;
                }
                _ffStop = true;
            };
            FormClosed += delegate
            {
                _ffStop = true;
                if (_statusTimer != null) { _statusTimer.Stop(); _statusTimer.Dispose(); _statusTimer = null; }
                if (_descFont != null) _descFont.Dispose();
                if (_itemFontBold != null) _itemFontBold.Dispose();
                if (_itemFont != null) _itemFont.Dispose();
                if (_btnFont != null) _btnFont.Dispose();
                if (_titleFont != null) _titleFont.Dispose();
                if (_uiFontBold != null) _uiFontBold.Dispose();
                if (_uiFont != null) _uiFont.Dispose();
            };
        }

        private void InitializeUi()
        {
            Text = AppConfig.AppName + "  v" + AppConfig.AppVer;
            ClientSize = new Size(800, 464);
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            _uiFont = new Font("Microsoft YaHei UI", 9f);
            _uiFontBold = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
            _titleFont = new Font("Microsoft YaHei UI", 14f, FontStyle.Bold);
            _btnFont = new Font("Microsoft YaHei UI", 10f, FontStyle.Bold);
            _itemFont = new Font("Microsoft YaHei UI", 10.5f);
            _itemFontBold = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Bold);
            _descFont = new Font("Microsoft YaHei UI", 9.5f);
            Font = _uiFont;

            // ---- 功能清单（新增功能：往这里加一项，左侧自动多一个按钮） ----
            _features.Add(new FeatureItem
            {
                Name = AppConfig.FixFeatureName,
                Tag = "无损 · 不重新编码",
                Icon = AppIcons.Timeline,
                Desc = "修复视频起始时间偏移、时间戳缺失或错乱、播放器拖动进度条错位等问题。修复采用 stream copy，速度快、画质无损。\r\n\r\n" +
                       "进入窗口后可选择视频文件 / 文件夹或直接拖入，设置输出方式后开始修复。",
                CreateForm = delegate { return new MainForm(); }
            });
            _features.Add(new FeatureItem
            {
                Name = AppConfig.EncodeFeatureName,
                Tag = "软硬件编码 · 多轨音字幕",
                Icon = AppIcons.Encode,
                Desc = "对视频重新编码：H.264 / H.265 软硬件编码、分辨率 / 帧率 / 目标码率、AAC / MP3 多音轨（各轨可提前/延后，可添加外部音轨）、ASS 直接烧录与 SRT 样式烧录（字体/颜色/阴影/位置/延迟）、MKV 软字幕封装。\r\n\r\n" +
                       "支持队列、右键编辑/上移/下移/删除、并发数 1-5（1 为单线程），配置组保存与切换。",
                CreateForm = delegate { return new EncodeForm(); }
            });
            _features.Add(new FeatureItem
            {
                Name = AppConfig.TrimFeatureName,
                Tag = "无损复制 / 精确重编码",
                Icon = AppIcons.Trim,
                Desc = "按时间区间截取视频片段：拖动进度条松手显示精确帧，可设为起点/终点，并显示该时间点的前/后关键帧与关键帧预览图。\r\n\r\n" +
                       "无损复制：保持源容器、不重新编码，直接生成片段；精确重编码：把区间交给「视频重编码」窗口按编码配置处理。同一视频可添加多个区间，每个区间生成一个片段。",
                CreateForm = delegate { return new TrimForm(); }
            });
            _features.Add(new FeatureItem
            {
                Name = AppConfig.CropFeatureName,
                Tag = "框选裁切 · 自动去黑边",
                Icon = AppIcons.Crop,
                Desc = "按画面区域裁切视频：在预览图上框选或输入 x / y / 宽 / 高，支持比例锁定与自动检测黑边；裁切决定输出分辨率（不缩放）。\r\n\r\n" +
                       "设定好后交接给「视频重编码」窗口，按当前编码配置作为未开始任务入队；启用裁切时视频流复制会自动改为 H.265 重编码。",
                CreateForm = delegate { return new CropForm(); }
            });
            _features.Add(new FeatureItem
            {
                Name = AppConfig.MuxFeatureName,
                Tag = "按轨混流 · 多片合并",
                Icon = AppIcons.Mux,
                Desc = "按轨级混流（mux）或多视频合并（concat）生成新文件：混流可勾选多个文件的视频 / 音频 / 字幕轨并调整输出轨顺序；合并按文件列表顺序首尾拼接，执行前预检编码参数是否一致。\r\n\r\n" +
                       "两种模式均为 stream copy 并附加时间轴重编参数，速度快、画质无损；默认输出到 <源文件夹>\\FFoutput\\，目标已存在时自动加序号不覆盖。",
                CreateForm = delegate { return new MuxForm(); }
            });
            _features.Add(new FeatureItem
            {
                Name = AppConfig.SeparateFeatureName,
                Tag = "五类轨一次导出",
                Icon = AppIcons.Separate,
                Desc = "把源文件的视频、音频、字幕、章节、附件分别导出为独立文件：均可勾选，一次分离全部输出。\r\n\r\n" +
                       "视频为 stream copy 无损直出；音频可选 copy / AAC / MP3、码率与采样率；章节导出为 txt 与 ffmeta 两个文件；默认输出到 <源文件夹>\\FFoutput\\。",
                CreateForm = delegate { return new SeparateForm(); }
            });

            // ---- 左侧：功能卡片（无刻线分组，标题直接放在卡片上方） ----
            _lblFuncTitle = new Label();
            _lblFuncTitle.Text = "选择功能";
            _lblFuncTitle.Font = _uiFontBold;
            _lblFuncTitle.ForeColor = Color.FromArgb(0x6B, 0x6B, 0x6B);
            _lblFuncTitle.BackColor = UiTheme.WindowBack;
            _lblFuncTitle.AutoSize = true;
            _lblFuncTitle.Location = new Point(20, 16);
            Controls.Add(_lblFuncTitle);

            _cardFunc = new Panel();
            _cardFunc.Location = new Point(16, 42);
            _cardFunc.Size = new Size(400, 374);
            Controls.Add(_cardFunc);
            UiTheme.MakeCard(_cardFunc);

            // 功能卡片两列三行等距铺满卡片面板（400×374）：卡片 182×104、列距 12、行距 12、左右边距 12、上下边距 19
            // 宽 12+182*2+12+12 = 400，高 19+104*3+12*2+19 = 374
            const int btnW = 182, btnH = 104, gapX = 12, gapY = 12, padX = 12, padY = 19;
            int perRow = 2;
            for (int i = 0; i < _features.Count; i++)
            {
                int idx = i;
                var b = new Button();
                b.Text = _features[i].Name;
                int col = i % perRow;
                int row = i / perRow;
                b.Location = new Point(padX + col * (btnW + gapX), padY + row * (btnH + gapY));
                b.Size = new Size(btnW, btnH);
                b.Click += delegate { SelectFeature(idx); };
                _cardFunc.Controls.Add(b);
                _featureButtons.Add(b);
                UiTheme.MakeTile(b, _features[i].Icon);
            }

            // ---- 右侧：说明卡片 + 启动 ----
            _cardDesc = new Panel();
            _cardDesc.Location = new Point(430, 42);
            _cardDesc.Size = new Size(354, 374);
            Controls.Add(_cardDesc);
            UiTheme.MakeCard(_cardDesc);

            _lblName = new Label();
            _lblName.Text = "";
            _lblName.Font = _titleFont;
            _lblName.AutoSize = true;
            _lblName.Location = new Point(22, 22);
            _cardDesc.Controls.Add(_lblName);

            _lblTag = new Label();
            _lblTag.Text = "";
            _lblTag.Font = new Font("Microsoft YaHei UI", 8.5f);
            _lblTag.BackColor = UiTheme.AccentSoft;
            _lblTag.ForeColor = UiTheme.Accent;
            _lblTag.AutoSize = false;
            _lblTag.Location = new Point(22, 60);
            _lblTag.Size = new Size(140, 22);
            _lblTag.TextAlign = ContentAlignment.MiddleCenter;
            _lblTag.UseMnemonic = false;
            _cardDesc.Controls.Add(_lblTag);
            UiTheme.MakePill(_lblTag);

            _lblDesc = new Label();
            _lblDesc.Text = "";
            _lblDesc.AutoSize = false;      // 固定大小 + 自动换行，防止文字冲出窗口
            _lblDesc.Font = _descFont;
            _lblDesc.Location = new Point(22, 94);
            _lblDesc.Size = new Size(310, 224);
            _lblDesc.BackColor = UiTheme.CardBack;
            _lblDesc.ForeColor = UiTheme.TextBody;
            _cardDesc.Controls.Add(_lblDesc);

            _btnStart = new Button();
            _btnStart.Text = "启动";
            _btnStart.Font = _btnFont;
            _btnStart.Location = new Point(232, 322);
            _btnStart.Size = new Size(100, 40);
            _btnStart.Click += delegate { OnStartFeature(); };
            _btnStart.Enabled = false;
            _cardDesc.Controls.Add(_btnStart);
            _btnStart.BringToFront();
            AcceptButton = _btnStart;
            UiTheme.MakePrimary(_btnStart);

            // 「下载 FFmpeg」按钮：FFmpeg 缺失且用户暂不下载时显示，点击后再次询问确认
            _btnDownloadFf = new Button();
            _btnDownloadFf.Text = "下载 FFmpeg";
            _btnDownloadFf.Font = _uiFontBold;
            _btnDownloadFf.Location = new Point(108, 322);
            _btnDownloadFf.Size = new Size(114, 40);
            _btnDownloadFf.Visible = false;
            _btnDownloadFf.Click += delegate { OnDownloadFfClick(); };
            _cardDesc.Controls.Add(_btnDownloadFf);
            _btnDownloadFf.BringToFront();

            // ---- 底部状态栏：只显示一行文本，超出不换行、水平滚动；后续所有启动页状态提示都走这里 ----
            _statusBar = new Panel();
            _statusBar.Location = new Point(0, 428);
            _statusBar.Size = new Size(800, 36);
            _statusBar.BackColor = UiTheme.WindowBack;
            _statusBar.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom;
            _statusBar.Paint += delegate(object s, PaintEventArgs pe)
            {
                pe.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using (var pen = new Pen(UiTheme.Divider))
                {
                    // 顶线左右端与上方功能卡片、说明卡片的左右边界（各缩进 16）对齐
                    int inset = _statusBar.LogicalToDeviceUnits(16);
                    pe.Graphics.DrawLine(pen, inset, 0, _statusBar.Width - inset, 0);
                }
                // 状态圆点：颜色跟随状态语义（就绪绿 / 进行中橙 / 失败红 / 默认灰）
                int dot = _statusBar.LogicalToDeviceUnits(8);
                int dx = _statusBar.LogicalToDeviceUnits(18);
                int dy = (_statusBar.ClientSize.Height - dot) / 2;
                using (var br = new SolidBrush(_statusColor))
                    pe.Graphics.FillEllipse(br, dx, dy, dot, dot);
            };
            Controls.Add(_statusBar);

            _lblStatus = new Label();
            _lblStatus.AutoSize = false;
            _lblStatus.AutoEllipsis = false;
            _lblStatus.UseMnemonic = false;
            // 状态圆点占位 14 逻辑像素，文字从圆点右侧开始
            _lblStatus.Location = new Point(32, 8);
            _lblStatus.Size = new Size(752, 22);
            _lblStatus.Font = _uiFont;
            _lblStatus.ForeColor = Color.FromArgb(0x5C, 0x5C, 0x5C);
            _lblStatus.TextAlign = ContentAlignment.MiddleLeft;
            _lblStatus.Anchor = AnchorStyles.Left | AnchorStyles.Top;
            _lblStatus.Cursor = Cursors.Default;
            _lblStatus.Click += delegate { if (_ffCanRetry && !_ffBusy) OnDownloadFfClick(); };
            _statusBar.Controls.Add(_lblStatus);

            // 向上滚动动画中的「下一行」：平时隐藏，动画期间从下方滑入
            _lblStatusNext = new Label();
            _lblStatusNext.AutoSize = false;
            _lblStatusNext.AutoEllipsis = false;
            _lblStatusNext.UseMnemonic = false;
            _lblStatusNext.Location = new Point(32, 30);
            _lblStatusNext.Size = new Size(752, 22);
            _lblStatusNext.Font = _uiFont;
            _lblStatusNext.ForeColor = Color.FromArgb(0x5C, 0x5C, 0x5C);
            _lblStatusNext.TextAlign = ContentAlignment.MiddleLeft;
            _lblStatusNext.Visible = false;
            _lblStatusNext.Click += delegate { if (_ffCanRetry && !_ffBusy) OnDownloadFfClick(); };
            _statusBar.Controls.Add(_lblStatusNext);

            _statusTimer = new System.Windows.Forms.Timer();
            _statusTimer.Interval = 50;
            _statusTimer.Tick += delegate { ScrollStatusTick(); };
            _statusTimer.Start();   // 轮播常驻计时：停留时间到即向上滚动显示下一行

            UiDpi.Apply(this);
            // Win11 浅色外观（方案 A）：圆角卡片分组 / 圆角按钮 / 圆角输入控件 / DWM 圆角与 Mica
            UiTheme.Apply(this);
            UiTheme.SkinRecursive(this);
            SelectFeature(0);
            SetStatus("正在检查 FFmpeg…", UiTheme.TextSecondary);
        }

        /// <summary>状态区入队一条消息：一行一条、不拼接；按文字长度决定停留时长（每字 0.2 秒，1.6–12 秒），
        /// 停留结束后当前行向上滚动、显示下一行。重复文本不重复入队（仅续时/换色）。</summary>
        private void SetStatus(string text, Color color) { SetStatusCore(text, color, false); }

        /// <summary>高频进度刷新：原地更新当前显示行的文字与颜色（不新增行、不滚动）。</summary>
        private void SetStatusLive(string text, Color color) { SetStatusCore(text, color, true); }

        private void SetStatusCore(string text, Color color, bool live)
        {
            text = text ?? "";
            if (_lblStatus == null) return;
            int dur = StatusDuration(text);
            if (_statusQueue.Count == 0)
            {
                var first = new StatusItem();
                first.Text = text;
                first.Color = color;
                first.Until = DateTime.Now.AddMilliseconds(dur);
                _statusQueue.Add(first);
                _statusIndex = 0;
                ApplyCurrentStatus();
                return;
            }
            StatusItem cur = _statusQueue[_statusIndex];
            if (live || cur.Text == text)
            {
                cur.Text = text;
                cur.Color = color;
                cur.Until = DateTime.Now.AddMilliseconds(dur);
                if (_statusAnimStart == DateTime.MinValue) ApplyCurrentStatus();
                return;
            }
            // 同文本已在队列中：不重复入队（保持一行一条）
            bool exists = false;
            for (int i = 0; i < _statusQueue.Count; i++)
            {
                if (_statusQueue[i].Text == text) { _statusQueue[i].Color = color; exists = true; break; }
            }
            if (!exists)
            {
                _statusQueue.Add(new StatusItem { Text = text, Color = color, Until = DateTime.Now.AddMilliseconds(dur) });
                if (_statusQueue.Count > StatusQueueMax)
                {
                    _statusQueue.RemoveAt(0);
                    if (_statusIndex > 0) _statusIndex--;
                }
            }
        }

        private static int StatusDuration(string text)
        {
            return Math.Min(12000, Math.Max(1600, (text ?? "").Length * 200));
        }

        /// <summary>把当前行刷新到状态标签（动画期间不动当前行）。</summary>
        private void ApplyCurrentStatus()
        {
            if (_lblStatus == null || _statusQueue.Count == 0) return;
            StatusItem it = _statusQueue[_statusIndex];
            _lblStatus.Text = it.Text;
            _lblStatus.ForeColor = it.Color;
            _statusColor = it.Color;
            _lblStatus.Cursor = _ffCanRetry ? Cursors.Hand : Cursors.Default;
            if (_statusBar != null && !_statusBar.IsDisposed && _statusBar.IsHandleCreated) _statusBar.Invalidate();
        }

        /// <summary>DPI 缩放后实测状态行基准位置与行高（首次使用时采集一次）。</summary>
        private void EnsureStatusMetrics()
        {
            if (_statusLineH > 0 || _lblStatus == null) return;
            _statusLineH = Math.Max(10, _lblStatus.Height);
            _statusBaseTop = _lblStatus.Top;
            if (_lblStatusNext != null)
            {
                _lblStatusNext.Size = _lblStatus.Size;
                _lblStatusNext.Location = new Point(_lblStatus.Left, _statusBaseTop + _statusLineH);
            }
        }

        private void ScrollStatusTick()
        {
            if (_lblStatus == null || _statusQueue.Count == 0) return;
            EnsureStatusMetrics();
            if (_statusAnimStart != DateTime.MinValue)
            {
                double t = (DateTime.Now - _statusAnimStart).TotalMilliseconds / StatusAnimMs;
                if (t >= 1.0)
                {
                    _statusIndex = _pendingNextIndex;
                    _statusAnimStart = DateTime.MinValue;
                    _pendingNextIndex = -1;
                    _lblStatusNext.Visible = false;
                    _lblStatus.Top = _statusBaseTop;
                    _lblStatusNext.Top = _statusBaseTop + _statusLineH;
                    StatusItem it = _statusQueue[_statusIndex];
                    it.Until = DateTime.Now.AddMilliseconds(StatusDuration(it.Text));
                    ApplyCurrentStatus();
                }
                else
                {
                    int dy = (int)(_statusLineH * t);
                    _lblStatus.Top = _statusBaseTop - dy;
                    _lblStatusNext.Top = _statusBaseTop + _statusLineH - dy;
                }
                return;
            }
            if (_statusQueue.Count > 1 && DateTime.Now >= _statusQueue[_statusIndex].Until)
            {
                int next = (_statusIndex + 1) % _statusQueue.Count;
                StatusItem ni = _statusQueue[next];
                _lblStatusNext.Text = ni.Text;
                _lblStatusNext.ForeColor = ni.Color;
                _lblStatusNext.Visible = true;
                _pendingNextIndex = next;
                _statusAnimStart = DateTime.Now;
            }
        }

        private void Post(Action a)
        {
            if (a == null) return;
            if (IsDisposed || Disposing || !IsHandleCreated) return;
            try { BeginInvoke(a); } catch { }
        }

        /// <summary>启动页打开时后台清理超过 72 小时的缓存与临时文件（不阻塞界面，失败忽略）。</summary>
        private void StartExpiredCleanup()
        {
            var th = new Thread(delegate()
            {
                try { MergeCache.CleanupExpired(DateTime.UtcNow, AppConfig.CacheMaxAgeHours); }
                catch { }
            });
            th.IsBackground = true;
            th.Start();
        }

        /// <summary>启动时先检查 FFmpeg：已存在直接就绪；缺失则弹窗询问是否自动下载。
        /// 用户选择「暂不下载」时不做任何检测工作，仅保留功能浏览与介绍，启动按钮锁定。</summary>
        private void CheckFfmpegFirst()
        {
            if (FfmpegManager.Find() != null)
            {
                SetFfReady();
                return;
            }
            Log.Warn("启动页：未检测到 FFmpeg，询问用户是否下载");
            var r = MessageBox.Show(this,
                "未检测到 FFmpeg（本程序依赖 FFmpeg 处理视频）。\r\n\r\n是否现在自动下载完整版并安装到程序文件夹 tools\\ffmpeg？（约 250 MB）\r\n\r\n选择「否」可先浏览左侧各功能与右侧介绍，但「启动」按钮将保持锁定，直到 FFmpeg 就绪。",
                AppConfig.AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (r == DialogResult.Yes) StartFfmpegDownload();
            else FfDeferred();
        }

        /// <summary>用户暂不下载：不做任何检测，仅保留功能浏览；「启动」锁定，旁边显示「下载 FFmpeg」按钮。</summary>
        private void FfDeferred()
        {
            _ffReady = false;
            _ffCanRetry = false;
            _btnStart.Enabled = false;
            if (_btnDownloadFf != null) _btnDownloadFf.Visible = true;
            _lblStatus.Cursor = Cursors.Hand;
            SetStatus("FFmpeg 未就绪：功能启动已锁定，点击「下载 FFmpeg」按钮开始下载", UiTheme.Warn);
        }

        /// <summary>「下载 FFmpeg」按钮 / 状态栏点击：再次询问确认后才开始下载。</summary>
        private void OnDownloadFfClick()
        {
            if (_ffBusy) return;
            if (FfmpegManager.Find() != null) { SetFfReady(); return; }
            var r = MessageBox.Show(this,
                "确认现在下载并安装 FFmpeg 吗？（完整版，约 250 MB，安装到程序文件夹 tools\\ffmpeg）",
                AppConfig.AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (r == DialogResult.Yes) StartFfmpegDownload();
        }

        /// <summary>用户确认后自动下载 FFmpeg（不阻塞界面，状态栏实时显示进度）。</summary>
        private void StartFfmpegDownload()
        {
            if (_ffBusy) return;
            _ffReady = false;
            _ffCanRetry = false;
            _btnStart.Enabled = false;
            if (_btnDownloadFf != null) _btnDownloadFf.Visible = false;
            _lblStatus.Cursor = Cursors.Default;

            _ffBusy = true;
            _ffStop = false;
            SetStatusLive("未找到 FFmpeg，正在自动下载完整版（约 250 MB）…", UiTheme.Warn);

            var th = new Thread(delegate()
            {
                string got = null;
                Exception err = null;
                try
                {
                    got = FfmpegManager.Install(delegate(string m)
                    {
                        Post(delegate
                        {
                            if (_ffBusy && !_ffReady && !IsDisposed)
                            {
                                SetStatusLive(m ?? "", UiTheme.Warn);
                            }
                        });
                    }, delegate { return _ffStop; });
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { err = ex; }

                Post(delegate { FinishFfmpegCheck(got, err); });
            });
            th.IsBackground = true;
            th.Start();
        }

        private void FinishFfmpegCheck(string got, Exception err)
        {
            _ffBusy = false;
            if (IsDisposed || Disposing) return;

            if (_ffStop)
            {
                _ffReady = false;
                _btnStart.Enabled = false;
                _btnDownloadFf.Visible = true;
                if (_closeAfterCancel)
                {
                    _closeAfterCancel = false;
                    Close();
                    return;
                }
                _ffCanRetry = true;
                _lblStatus.Cursor = Cursors.Hand;
                SetStatus("已取消 FFmpeg 下载（点击「下载 FFmpeg」按钮重试）", UiTheme.Danger);
                return;
            }

            if (FfmpegManager.Find() != null || (!string.IsNullOrEmpty(got) && System.IO.File.Exists(got)))
            {
                SetFfReady();
                return;
            }

            _ffReady = false;
            _btnStart.Enabled = false;
            _btnDownloadFf.Visible = true;
            _ffCanRetry = true;
            _lblStatus.Cursor = Cursors.Hand;
            if (err != null)
            {
                string msg = err.Message ?? "";
                if (msg.Length > 80) msg = msg.Substring(0, 80) + "…";
                SetStatus("FFmpeg 下载失败：" + msg + "（点击「下载 FFmpeg」按钮重试）", UiTheme.Danger);
            }
            else SetStatus("FFmpeg 未就绪（点击「下载 FFmpeg」按钮重试）", UiTheme.Danger);
        }

        private void SetFfReady()
        {
            _ffBusy = false;
            _ffStop = false;
            _ffReady = true;
            _ffCanRetry = false;
            _lblStatus.Cursor = Cursors.Default;
            if (_btnDownloadFf != null) _btnDownloadFf.Visible = false;
            _btnStart.Enabled = true;
            SetStatus("FFmpeg 已就绪", UiTheme.Ok);
            Log.Info("启动页：FFmpeg 已就绪：" + (FfmpegManager.Find() ?? ""));
            StartCapabilityProbe();
        }

        /// <summary>FFmpeg 就绪后即在启动页后台检测硬件能力：当天已有且 FFmpeg 未变 → 直接读程序目录 XML；否则每天完整探测一次并写回。其他窗体只读，不再探测。</summary>
        private void StartCapabilityProbe()
        {
            if (_capBusy) return;
            if (_capability != null && GpuCapabilityProbe.IsFreshToday(_capability)) return;
            _capBusy = true;
            SetStatus("正在检测硬件能力…", UiTheme.Ok);
            string ff = FfmpegManager.Find();
            var th = new Thread(delegate()
            {
                GpuCapability cap = null;
                bool probed = false;
                try { cap = GpuCapabilityProbe.GetOrProbeDaily(ff, out probed); } catch { }
                Post(delegate
                {
                    _capBusy = false;
                    _capability = cap;
                    if (cap != null && !string.IsNullOrEmpty(cap.ProbeDate))
                        Log.Info("启动页：硬件能力" + (probed ? "已重新探测" : "读取当日缓存") + "（" + cap.ProbeDate + "）· " + CapabilityShort(cap));
                    else
                        Log.Warn("启动页：硬件能力探测未返回结果");
                    if (IsDisposed || Disposing) return;
                    if (cap != null)
                    {
                        // 每类能力一行，逐行轮播展示（不再拼接成一行横向滚动）
                        SetStatus("解码 " + (cap.Decoders.Count > 0 ? string.Join("/", cap.Decoders.ToArray()) : "无"), UiTheme.Ok);
                        SetStatus("GPU缩放 " + (cap.GpuScalers.Count > 0 ? string.Join("/", cap.GpuScalers.ToArray()) : "无"), UiTheme.Ok);
                        SetStatus("编码 " + (cap.Encoders.Count > 0 ? string.Join("/", cap.Encoders.ToArray()) : "无"), UiTheme.Ok);
                    }
                });
            });
            th.IsBackground = true;
            th.Start();
        }

        private static string CapabilityShort(GpuCapability cap)
        {
            return "解码 " + (cap.Decoders.Count > 0 ? string.Join("/", cap.Decoders.ToArray()) : "无")
                + " · GPU缩放 " + (cap.GpuScalers.Count > 0 ? string.Join("/", cap.GpuScalers.ToArray()) : "无")
                + " · 编码 " + (cap.Encoders.Count > 0 ? string.Join("/", cap.Encoders.ToArray()) : "无");
        }

        /// <summary>选中功能：右侧标题/说明随之切换。</summary>
        private void SelectFeature(int index)
        {
            if (index < 0 || index >= _features.Count) return;
            _selected = index;
            _lblName.Text = _features[index].Name;
            _lblDesc.Text = _features[index].Desc;
            _lblTag.Text = _features[index].Tag ?? "";
            int tw = TextRenderer.MeasureText(_lblTag.Text, _lblTag.Font).Width + 20;
            _lblTag.Width = Math.Max(40, Math.Min(310, tw));
            for (int i = 0; i < _featureButtons.Count; i++)
            {
                _featureButtons[i].Font = (i == index) ? _itemFontBold : _itemFont;
                UiTheme.SetSelected(_featureButtons[i], i == index);
            }
        }

        /// <summary>启动当前选中的功能窗口（隐藏启动页，关闭后回来）。</summary>
        private void OnStartFeature()
        {
            if (_opening) return;
            if (_selected < 0 || _selected >= _features.Count) return;
            if (!_ffReady || FfmpegManager.Find() == null)
            {
                MessageBox.Show(this, "FFmpeg 尚未就绪，请先点击「下载 FFmpeg」按钮下载。",
                    AppConfig.AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                if (!_ffBusy) OnDownloadFfClick();
                return;
            }
            _opening = true;
            try
            {
                Log.Info("启动页：打开功能「" + _features[_selected].Name + "」");
                Form f = _features[_selected].CreateForm();
                f.FormClosed += delegate
                {
                    _opening = false;
                    if (!IsDisposed && !Disposing)
                    {
                        Show();
                        StartCapabilityProbe();
                    }
                };
                Hide();
                f.Show();
            }
            catch
            {
                _opening = false;
                if (!IsDisposed && !Disposing) Show();
                throw;
            }
        }
    }
}
