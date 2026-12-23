using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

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
            string args = "-v error -print_format json -show_format -show_streams " + FixEngine.QuoteArg(file);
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
            }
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
            reason = "";
            var args = new List<string>();
            args.Add("-hide_banner");
            args.Add("-loglevel"); args.Add("error");
            args.Add("-f"); args.Add("lavfi");
            args.Add("-i"); args.Add("testsrc=size=320x240:rate=25:duration=0.4");
            args.Add("-frames:v"); args.Add("5");
            args.Add("-c:v"); args.Add(encoder);
            args.Add("-f"); args.Add("null");
            args.Add("-");
            var errLines = new List<string>();
            int exit = RunSimple(ffmpegExe, args, 12000, errLines);
            if (exit == 0) return true;
            for (int i = 0; i < errLines.Count; i++)
            {
                string ln = errLines[i].Trim();
                if (ln.Length == 0) continue;
                if (ln.IndexOf("Copyright", StringComparison.Ordinal) >= 0) continue;
                // 去掉 ffmpeg 的 "@ 0000..." 上下文部分，保留可读错误
                int at = ln.IndexOf("] ", StringComparison.Ordinal);
                if (at > 0) ln = ln.Substring(at + 2);
                reason = ln;
                if (reason.Length > 120) reason = reason.Substring(0, 120);
                break;
            }
            if (reason.Length == 0) reason = "探测失败（退出码 " + exit.ToString(CultureInfo.InvariantCulture) + "）";
            return false;
        }

        private static int RunSimple(string exe, List<string> args, int timeoutMs, List<string> errLines)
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

            bool canHardware = task.Settings.UseHardware && task.Settings.Hardware != HardwareKind.None;
            int attempts = canHardware ? 2 : 1;
            for (int attempt = 0; attempt < attempts; attempt++)
            {
                if (shouldStop != null && shouldStop())
                {
                    result.ExitCode = StoppedExitCode;
                    result.Error = "已停止";
                    return result;
                }
                bool forceSoftware = attempt == 1;
                EncodeCommand cmd = EncodePlanner.BuildCommand(task, forceSoftware);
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
                int exit = RunFfmpeg(ffmpeg, cmd.Args, task.SourceInfo != null ? task.SourceInfo.DurationSeconds : 0,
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
                    result.HardwareFallback = attempt == 1;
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

                // 硬件尝试失败 → 回退软件重试一次
                if (attempt == 0 && canHardware)
                {
                    if (onNotice != null)
                        onNotice("硬件编码（" + EncodePlanner.VideoCodecLabel(task.Settings.VideoCodec) + " "
                            + EncodePlanner.HardwareLabel(task.Settings.Hardware) + "）失败，退出码 "
                            + exit.ToString(CultureInfo.InvariantCulture) + "，自动回退软件编码重试");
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

    /// <summary>线程安全并发槽池：获取即占用，进度更新与释放都在锁内完成；UI 只读快照。</summary>
    internal class SlotPool
    {
        private readonly object _gate = new object();
        private readonly string[] _texts;
        private readonly bool[] _busy;

        public SlotPool(int capacity)
        {
            if (capacity < 1) capacity = 1;
            _texts = new string[capacity];
            _busy = new bool[capacity];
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

        public void Release(int slot)
        {
            lock (_gate)
            {
                if (slot >= 0 && slot < _texts.Length)
                {
                    _busy[slot] = false;
                    _texts[slot] = null;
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
    }
}
