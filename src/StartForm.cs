using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;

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
        private Button _btnStart;
        private Panel _statusBar;
        private Label _lblStatus;
        private System.Windows.Forms.Timer _statusTimer;
        private string _statusText = "";
        private int _statusOffset;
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
            Shown += delegate { StartFfmpegCheck(); };
            FormClosing += delegate(object s, FormClosingEventArgs e)
            {
                if (_ffBusy)
                {
                    // 下载中关闭：先取消并等待后台完成清理（分段/临时文件）后再真正关闭
                    _ffStop = true;
                    _closeAfterCancel = true;
                    SetStatus("正在取消下载并清理临时文件…", Color.FromArgb(0xB0, 0x50, 0x00));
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
            ClientSize = new Size(700, 420);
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
                Desc = "修复视频起始时间偏移、时间戳缺失或错乱、播放器拖动进度条错位等问题。\r\n\r\n" +
                       "修复采用 stream copy，不重新编码，速度快、画质无损。\r\n\r\n" +
                       "进入窗口后可选择视频文件 / 文件夹或直接拖入，设置输出方式后开始修复。",
                CreateForm = delegate { return new MainForm(); }
            });
            _features.Add(new FeatureItem
            {
                Name = AppConfig.EncodeFeatureName,
                Desc = "对视频重新编码：H.264 / H.265 软硬件编码、分辨率 / 帧率 / 目标码率、\r\n" +
                       "AAC / MP3 多音轨（各轨可提前/延后，可添加外部音轨）、\r\n" +
                       "ASS 直接烧录与 SRT 样式烧录（字体/颜色/阴影/位置/延迟）、MKV 软字幕封装。\r\n\r\n" +
                       "支持队列、右键编辑/上移/下移/删除、并发数 1-5（1 为单线程），配置组保存与切换。",
                CreateForm = delegate { return new EncodeForm(); }
            });
            _features.Add(new FeatureItem
            {
                Name = AppConfig.TrimFeatureName,
                Desc = "按时间区间截取视频片段：拖动进度条松手显示精确帧，可设为起点/终点，\r\n" +
                       "并显示该时间点的前/后关键帧与关键帧预览图，便于判断是否需要精确重编码。\r\n\r\n" +
                       "无损复制：保持源容器、不重新编码，直接生成片段；精确重编码：把区间交给「视频重编码」\r\n" +
                       "窗口按编码配置处理。同一视频可添加多个区间，每个区间生成一个片段。",
                CreateForm = delegate { return new TrimForm(); }
            });

            // ---- 左侧：功能按钮 ----
            var gbFunc = new GroupBox();
            gbFunc.Text = "功能";
            gbFunc.Location = new Point(16, 16);
            gbFunc.Size = new Size(214, 364);
            Controls.Add(gbFunc);

            for (int i = 0; i < _features.Count; i++)
            {
                int idx = i;
                var b = new Button();
                b.Text = _features[i].Name;
                b.Location = new Point(18, 34 + i * 68);
                b.Size = new Size(178, 56);
                b.Click += delegate { SelectFeature(idx); };
                gbFunc.Controls.Add(b);
                _featureButtons.Add(b);
            }

            // ---- 右侧：说明 + 启动 ----
            var gbDesc = new GroupBox();
            gbDesc.Text = "说明";
            gbDesc.Location = new Point(244, 16);
            gbDesc.Size = new Size(440, 364);
            Controls.Add(gbDesc);

            _lblName = new Label();
            _lblName.Text = "";
            _lblName.Font = _titleFont;
            _lblName.AutoSize = true;
            _lblName.Location = new Point(18, 26);
            gbDesc.Controls.Add(_lblName);

            _lblDesc = new Label();
            _lblDesc.Text = "";
            _lblDesc.AutoSize = false;      // 固定大小 + 自动换行，防止文字冲出窗口
            _lblDesc.Font = _descFont;
            _lblDesc.Location = new Point(18, 68);
            // 底边 302，与下方「启动」按钮（顶边 312）留出间距，避免说明文字遮挡按钮上边框
            _lblDesc.Size = new Size(404, 234);
            _lblDesc.BackColor = Color.Transparent;
            _lblDesc.ForeColor = Color.FromArgb(0x44, 0x44, 0x41);
            gbDesc.Controls.Add(_lblDesc);

            _btnStart = new Button();
            _btnStart.Text = "启动";
            _btnStart.Font = _btnFont;
            _btnStart.Location = new Point(324, 312);
            _btnStart.Size = new Size(100, 40);
            _btnStart.Click += delegate { OnStartFeature(); };
            _btnStart.Enabled = false;
            gbDesc.Controls.Add(_btnStart);
            _btnStart.BringToFront();
            AcceptButton = _btnStart;

            // ---- 底部状态栏：只显示一行文本，超出不换行、水平滚动；后续所有启动页状态提示都走这里 ----
            _statusBar = new Panel();
            _statusBar.Location = new Point(0, 388);
            _statusBar.Size = new Size(700, 32);
            _statusBar.BackColor = Color.FromArgb(0xF2, 0xF2, 0xF2);
            _statusBar.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom;
            _statusBar.Paint += delegate(object s, PaintEventArgs pe)
            {
                using (var pen = new Pen(Color.FromArgb(0xD0, 0xD0, 0xD0)))
                {
                    pe.Graphics.DrawLine(pen, 0, 0, _statusBar.Width, 0);
                }
            };
            Controls.Add(_statusBar);

            _lblStatus = new Label();
            _lblStatus.AutoSize = false;
            _lblStatus.AutoEllipsis = false;
            _lblStatus.UseMnemonic = false;
            _lblStatus.Location = new Point(8, 6);
            _lblStatus.Size = new Size(684, 20);
            _lblStatus.Font = _uiFont;
            _lblStatus.ForeColor = Color.FromArgb(0x55, 0x55, 0x55);
            _lblStatus.TextAlign = ContentAlignment.MiddleLeft;
            _lblStatus.Anchor = AnchorStyles.Left | AnchorStyles.Top;
            _lblStatus.Cursor = Cursors.Default;
            _lblStatus.Click += delegate { if (_ffCanRetry && !_ffBusy) StartFfmpegCheck(); };
            _statusBar.Controls.Add(_lblStatus);

            _statusTimer = new System.Windows.Forms.Timer();
            _statusTimer.Interval = 50;
            _statusTimer.Tick += delegate { ScrollStatusTick(); };

            SelectFeature(0);
            SetStatus("正在检查 FFmpeg…", Color.FromArgb(0x55, 0x55, 0x55));
        }

        /// <summary>设置启动页底部状态栏文本：单行、不换行，超宽时水平滚动。后续新增状态提示统一调用此方法。</summary>
        private void SetStatus(string text, Color color)
        {
            _statusText = text ?? "";
            _statusOffset = 0;
            if (_lblStatus == null) return;
            _lblStatus.ForeColor = color;
            UpdateStatusDisplay();
        }

        private const int StatusPadLeft = 8;

        private void UpdateStatusDisplay()
        {
            if (_lblStatus == null) return;
            int available = _statusBar.ClientSize.Width - StatusPadLeft * 2;
            string oneLine = _statusText.Replace("\r", "").Replace("\n", " ");
            int textWidth = TextRenderer.MeasureText(oneLine, _lblStatus.Font).Width;
            if (textWidth <= available)
            {
                // 放得下：停表，单行静态显示
                _statusTimer.Stop();
                _statusOffset = 0;
                _lblStatus.Text = oneLine;
                _lblStatus.Left = StatusPadLeft;
                _lblStatus.Width = available;
                return;
            }
            // 放不下：标签宽度设为整段文本宽（不换行），由状态栏裁剪，靠左移实现水平滚动
            _lblStatus.Text = oneLine + "        ";
            _lblStatus.Width = TextRenderer.MeasureText(_lblStatus.Text, _lblStatus.Font).Width + 8;
            _statusOffset = 0;
            _lblStatus.Left = StatusPadLeft;
            if (!_statusTimer.Enabled) _statusTimer.Start();
            ScrollStatusTick();
        }

        private void ScrollStatusTick()
        {
            if (_lblStatus == null) return;
            int available = _statusBar.ClientSize.Width - StatusPadLeft * 2;
            int fullWidth = _lblStatus.Width;
            if (fullWidth <= available)
            {
                _statusTimer.Stop();
                return;
            }
            _statusOffset += 2;
            if (_statusOffset >= fullWidth) _statusOffset = 0;
            _lblStatus.Left = StatusPadLeft - _statusOffset;
        }

        private void Post(Action a)
        {
            if (a == null) return;
            if (IsDisposed || Disposing || !IsHandleCreated) return;
            try { BeginInvoke(a); } catch { }
        }

        /// <summary>启动时检查 FFmpeg：已存在直接就绪，缺失则后台自动下载（不阻塞界面）。</summary>
        private void StartFfmpegCheck()
        {
            if (_ffBusy) return;
            _ffReady = false;
            _ffCanRetry = false;
            _btnStart.Enabled = false;

            string existing = FfmpegManager.Find();
            if (existing != null)
            {
                SetFfReady();
                return;
            }

            _ffBusy = true;
            _ffStop = false;
            SetStatus("未找到 FFmpeg，正在自动下载完整版（约 250 MB）…", Color.FromArgb(0xB0, 0x50, 0x00));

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
                                SetStatus(m ?? "", Color.FromArgb(0xB0, 0x50, 0x00));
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
                if (_closeAfterCancel)
                {
                    _closeAfterCancel = false;
                    Close();
                    return;
                }
                _ffCanRetry = true;
                _lblStatus.Cursor = Cursors.Hand;
                SetStatus("已取消 FFmpeg 下载（点击此处重试）", Color.FromArgb(0xC0, 0x30, 0x30));
                return;
            }

            if (FfmpegManager.Find() != null || (!string.IsNullOrEmpty(got) && System.IO.File.Exists(got)))
            {
                SetFfReady();
                return;
            }

            _ffReady = false;
            _btnStart.Enabled = false;
            _ffCanRetry = true;
            _lblStatus.Cursor = Cursors.Hand;
            if (err != null)
            {
                string msg = err.Message ?? "";
                if (msg.Length > 80) msg = msg.Substring(0, 80) + "…";
                SetStatus("FFmpeg 下载失败：" + msg + "（点击此处重试）", Color.FromArgb(0xC0, 0x30, 0x30));
            }
            else SetStatus("FFmpeg 未就绪（点击此处重试）", Color.FromArgb(0xC0, 0x30, 0x30));
        }

        private void SetFfReady()
        {
            _ffBusy = false;
            _ffStop = false;
            _ffReady = true;
            _ffCanRetry = false;
            _lblStatus.Cursor = Cursors.Default;
            _btnStart.Enabled = true;
            SetStatus("FFmpeg 已就绪", Color.FromArgb(0x1F, 0x6F, 0x3F));
            StartCapabilityProbe();
        }

        /// <summary>FFmpeg 就绪后即在启动页后台检测硬件编解码/缩放能力（磁盘缓存，仅首次耗时）。</summary>
        private void StartCapabilityProbe()
        {
            if (_capBusy || _capability != null) return;
            _capBusy = true;
            SetStatus("FFmpeg 已就绪 · 正在检测硬件能力…", Color.FromArgb(0x1F, 0x6F, 0x3F));
            string ff = FfmpegManager.Find();
            var th = new Thread(delegate()
            {
                GpuCapability cap = null;
                try { cap = GpuCapabilityProbe.Get(ff); } catch { }
                Post(delegate
                {
                    _capBusy = false;
                    _capability = cap;
                    if (IsDisposed || Disposing) return;
                    SetStatus(cap != null ? "FFmpeg 已就绪 · " + CapabilityShort(cap) : "FFmpeg 已就绪",
                        Color.FromArgb(0x1F, 0x6F, 0x3F));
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
            for (int i = 0; i < _featureButtons.Count; i++)
            {
                _featureButtons[i].Font = (i == index) ? _itemFontBold : _itemFont;
            }
        }

        /// <summary>启动当前选中的功能窗口（隐藏启动页，关闭后回来）。</summary>
        private void OnStartFeature()
        {
            if (_opening) return;
            if (_selected < 0 || _selected >= _features.Count) return;
            if (!_ffReady || FfmpegManager.Find() == null)
            {
                MessageBox.Show(this, "FFmpeg 尚未就绪，请等待下载完成，或点击底部状态栏重试。",
                    AppConfig.AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                if (!_ffBusy) StartFfmpegCheck();
                return;
            }
            _opening = true;
            try
            {
                Form f = _features[_selected].CreateForm();
                f.FormClosed += delegate
                {
                    _opening = false;
                    if (!IsDisposed && !Disposing) Show();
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
