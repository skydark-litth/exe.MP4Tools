using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Xml;

namespace FixVideoTimeLine
{
    /// <summary>用 ffprobe（缺失时退回 ffmpeg -i 文本解析）读取源媒体信息。</summary>
    internal static class MediaProbe
    {
        public static MediaInfo Probe(string ffmpegExe, string file)
        {
            MediaInfo info = null;
            if (!string.IsNullOrEmpty(ffmpegExe))
            {
                string dir = "";
                try { dir = Path.GetDirectoryName(ffmpegExe); } catch { }
                string ffprobe = string.IsNullOrEmpty(dir) ? "" : Path.Combine(dir, "ffprobe.exe");
                if (ffprobe.Length > 0 && File.Exists(ffprobe))
                {
                    try { info = ProbeByFfprobe(ffprobe, file); }
                    catch { info = null; }
                }
                if (info == null && !string.IsNullOrEmpty(ffmpegExe) && File.Exists(ffmpegExe))
                {
                    try { info = ProbeByFfmpeg(ffmpegExe, file); }
                    catch { info = null; }
                }
            }
            if (info == null)
            {
                info = new MediaInfo();
                info.Probed = false;
                info.ProbeError = "无法读取媒体信息";
            }
            return info;
        }

        private static string ReadProcess(string exe, string args, out int exitCode)
        {
            // 注意：必须异步读 stdout/stderr。Windows 匿名管道缓冲区很小（约 4KB），
            // ffprobe 的 JSON（8KB+）会写满 stdout，若先同步 ReadToEnd(stderr) 会互相等待死锁。
            exitCode = -1;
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
                    if (!p.WaitForExit(20000))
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
                catch (Exception ex)
                {
                    lock (gate) { errBuf.Append("[执行异常] ").Append(ex.Message); }
                    exitCode = -1;
                }
                lock (gate) { return outBuf.ToString() + errBuf.ToString(); }
            }
        }

        private static object DictGet(Dictionary<string, object> d, string key)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v)) return v;
            return null;
        }

        private static string StrVal(object o)
        {
            return o == null ? "" : Convert.ToString(o, CultureInfo.InvariantCulture);
        }

        private static int IntVal(object o)
        {
            if (o == null) return 0;
            int v;
            if (o is int) return (int)o;
            if (int.TryParse(StrVal(o), NumberStyles.Integer, CultureInfo.InvariantCulture, out v)) return v;
            return 0;
        }

        private static long LongVal(object o)
        {
            if (o == null) return 0;
            if (o is long) return (long)o;
            long v;
            if (long.TryParse(StrVal(o), NumberStyles.Integer, CultureInfo.InvariantCulture, out v)) return v;
            return 0;
        }

        private static double DoubleVal(object o)
        {
            if (o == null) return 0;
            if (o is double) return (double)o;
            double v;
            if (double.TryParse(StrVal(o), NumberStyles.Float, CultureInfo.InvariantCulture, out v)) return v;
            return 0;
        }

        private static double ParseFps(string s)
        {
            if (string.IsNullOrEmpty(s)) return 0;
            string[] parts = s.Split('/');
            double a, b = 1;
            if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out a)) return 0;
            if (parts.Length > 1 && !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out b)) b = 1;
            if (b == 0) return 0;
            return a / b;
        }

        private static MediaInfo ProbeByFfprobe(string ffprobe, string file)
        {
            string args = "-v error -print_format json -show_format -show_streams -show_chapters " + FixEngine.QuoteArg(file);
            int code;
            string text = ReadProcess(ffprobe, args, out code);
            if (string.IsNullOrEmpty(text)) return null;
            int brace = text.IndexOf('{');
            if (brace < 0) return null;
            var ser = new JavaScriptSerializer();
            ser.MaxJsonLength = int.MaxValue;
            var root = ser.Deserialize<Dictionary<string, object>>(text.Substring(brace));
            if (root == null) return null;

            var info = new MediaInfo();
            info.Probed = true;
            object fmtObj = DictGet(root, "format");
            var fmt = fmtObj as Dictionary<string, object>;
            if (fmt != null)
            {
                info.FormatName = StrVal(DictGet(fmt, "format_name"));
                info.FormatLongName = StrVal(DictGet(fmt, "format_long_name"));
                info.DurationSeconds = DoubleVal(DictGet(fmt, "duration"));
                info.SizeBytes = LongVal(DictGet(fmt, "size"));
                info.BitRate = LongVal(DictGet(fmt, "bit_rate"));
                if (info.BitRate <= 0 && info.SizeBytes > 0 && info.DurationSeconds > 0)
                    info.BitRate = (long)Math.Round(info.SizeBytes * 8.0 / info.DurationSeconds);
                var ftags = DictGet(fmt, "tags") as Dictionary<string, object>;
                if (ftags != null)
                    foreach (KeyValuePair<string, object> kv in ftags)
                        info.FormatTags[kv.Key] = StrVal(kv.Value);
            }
            // 章节明细（起始/结束/标题），供章节导出使用
            object chaptersRaw = DictGet(root, "chapters");
            var chList = chaptersRaw as System.Collections.IEnumerable;
            if (chList != null && !(chaptersRaw is string))
            {
                foreach (object cho in chList)
                {
                    var chd = cho as Dictionary<string, object>;
                    if (chd == null) continue;
                    var chInfo = new ChapterInfo();
                    chInfo.StartSeconds = DoubleVal(DictGet(chd, "start_time"));
                    chInfo.EndSeconds = DoubleVal(DictGet(chd, "end_time"));
                    var ctags = DictGet(chd, "tags") as Dictionary<string, object>;
                    if (ctags != null) chInfo.Title = StrVal(DictGet(ctags, "title"));
                    info.Chapters.Add(chInfo);
                }
            }
            object chaptersObj = DictGet(root, "chapters");
            System.Collections.IEnumerable chapters = chaptersObj as System.Collections.IEnumerable;
            if (chapters != null && !(chaptersObj is string))
                foreach (object ch in chapters) info.ChapterCount++;
            object streamsObj = DictGet(root, "streams");
            int audioOrd = 0;
            int subOrd = 0;
            bool gotVideo = false;
            var streams = new List<object>();
            System.Collections.IEnumerable seq = streamsObj as System.Collections.IEnumerable;
            if (seq != null && !(streamsObj is string))
            {
                foreach (object o in seq) streams.Add(o);
            }
            if (streams.Count > 0)
            {
                for (int i = 0; i < streams.Count; i++)
                {
                    var s = streams[i] as Dictionary<string, object>;
                    if (s == null) continue;
                    string type = StrVal(DictGet(s, "codec_type"));
                    string codec = StrVal(DictGet(s, "codec_name"));
                    var tags = DictGet(s, "tags") as Dictionary<string, object>;
                    if (type == "video" && !gotVideo)
                    {
                        int attached = 0;
                        var disp = DictGet(s, "disposition") as Dictionary<string, object>;
                        if (disp != null) attached = IntVal(DictGet(disp, "attached_pic"));
                        if (attached == 1) continue;
                        gotVideo = true;
                        info.VideoCodec = codec;
                        info.VideoProfile = StrVal(DictGet(s, "profile"));
                        info.VideoLevel = IntVal(DictGet(s, "level"));
                        info.PixFmt = StrVal(DictGet(s, "pix_fmt"));
                        info.VideoBitRate = LongVal(DictGet(s, "bit_rate"));
                        info.FrameCount = LongVal(DictGet(s, "nb_frames"));
                        info.ColorSpace = StrVal(DictGet(s, "color_space"));
                        info.ColorTransfer = StrVal(DictGet(s, "color_transfer"));
                        info.ColorPrimaries = StrVal(DictGet(s, "color_primaries"));
                        info.ColorRange = StrVal(DictGet(s, "color_range"));
                        info.ChromaLocation = StrVal(DictGet(s, "chroma_location"));
                        info.SampleAspectRatio = StrVal(DictGet(s, "sample_aspect_ratio"));
                        info.DisplayAspectRatio = StrVal(DictGet(s, "display_aspect_ratio"));
                        info.Width = IntVal(DictGet(s, "width"));
                        info.Height = IntVal(DictGet(s, "height"));
                        double fps = ParseFps(StrVal(DictGet(s, "avg_frame_rate")));
                        if (fps <= 0) fps = ParseFps(StrVal(DictGet(s, "r_frame_rate")));
                        info.Fps = fps;
                        if (info.DurationSeconds <= 0)
                            info.DurationSeconds = DoubleVal(DictGet(s, "duration"));
                    }
                    else if (type == "audio")
                    {
                        var a = new AudioStreamInfo();
                        a.Index = audioOrd++;
                        a.Codec = codec;
                        a.Profile = StrVal(DictGet(s, "profile"));
                        a.Channels = IntVal(DictGet(s, "channels"));
                        a.ChannelLayout = StrVal(DictGet(s, "channel_layout"));
                        a.BitRate = LongVal(DictGet(s, "bit_rate"));
                        int sr;
                        if (int.TryParse(StrVal(DictGet(s, "sample_rate")), NumberStyles.Integer, CultureInfo.InvariantCulture, out sr))
                            a.SampleRate = sr;
                        if (tags != null)
                        {
                            a.Language = StrVal(DictGet(tags, "language"));
                            a.Title = StrVal(DictGet(tags, "title"));
                        }
                        info.Audio.Add(a);
                    }
                    else if (type == "subtitle")
                    {
                        var sub = new SubtitleStreamInfo();
                        sub.Index = subOrd++;
                        sub.Codec = codec;
                        var sdisp = DictGet(s, "disposition") as Dictionary<string, object>;
                        if (sdisp != null) sub.IsDefault = IntVal(DictGet(sdisp, "default")) != 0;
                        if (tags != null)
                        {
                            sub.Language = StrVal(DictGet(tags, "language"));
                            sub.Title = StrVal(DictGet(tags, "title"));
                        }
                        info.Subtitles.Add(sub);
                    }
                }
            }
            return info;
        }

        private static MediaInfo ProbeByFfmpeg(string ffmpeg, string file)
        {
            string args = "-hide_banner -i " + FixEngine.QuoteArg(file);
            int code;
            string text = ReadProcess(ffmpeg, args, out code);
            if (string.IsNullOrEmpty(text)) return null;
            var info = new MediaInfo();
            info.Probed = true;
            string[] lines = text.Replace("\r", "").Split('\n');
            int audioOrd = 0, subOrd = 0;
            for (int i = 0; i < lines.Length; i++)
            {
                string ln = lines[i].Trim();
                if (ln.StartsWith("Input #", StringComparison.Ordinal) && info.FormatName.Length == 0)
                {
                    Match im = Regex.Match(ln, @"Input #\d+,\s*(.+),\s*from\b");
                    if (im.Success) info.FormatName = im.Groups[1].Value.Trim();
                }
                else if (ln.StartsWith("Duration:", StringComparison.Ordinal) && info.DurationSeconds <= 0)
                {
                    Match m = Regex.Match(ln, @"Duration:\s*(\d+):(\d+):([\d.]+)");
                    if (m.Success)
                    {
                        info.DurationSeconds = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * 3600
                            + int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) * 60
                            + double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
                    }
                    Match bm = Regex.Match(ln, @"bitrate:\s*(\d+)\s*kb/s");
                    if (bm.Success) info.BitRate = long.Parse(bm.Groups[1].Value, CultureInfo.InvariantCulture) * 1000;
                }
                else if (ln.StartsWith("Stream #", StringComparison.Ordinal))
                {
                    string lang = "";
                    Match lm = Regex.Match(ln, @"Stream #\d+:\d+(?:\(([^)]+)\))?");
                    if (lm.Success && lm.Groups[1].Success) lang = lm.Groups[1].Value;
                    if (ln.IndexOf("Video:", StringComparison.Ordinal) >= 0 && info.VideoCodec.Length == 0)
                    {
                        Match m = Regex.Match(ln, @"Video:\s*([A-Za-z0-9_]+)(?:\s*\(([^)]+)\))?");
                        if (m.Success)
                        {
                            info.VideoCodec = m.Groups[1].Value;
                            if (m.Groups[2].Success) info.VideoProfile = m.Groups[2].Value.Trim();
                        }
                        Match pm = Regex.Match(ln, @"\b(yuv[a-z0-9]+|nv12|nv21|p010[a-z0-9]*|rgb[a-z0-9]*|bgr[a-z0-9]*)\b");
                        if (pm.Success) info.PixFmt = pm.Groups[1].Value;
                        Match dm = Regex.Match(ln, @"(\d{2,5})x(\d{2,5})");
                        if (dm.Success)
                        {
                            info.Width = int.Parse(dm.Groups[1].Value, CultureInfo.InvariantCulture);
                            info.Height = int.Parse(dm.Groups[2].Value, CultureInfo.InvariantCulture);
                        }
                        Match fm = Regex.Match(ln, @"([\d.]+)\s*fps");
                        if (fm.Success) info.Fps = double.Parse(fm.Groups[1].Value, CultureInfo.InvariantCulture);
                        Match brv = Regex.Match(ln, @"(\d+)\s*kb/s");
                        if (brv.Success) info.VideoBitRate = long.Parse(brv.Groups[1].Value, CultureInfo.InvariantCulture) * 1000;
                    }
                    else if (ln.IndexOf("Audio:", StringComparison.Ordinal) >= 0)
                    {
                        var a = new AudioStreamInfo();
                        a.Index = audioOrd++;
                        a.Language = lang;
                        Match m = Regex.Match(ln, @"Audio:\s*([A-Za-z0-9_]+)(?:\s*\(([^)]+)\))?");
                        if (m.Success)
                        {
                            a.Codec = m.Groups[1].Value;
                            if (m.Groups[2].Success) a.Profile = m.Groups[2].Value.Trim();
                        }
                        Match cm = Regex.Match(ln, @"(\d+)\s*channels?");
                        if (cm.Success) a.Channels = int.Parse(cm.Groups[1].Value, CultureInfo.InvariantCulture);
                        else if (ln.IndexOf("stereo", StringComparison.OrdinalIgnoreCase) >= 0) { a.Channels = 2; a.ChannelLayout = "stereo"; }
                        else if (ln.IndexOf("mono", StringComparison.OrdinalIgnoreCase) >= 0) { a.Channels = 1; a.ChannelLayout = "mono"; }
                        Match sm = Regex.Match(ln, @"(\d+)\s*Hz");
                        if (sm.Success) a.SampleRate = int.Parse(sm.Groups[1].Value, CultureInfo.InvariantCulture);
                        Match bm = Regex.Match(ln, @"(\d+)\s*kb/s");
                        if (bm.Success) a.BitRate = long.Parse(bm.Groups[1].Value, CultureInfo.InvariantCulture) * 1000;
                        info.Audio.Add(a);
                    }
                    else if (ln.IndexOf("Subtitle:", StringComparison.Ordinal) >= 0)
                    {
                        var sub = new SubtitleStreamInfo();
                        sub.Index = subOrd++;
                        sub.Language = lang;
                        Match m = Regex.Match(ln, @"Subtitle:\s*([A-Za-z0-9_]+)");
                        if (m.Success) sub.Codec = m.Groups[1].Value;
                        info.Subtitles.Add(sub);
                    }
                }
            }
            return info;
        }
    }

    /// <summary>硬件编码器探测结果（按 编码格式+硬件家族 缓存）。</summary>
    internal class HardwareProbe
    {
        private readonly Dictionary<string, string> _status = new Dictionary<string, string>();

        private static string Key(VideoCodecKind c, HardwareKind h)
        {
            return ((int)c).ToString(CultureInfo.InvariantCulture) + "|" + ((int)h).ToString(CultureInfo.InvariantCulture);
        }

        internal void Set(VideoCodecKind c, HardwareKind h, bool ok, string reason)
        {
            _status[Key(c, h)] = ok ? "" : (string.IsNullOrEmpty(reason) ? "不可用" : reason);
        }

        public bool IsAvailable(VideoCodecKind c, HardwareKind h)
        {
            if (h == HardwareKind.None) return false;
            string v;
            return _status.TryGetValue(Key(c, h), out v) && v.Length == 0;
        }

        public string Reason(VideoCodecKind c, HardwareKind h)
        {
            if (h == HardwareKind.None) return "未选择硬件编码器";
            string v;
            if (!_status.TryGetValue(Key(c, h), out v)) return "未探测";
            return v.Length == 0 ? "可用" : v;
        }

        public List<HardwareKind> AvailableFor(VideoCodecKind c)
        {
            var list = new List<HardwareKind>();
            if (IsAvailable(c, HardwareKind.Nvenc)) list.Add(HardwareKind.Nvenc);
            if (IsAvailable(c, HardwareKind.Qsv)) list.Add(HardwareKind.Qsv);
            if (IsAvailable(c, HardwareKind.Amf)) list.Add(HardwareKind.Amf);
            if (IsAvailable(c, HardwareKind.Mf)) list.Add(HardwareKind.Mf);
            return list;
        }

        public HardwareKind FirstAvailable(VideoCodecKind c)
        {
            List<HardwareKind> a = AvailableFor(c);
            return a.Count > 0 ? a[0] : HardwareKind.None;
        }

        public string Describe(VideoCodecKind c)
        {
            List<HardwareKind> a = AvailableFor(c);
            if (a.Count == 0) return VideoCodecLabel(c) + "：未检测到可用硬件编码器";
            var parts = new List<string>();
            for (int i = 0; i < a.Count; i++) parts.Add(EncodePlanner.HardwareLabel(a[i]));
            return VideoCodecLabel(c) + " 可用硬件编码器：" + string.Join("、", parts.ToArray());
        }

        private static string VideoCodecLabel(VideoCodecKind c) { return EncodePlanner.VideoCodecLabel(c); }
    }

    internal class EncodeResult
    {
        public int ExitCode = -1;
        public double Seconds;
        public string OutputPath = "";
        public string WritePath = "";
        public bool HardwareFallback;
        public string Error = "";
        public List<string> Lines = new List<string>();
        public List<string> Warnings = new List<string>();
    }

    /// <summary>
    /// 硬件能力探测（视频编码/解码/GPU 缩放/10bit + 硬件编码器矩阵）。
    /// 仅在启动页每天探测一次，结果以标准 XML 保存到程序目录 hardware_capability.xml；
    /// 其他窗体只读（GetCached / HardwareFor），不再进行任何真实探测。
    /// 关键：结论必须来自程序自身运行环境下的真实短编码，不能靠环境推断。
    /// </summary>
    internal static class GpuCapabilityProbe
    {
        private static readonly object _gate = new object();
        private static readonly object _probeLock = new object();
        private static GpuCapability _cached;
        private static string _cachedKey = "";
        private static bool _probing;
        private const int TimeoutMs = 8000;
        private const string CapabilityFileName = "hardware_capability.xml";

        public static string CachePath
        {
            get { return Path.Combine(AppConfig.Root, CapabilityFileName); }
        }

        private static string Today()
        {
            return DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        /// <summary>能力快照是否为当天探测（每天更新一次的判定）。</summary>
        public static bool IsFreshToday(GpuCapability cap)
        {
            return cap != null && string.Equals(cap.ProbeDate ?? "", Today(), StringComparison.Ordinal);
        }

        /// <summary>读取 ffmpeg 版本首行（不依赖 FfmpegManager，便于纯代码测试项目复用）。</summary>
        private static string ReadVersion(string ff)
        {
            try
            {
                var psi = new ProcessStartInfo();
                psi.FileName = ff;
                psi.Arguments = "-hide_banner -version";
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                using (var p = new Process())
                {
                    p.StartInfo = psi;
                    p.Start();
                    string line = p.StandardOutput.ReadLine();
                    p.StandardOutput.ReadToEnd();
                    p.StandardError.ReadToEnd();
                    if (!p.WaitForExit(4000)) { try { p.Kill(); } catch { } }
                    return line ?? "";
                }
            }
            catch { return ""; }
        }

        public static string MakeKey(string ffmpegExe)
        {
            string ver = "";
            try { ver = ReadVersion(ffmpegExe); } catch { }
            long size = 0;
            long ticks = 0;
            try
            {
                var fi = new FileInfo(ffmpegExe);
                size = fi.Length;
                ticks = fi.LastWriteTimeUtc.Ticks;
            }
            catch { }
            return (ffmpegExe ?? "") + "|" + ver + "|" + size.ToString(CultureInfo.InvariantCulture)
                + "|" + ticks.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>只读获取能力（内存 → 程序目录 XML）；绝不启动探测。若启动页探测正在进行则等待其结束。</summary>
        public static GpuCapability GetCached(string ffmpegExe)
        {
            if (string.IsNullOrEmpty(ffmpegExe)) return new GpuCapability();
            lock (_gate)
            {
                DateTime deadline = DateTime.UtcNow.AddSeconds(90);
                while (_probing)
                {
                    int ms = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
                    if (ms <= 0) break;
                    Monitor.Wait(_gate, ms);
                }
                if (_cached != null) return _cached;
            }
            lock (_probeLock)
            {
                lock (_gate) { if (_cached != null) return _cached; }
                GpuCapability cap = LoadXml(CachePath);
                if (cap != null)
                {
                    lock (_gate)
                    {
                        if (_cached == null) { _cached = cap; _cachedKey = cap.Key; }
                        return _cached;
                    }
                }
                return new GpuCapability();
            }
        }

        /// <summary>从能力快照还原硬件编码器矩阵（供重编码窗体显示与判定，不触发探测）。</summary>
        public static HardwareProbe HardwareFor(GpuCapability cap)
        {
            var hp = new HardwareProbe();
            if (cap == null || cap.Hardware == null) return hp;
            for (int i = 0; i < cap.Hardware.Count; i++)
            {
                HwProbeItem it = cap.Hardware[i];
                if (it == null) continue;
                VideoCodecKind codec;
                HardwareKind hw;
                if (!Enum.TryParse<VideoCodecKind>(it.Codec, true, out codec)) continue;
                if (!Enum.TryParse<HardwareKind>(it.Hardware, true, out hw)) continue;
                hp.Set(codec, hw, it.Available, it.Available ? "" : it.Reason);
            }
            return hp;
        }

        /// <summary>启动页专用：当天已探测且 FFmpeg 未变 → 直接读缓存；否则完整探测一次并写回程序目录 XML。</summary>
        public static GpuCapability GetOrProbeDaily(string ffmpegExe, out bool probed)
        {
            probed = false;
            if (string.IsNullOrEmpty(ffmpegExe) || !File.Exists(ffmpegExe)) return new GpuCapability();
            string key = MakeKey(ffmpegExe);
            lock (_gate)
            {
                if (_cached != null && _cachedKey == key && IsFreshToday(_cached)) return _cached;
            }
            lock (_probeLock)
            {
                lock (_gate)
                {
                    if (_cached != null && _cachedKey == key && IsFreshToday(_cached)) return _cached;
                }
                GpuCapability disk = LoadXml(CachePath);
                if (disk != null && string.Equals(disk.Key, key, StringComparison.Ordinal) && IsFreshToday(disk))
                {
                    lock (_gate) { _cached = disk; _cachedKey = key; }
                    return disk;
                }
                lock (_gate) { _probing = true; }
                try
                {
                    GpuCapability cap = Probe(ffmpegExe, key);
                    cap.ProbeDate = Today();
                    cap.ProbeTime = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                    SaveXml(CachePath, cap);
                    lock (_gate) { _cached = cap; _cachedKey = key; }
                    probed = true;
                    return cap;
                }
                finally
                {
                    lock (_gate) { _probing = false; Monitor.PulseAll(_gate); }
                }
            }
        }

        public static GpuCapability GetOrProbeDaily(string ffmpegExe)
        {
            bool probed;
            return GetOrProbeDaily(ffmpegExe, out probed);
        }

        /// <summary>把能力快照写成标准 XML（UTF-8 无 BOM；先写临时文件再原子替换）。</summary>
        public static bool SaveXml(string path, GpuCapability cap)
        {
            if (string.IsNullOrEmpty(path) || cap == null) return false;
            try
            {
                XmlDocument doc = new XmlDocument();
                XmlElement root = doc.CreateElement("hardware_capability");
                doc.AppendChild(root);
                AddEl(doc, root, "ProbeDate", cap.ProbeDate ?? "");
                AddEl(doc, root, "ProbeTime", cap.ProbeTime ?? "");
                AddEl(doc, root, "FfmpegKey", cap.Key ?? "");
                AddEl(doc, root, "FfmpegVersion", cap.FfmpegVersion ?? "");
                AddList(doc, root, "Decoders", cap.Decoders);
                AddList(doc, root, "GpuScalers", cap.GpuScalers);
                AddList(doc, root, "Encoders", cap.Encoders);
                AddList(doc, root, "TenBitEncoders", cap.TenBitEncoders);
                AddList(doc, root, "HwPresetList", cap.HwPresetList);
                XmlElement hw = doc.CreateElement("HardwareProbe");
                root.AppendChild(hw);
                if (cap.Hardware != null)
                {
                    for (int i = 0; i < cap.Hardware.Count; i++)
                    {
                        HwProbeItem it = cap.Hardware[i];
                        if (it == null) continue;
                        XmlElement e = doc.CreateElement("Item");
                        hw.AppendChild(e);
                        AddEl(doc, e, "Codec", it.Codec ?? "");
                        AddEl(doc, e, "Hardware", it.Hardware ?? "");
                        AddEl(doc, e, "Available", it.Available ? "true" : "false");
                        AddEl(doc, e, "Reason", it.Reason ?? "");
                    }
                }
                AddEl(doc, root, "DescribeText", cap.DescribeText ?? "");
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                string tmp = path + ".tmp";
                XmlWriterSettings ws = new XmlWriterSettings();
                ws.Indent = true;
                ws.IndentChars = "  ";
                ws.Encoding = new UTF8Encoding(false);
                using (XmlWriter w = XmlWriter.Create(tmp, ws))
                {
                    doc.Save(w);
                }
                if (File.Exists(path)) File.Delete(path);
                File.Move(tmp, path);
                return true;
            }
            catch { return false; }
        }

        /// <summary>读取标准 XML 能力文件（不存在/损坏/根节点不符返回 null）。</summary>
        public static GpuCapability LoadXml(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
                XmlDocument doc = new XmlDocument();
                doc.Load(path);
                XmlElement root = doc.DocumentElement;
                if (root == null || root.Name != "hardware_capability") return null;
                GpuCapability cap = new GpuCapability();
                cap.ProbeDate = StrEl(root, "ProbeDate", "");
                cap.ProbeTime = StrEl(root, "ProbeTime", "");
                cap.Key = StrEl(root, "FfmpegKey", "");
                cap.FfmpegVersion = StrEl(root, "FfmpegVersion", "");
                ReadList(root, "Decoders", cap.Decoders);
                ReadList(root, "GpuScalers", cap.GpuScalers);
                ReadList(root, "Encoders", cap.Encoders);
                ReadList(root, "TenBitEncoders", cap.TenBitEncoders);
                ReadList(root, "HwPresetList", cap.HwPresetList);
                XmlElement hw = ChildEl(root, "HardwareProbe");
                if (hw != null)
                {
                    for (XmlNode n = hw.FirstChild; n != null; n = n.NextSibling)
                    {
                        XmlElement e = n as XmlElement;
                        if (e == null || e.Name != "Item") continue;
                        HwProbeItem it = new HwProbeItem();
                        it.Codec = StrEl(e, "Codec", "");
                        it.Hardware = StrEl(e, "Hardware", "");
                        it.Available = string.Equals(StrEl(e, "Available", "false"), "true", StringComparison.OrdinalIgnoreCase);
                        it.Reason = StrEl(e, "Reason", "");
                        cap.Hardware.Add(it);
                    }
                }
                cap.DescribeText = StrEl(root, "DescribeText", "");
                if (string.IsNullOrEmpty(cap.Key) && string.IsNullOrEmpty(cap.FfmpegVersion)) return null;
                return cap;
            }
            catch { return null; }
        }

        private static void AddEl(XmlDocument doc, XmlElement parent, string name, string value)
        {
            XmlElement e = doc.CreateElement(name);
            e.InnerText = value ?? "";
            parent.AppendChild(e);
        }

        private static void AddList(XmlDocument doc, XmlElement parent, string name, List<string> items)
        {
            XmlElement e = doc.CreateElement(name);
            parent.AppendChild(e);
            if (items == null) return;
            for (int i = 0; i < items.Count; i++)
            {
                XmlElement it = doc.CreateElement("Item");
                it.InnerText = items[i] ?? "";
                e.AppendChild(it);
            }
        }

        private static void ReadList(XmlElement parent, string name, List<string> target)
        {
            XmlElement e = ChildEl(parent, name);
            if (e == null) return;
            for (XmlNode n = e.FirstChild; n != null; n = n.NextSibling)
            {
                XmlElement it = n as XmlElement;
                if (it != null && it.Name == "Item") target.Add(it.InnerText ?? "");
            }
        }

        private static XmlElement ChildEl(XmlElement parent, string name)
        {
            if (parent == null) return null;
            for (XmlNode n = parent.FirstChild; n != null; n = n.NextSibling)
            {
                XmlElement e = n as XmlElement;
                if (e != null && e.Name == name) return e;
            }
            return null;
        }

        private static string StrEl(XmlElement parent, string name, string def)
        {
            XmlElement e = ChildEl(parent, name);
            return e == null ? def : (e.InnerText ?? "");
        }

        private static GpuCapability Probe(string ff, string key)
        {
            var cap = new GpuCapability();
            cap.Key = key;
            try { cap.FfmpegVersion = ReadVersion(ff); } catch { }
            string sample = "";
            try
            {
                Directory.CreateDirectory(AppConfig.TempRoot);
                sample = Path.Combine(AppConfig.TempRoot, "_cap_probe.mp4");
                var mk = new List<string>();
                mk.Add("-hide_banner"); mk.Add("-loglevel"); mk.Add("error");
                mk.Add("-f"); mk.Add("lavfi");
                mk.Add("-i"); mk.Add("testsrc=size=320x240:rate=25:duration=0.6");
                mk.Add("-c:v"); mk.Add("libx264"); mk.Add("-pix_fmt"); mk.Add("yuv420p");
                mk.Add("-y"); mk.Add(sample);
                var e0 = new List<string>();
                EncodeEngine.RunSimple(ff, mk, TimeoutMs, e0);
                if (!File.Exists(sample)) sample = "";
            }
            catch { sample = ""; }

            // 视频编码器：复用既有 HardwareProbe（2 格式 × 4 硬件家族），同时记录完整矩阵与失败原因
            try
            {
                HardwareProbe hp = EncodeEngine.ProbeHardware(ff);
                var codecs = new List<VideoCodecKind>();
                codecs.Add(VideoCodecKind.H264); codecs.Add(VideoCodecKind.H265);
                var hws = new List<HardwareKind>();
                hws.Add(HardwareKind.Nvenc); hws.Add(HardwareKind.Qsv);
                hws.Add(HardwareKind.Amf); hws.Add(HardwareKind.Mf);
                for (int ci = 0; ci < codecs.Count; ci++)
                {
                    for (int hi = 0; hi < hws.Count; hi++)
                    {
                        bool ok = hp.IsAvailable(codecs[ci], hws[hi]);
                        HwProbeItem item = new HwProbeItem();
                        item.Codec = codecs[ci].ToString();
                        item.Hardware = hws[hi].ToString();
                        item.Available = ok;
                        item.Reason = ok ? "" : hp.Reason(codecs[ci], hws[hi]);
                        cap.Hardware.Add(item);
                        if (ok)
                        {
                            string enc = EncodePlanner.VideoEncoderName(codecs[ci], true, hws[hi]);
                            cap.Encoders.Add(enc);
                            cap.HwPresetList.Add(EncodePlanner.HardwareLabel(hws[hi]));
                        }
                    }
                }
            }
            catch { }

            // 硬件解码：只对真实短片实测
            var decoders = new List<string>();
            decoders.Add("cuda"); decoders.Add("qsv"); decoders.Add("d3d11va");
            decoders.Add("d3d12va"); decoders.Add("dxva2"); decoders.Add("amf");
            if (sample.Length > 0)
            {
                for (int i = 0; i < decoders.Count; i++)
                {
                    var a = new List<string>();
                    a.Add("-hide_banner"); a.Add("-loglevel"); a.Add("error");
                    a.Add("-hwaccel"); a.Add(decoders[i]);
                    a.Add("-i"); a.Add(sample);
                    a.Add("-frames:v"); a.Add("5");
                    a.Add("-f"); a.Add("null"); a.Add("-");
                    var e = new List<string>();
                    if (EncodeEngine.RunSimple(ff, a, TimeoutMs, e) == 0) cap.Decoders.Add(decoders[i]);
                }
            }

            // GPU 缩放：需与解码帧格式、编码器组成完整链路实测
            if (sample.Length > 0)
            {
                if (cap.HasDecoder("qsv") && cap.HasEncoder("hevc_qsv"))
                {
                    var a = new List<string>();
                    a.Add("-hide_banner"); a.Add("-loglevel"); a.Add("error");
                    a.Add("-hwaccel"); a.Add("qsv"); a.Add("-hwaccel_output_format"); a.Add("qsv");
                    a.Add("-i"); a.Add(sample); a.Add("-frames:v"); a.Add("5");
                    a.Add("-vf"); a.Add("fps=25,vpp_qsv=w=160:h=120:format=nv12");
                    a.Add("-c:v"); a.Add("hevc_qsv"); a.Add("-pix_fmt"); a.Add("nv12");
                    a.Add("-f"); a.Add("null"); a.Add("-");
                    var e = new List<string>();
                    if (EncodeEngine.RunSimple(ff, a, TimeoutMs, e) == 0) cap.GpuScalers.Add("vpp_qsv");
                }
                if (cap.HasDecoder("cuda") && cap.HasEncoder("hevc_nvenc"))
                {
                    var a = new List<string>();
                    a.Add("-hide_banner"); a.Add("-loglevel"); a.Add("error");
                    a.Add("-hwaccel"); a.Add("cuda"); a.Add("-hwaccel_output_format"); a.Add("cuda");
                    a.Add("-i"); a.Add(sample); a.Add("-frames:v"); a.Add("5");
                    a.Add("-vf"); a.Add("scale_cuda=w=160:h=120:format=nv12");
                    a.Add("-c:v"); a.Add("hevc_nvenc");
                    a.Add("-f"); a.Add("null"); a.Add("-");
                    var e = new List<string>();
                    if (EncodeEngine.RunSimple(ff, a, TimeoutMs, e) == 0) cap.GpuScalers.Add("scale_cuda");
                }
            }

            // 10bit 输出能力（按编码器名实测）
            var enc10 = new List<string>();
            enc10.Add("hevc_qsv"); enc10.Add("hevc_nvenc"); enc10.Add("h264_qsv"); enc10.Add("h264_nvenc");
            enc10.Add("libx265"); enc10.Add("libx264");
            if (sample.Length > 0)
            {
                for (int i = 0; i < enc10.Count; i++)
                {
                    string enc = enc10[i];
                    if (enc.IndexOf("qsv") >= 0 || enc.IndexOf("nvenc") >= 0)
                        if (!cap.HasEncoder(enc)) continue;
                    var a = new List<string>();
                    a.Add("-hide_banner"); a.Add("-loglevel"); a.Add("error");
                    a.Add("-i"); a.Add(sample); a.Add("-frames:v"); a.Add("5");
                    a.Add("-c:v"); a.Add(enc);
                    a.Add("-pix_fmt"); a.Add(enc == "libx265" || enc == "libx264" ? "yuv420p10le" : "p010le");
                    a.Add("-b:v"); a.Add("500k");
                    a.Add("-f"); a.Add("null"); a.Add("-");
                    var e = new List<string>();
                    if (EncodeEngine.RunSimple(ff, a, TimeoutMs, e) == 0) cap.TenBitEncoders.Add(enc);
                }
            }

            cap.DescribeText = "硬件解码：" + (cap.Decoders.Count > 0 ? string.Join("、", cap.Decoders.ToArray()) : "无")
                + " ｜ GPU 缩放：" + (cap.GpuScalers.Count > 0 ? string.Join("、", cap.GpuScalers.ToArray()) : "无")
                + " ｜ 硬件编码：" + (cap.Encoders.Count > 0 ? string.Join("、", cap.Encoders.ToArray()) : "无");
            if (sample.Length > 0) { try { File.Delete(sample); } catch { } }
            return cap;
        }
    }

    internal static class EncodeEngine
    {
        public const int StoppedExitCode = FixEngine.StoppedExitCode;

        private static readonly Regex ReTime =
            new Regex(@"time=\s*(\d+):(\d+):([\d.]+)", RegexOptions.Compiled);

        private static HardwareProbe _cachedProbe;
        private static string _cachedProbeExe;

        public static HardwareProbe ProbeHardware(string ffmpegExe)
        {
            if (_cachedProbe != null && string.Equals(_cachedProbeExe, ffmpegExe, StringComparison.OrdinalIgnoreCase))
                return _cachedProbe;

            var probe = new HardwareProbe();
            if (!string.IsNullOrEmpty(ffmpegExe) && File.Exists(ffmpegExe))
            {
                var codecs = new List<VideoCodecKind>();
                codecs.Add(VideoCodecKind.H264);
                codecs.Add(VideoCodecKind.H265);
                var hws = new List<HardwareKind>();
                hws.Add(HardwareKind.Nvenc);
                hws.Add(HardwareKind.Qsv);
                hws.Add(HardwareKind.Amf);
                hws.Add(HardwareKind.Mf);
                for (int ci = 0; ci < codecs.Count; ci++)
                {
                    for (int hi = 0; hi < hws.Count; hi++)
                    {
                        string enc = EncodePlanner.VideoEncoderName(codecs[ci], true, hws[hi]);
                        string reason;
                        bool ok = TestEncoder(ffmpegExe, enc, out reason);
                        probe.Set(codecs[ci], hws[hi], ok, reason);
                    }
                }
            }
            _cachedProbe = probe;
            _cachedProbeExe = ffmpegExe;
            return probe;
        }

        private static bool TestEncoder(string ffmpegExe, string encoder, out string reason)
        {
            // 部分硬件编码器（如 QSV/AMF）对默认像素格式敏感：默认失败时依次尝试常见硬件像素格式，
            // 任一成功即视为可用，避免把可用编码器误判为不可用。
            string[] pixList = new string[3];
            pixList[0] = "";
            pixList[1] = "nv12";
            pixList[2] = "p010le";
            reason = "";
            string lastReason = "";
            for (int pi = 0; pi < pixList.Length; pi++)
            {
                var args = new List<string>();
                args.Add("-hide_banner");
                args.Add("-loglevel"); args.Add("error");
                args.Add("-f"); args.Add("lavfi");
                args.Add("-i"); args.Add("testsrc=size=320x240:rate=25:duration=0.4");
                args.Add("-frames:v"); args.Add("5");
                args.Add("-c:v"); args.Add(encoder);
                if (pixList[pi].Length > 0) { args.Add("-pix_fmt"); args.Add(pixList[pi]); }
                args.Add("-f"); args.Add("null");
                args.Add("-");
                var errLines = new List<string>();
                int exit = RunSimple(ffmpegExe, args, 12000, errLines);
                if (exit == 0) { reason = ""; return true; }
                string r = "";
                for (int i = 0; i < errLines.Count; i++)
                {
                    string ln = errLines[i].Trim();
                    if (ln.Length == 0) continue;
                    if (ln.IndexOf("Copyright", StringComparison.Ordinal) >= 0) continue;
                    // 去掉 ffmpeg 的 "@ 0000..." 上下文部分，保留可读错误
                    int at = ln.IndexOf("] ", StringComparison.Ordinal);
                    if (at > 0) ln = ln.Substring(at + 2);
                    r = ln;
                    if (r.Length > 120) r = r.Substring(0, 120);
                    break;
                }
                if (r.Length == 0) r = "探测失败（退出码 " + exit.ToString(CultureInfo.InvariantCulture) + "）";
                if (lastReason.Length == 0) lastReason = r;
            }
            reason = lastReason.Length > 0 ? lastReason : "探测失败";
            return false;
        }

        internal static int RunSimple(string exe, List<string> args, int timeoutMs, List<string> errLines)
        {
            int exit = -1;
            var psi = new ProcessStartInfo();
            psi.FileName = exe;
            psi.Arguments = FixEngine.ArgString(args);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;
            Process p = new Process();
            p.StartInfo = psi;
            object gate = new object();
            p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
            {
                if (e.Data == null) return;
                lock (gate) { errLines.Add(e.Data); }
            };
            try
            {
                p.Start();
                p.BeginErrorReadLine();
                p.BeginOutputReadLine();
                if (!p.WaitForExit(timeoutMs))
                {
                    try { p.Kill(); } catch { }
                    lock (gate) { errLines.Add("探测超时"); }
                    exit = -2;
                }
                else
                {
                    try { exit = p.ExitCode; } catch { exit = -1; }
                }
                try { p.WaitForExit(); } catch { }
            }
            catch (Exception ex)
            {
                lock (gate) { errLines.Add("[执行异常] " + ex.Message); }
                exit = -1;
            }
            finally
            {
                try { p.Dispose(); } catch { }
            }
            return exit;
        }

        private static string ArgString(List<string> args) { return FixEngine.ArgString(args); }

        /// <summary>
        /// 编码一个任务（自动处理硬件失败回退软件一次、覆盖模式临时文件+原子替换、字幕抽取临时文件）。
        /// task 必须是已 NormalizeTask 且 EffectiveTargetPath 已确定为本次实际目标的副本。
        /// </summary>
        public static EncodeResult EncodeTask(
            string ffmpeg, EncodeTask task,
            Action<string> onFfLine, Action<int> onProgress, Action<string> onNotice,
            Func<bool> shouldStop, Action<Process> registerProcess)
        {
            var result = new EncodeResult();
            if (task == null || task.Settings == null) { result.Error = "任务为空"; return result; }
            var swTotal = Stopwatch.StartNew();

            // 封面（v2.6）：编码前先把图片文件或源视频某一帧归一化为成片分辨率与格式的临时封面文件；
            // 同一任务的多级重试复用同一文件，结束时统一清理；失败直接报错（不重试、不编码）。
            string coverPath = "";
            if (task.HasCover)
            {
                string coverErr = CoverPlanner.Validate(task);
                if (coverErr.Length > 0)
                {
                    result.ExitCode = -1;
                    result.Error = "封面不可用：" + coverErr;
                    result.Seconds = swTotal.Elapsed.TotalSeconds;
                    return result;
                }
                coverPath = CoverPlanner.NormalizedPath(task);
                CoverPlanner.DeleteNormalized(coverPath);
                var coverErrLines = new List<string>();
                int coverExit = -1;
                try
                {
                    EnsureDir(coverPath);
                    List<string> coverArgs = CoverPlanner.BuildNormalizeArgs(task, coverPath);
                    coverExit = RunSimple(ffmpeg, coverArgs, 60000, coverErrLines);
                }
                catch (Exception ex)
                {
                    coverErrLines.Add(ex.Message);
                }
                if (coverExit != 0 || !File.Exists(coverPath))
                {
                    for (int z = 0; z < coverErrLines.Count; z++)
                        if (onFfLine != null) onFfLine(coverErrLines[z].Trim());
                    CoverPlanner.DeleteNormalized(coverPath);
                    result.ExitCode = coverExit == 0 ? -1 : coverExit;
                    result.Error = "封面生成失败（" + (task.Cover.Mode == CoverMode.Frame ? "视频取帧" : "图片转换") + "，退出码 "
                        + coverExit.ToString(CultureInfo.InvariantCulture) + "）";
                    result.Seconds = swTotal.Elapsed.TotalSeconds;
                    return result;
                }
            }
            try
            {
                return EncodeTaskCore(ffmpeg, task, onFfLine, onProgress, onNotice, shouldStop, registerProcess, result, swTotal);
            }
            finally
            {
                CoverPlanner.DeleteNormalized(coverPath);
            }
        }

        private static EncodeResult EncodeTaskCore(
            string ffmpeg, EncodeTask task,
            Action<string> onFfLine, Action<int> onProgress, Action<string> onNotice,
            Func<bool> shouldStop, Action<Process> registerProcess, EncodeResult result, Stopwatch swTotal)
        {
            // 三级回退：全 GPU → 软解+硬编码 → 全软。只有实际存在 GPU 链路时才需要逐级尝试。
            GpuPathPlan planned = EncodePlanner.PlanGpuPath(task, task.Capability, false);
            int attempts = planned.Tier == 1 ? 3 : (planned.Tier == 2 ? 2 : 1);
            for (int attempt = 0; attempt < attempts; attempt++)
            {
                if (shouldStop != null && shouldStop())
                {
                    result.ExitCode = StoppedExitCode;
                    result.Error = "已停止";
                    return result;
                }
                int tier = attempt == 0 ? 0 : (attempt == 1 ? (planned.Tier == 1 ? 2 : 3) : 3);
                bool forceSoftware = tier == 3;
                EncodeCommand cmd = EncodePlanner.BuildCommand(task, forceSoftware, tier);
                for (int w = 0; w < cmd.Warnings.Count; w++)
                {
                    if (!result.Warnings.Contains(cmd.Warnings[w])) result.Warnings.Add(cmd.Warnings[w]);
                    if (onNotice != null) onNotice(cmd.Warnings[w]);
                }
                result.WritePath = cmd.WritePath;

                // 1) 字幕抽取（内嵌文本轨 → 临时字幕文件）
                string extractError = "";
                if (cmd.Extracts.Count > 0)
                {
                    try { Directory.CreateDirectory(AppConfig.TempRoot); } catch { }
                    for (int ei = 0; ei < cmd.Extracts.Count; ei++)
                    {
                        SubtitleExtract ex = cmd.Extracts[ei];
                        List<string> exArgs = EncodePlanner.BuildExtractArgs(ex);
                        var exErr = new List<string>();
                        int exCode = RunSimple(ffmpeg, exArgs, 30000, exErr);
                        if (exCode != 0 || !File.Exists(ex.Output))
                        {
                            extractError = "字幕抽取失败（退出码 " + exCode.ToString(CultureInfo.InvariantCulture) + "）";
                            for (int z = 0; z < exErr.Count; z++)
                                if (onFfLine != null) onFfLine(exErr[z].Trim());
                            break;
                        }
                    }
                }
                if (extractError.Length > 0)
                {
                    CleanupExtracts(cmd);
                    result.ExitCode = -1;
                    result.Error = extractError;
                    result.Seconds = swTotal.Elapsed.TotalSeconds;
                    return result;
                }

                // 2) 主编码
                EnsureDir(cmd.WritePath);
                bool existedBefore = false;
                long lenBefore = 0;
                DateTime writeBeforeUtc = DateTime.MinValue;
                if (!cmd.DoOverwrite)
                {
                    try
                    {
                        if (File.Exists(cmd.WritePath))
                        {
                            existedBefore = true;
                            var fiBefore = new FileInfo(cmd.WritePath);
                            lenBefore = fiBefore.Length;
                            writeBeforeUtc = fiBefore.LastWriteTimeUtc;
                        }
                    }
                    catch { }
                }
                var lines = new List<string>();
                double totalSeconds = task.HasTrim
                    ? task.TrimDurationSeconds
                    : (task.SourceInfo != null ? task.SourceInfo.DurationSeconds : 0);
                int exit = RunFfmpeg(ffmpeg, cmd.Args, totalSeconds,
                    onFfLine, onProgress, shouldStop, registerProcess, lines);
                result.Lines.AddRange(lines);
                CleanupExtracts(cmd);

                bool success = exit == 0 && File.Exists(cmd.WritePath);
                string commitError = "";
                if (success && cmd.DoOverwrite)
                {
                    try
                    {
                        OutputPlanner.Commit(task.SourcePath, cmd.WritePath);
                    }
                    catch (Exception ex)
                    {
                        success = false;
                        commitError = ex.Message;
                    }
                }
                if (success)
                {
                    swTotal.Stop();
                    result.ExitCode = 0;
                    result.Seconds = swTotal.Elapsed.TotalSeconds;
                    result.OutputPath = cmd.FinalPath;
                    result.WritePath = cmd.WritePath;
                    result.HardwareFallback = attempt > 0;
                    return result;
                }

                // 失败 / 停止：清理半成品
                if (exit == StoppedExitCode)
                {
                    CleanupFailedOutput(task, cmd, existedBefore, lenBefore, writeBeforeUtc);
                    result.ExitCode = StoppedExitCode;
                    result.Seconds = swTotal.Elapsed.TotalSeconds;
                    result.Error = "用户停止";
                    return result;
                }
                CleanupFailedOutput(task, cmd, existedBefore, lenBefore, writeBeforeUtc);
                if (commitError.Length > 0)
                {
                    result.Error = "替换原文件失败：" + commitError;
                    result.ExitCode = exit == 0 ? -1 : exit;
                    result.Seconds = swTotal.Elapsed.TotalSeconds;
                    return result;
                }

                // 逐级降级：全 GPU → 软解+硬编码 → 全软
                if (attempt < attempts - 1)
                {
                    if (onNotice != null)
                        onNotice("第 " + (attempt + 1).ToString(CultureInfo.InvariantCulture)
                            + " 级链路失败（退出码 " + exit.ToString(CultureInfo.InvariantCulture) + "），"
                            + (attempt == 0 && planned.Tier == 1 ? "降级为软解+硬编码重试" : "回退软件编码重试"));
                    continue;
                }
                swTotal.Stop();
                result.ExitCode = exit;
                result.Seconds = swTotal.Elapsed.TotalSeconds;
                result.Error = "ffmpeg 退出码 " + exit.ToString(CultureInfo.InvariantCulture);
                return result;
            }
            result.Seconds = swTotal.Elapsed.TotalSeconds;
            if (result.ExitCode == 0) result.ExitCode = -1;
            return result;
        }

        /// <summary>
        /// 无损复制截取（-ss 输入定位 + -c copy + -t）。成功返回退出码 0 与输出路径；
        /// 停止返回 StoppedExitCode；失败清理半成品并返回 ffmpeg 退出码。
        /// </summary>
        public static EncodeResult CopyTrim(string ffmpeg, string source, string target,
            double start, double end,
            Action<string> onFfLine, Action<int> onProgress,
            Func<bool> shouldStop, Action<Process> registerProcess)
        {
            var result = new EncodeResult();
            result.OutputPath = target;
            result.WritePath = target;
            if (string.IsNullOrEmpty(ffmpeg) || !File.Exists(ffmpeg)) { result.Error = "FFmpeg 不可用"; return result; }
            if (string.IsNullOrEmpty(source) || !File.Exists(source)) { result.Error = "源文件不存在"; return result; }
            if (string.IsNullOrEmpty(target)) { result.Error = "输出路径为空"; return result; }
            var sw = Stopwatch.StartNew();
            List<string> args = TrimPlanner.BuildCopyArgs(source, target, start, end);
            EnsureDir(target);
            bool existedBefore = false;
            long lenBefore = 0;
            DateTime writeBeforeUtc = DateTime.MinValue;
            try
            {
                if (File.Exists(target))
                {
                    existedBefore = true;
                    var fi = new FileInfo(target);
                    lenBefore = fi.Length;
                    writeBeforeUtc = fi.LastWriteTimeUtc;
                }
            }
            catch { }
            var lines = new List<string>();
            int exit = RunFfmpeg(ffmpeg, args, TrimPlanner.DurationFromStartEnd(start, end),
                onFfLine, onProgress, shouldStop, registerProcess, lines);
            sw.Stop();
            result.Lines.AddRange(lines);
            result.Seconds = sw.Elapsed.TotalSeconds;
            bool success = exit == 0 && File.Exists(target);
            if (success) { result.ExitCode = 0; return result; }
            try
            {
                OutputPlanner.DiscardFailedOutput(target, target, OutputMode.SubDirectory,
                    existedBefore, lenBefore, writeBeforeUtc);
            }
            catch { }
            if (exit == StoppedExitCode)
            {
                result.ExitCode = StoppedExitCode;
                result.Error = "用户停止";
                return result;
            }
            result.ExitCode = exit;
            result.Error = "ffmpeg 退出码 " + exit.ToString(CultureInfo.InvariantCulture);
            return result;
        }

        private static void CleanupExtracts(EncodeCommand cmd)
        {
            for (int i = 0; i < cmd.Extracts.Count; i++)
            {
                try { if (File.Exists(cmd.Extracts[i].Output)) File.Delete(cmd.Extracts[i].Output); } catch { }
            }
        }

        private static void CleanupFailedOutput(EncodeTask task, EncodeCommand cmd,
            bool existedBefore, long lenBefore, DateTime writeBeforeUtc)
        {
            if (cmd.DoOverwrite)
            {
                try { OutputPlanner.DiscardWorking(cmd.WritePath, task.SourcePath, OutputMode.Overwrite); } catch { }
            }
            else
            {
                try
                {
                    OutputPlanner.DiscardFailedOutput(cmd.WritePath, cmd.FinalPath, OutputMode.SubDirectory,
                        existedBefore, lenBefore, writeBeforeUtc);
                }
                catch { }
            }
        }

        private static void EnsureDir(string filePath)
        {
            try
            {
                string d = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrEmpty(d) && !Directory.Exists(d)) Directory.CreateDirectory(d);
            }
            catch { }
        }

        private static int RunFfmpeg(
            string exe, List<string> args, double totalSeconds,
            Action<string> onFfLine, Action<int> onProgress,
            Func<bool> shouldStop, Action<Process> registerProcess, List<string> lines)
        {
            double total = totalSeconds;
            DateTime lastPct = DateTime.MinValue;
            int exitCode = -1;
            bool killed = false;

            var psi = new ProcessStartInfo();
            psi.FileName = exe;
            psi.Arguments = FixEngine.ArgString(args);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardError = true;
            psi.RedirectStandardOutput = true;
            psi.StandardErrorEncoding = Encoding.UTF8;
            psi.StandardOutputEncoding = Encoding.UTF8;

            Process p = new Process();
            p.StartInfo = psi;
            object gate = new object();

            p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
            {
                if (e.Data == null) return;
                string line = e.Data;
                lock (gate) { lines.Add(line); }

                bool isProgress = line.IndexOf("time=", StringComparison.Ordinal) >= 0
                    && (line.TrimStart().StartsWith("frame=", StringComparison.Ordinal)
                        || line.TrimStart().StartsWith("size=", StringComparison.Ordinal));
                if (isProgress)
                {
                    if (onProgress != null && total > 0)
                    {
                        Match mt = ReTime.Match(line);
                        if (mt.Success)
                        {
                            DateTime now = DateTime.Now;
                            if ((now - lastPct).TotalMilliseconds >= 200)
                            {
                                lastPct = now;
                                double cur = double.Parse(mt.Groups[1].Value, CultureInfo.InvariantCulture) * 3600
                                    + double.Parse(mt.Groups[2].Value, CultureInfo.InvariantCulture) * 60
                                    + double.Parse(mt.Groups[3].Value, CultureInfo.InvariantCulture);
                                int pct = (int)Math.Min(100, Math.Max(0, cur / total * 100));
                                onProgress(pct);
                            }
                        }
                    }
                    return; // 进度行不写日志、不回调原文
                }
                if (onFfLine != null) onFfLine(line);
            };

            try
            {
                p.Start();
                if (registerProcess != null) registerProcess(p);
                p.BeginErrorReadLine();
                p.BeginOutputReadLine();
                while (!p.HasExited)
                {
                    if (shouldStop != null && shouldStop())
                    {
                        try { p.Kill(); } catch { }
                        killed = true;
                        break;
                    }
                    Thread.Sleep(50);
                }
                try { p.WaitForExit(); } catch { }
                if (killed) exitCode = StoppedExitCode;
                else
                {
                    try { exitCode = p.ExitCode; } catch { exitCode = -1; }
                }
            }
            catch (Exception ex)
            {
                string t = "[执行异常] " + ex.Message;
                lock (gate) { lines.Add(t); }
                if (onFfLine != null) onFfLine(t);
                exitCode = -1;
            }
            finally
            {
                try { p.Dispose(); } catch { }
            }
            return exitCode;
        }
    }

    /// <summary>简单并发任务池：最多 concurrency 个线程同时执行 work(index)。</summary>
    internal static class EncodeBatchRunner
    {
        public static void Run(int count, int concurrency, Func<bool> shouldStop, Action<int> work)
        {
            if (count <= 0 || work == null) return;
            if (concurrency < 1) concurrency = 1;
            if (concurrency > count) concurrency = count;
            object gate = new object();
            int next = -1;
            Exception failure = null;

            var threads = new Thread[concurrency];
            for (int i = 0; i < concurrency; i++)
            {
                var t = new Thread(delegate()
                {
                    try
                    {
                        while (true)
                        {
                            if (shouldStop != null && shouldStop()) break;
                            int idx;
                            lock (gate)
                            {
                                next++;
                                idx = next;
                            }
                            if (idx >= count) break;
                            work(idx);
                        }
                    }
                    catch (Exception ex)
                    {
                        lock (gate) { if (failure == null) failure = ex; }
                    }
                });
                t.IsBackground = true;
                threads[i] = t;
                t.Start();
            }
            for (int i = 0; i < threads.Length; i++) threads[i].Join();
            if (failure != null) throw new AggregateException(failure);
        }
    }

    /// <summary>
    /// 动态批次：固定 workerCap 个工作线程，用 activeLimit 控制同时活跃数（可运行中调整），
    /// acquire() 领取下一个可执行任务；运行中追加任务会被空转的 worker 立即领取。
    /// canFinish() 且全部空闲时队列取空自动收尾。
    /// </summary>
    internal static class DynamicBatchRunner
    {
        public static void Run(int workerCap, Func<int> activeLimit, Func<int?> acquire,
            Func<bool> shouldStop, Func<bool> canFinish, Action<int> work)
        {
            if (work == null) return;
            if (workerCap < 1) workerCap = 1;
            object gate = new object();
            int active = 0;
            bool finished = false;
            Exception failure = null;
            var threads = new Thread[workerCap];
            for (int i = 0; i < workerCap; i++)
            {
                var t = new Thread(delegate()
                {
                    try
                    {
                        while (true)
                        {
                            if (shouldStop != null && shouldStop()) return;
                            lock (gate) { if (finished) return; }
                            int limit = activeLimit != null ? activeLimit() : 1;
                            if (limit < 1) limit = 1;
                            int idx = -1;
                            lock (gate)
                            {
                                if (active < limit)
                                {
                                    int? got = acquire != null ? acquire() : null;
                                    if (got.HasValue) { idx = got.Value; active++; }
                                }
                            }
                            if (idx >= 0)
                            {
                                try { work(idx); }
                                finally { lock (gate) { active--; } }
                                continue;
                            }
                            bool done;
                            lock (gate)
                            {
                                done = finished;
                                if (!done && active == 0 && canFinish != null && canFinish())
                                {
                                    finished = true;
                                    done = true;
                                }
                            }
                            if (done) return;
                            Thread.Sleep(120);
                        }
                    }
                    catch (Exception ex)
                    {
                        lock (gate) { if (failure == null) failure = ex; finished = true; }
                    }
                });
                t.IsBackground = true;
                threads[i] = t;
                t.Start();
            }
            for (int i = 0; i < threads.Length; i++) threads[i].Join();
            if (failure != null) throw new AggregateException(failure);
        }
    }

    /// <summary>单槽进度快照（只读，供 UI 展示进度与预计剩余时间）。</summary>
    internal class SlotInfo
    {
        public string Text;              // null = 空闲
        public int Progress;             // 0..100
        public double ElapsedSeconds;
        public double RemainingSeconds;  // -1 = 无法估算
    }

    /// <summary>按「已用时间 / 进度比例」线性估算剩余时间并格式化为倒计时（纯函数，可回归测试）。</summary>
    internal static class EtaEstimator
    {
        /// <summary>进度 0 或已用时间 &lt;=0 时返回 -1；进度 100 返回 0。</summary>
        public static double RemainingSeconds(double elapsedSeconds, int pct)
        {
            if (elapsedSeconds <= 0 || pct <= 0) return -1;
            if (pct >= 100) return 0;
            double remain = elapsedSeconds * (100.0 - pct) / pct;
            return remain < 0 ? 0 : remain;
        }

        /// <summary>秒数格式化为 HH:MM:SS（向上取整到秒），负数返回 --:--:--，上限 99:59:59。</summary>
        public static string FormatCountdown(double seconds)
        {
            if (seconds < 0) return "--:--:--";
            long total = (long)Math.Ceiling(seconds);
            if (total > 359999) total = 359999;
            long h = total / 3600;
            long m = (total % 3600) / 60;
            long s = total % 60;
            return h.ToString("00", CultureInfo.InvariantCulture) + ":"
                + m.ToString("00", CultureInfo.InvariantCulture) + ":"
                + s.ToString("00", CultureInfo.InvariantCulture);
        }

        /// <summary>进程槽位展示行：空闲「进程 N：空闲」，运行中「进程 N：标签 进度 剩 HH:MM:SS」。</summary>
        public static string FormatSlotLine(int slotNo, SlotInfo info)
        {
            string head = "进程 " + slotNo.ToString(CultureInfo.InvariantCulture) + "：";
            if (info == null || string.IsNullOrEmpty(info.Text)) return head + "空闲";
            string eta = info.RemainingSeconds < 0 ? "--:--:--" : FormatCountdown(info.RemainingSeconds);
            return head + info.Text + " 剩 " + eta;
        }
    }

    /// <summary>线程安全并发槽池：获取即占用，进度更新与释放都在锁内完成；UI 只读快照。</summary>
    internal class SlotPool
    {
        private readonly object _gate = new object();
        private readonly string[] _texts;
        private readonly bool[] _busy;
        private readonly int[] _pct;
        private readonly DateTime[] _startedUtc;

        public SlotPool(int capacity)
        {
            if (capacity < 1) capacity = 1;
            _texts = new string[capacity];
            _busy = new bool[capacity];
            _pct = new int[capacity];
            _startedUtc = new DateTime[capacity];
        }

        public int Capacity { get { return _texts.Length; } }

        /// <summary>占用一个空闲槽；返回槽号，无空闲返回 -1。text 在锁内同步写入，不依赖 UI 回调。</summary>
        public int Acquire(string text)
        {
            lock (_gate)
            {
                for (int i = 0; i < _busy.Length; i++)
                {
                    if (_busy[i]) continue;
                    _busy[i] = true;
                    _texts[i] = text;
                    _pct[i] = 0;
                    _startedUtc[i] = DateTime.UtcNow;
                    return i;
                }
                return -1;
            }
        }

        public void Update(int slot, string text)
        {
            lock (_gate)
            {
                if (slot >= 0 && slot < _texts.Length && _busy[slot]) _texts[slot] = text;
            }
        }

        /// <summary>同步更新文字与进度百分比（0..100），供倒计时估算使用。</summary>
        public void Update(int slot, string text, int pct)
        {
            lock (_gate)
            {
                if (slot >= 0 && slot < _texts.Length && _busy[slot])
                {
                    _texts[slot] = text;
                    _pct[slot] = pct < 0 ? 0 : (pct > 100 ? 100 : pct);
                }
            }
        }

        /// <summary>重试导致进度归零时重置计时起点。</summary>
        public void Restart(int slot)
        {
            lock (_gate)
            {
                if (slot >= 0 && slot < _busy.Length && _busy[slot])
                {
                    _pct[slot] = 0;
                    _startedUtc[slot] = DateTime.UtcNow;
                }
            }
        }

        public void Release(int slot)
        {
            lock (_gate)
            {
                if (slot >= 0 && slot < _texts.Length)
                {
                    _busy[slot] = false;
                    _texts[slot] = null;
                    _pct[slot] = 0;
                }
            }
        }

        public void Reset()
        {
            lock (_gate)
            {
                for (int i = 0; i < _busy.Length; i++)
                {
                    _busy[i] = false;
                    _texts[i] = null;
                    _pct[i] = 0;
                }
            }
        }

        /// <summary>返回前 count 个槽的文字快照（null=空闲）。</summary>
        public string[] Snapshot(int count)
        {
            lock (_gate)
            {
                if (count < 0) count = 0;
                if (count > _texts.Length) count = _texts.Length;
                string[] arr = new string[count];
                for (int i = 0; i < count; i++) arr[i] = _texts[i];
                return arr;
            }
        }

        /// <summary>返回前 count 个槽的进度与倒计时快照（nowUtc 可注入以便回归测试）。</summary>
        public SlotInfo[] SnapshotSlots(int count, DateTime nowUtc)
        {
            lock (_gate)
            {
                if (count < 0) count = 0;
                if (count > _texts.Length) count = _texts.Length;
                SlotInfo[] arr = new SlotInfo[count];
                for (int i = 0; i < count; i++)
                {
                    var s = new SlotInfo();
                    if (_busy[i])
                    {
                        s.Text = _texts[i];
                        s.Progress = _pct[i];
                        s.ElapsedSeconds = (nowUtc - _startedUtc[i]).TotalSeconds;
                        if (s.ElapsedSeconds < 0) s.ElapsedSeconds = 0;
                        s.RemainingSeconds = EtaEstimator.RemainingSeconds(s.ElapsedSeconds, s.Progress);
                    }
                    arr[i] = s;
                }
                return arr;
            }
        }
    }
}
