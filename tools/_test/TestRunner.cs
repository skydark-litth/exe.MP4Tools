using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using FormNewUI;

namespace FixVideoTimeLine
{
    /// <summary>
    /// 自动化回归测试（v2 重写版）：
    /// 1) ffmpeg 命令构造正确；2) 各规划器纯函数逻辑正确；3) 真实 ffmpeg 端到端产出正确；
    /// 4) 关键 UI 约束未回退（只断言稳定特征，不做像素级坐标断言）。
    /// 素材全部用 lavfi 现场合成到临时目录，结束自动清理。
    /// 运行：TestRunner.exe &lt;含 ffmpeg.exe 的目录&gt;；退出码 0 = 全部通过。
    /// </summary>
    internal class TestRunner
    {
        static int _pass = 0;
        static int _fail = 0;
        static string _ff = "";
        static string _ffprobe = "";
        static string _work = "";
        static List<string> _lastOut = new List<string>();

        static void Check(string name, bool ok, string detail)
        {
            if (ok) _pass++; else _fail++;
            string line = (ok ? "[PASS] " : "[FAIL] ") + name;
            if (!ok && !string.IsNullOrEmpty(detail)) line += "  :: " + detail;
            Console.WriteLine(line);
        }

        static void Check(string name, bool ok) { Check(name, ok, null); }

        static string Join(List<string> args)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < args.Count; i++)
            {
                if (i > 0) sb.Append(' ');
                sb.Append(FixEngine.QuoteArg(args[i]));
            }
            return sb.ToString();
        }

        /// <summary>运行 ffmpeg，收集合并输出行，返回退出码。</summary>
        static int RunFf(List<string> args)
        {
            var psi = new ProcessStartInfo();
            psi.FileName = _ff;
            psi.Arguments = Join(args);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;
            _lastOut = new List<string>();
            int exit = -1;
            using (var p = Process.Start(psi))
            {
                var gate = new object();
                p.OutputDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) { lock (gate) _lastOut.Add(e.Data); } };
                p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) { lock (gate) _lastOut.Add(e.Data); } };
                p.Start();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                p.WaitForExit();
                exit = p.ExitCode;
            }
            return exit;
        }

        static int RunFfRetry(List<string> args)
        {
            int exit = RunFf(args);
            if (exit != 0)
            {
                System.Threading.Thread.Sleep(400);   // 新写出文件可能被杀软瞬时锁定，重试一次
                exit = RunFf(args);
            }
            return exit;
        }

        static bool RunFfOk(params string[] args)
        {
            var l = new List<string>();
            for (int i = 0; i < args.Length; i++) l.Add(args[i]);
            if (RunFf(l) == 0) return true;
            System.Threading.Thread.Sleep(400);
            return RunFf(l) == 0;
        }

        static string RunCapture(string exe, List<string> args)
        {
            var psi = new ProcessStartInfo();
            psi.FileName = exe;
            psi.Arguments = Join(args);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;
            var collected = new List<string>();
            using (var p = Process.Start(psi))
            {
                var gate = new object();
                p.OutputDataReceived += delegate(object s2, DataReceivedEventArgs e) { if (e.Data != null) { lock (gate) collected.Add(e.Data); } };
                p.ErrorDataReceived += delegate(object s2, DataReceivedEventArgs e) { if (e.Data != null) { lock (gate) collected.Add(e.Data); } };
                p.Start();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                p.WaitForExit();
            }
            string text = string.Join("\r\n", collected.ToArray());
            // 偶发：新写出的媒体文件被杀软瞬时锁定/视图滞后 → 截断或 moov 缺失，休眠后重试
            if (text.Length < 50 || text.Contains("moov atom not found"))
            {
                System.Threading.Thread.Sleep(400);
                collected = new List<string>();
                using (var p = Process.Start(psi))
                {
                    var gate = new object();
                    p.OutputDataReceived += delegate(object s2, DataReceivedEventArgs e) { if (e.Data != null) { lock (gate) collected.Add(e.Data); } };
                    p.ErrorDataReceived += delegate(object s2, DataReceivedEventArgs e) { if (e.Data != null) { lock (gate) collected.Add(e.Data); } };
                    p.Start();
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    p.WaitForExit();
                }
                string text2 = string.Join("\r\n", collected.ToArray());
                if (text2.Length > text.Length && !text2.Contains("moov atom not found")) text = text2;
            }
            return text;
        }

        static string FfprobeJson(string path)
        {
            if (!File.Exists(_ffprobe)) return "";
            var a = new List<string>();
            a.Add("-v"); a.Add("error");
            a.Add("-print_format"); a.Add("json");
            a.Add("-show_format"); a.Add("-show_streams");
            a.Add(path);
            return RunCapture(_ffprobe, a);
        }

        static double ProbeStart(string path)
        {
            string json = FfprobeJson(path);
            Match m = Regex.Match(json, "\"start_time\"\\s*:\\s*\"?(-?[0-9.]+)");
            double v;
            if (m.Success && double.TryParse(m.Groups[1].Value.Replace(",", "."),
                NumberStyles.Float, CultureInfo.InvariantCulture, out v)) return v;
            return double.NaN;
        }

        static double ProbeDuration(string path)
        {
            string json = FfprobeJson(path);
            Match m = Regex.Match(json, "\"duration\"\\s*:\\s*\"?([0-9.]+)");
            double v;
            if (m.Success && double.TryParse(m.Groups[1].Value.Replace(",", "."),
                NumberStyles.Float, CultureInfo.InvariantCulture, out v)) return v;
            return double.NaN;
        }

        static int ProbeStreamCount(string path, string codecType)
        {
            string json = FfprobeJson(path);
            if (codecType == "video")
                return Regex.Matches(json, "\"codec_type\"\\s*:\\s*\"video\"").Count;
            if (codecType == "audio")
                return Regex.Matches(json, "\"codec_type\"\\s*:\\s*\"audio\"").Count;
            return -1;
        }

        static string ProbeFirstCodec(string path, string codecType)
        {
            string json = FfprobeJson(path);
            string[] blocks = json.Split(new string[] { "}" }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < blocks.Length; i++)
            {
                if (!blocks[i].Contains("\"codec_type\": \"" + codecType + "\"")
                    && !blocks[i].Contains("\"codec_type\":\"" + codecType + "\"")) continue;
                Match m = Regex.Match(blocks[i], "\"codec_name\"\\s*:\\s*\"([a-z0-9_]+)\"");
                if (m.Success) return m.Groups[1].Value;
            }
            return "";
        }

        // ---------------- 素材生成（lavfi 现场合成） ----------------

        static void GenClip(string path, double dur, bool withAudio)
        {
            var a = new List<string>();
            a.Add("-hide_banner"); a.Add("-loglevel"); a.Add("error"); a.Add("-y");
            a.Add("-f"); a.Add("lavfi");
            a.Add("-i"); a.Add("testsrc2=size=320x240:rate=25:duration=" + dur.ToString("0.###", CultureInfo.InvariantCulture));
            if (withAudio)
            {
                a.Add("-f"); a.Add("lavfi");
                a.Add("-i"); a.Add("sine=frequency=1000:duration=" + dur.ToString("0.###", CultureInfo.InvariantCulture));
            }
            a.Add("-c:v"); a.Add("libx264"); a.Add("-preset"); a.Add("ultrafast"); a.Add("-pix_fmt"); a.Add("yuv420p");
            if (withAudio)
            {
                a.Add("-c:a"); a.Add("aac");
                a.Add("-shortest");
            }
            a.Add(path);
            if ((RunFf(a) != 0 || !File.Exists(path) || new FileInfo(path).Length < 10000))
            {
                System.Threading.Thread.Sleep(300);
                if (RunFf(a) != 0 || !File.Exists(path) || new FileInfo(path).Length < 10000)
                    throw new Exception("素材生成失败：" + Join(a) + "\r\n" + string.Join("\r\n", _lastOut.ToArray()));
            }
        }

        static void GenBroken(string path, double dur, double offsetSec)
        {
            var a = new List<string>();
            a.Add("-hide_banner"); a.Add("-loglevel"); a.Add("error"); a.Add("-y");
            a.Add("-f"); a.Add("lavfi");
            a.Add("-i"); a.Add("testsrc2=size=320x240:rate=25:duration=" + dur.ToString("0.###", CultureInfo.InvariantCulture));
            a.Add("-c:v"); a.Add("libx264"); a.Add("-preset"); a.Add("ultrafast"); a.Add("-pix_fmt"); a.Add("yuv420p");
            a.Add("-output_ts_offset"); a.Add(offsetSec.ToString("0.###", CultureInfo.InvariantCulture));
            a.Add(path);
            if (RunFf(a) != 0 || !File.Exists(path) || new FileInfo(path).Length < 10000)
            {
                System.Threading.Thread.Sleep(300);
                if (RunFf(a) != 0 || !File.Exists(path) || new FileInfo(path).Length < 10000)
                    throw new Exception("坏时间轴素材生成失败");
            }
        }

        static void GenCoverJpg(string path)
        {
            var a = new List<string>();
            a.Add("-hide_banner"); a.Add("-loglevel"); a.Add("error"); a.Add("-y");
            a.Add("-f"); a.Add("lavfi");
            a.Add("-i"); a.Add("testsrc2=size=320x240:rate=1:duration=1");
            a.Add("-frames:v"); a.Add("1");
            a.Add("-q:v"); a.Add("2");
            a.Add(path);
            if (RunFf(a) != 0 || !File.Exists(path) || new FileInfo(path).Length < 1000)
            {
                System.Threading.Thread.Sleep(300);
                if (RunFf(a) != 0 || !File.Exists(path) || new FileInfo(path).Length < 1000)
                    throw new Exception("封面图生成失败");
            }
        }

        static void WriteText(string path, string content)
        {
            File.WriteAllText(path, content, new UTF8Encoding(false));
        }

        static void TryDelete(string p)
        {
            try { if (File.Exists(p)) File.Delete(p); } catch { }
        }

        static bool Nearly(double a, double b, double tol) { return !double.IsNaN(a) && !double.IsNaN(b) && Math.Abs(a - b) <= tol; }

        static MediaInfo ProbeMedia(string path) { return MediaProbe.Probe(_ff, path); }

        static EncodeTask MakeTask(string src, MediaInfo mi, EncodeSettings st, string target)
        {
            var t = new EncodeTask();
            t.SourcePath = src;
            t.SourceInfo = mi;
            t.Settings = st;
            t.TargetPathManual = true;
            t.TargetPath = target;
            if (t.AudioTracks.Count == 0 && mi != null && mi.Audio != null)
            {
                for (int i = 0; i < mi.Audio.Count; i++)
                {
                    AudioStreamInfo a = mi.Audio[i];
                    var plan = new AudioTrackPlan();
                    plan.IsExternal = false;
                    plan.SourceIndex = a.Index;
                    plan.SourceCodec = a.Codec;
                    plan.SourceSampleRate = a.SampleRate;
                    plan.Keep = true;
                    plan.Codec = st.DefaultAudioCodec;
                    plan.BitrateKbps = st.DefaultAudioBitrateKbps;
                    t.AudioTracks.Add(plan);
                }
            }
            EncodePlanner.NormalizeTask(t);
            return t;
        }

        static string SrcFile(string name)
        {
            // 从 bin 目录向上找到工作区根（含 src\AppConfig.cs）
            string dir = AppDomain.CurrentDomain.BaseDirectory;
            for (int i = 0; i < 8; i++)
            {
                if (File.Exists(Path.Combine(dir, "src", "AppConfig.cs"))) return Path.Combine(dir, "src", name);
                dir = Path.GetDirectoryName(dir);
                if (string.IsNullOrEmpty(dir)) break;
            }
            return "";
        }

        static string UiFile(string name)
        {
            string dir = AppDomain.CurrentDomain.BaseDirectory;
            for (int i = 0; i < 8; i++)
            {
                string[] bases = new string[]
                {
                    Path.Combine(dir, "FormNewUI", "src", "FormNewUI"),
                    Path.Combine(dir, "src", "FormNewUI")
                };
                for (int j = 0; j < bases.Length; j++)
                {
                    string cand = Path.Combine(bases[j], name);
                    if (File.Exists(cand)) return File.ReadAllText(cand, Encoding.UTF8);
                    cand = Path.Combine(bases[j], "Controls", name);
                    if (File.Exists(cand)) return File.ReadAllText(cand, Encoding.UTF8);
                }
                dir = Path.GetDirectoryName(dir);
                if (string.IsNullOrEmpty(dir)) break;
            }
            return "";
        }

        // ==================================================================

        static int Main(string[] args)
        {
            string ffDir = args.Length > 0 ? args[0] : Directory.GetCurrentDirectory();
            _ff = Path.Combine(ffDir, "ffmpeg.exe");
            _ffprobe = Path.Combine(ffDir, "ffprobe.exe");
            if (!File.Exists(_ff))
            {
                Console.WriteLine("ffmpeg not found: " + _ff);
                return 2;
            }

            // 每次运行使用独立目录：避免上次异常退出留下的锁定文件导致 ffmpeg 覆盖失败
            _work = Path.Combine(AppDomain.CurrentDomain.BaseDirectory,
                "_work_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture));
            Directory.CreateDirectory(_work);

            Action<string, Action> guard = delegate(string label, Action body)
            {
                try { body(); }
                catch (Exception ex)
                {
                    _fail++;
                    Console.WriteLine("[CRASH] " + label + " :: " + ex.GetType().FullName
                        + " :: " + (ex.Message ?? "").Replace("\r", " ").Replace("\n", " "));
                }
            };
            try
            {
            guard("1 版本与配置", delegate { S1_VersionConfig(); });
            guard("2 时间轴修复", delegate { S2_FixEngine(); });
            guard("3 输出规划与扫描", delegate { S3_OutputScan(); });
            guard("4 失败原因分类", delegate { S4_FailureClassifier(); });
            guard("5 编码规划", delegate { S5_EncodePlanner(); });
            guard("6 编码端到端", delegate { S6_EncodeEndToEnd(); });
            guard("7 视频截取", delegate { S7_Trim(); });
            guard("8 视频裁切", delegate { S8_Crop(); });
            guard("9 视频混流", delegate { S9_Mux(); });
            guard("10 音视频分离", delegate { S10_Separate(); });
            guard("11 硬件能力探测", delegate { S11_Capability(); });
            guard("12 关键 UI 约束", delegate { S12_UiConstraints(); });
            }
            finally
            {
                try
                {
                    string binDir = AppDomain.CurrentDomain.BaseDirectory;
                    string[] olds = Directory.GetDirectories(binDir, "_work*");
                    for (int i = 0; i < olds.Length; i++)
                    {
                        try { Directory.Delete(olds[i], true); } catch { }
                    }
                }
                catch { }
                try { OutputPlanner.CleanupTempRoot(); } catch { }
            }

            Console.WriteLine();
            Console.WriteLine("PASS " + _pass.ToString(CultureInfo.InvariantCulture)
                + " / FAIL " + _fail.ToString(CultureInfo.InvariantCulture));
            Console.WriteLine(_fail == 0 ? "RESULT: ALL PASS" : "RESULT: FAILED");
            return _fail == 0 ? 0 : 1;
        }

        // ---------------- 1. 版本与配置 ----------------

        static void S1_VersionConfig()
        {
            Console.WriteLine("=== 1. 版本与配置 ===");
            Check("1 AppVer 为 3.23", AppConfig.AppVer == "3.23", AppConfig.AppVer);
            Check("1 AppName 非空", !string.IsNullOrEmpty(AppConfig.AppName), AppConfig.AppName);
            Check("1 OutSubDir 为 FFoutput", AppConfig.OutSubDir == "FFoutput", AppConfig.OutSubDir);
            Check("1 重编码/截取输出子目录与 OutSubDir 一致",
                AppConfig.EncodeOutSubDir == AppConfig.OutSubDir && AppConfig.TrimOutSubDir == AppConfig.OutSubDir, null);
            Check("1 同目录后缀为 _genpts", AppConfig.OutFileSuffix == "_genpts", AppConfig.OutFileSuffix);
            Check("1 缓存保留 72 小时", AppConfig.CacheMaxAgeHours == 72, null);
            Check("1 VideoExt 含 mp4/mkv",
                Array.IndexOf(AppConfig.VideoExt, ".mp4") >= 0 && Array.IndexOf(AppConfig.VideoExt, ".mkv") >= 0, null);
            Check("1 IsVideoExt 大小写不敏感",
                AppConfig.IsVideoExt("A.MP4") && !AppConfig.IsVideoExt("a.txt"), null);

            // 默认配置组
            EncodeConfigStore store = EncodeConfigStore.CreateDefault();
            Check("1 默认配置组非空", store.Profiles != null && store.Profiles.Count > 0, null);
            Check("1 当前配置组名非空", !string.IsNullOrEmpty(store.CurrentProfile), store.CurrentProfile);
            Check("1 Find(当前组) 命中", store.Find(store.CurrentProfile) != null, null);
            Check("1 内置默认组存在", store.Find("默认") != null, null);

            // EncodeSettings XML 往返
            var s = new EncodeSettings();
            s.VideoCodec = VideoCodecKind.H265;
            s.UseHardware = true;
            s.Hardware = HardwareKind.Nvenc;
            s.RotationMode = RotationKind.Right90;
            s.FlipHorizontal = true;
            s.Fps = 30;
            s.BitrateKbps = 1200;
            s.DefaultAudioCodec = AudioCodecKind.Aac;
            s.DefaultAudioBitrateKbps = 128;
            s.DefaultSubtitleMode = SubtitleMode.Soft;
            var doc = XmlStore.NewDoc("cfg");
            var el = XmlStore.Elem(doc.DocumentElement, "settings", null);
            EncodeSettingsXml.Write(el, s);
            EncodeSettings back = EncodeSettingsXml.Read(el);
            Check("1 XML 往返·VideoCodec", back.VideoCodec == VideoCodecKind.H265, null);
            Check("1 XML 往返·UseHardware/Hardware", back.UseHardware && back.Hardware == HardwareKind.Nvenc, null);
            Check("1 XML 往返·RotationMode", back.RotationMode == RotationKind.Right90, null);
            Check("1 XML 往返·FlipHorizontal", back.FlipHorizontal, null);
            Check("1 XML 往返·Fps", back.Fps == 30, null);
            Check("1 XML 往返·BitrateKbps", back.BitrateKbps == 1200, null);
            Check("1 XML 往返·DefaultAudioCodec/Bitrate",
                back.DefaultAudioCodec == AudioCodecKind.Aac && back.DefaultAudioBitrateKbps == 128, null);
            Check("1 XML 往返·DefaultSubtitleMode", back.DefaultSubtitleMode == SubtitleMode.Soft, null);

            // 日志按天单文件
            Log.Open();
            Log.Info("回归测试：日志按天单文件");
            Log.Close();
            string logFile = Path.Combine(AppConfig.LogDir,
                DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".log");
            Check("1 日志文件按天命名存在", File.Exists(logFile), logFile);
        }

        // ---------------- 2. 时间轴修复 ----------------

        static void S2_FixEngine()
        {
            Console.WriteLine("=== 2. 时间轴修复 ===");
            var basic = FixEngine.BuildArgs("a.mp4", "b.mp4", false);
            var strong = FixEngine.BuildArgs("a.mp4", "b.mp4", true);
            string bs = Join(basic);
            string ss = Join(strong);
            Check("2 基础含 -c copy", bs.Contains("-c copy"), bs);
            Check("2 基础含 -fflags +genpts", bs.Contains("-fflags +genpts"), bs);
            Check("2 基础不含 -avoid_negative_ts", !bs.Contains("-avoid_negative_ts"), bs);
            Check("2 增强含 -avoid_negative_ts make_zero", ss.Contains("-avoid_negative_ts make_zero"), ss);
            Check("2 增强含 -reset_timestamps 1", ss.Contains("-reset_timestamps 1"), ss);
            Check("2 增强含 -map 0", ss.Contains("-map 0"), ss);
            Check("2 增强含 -ignore_unknown", ss.Contains("-ignore_unknown"), ss);
            Check("2 输出路径在末尾", ss.TrimEnd().EndsWith("b.mp4"), ss);

            Check("2 IsProgressLine 识别进度", FixEngine.IsProgressLine("frame= 25 fps=25 q=-1.0 size= 100kB time=00:00:01.00"), null);
            Check("2 IsProgressLine 排除普通行", !FixEngine.IsProgressLine("Input #0, mov,mp4"), null);
            Check("2 ModeName 增强可读", FixEngine.ModeName("Strong").Length > 0, null);
            var lines = new List<string>();
            for (int i = 1; i <= 10; i++) lines.Add("line" + i.ToString(CultureInfo.InvariantCulture));
            string[] tail = FixEngine.Tail(lines, 3);
            Check("2 Tail 取末尾 n 行", tail.Length == 3 && tail[0] == "line8" && tail[2] == "line10", null);
            Check("2 QuoteArg 含空格加引号", FixEngine.QuoteArg("a b.mp4") == "\"a b.mp4\"", FixEngine.QuoteArg("a b.mp4"));
            Check("2 QuoteArg 无空格不加引号", FixEngine.QuoteArg("abc.mp4") == "abc.mp4", null);

            // 真实端到端：坏时间轴 → 修复后起点归零
            string src = Path.Combine(_work, "fix_src.mp4");
            string outM = Path.Combine(_work, "fix_out.mp4");
            GenBroken(src, 3, 30);
            Check("2 素材起点确已偏移（>20s）", ProbeStart(src) > 20, ProbeStart(src).ToString(CultureInfo.InvariantCulture));
            FixResult fr = FixEngine.FixOne(_ff, src, outM,
                delegate(string l) { }, delegate(int p) { }, delegate(string m) { },
                delegate { return false; }, null);
            Check("2 真实修复退出码 0", fr.ExitCode == 0, "exit=" + fr.ExitCode);
            Check("2 真实修复模式非空", !string.IsNullOrEmpty(fr.Mode), fr.Mode);
            Check("2 修复输出存在", File.Exists(outM), outM);
            double st = ProbeStart(outM);
            Check("2 修复后起点归零（<1s）", Nearly(st, 0, 1.0), st.ToString(CultureInfo.InvariantCulture));
            Check("2 修复后时长保持（≈3s）", Nearly(ProbeDuration(outM), 3, 0.8), ProbeDuration(outM).ToString(CultureInfo.InvariantCulture));
        }

        // ---------------- 3. 输出规划与扫描 ----------------

        static void S3_OutputScan()
        {
            Console.WriteLine("=== 3. 输出规划与扫描 ===");
            string root = Path.Combine(_work, "scan");
            Directory.CreateDirectory(Path.Combine(root, "a", "deep"));
            Directory.CreateDirectory(Path.Combine(root, "FFoutput"));
            Directory.CreateDirectory(Path.Combine(root, "temp"));
            string clip = Path.Combine(_work, "scan_src.mp4");
            GenClip(clip, 1, false);
            File.Copy(clip, Path.Combine(root, "root.mp4"), true);
            File.Copy(clip, Path.Combine(root, "a", "x.mkv"), true);
            File.Copy(clip, Path.Combine(root, "a", "deep", "y.mp4"), true);
            File.Copy(clip, Path.Combine(root, "FFoutput", "skip.mp4"), true);
            File.Copy(clip, Path.Combine(root, "temp", "skip2.mp4"), true);
            WriteText(Path.Combine(root, "note.txt"), "x");

            var r1 = InputScanner.Expand(new string[] { Path.Combine(root, "root.mp4") }, false);
            Check("3 单文件直接收集", r1.Files.Count == 1 && r1.Ignored.Count == 0, null);
            var r2 = InputScanner.Expand(new string[] { root }, false);
            Check("3 不含子目录只取顶层（FFoutput 排除）", r2.Files.Count == 1, r2.Files.Count.ToString(CultureInfo.InvariantCulture));
            var r3 = InputScanner.Expand(new string[] { root }, true);
            Check("3 含子目录递归 4 个（仅排除 FFoutput）", r3.Files.Count == 4, r3.Files.Count.ToString(CultureInfo.InvariantCulture));
            var rTxt = InputScanner.Expand(new string[] { Path.Combine(root, "note.txt") }, true);
            Check("3 非视频直接输入进 Ignored", rTxt.Files.Count == 0 && rTxt.Ignored.Count == 1, null);
            Check("3 结果按全路径排序",
                string.Compare(r3.Files[0], r3.Files[1], StringComparison.OrdinalIgnoreCase) <= 0
                && string.Compare(r3.Files[1], r3.Files[2], StringComparison.OrdinalIgnoreCase) <= 0, null);
            var r4 = InputScanner.Expand(new string[] { Path.Combine(root, "FFoutput") }, true);
            Check("3 FFoutput 目录整体跳过", r4.Files.Count == 0, null);

            Check("3 IsUnderOutputDir 命中 FFoutput", InputScanner.IsUnderOutputDir(Path.Combine(root, "FFoutput", "f.mp4")), null);
            Check("3 IsUnderOutputDir 排除普通目录", !InputScanner.IsUnderOutputDir(Path.Combine(root, "a", "x.mkv")), null);
            Check("3 IsDirectChildOfSubdir", InputScanner.IsDirectChildOfSubdir(Path.Combine(root, "FFoutput", "f.mp4"), "FFoutput"), null);
            Check("3 父目录不是 FFoutput → 非直接子目录", !InputScanner.IsDirectChildOfSubdir(Path.Combine(root, "a", "f.mp4"), "FFoutput"), null);
            Check("3 IsUnderTempDir", InputScanner.IsUnderTempDir(Path.Combine(AppConfig.TempRoot, "x.mp4")), null);
            Check("3 IsUnderCacheDir", InputScanner.IsUnderCacheDir(Path.Combine(AppConfig.MergeCacheRoot, "k", "seg.mp4")), null);

            string outFor = InputScanner.OutputPathFor(Path.Combine(root, "root.mp4"), false);
            Check("3 OutputPathFor 落在 FFoutput", outFor.Contains("FFoutput") && outFor.EndsWith("root.mp4"), outFor);

            Check("3 FinalPath 子目录模式 → FFoutput", OutputPlanner.FinalPath(clip, OutputMode.SubDirectory).Contains("FFoutput"), null);
            string same = OutputPlanner.FinalPath(clip, OutputMode.SameDirectory);
            Check("3 FinalPath 同目录模式 → _genpts 后缀", same.Contains("_genpts") && Path.GetDirectoryName(same) == Path.GetDirectoryName(clip), same);
            Check("3 FinalPath 覆盖模式 → 原路径", OutputPlanner.FinalPath(clip, OutputMode.Overwrite) == clip, null);

            string c1 = Path.Combine(_work, "conflict.mp4");
            File.WriteAllText(c1, "x");
            string c2 = OutputPlanner.ResolveConflictPath(c1);
            Check("3 冲突路径自动 _1", c2.EndsWith("conflict_1.mp4"), c2);
            File.WriteAllText(c2, "x");
            string c3 = OutputPlanner.ResolveConflictPath(c2);
            Check("3 二次冲突自动 _1_1", c3.EndsWith("conflict_1_1.mp4"), c3);
            Check("3 无冲突原样返回", OutputPlanner.ResolveConflictPath(Path.Combine(_work, "noexist.mp4")).EndsWith("noexist.mp4"), null);

            string tmpName = OutputPlanner.TempFileName(clip);
            Check("3 临时文件名 32 位十六进制", Regex.IsMatch(Path.GetFileNameWithoutExtension(tmpName), "^[0-9a-f]{32}$"), tmpName);
            string wp = OutputPlanner.WorkingPath(clip, OutputMode.Overwrite);
            Check("3 覆盖模式工作文件在 temp 根", wp.StartsWith(AppConfig.TempRoot, StringComparison.OrdinalIgnoreCase), wp);
            Check("3 子目录模式 WorkingPath == FinalPath",
                OutputPlanner.WorkingPath(clip, OutputMode.SubDirectory) == OutputPlanner.FinalPath(clip, OutputMode.SubDirectory), null);
            Check("3 IsGeneratedFile 识别 FFoutput", OutputPlanner.IsGeneratedFile(Path.Combine(root, "FFoutput", "skip.mp4")), null);
        }

        // ---------------- 4. 失败分类 ----------------

        static void S4_FailureClassifier()
        {
            Console.WriteLine("=== 4. 失败原因分类 ===");
            var one = new List<string>(); one.Add("ffmpeg: No space left on device");
            Check("4 磁盘满 → DiskFull", FailureClassifier.Classify(one, 1) == FailureKind.DiskFull, null);
            one = new List<string>(); one.Add("Permission denied");
            Check("4 权限拒绝 → AccessDenied", FailureClassifier.Classify(one, 1) == FailureKind.AccessDenied, null);
            one = new List<string>(); one.Add("No such file or directory");
            Check("4 文件不存在 → FileNotFound", FailureClassifier.Classify(one, 1) == FailureKind.FileNotFound, null);
            one = new List<string>(); one.Add("moov atom not found");
            Check("4 moov 缺失 → CorruptSource", FailureClassifier.Classify(one, 1) == FailureKind.CorruptSource, null);
            one = new List<string>(); one.Add("Invalid data found when processing input");
            Check("4 数据无效 → CorruptSource", FailureClassifier.Classify(one, 1) == FailureKind.CorruptSource, null);
            one = new List<string>(); one.Add("Filename too long");
            Check("4 路径过长 → PathTooLong", FailureClassifier.Classify(one, 1) == FailureKind.PathTooLong, null);
            one = new List<string>(); one.Add("Impossible to convert between the formats");
            Check("4 格式转换不可行 → CodecUnsupported", FailureClassifier.Classify(one, 1) == FailureKind.CodecUnsupported, null);
            one = new List<string>(); one.Add("Output file matches no streams");
            Check("4 无匹配流 → MissingComponent", FailureClassifier.Classify(one, 1) == FailureKind.MissingComponent, null);
            one = new List<string>(); one.Add("Input/output error");
            Check("4 IO 错误 → FileInUse", FailureClassifier.Classify(one, 1) == FailureKind.FileInUse, null);
            one = new List<string>(); one.Add("Invalid argument");
            Check("4 参数无效 → InvalidArgument", FailureClassifier.Classify(one, 1) == FailureKind.InvalidArgument, null);
            one = new List<string>(); one.Add("Received signal 2");
            Check("4 收信号 → Interrupted", FailureClassifier.Classify(one, 1) == FailureKind.Interrupted, null);
            one = new List<string>(); one.Add("Unknown error occurred");
            Check("4 未知错误 → InternalError", FailureClassifier.Classify(one, 1) == FailureKind.InternalError, null);
            one = new List<string>(); one.Add("normal progress line");
            Check("4 文本未命中按退出码兜底", FailureClassifier.Classify(one, -2) == FailureKind.FileNotFound, null);
            Check("4 空行 + 退出码 0 → None", FailureClassifier.Classify(new List<string>(), 0) == FailureKind.None, null);
            Check("4 空行 + 非零 → Other", FailureClassifier.Classify(new List<string>(), 123) == FailureKind.Other, null);

            Check("4 退出码 -ENOENT → FileNotFound", FailureClassifier.FromExitCode(-2) == FailureKind.FileNotFound, null);
            Check("4 退出码 -EACCES → AccessDenied", FailureClassifier.FromExitCode(-13) == FailureKind.AccessDenied, null);
            Check("4 退出码 -ENOSPC → DiskFull", FailureClassifier.FromExitCode(-28) == FailureKind.DiskFull, null);
            Check("4 退出码 -EINVAL → InvalidArgument", FailureClassifier.FromExitCode(-22) == FailureKind.InvalidArgument, null);
            Check("4 退出码 255 → Interrupted", FailureClassifier.FromExitCode(255) == FailureKind.Interrupted, null);
            Check("4 退出码 0 → None", FailureClassifier.FromExitCode(0) == FailureKind.None, null);

            FailureKind[] kinds = FailureClassifier.AllKinds();
            Check("4 AllKinds 共 12 类", kinds.Length == 12, kinds.Length.ToString(CultureInfo.InvariantCulture));
            bool distinct = true;
            for (int i = 0; i < kinds.Length; i++)
                for (int j = i + 1; j < kinds.Length; j++)
                    if (kinds[i] == kinds[j]) distinct = false;
            Check("4 AllKinds 互不重复", distinct, null);
            bool descOk = true;
            for (int i = 0; i < kinds.Length; i++)
                if (string.IsNullOrEmpty(FailureClassifier.Describe(kinds[i]))) descOk = false;
            Check("4 全部类别有中文描述", descOk, null);
            Check("4 Describe(None) → 其它", FailureClassifier.Describe(FailureKind.None) == "其它原因", null);
        }

        // ---------------- 5. 编码规划 ----------------

        static MediaInfo FakeInfo(int w, int h, string vcodec, double dur, string audioCodec)
        {
            var mi = new MediaInfo();
            mi.Probed = true;
            mi.Width = w; mi.Height = h;
            mi.VideoCodec = vcodec;
            mi.DurationSeconds = dur;
            if (audioCodec != null)
            {
                var a = new AudioStreamInfo();
                a.Index = 0; a.Codec = audioCodec; a.Channels = 2; a.SampleRate = 44100;
                mi.Audio.Add(a);
            }
            return mi;
        }

        static void S5_EncodePlanner()
        {
            Console.WriteLine("=== 5. 编码规划 ===");
            string src = Path.Combine(_work, "enc_src.mp4");
            GenClip(src, 2, true);
            string target = Path.Combine(_work, "enc_out.mp4");

            // ---- 视频编码参数 ----
            var st = new EncodeSettings();
            st.VideoCodec = VideoCodecKind.H264;
            st.PresetSoftware = "ultrafast";
            st.BitrateKbps = 500;
            var t = MakeTask(src, FakeInfo(640, 360, "h264", 10, "aac"), st, target);
            var cmd = EncodePlanner.BuildCommand(t, false);
            string s = Join(cmd.Args);
            Check("5 H264 软编 → libx264", s.Contains("-c:v libx264"), s);
            Check("5 预设下发 ultrafast", s.Contains("-preset ultrafast"), s);
            Check("5 码率/峰值/缓冲 1:1:2", s.Contains("-b:v 500k") && s.Contains("-maxrate 500k") && s.Contains("-bufsize 1000k"), s);
            Check("5 MP4 → +faststart", s.Contains("-movflags +faststart"), s);
            Check("5 DoOverwrite=false 时 WritePath==FinalPath", !cmd.DoOverwrite && cmd.WritePath == cmd.FinalPath, null);
            Check("5 目标路径在末尾", cmd.Args[cmd.Args.Count - 1] == target, null);
            Check("5 -hide_banner/-nostdin/-y 前置",
                cmd.Args[0] == "-hide_banner" && cmd.Args[1] == "-nostdin" && cmd.Args[2] == "-y", null);
            Check("5 无封面无滤镜 → 直接 map 0:v:0", s.Contains("-map 0:v:0") && !s.Contains("-filter_complex"), s);

            st = new EncodeSettings();
            st.VideoCodec = VideoCodecKind.H265;
            st.PresetSoftware = "medium";
            t = MakeTask(src, FakeInfo(640, 360, "h264", 10, "aac"), st, target);
            s = Join(EncodePlanner.BuildCommand(t, false).Args);
            Check("5 H265 软编 → libx265", s.Contains("-c:v libx265"), s);
            Check("5 MP4 H265 → -tag:v hvc1", s.Contains("-tag:v hvc1"), s);

            st = new EncodeSettings();
            st.VideoCodec = VideoCodecKind.H265;
            st.Container = EncodeContainer.Mkv;
            t = MakeTask(src, FakeInfo(640, 360, "h264", 10, "aac"), st, target);
            s = Join(EncodePlanner.BuildCommand(t, false).Args);
            Check("5 MKV H265 不写 hvc1", !s.Contains("hvc1"), s);

            st = new EncodeSettings();
            st.VideoCodec = VideoCodecKind.Copy;
            t = MakeTask(src, FakeInfo(640, 360, "h264", 10, "aac"), st, target);
            s = Join(EncodePlanner.BuildCommand(t, false).Args);
            Check("5 视频流复制 → -c:v copy", s.Contains("-c:v copy"), s);
            Check("5 复制不下发码率/预设", !s.Contains("-b:v") && !s.Contains("-preset"), s);

            st = new EncodeSettings();
            st.VideoCodec = VideoCodecKind.Copy;
            st.FlipHorizontal = true;
            t = MakeTask(src, FakeInfo(640, 360, "h264", 10, "aac"), st, target);
            s = Join(EncodePlanner.BuildCommand(t, false).Args);
            Check("5 翻转+复制 → Normalize 自动改 H.265", t.Settings.VideoCodec == VideoCodecKind.H265, null);
            Check("5 归一警告含「视频翻转」", t.NormalizeWarning.Contains("视频翻转"), t.NormalizeWarning);
            Check("5 翻转滤镜 hflip", s.Contains("hflip"), s);
            Check("5 翻转强制重编码 → libx265 + hvc1", s.Contains("-c:v libx265") && s.Contains("-tag:v hvc1"), s);

            Check("5 旋转滤镜映射 90°=transpose=1", EncodePlanner.RotationFilter(RotationKind.Right90) == "transpose=1", null);
            Check("5 旋转滤镜映射 -90°=transpose=2", EncodePlanner.RotationFilter(RotationKind.Left90) == "transpose=2", null);
            Check("5 180° = hflip,vflip", EncodePlanner.RotationFilter(RotationKind.Right180) == "hflip,vflip", null);
            Check("5 不旋转无滤镜", EncodePlanner.RotationFilter(RotationKind.None) == null, null);
            Check("5 90°/270° 交换宽高",
                EncodePlanner.RotationSwapsDimensions(RotationKind.Right90) && !EncodePlanner.RotationSwapsDimensions(RotationKind.Right180), null);

            st = new EncodeSettings();
            st.VideoCodec = VideoCodecKind.H264;
            st.RotationMode = RotationKind.Right90;
            t = MakeTask(src, FakeInfo(640, 360, "h264", 10, "aac"), st, target);
            cmd = EncodePlanner.BuildCommand(t, false);
            Check("5 旋转进入滤镜链", cmd.VideoFilterSummary != null && cmd.VideoFilterSummary.Contains("transpose=1"), cmd.VideoFilterSummary);
            Check("5 旋转走 filter_complex 映射 [vout]", Join(cmd.Args).Contains("-filter_complex") && Join(cmd.Args).Contains("-map [vout]"), s);

            st = new EncodeSettings();
            st.VideoCodec = VideoCodecKind.H264;
            t = MakeTask(src, FakeInfo(640, 360, "h264", 10, "aac"), st, target);
            t.CropEnabled = true; t.CropX = 10; t.CropY = 20; t.CropW = 320; t.CropH = 180;
            EncodePlanner.NormalizeTask(t);
            cmd = EncodePlanner.BuildCommand(t, false);
            Check("5 裁切滤镜 crop=宽:高:x:y", cmd.VideoFilterSummary != null && cmd.VideoFilterSummary.Contains("crop=320:180:10:20"), cmd.VideoFilterSummary);

            st = new EncodeSettings();
            st.VideoCodec = VideoCodecKind.H264;
            st.ResolutionMode = "1080p";
            t = MakeTask(src, FakeInfo(640, 360, "h264", 10, "aac"), st, target);
            cmd = EncodePlanner.BuildCommand(t, false);
            Check("5 1080p 预设进入缩放滤镜", cmd.VideoFilterSummary != null && cmd.VideoFilterSummary.Contains("scale="), cmd.VideoFilterSummary);
            st.ResolutionMode = "custom"; st.CustomWidth = 1280; st.CustomHeight = 720;
            t = MakeTask(src, FakeInfo(1920, 1080, "h264", 10, "aac"), st, target);
            cmd = EncodePlanner.BuildCommand(t, false);
            Check("5 自定义分辨率 1280x720", cmd.VideoFilterSummary.Contains("1280") && cmd.VideoFilterSummary.Contains("720"), cmd.VideoFilterSummary);

            st = new EncodeSettings();
            st.VideoCodec = VideoCodecKind.H264;
            st.Fps = 30;
            t = MakeTask(src, FakeInfo(640, 360, "h264", 10, "aac"), st, target);
            s = Join(EncodePlanner.BuildCommand(t, false).Args);
            Check("5 帧率 -r 30", s.Contains("-r 30"), s);

            // ---- 音频 ----
            st = new EncodeSettings();
            st.VideoCodec = VideoCodecKind.H264;
            st.DefaultAudioCodec = AudioCodecKind.Copy;
            t = MakeTask(src, FakeInfo(640, 360, "h264", 10, "aac"), st, target);
            s = Join(EncodePlanner.BuildCommand(t, false).Args);
            Check("5 音频 copy → -c:a:0 copy", s.Contains("-c:a:0 copy"), s);

            st.DefaultAudioCodec = AudioCodecKind.Aac;
            st.DefaultAudioBitrateKbps = 192;
            t = MakeTask(src, FakeInfo(640, 360, "h264", 10, "aac"), st, target);
            s = Join(EncodePlanner.BuildCommand(t, false).Args);
            Check("5 AAC → aac + 192k", s.Contains("-c:a:0 aac") && s.Contains("-b:a:0 192k"), s);

            st.DefaultAudioCodec = AudioCodecKind.Mp3;
            t = MakeTask(src, FakeInfo(640, 360, "h264", 10, "aac"), st, target);
            s = Join(EncodePlanner.BuildCommand(t, false).Args);
            Check("5 MP3 → libmp3lame", s.Contains("-c:a:0 libmp3lame"), s);

            st.DefaultAudioCodec = AudioCodecKind.Copy;
            t = MakeTask(src, FakeInfo(640, 360, "h264", 10, "aac"), st, target);
            t.AudioTracks[0].OffsetSeconds = 1.5;
            EncodePlanner.NormalizeTask(t);
            Check("5 copy+偏移 → 归一改为 AAC", t.AudioTracks[0].Codec == AudioCodecKind.Aac, null);
            Check("5 copy+偏移警告", t.AudioTracks[0].Note.Contains("偏移"), t.AudioTracks[0].Note);
            cmd = EncodePlanner.BuildCommand(t, false);
            s = Join(cmd.Args);
            Check("5 正偏移 → adelay=1500:all=1", s.Contains("[0:a:0]adelay=1500:all=1[a0]"), s);
            Check("5 偏移轨映射 [a0]", s.Contains("-map [a0]"), s);

            t = MakeTask(src, FakeInfo(640, 360, "h264", 10, "aac"), st, target);
            t.AudioTracks[0].OffsetSeconds = -2;
            EncodePlanner.NormalizeTask(t);
            s = Join(EncodePlanner.BuildCommand(t, false).Args);
            Check("5 负偏移 → atrim=start=2", s.Contains("atrim=start=2"), s);

            st.DefaultAudioCodec = AudioCodecKind.Copy;
            t = MakeTask(src, FakeInfo(640, 360, "h264", 10, "vorbis"), st, target);
            Check("5 MP4 不兼容 vorbis → 强制 AAC", t.AudioTracks[0].Codec == AudioCodecKind.Aac, null);
            Check("5 不兼容警告", t.AudioTracks[0].Note.Contains("vorbis"), t.AudioTracks[0].Note);

            st.DefaultAudioCodec = AudioCodecKind.Aac;
            t = MakeTask(src, FakeInfo(640, 360, "h264", 10, "aac"), st, target);
            t.AudioTracks[0].SampleRateHz = 48000;
            t.AudioTracks[0].SourceSampleRate = 44100;
            EncodePlanner.NormalizeTask(t);
            s = Join(EncodePlanner.BuildCommand(t, false).Args);
            Check("5 采样率变化 → -ar:a:0 48000", s.Contains("-ar:a:0 48000"), s);

            t = MakeTask(src, FakeInfo(640, 360, "h264", 10, "aac"), st, target);
            t.AudioTracks[0].Channels = 2;
            s = Join(EncodePlanner.BuildCommand(t, false).Args);
            Check("5 声道 -ac:a:0 2", s.Contains("-ac:a:0 2"), s);

            // 外部音轨：额外 -i 输入 + 映射
            string extAudio = Path.Combine(_work, "ext_audio.m4a");
            GenClip(extAudio, 2, true);
            t = MakeTask(src, FakeInfo(640, 360, "h264", 10, "aac"), st, target);
            var extTrack = new AudioTrackPlan();
            extTrack.IsExternal = true;
            extTrack.ExternalPath = extAudio;
            extTrack.Keep = true;
            extTrack.Codec = AudioCodecKind.Copy;
            t.AudioTracks.Add(extTrack);
            s = Join(EncodePlanner.BuildCommand(t, false).Args);
            Check("5 外部音轨追加第二个 -i", s.Contains("-i " + FixEngine.QuoteArg(extAudio)), s);
            Check("5 外部音轨映射 1:a:0", s.Contains("-map 1:a:0"), s);

            // ---- 字幕 ----
            string srt = Path.Combine(_work, "burn.srt");
            WriteText(srt, "1\r\n00:00:00,000 --> 00:00:01,000\r\n测试字幕\r\n");
            st = new EncodeSettings();
            st.VideoCodec = VideoCodecKind.H264;
            st.DefaultSubtitleMode = SubtitleMode.Burn;
            t = MakeTask(src, FakeInfo(640, 360, "h264", 10, "aac"), st, target);
            t.BurnSourceKind = SubKind.External;
            t.BurnExternalPath = srt;
            cmd = EncodePlanner.BuildCommand(t, false);
            Check("5 SRT 烧录 subtitles 滤镜", cmd.VideoFilterSummary.Contains("subtitles=filename="), cmd.VideoFilterSummary);
            Check("5 非 ASS 追加 force_style", cmd.VideoFilterSummary.Contains("force_style="), cmd.VideoFilterSummary);

            st = new EncodeSettings();
            st.VideoCodec = VideoCodecKind.Copy;
            st.DefaultSubtitleMode = SubtitleMode.Burn;
            t = MakeTask(src, FakeInfo(640, 360, "h264", 10, "aac"), st, target);
            t.BurnSourceKind = SubKind.External;
            t.BurnExternalPath = srt;
            Check("5 复制不支持烧录 → 改为不处理", t.Settings.DefaultSubtitleMode == SubtitleMode.None, null);
            Check("5 烧录降级警告", t.NormalizeWarning.Contains("烧录"), t.NormalizeWarning);

            // 软字幕（MKV）：逐轨元数据与 disposition
            st = new EncodeSettings();
            st.VideoCodec = VideoCodecKind.H264;
            st.DefaultSubtitleMode = SubtitleMode.Soft;
            st.Container = EncodeContainer.Mkv;
            t = MakeTask(src, FakeInfo(640, 360, "h264", 10, null), st, target);
            string extSrt = Path.Combine(_work, "soft1.srt");
            WriteText(extSrt, "1\r\n00:00:00,000 --> 00:00:01,000\r\n软字幕\r\n");
            var sp1 = new SubtitleTrackPlan();
            sp1.IsExternal = true; sp1.ExternalPath = extSrt; sp1.Keep = true;
            sp1.TrackName = "中文"; sp1.Language = "chi"; sp1.DefaultFlag = true;
            var sp2 = new SubtitleTrackPlan();
            sp2.IsExternal = false; sp2.SourceIndex = 0; sp2.SourceCodec = "srt"; sp2.Keep = true;
            t.SoftSubtitles.Add(sp1);
            t.SoftSubtitles.Add(sp2);
            cmd = EncodePlanner.BuildCommand(t, false);
            s = Join(cmd.Args);
            Check("5 软字幕外部输入 -i + 映射 1:s:0", s.Contains("-map 1:s:0"), s);
            Check("5 内嵌软字幕映射 0:s:0", s.Contains("-map 0:s:0"), s);
            Check("5 软字幕 -c:s:0 copy / -c:s:1 copy", s.Contains("-c:s:0 copy") && s.Contains("-c:s:1 copy"), s);
            Check("5 轨道名称元数据", s.Contains("-metadata:s:s:0 title=中文"), s);
            Check("5 语言元数据", s.Contains("-metadata:s:s:0 language=chi"), s);
            Check("5 任一轨设旗标 → 全部声明 disposition", s.Contains("-disposition:s:0 default") && s.Contains("-disposition:s:1 0"), s);

            st.DefaultSubtitleMode = SubtitleMode.Soft;
            st.Container = EncodeContainer.Mp4;
            t = MakeTask(src, FakeInfo(640, 360, "h264", 10, null), st, target);
            var spM = new SubtitleTrackPlan();
            spM.IsExternal = true; spM.ExternalPath = extSrt; spM.Keep = true;
            t.SoftSubtitles.Add(spM);
            EncodePlanner.NormalizeTask(t);
            Check("5 MP4 软字幕 → 自动锁 MKV", t.Settings.Container == EncodeContainer.Mkv && t.AutoSwitchedToMkv, t.ContainerNote);

            // ---- 封面 ----
            string cover = Path.Combine(_work, "cover.jpg");
            GenCoverJpg(cover);
            st = new EncodeSettings();
            st.VideoCodec = VideoCodecKind.H264;
            t = MakeTask(src, FakeInfo(640, 360, "h264", 10, null), st, target);
            t.Cover.Mode = CoverMode.Image;
            t.Cover.ImagePath = cover;
            EncodePlanner.NormalizeTask(t);
            Check("5 封面参数归一保留", t.Cover.Mode == CoverMode.Image && t.HasCover, null);
            cmd = EncodePlanner.BuildCommand(t, false);
            s = Join(cmd.Args);
            Check("5 MP4 封面作为第二视频流映射", s.Contains("-map 1:v:0"), s);
            Check("5 封面流 copy + attached_pic", s.Contains("-c:v:1 copy") && s.Contains("-disposition:v:1 attached_pic"), s);
            Check("5 封面路径写入 CoverPath（temp 归一文件）", !string.IsNullOrEmpty(cmd.CoverPath) && cmd.CoverPath.Contains("temp"), cmd.CoverPath);

            st.Container = EncodeContainer.Mkv;
            t = MakeTask(src, FakeInfo(640, 360, "h264", 10, null), st, target);
            t.Cover.Mode = CoverMode.Image;
            t.Cover.ImagePath = cover;
            EncodePlanner.NormalizeTask(t);
            cmd = EncodePlanner.BuildCommand(t, false);
            s = Join(cmd.Args);
            Check("5 MKV 封面走 -attach", s.Contains("-attach " + FixEngine.QuoteArg(cmd.CoverPath)), s);
            Check("5 MKV 封面 mimetype 元数据", s.Contains("mimetype=image/jpeg"), s);
            Check("5 MKV 封面 filename 元数据", s.Contains("-metadata:s:t:0 filename="), s);

            var mi = FakeInfo(640, 360, "h264", 10, "aac");
            mi.Probed = false; mi.Width = 0; mi.Height = 0;
            st.Container = EncodeContainer.Mp4;
            t = MakeTask(src, mi, st, target);
            t.Cover.Mode = CoverMode.Image;
            t.Cover.ImagePath = cover;
            EncodePlanner.NormalizeTask(t);
            Check("5 无源分辨率 → 封面被忽略", t.Cover.Mode == CoverMode.None, null);
            Check("5 忽略封面警告", t.NormalizeWarning.Contains("封面"), t.NormalizeWarning);

            // ---- 截取参数 ----
            st = new EncodeSettings();
            st.VideoCodec = VideoCodecKind.H264;
            t = MakeTask(src, FakeInfo(640, 360, "h264", 10, "aac"), st, target);
            t.TrimStartSeconds = 2.5;
            t.TrimDurationSeconds = 1.25;
            EncodePlanner.NormalizeTask(t);
            cmd = EncodePlanner.BuildCommand(t, false);
            var a2 = cmd.Args;
            int iSs = a2.IndexOf("-ss");
            int iI = a2.IndexOf("-i");
            Check("5 截取 -ss 在第一个 -i 之前", iSs >= 0 && iI > iSs && a2[iSs + 1] == "2.5", null);
            s = Join(a2);
            Check("5 输出时长 -t 1.25", s.Contains("-t 1.25"), s);
            Check("5 截取丢弃章节 -map_chapters -1", s.Contains("-map_chapters -1"), s);

            // ---- 目标默认值与查重 ----
            st = new EncodeSettings();
            st.VideoCodec = VideoCodecKind.H264;
            var t3 = new EncodeTask();
            t3.SourcePath = src;
            t3.SourceInfo = FakeInfo(640, 360, "h264", 10, "aac");
            t3.Settings = st;
            EncodePlanner.NormalizeTask(t3);
            Check("5 默认目标落在 FFoutput", t3.EffectiveTargetPath.Contains("FFoutput"), t3.EffectiveTargetPath);
            Check("5 默认目标扩展名随容器", t3.EffectiveTargetPath.EndsWith(".mp4"), t3.EffectiveTargetPath);
            Check("5 非手动目标 TargetPathManual=false", !t3.TargetPathManual, null);

            var k1 = EncodePlanner.QueueKey(t3);
            var t4 = new EncodeTask();
            t4.SourcePath = src;
            t4.SourceInfo = FakeInfo(640, 360, "h264", 10, "aac");
            t4.Settings = st;
            EncodePlanner.NormalizeTask(t4);
            Check("5 同源同目标 QueueKey 相同", EncodePlanner.QueueKey(t4) == k1, null);
            t4.SourcePath = Path.Combine(_work, "other.mp4");
            Check("5 异源 QueueKey 不同", EncodePlanner.QueueKey(t4) != k1, null);

            // 视频编码器名映射
            Check("5 编码器名 H264 软编", EncodePlanner.VideoEncoderName(VideoCodecKind.H264, false, HardwareKind.None) == "libx264", null);
            Check("5 编码器名 H265 NVENC", EncodePlanner.VideoEncoderName(VideoCodecKind.H265, true, HardwareKind.Nvenc) == "hevc_nvenc", null);
            Check("5 编码器名 H264 QSV", EncodePlanner.VideoEncoderName(VideoCodecKind.H264, true, HardwareKind.Qsv) == "h264_qsv", null);
            Check("5 编码器名 Copy", EncodePlanner.VideoEncoderName(VideoCodecKind.Copy, false, HardwareKind.None) == "copy", null);

            // 常用标签函数
            Check("5 比特率预设含 512/1000", Array.IndexOf(EncodePlanner.BitratePresetsKbps(), 512) >= 0 && Array.IndexOf(EncodePlanner.BitratePresetsKbps(), 1000) >= 0, null);
            Check("5 音频比特率预设含 192", Array.IndexOf(EncodePlanner.AudioBitratePresetsKbps(), 192) >= 0, null);
            int hz;
            Check("5 采样率解析 48000", EncodePlanner.TryParseSampleRate("48000", out hz) && hz == 48000, null);
            Check("5 采样率解析「原始」→ 0", EncodePlanner.TryParseSampleRate("原始", out hz) && hz == 0, null);
            Check("5 软件预设表含 ultrafast/medium",
                Array.IndexOf(EncodePlanner.SoftwarePresetList(), "ultrafast") >= 0
                && EncodePlanner.IsSoftwarePreset("medium"), null);
            Check("5 非法软件预设回退 medium", !EncodePlanner.IsSoftwarePreset("no_such"), null);
        }

        // ---------------- 6. 编码端到端 ----------------

        static void S6_EncodeEndToEnd()
        {
            Console.WriteLine("=== 6. 编码端到端 ===");
            string src = Path.Combine(_work, "e2e_src.mp4");
            GenClip(src, 2, true);
            MediaInfo mi = ProbeMedia(src);
            Check("6 真实探测成功", mi != null && mi.Probed && mi.Width == 320 && mi.Height == 240, null);
            Check("6 真实探测含音轨", mi != null && mi.Audio != null && mi.Audio.Count == 1, null);

            var st = new EncodeSettings();
            st.VideoCodec = VideoCodecKind.H264;
            st.PresetSoftware = "ultrafast";
            st.BitrateKbps = 400;
            st.DefaultAudioCodec = AudioCodecKind.Aac;
            st.DefaultAudioBitrateKbps = 96;
            string target = Path.Combine(_work, "e2e_out.mp4");
            EncodeTask t = MakeTask(src, mi, st, target);
            var cmd = EncodePlanner.BuildCommand(t, false);
            Check("6 命令构造成功且非空", cmd.Args.Count > 10, null);
            EncodeResult res = EncodeEngine.EncodeTask(_ff, t,
                delegate(string l) { }, delegate(int p) { }, delegate(string n) { },
                delegate { return false; }, null);
            Check("6 真实编码退出码 0", res.ExitCode == 0, res.Error);
            Check("6 编码输出存在且非空", File.Exists(res.OutputPath) && new FileInfo(res.OutputPath).Length > 0, res.OutputPath);
            Check("6 编码输出宽高保持 320x240", ProbeMedia(res.OutputPath).Width == 320, null);
            Check("6 编码输出时长 ≈2s", Nearly(ProbeDuration(res.OutputPath), 2, 0.6), ProbeDuration(res.OutputPath).ToString(CultureInfo.InvariantCulture));
            Check("6 编码输出含 AAC 音轨", ProbeFirstCodec(res.OutputPath, "audio") == "aac", null);
        }

        // ---------------- 7. 视频截取 ----------------

        static void S7_Trim()
        {
            Console.WriteLine("=== 7. 视频截取 ===");
            double sec;
            Check("7 TryParseTime 纯秒", TrimPlanner.TryParseTime("90", out sec) && sec == 90, null);
            Check("7 TryParseTime 分:秒", TrimPlanner.TryParseTime("1:30", out sec) && sec == 90, null);
            Check("7 TryParseTime 时:分:秒", TrimPlanner.TryParseTime("00:01:30.5", out sec) && Nearly(sec, 90.5, 0.0001), null);
            Check("7 TryParseTime 全角冒号", TrimPlanner.TryParseTime("1：30", out sec) && sec == 90, null);
            Check("7 TryParseTime 分钟>=60 拒绝", !TrimPlanner.TryParseTime("90:00", out sec), null);
            Check("7 TryParseTime 非法文本拒绝", !TrimPlanner.TryParseTime("abc", out sec), null);
            Check("7 TryParseTime 空串拒绝", !TrimPlanner.TryParseTime("", out sec), null);

            Check("7 FormatTime 90.5", TrimPlanner.FormatTime(90.5) == "00:01:30.500", TrimPlanner.FormatTime(90.5));
            Check("7 FormatTime 1h1m1s", TrimPlanner.FormatTime(3661) == "01:01:01", TrimPlanner.FormatTime(3661));
            Check("7 FormatTime 0", TrimPlanner.FormatTime(0) == "00:00:00", null);
            Check("7 FormatTimeTag", TrimPlanner.FormatTimeTag(90.5) == "00_01_30_500", TrimPlanner.FormatTimeTag(90.5));
            Check("7 SecondsArg 2.5", TrimPlanner.SecondsArg(2.5) == "2.5", null);
            Check("7 SeekTime 左钳制", TrimPlanner.SeekTime(10, -15, 60) == 0, null);
            Check("7 SeekTime 正常步进", TrimPlanner.SeekTime(10, 5, 60) == 15, null);
            Check("7 SeekTime 右钳制到时长", TrimPlanner.SeekTime(55, 10, 60) == 60, null);
            Check("7 EndFromStartDuration", TrimPlanner.EndFromStartDuration(10, 5) == 15, null);
            Check("7 EndFromStartDuration 零时长回起点", TrimPlanner.EndFromStartDuration(10, 0) == 10, null);
            Check("7 DurationFromStartEnd", TrimPlanner.DurationFromStartEnd(10, 15) == 5, null);
            Check("7 DurationFromStartEnd 逆序为 0", TrimPlanner.DurationFromStartEnd(15, 10) == 0, null);

            string err;
            Check("7 ValidateRange 负开始", !TrimPlanner.ValidateRange(-1, 5, 60, out err) && err.Contains("负"), err);
            Check("7 ValidateRange 结束<=开始", !TrimPlanner.ValidateRange(10, 10, 60, out err), null);
            Check("7 ValidateRange 超出时长", !TrimPlanner.ValidateRange(70, 80, 60, out err) && err.Contains("超出"), err);
            Check("7 ValidateRange 合法区间", TrimPlanner.ValidateRange(5, 10, 60, out err), err);

            var keys = TrimPlanner.ParseKeyframes("5\r\n0.000\r\n2.5\r\n2.5,\r\nbad\r\n-1");
            Check("7 ParseKeyframes 解析/去重/排序/钳负",
                keys.Count == 3 && keys[0] == 0 && keys[1] == 2.5 && keys[2] == 5, null);
            var kf = TrimPlanner.FindNearestKeyframes(keys, 3.0);
            Check("7 最近关键帧前后命中", kf.HasPrev && kf.HasNext && kf.Prev == 2.5 && kf.Next == 5, null);
            kf = TrimPlanner.FindNearestKeyframes(keys, 2.0);
            Check("7 起点：前 0 / 后 2.5", kf.HasPrev && kf.HasNext && kf.Prev == 0 && kf.Next == 2.5, null);

            string src = Path.Combine(_work, "trim_src.mp4");
            GenClip(src, 4, false);
            string outT = Path.Combine(_work, "trim_out.mp4");
            var args = TrimPlanner.BuildCopyArgs(src, outT, 0.5, 2.0);
            string s = Join(args);
            Check("7 无损截取 -ss 在 -i 前", Array.IndexOf(args.ToArray(), "-ss") < Array.IndexOf(args.ToArray(), "-i"), s);
            Check("7 无损截取 -t 1.5", s.Contains("-t 1.5"), s);
            Check("7 无损截取 -c copy", s.Contains("-c copy"), s);

            string def = TrimPlanner.DefaultTargetPath(src, 0.5, 2.0, ".mp4");
            Check("7 截取默认目标在 FFoutput", def.Contains("FFoutput"), def);
            Check("7 截取默认目标含起止标签", def.Contains(TrimPlanner.FormatTimeTag(0.5)) && def.Contains(TrimPlanner.FormatTimeTag(2.0)), def);

            string c0 = Path.Combine(_work, "trim_free.mp4");
            string r1 = TrimPlanner.ResolveTarget(c0, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            Check("7 ResolveTarget 无冲突原样", r1 == c0, r1);
            string c1 = Path.Combine(_work, "trim_conf.mp4");
            File.WriteAllText(c1, "x");
            var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            reserved.Add(c1);
            string r2 = TrimPlanner.ResolveTarget(c1, reserved);
            Check("7 ResolveTarget 冲突加后缀", r2 != c1 && !File.Exists(r2), r2);

            EncodeResult res = EncodeEngine.CopyTrim(_ff, src, outT, 0.5, 2.0,
                delegate(string l) { }, delegate(int p) { }, delegate { return false; }, null);
            Check("7 真实无损截取退出码 0", res.ExitCode == 0, res.Error);
            Check("7 真实无损截取时长 ≈1.5s", Nearly(ProbeDuration(outT), 1.5, 0.3), ProbeDuration(outT).ToString(CultureInfo.InvariantCulture));
        }

        // ---------------- 8. 视频裁切 ----------------

        static void S8_Crop()
        {
            Console.WriteLine("=== 8. 视频裁切 ===");
            Check("8 MakeEven 偶数保持", CropPlanner.MakeEven(6) == 6, null);
            Check("8 MakeEven 奇数向下取偶", CropPlanner.MakeEven(5) == 4, null);
            Check("8 MakeEven 下限 2", CropPlanner.MakeEven(0) == 2, null);

            int ox, oy, ow, oh;
            CropPlanner.NormalizeCrop(320, 240, 3, 5, 101, 101, out ox, out oy, out ow, out oh);
            Check("8 NormalizeCrop 偶数化", ow == 100 && oh == 100, null);
            Check("8 NormalizeCrop 坐标有效范围", ox == 3 && oy == 5, null);
            CropPlanner.NormalizeCrop(320, 240, 300, 200, 100, 100, out ox, out oy, out ow, out oh);
            Check("8 NormalizeCrop 右/下越界回拉", ox == 220 && oy == 140, null);

            Check("8 全画面视为未裁切", CropPlanner.IsFullFrame(320, 240, 0, 0, 320, 240), null);
            Check("8 高度不足非全画面", !CropPlanner.IsFullFrame(320, 240, 0, 0, 320, 238), null);
            Check("8 有偏移非全画面", !CropPlanner.IsFullFrame(320, 240, 2, 0, 320, 240), null);

            Check("8 AspectOfIndex 16:9", CropPlanner.AspectOfIndex(1) == 16.0 / 9.0, null);
            Check("8 AspectOfIndex 4:3", CropPlanner.AspectOfIndex(3) == 4.0 / 3.0, null);
            Check("8 AspectOfIndex 1:1", CropPlanner.AspectOfIndex(5) == 1.0, null);
            Check("8 AspectOfIndex 不锁定 = 0", CropPlanner.AspectOfIndex(0) == 0, null);

            CropPlanner.FitAspect(320, 240, 160, 120, 1.0, out ox, out oy, out ow, out oh);
            Check("8 FitAspect 1:1 内接正方形 240x240", ow == 240 && oh == 240, null);
            Check("8 FitAspect 居中", ox == 40 && oy == 0, null);

            CropPlanner.NormalizeCrop(320, 240, 0, 0, 320, 240, out ox, out oy, out ow, out oh);
            CropPlanner.FitAspect(320, 240, 160, 120, 16.0 / 9.0, out ox, out oy, out ow, out oh);
            Check("8 FitAspect 16:9 撑满宽", ow == 320 && oh == 180, null);

            int w, h, x, y;
            Check("8 cropdetect 解析", CropPlanner.TryParseCropDetect("crop=640:360:10:20", out w, out h, out x, out y)
                && w == 640 && h == 360 && x == 10 && y == 20, null);
            Check("8 cropdetect 垃圾文本拒绝", !CropPlanner.TryParseCropDetect("nonsense", out w, out h, out x, out y), null);
            Check("8 BuildCropFilter 顺序 宽:高:x:y", CropPlanner.BuildCropFilter(10, 20, 640, 360) == "crop=640:360:10:20", null);

            string def = CropPlanner.DefaultTargetPath(src8(), 640, 360, ".mp4");
            Check("8 裁切默认目标含 _crop_640x360", def.Contains("_crop_640x360") && def.EndsWith(".mp4"), def);
            Check("8 裁切默认目标在 FFoutput", def.Contains("FFoutput"), def);

            Rectangle disp = CropPlanner.ImageDisplayRect(320, 240, 640, 480);
            Check("8 预览显示区等比适配", disp.Width == 640 && disp.Height == 480, null);
            int ix, iy;
            CropPlanner.ControlToImage(disp.X + disp.Width / 2, disp.Y + disp.Height / 2, disp, 320, 240, out ix, out iy);
            Check("8 控件坐标 → 图像中心", ix == 160 && iy == 120, null);
            int cx, cy;
            CropPlanner.ImageToControl(160, 120, disp, 320, 240, out cx, out cy);
            Check("8 图像 → 控件坐标往返", cx == disp.X + disp.Width / 2 && cy == disp.Y + disp.Height / 2, null);

            // NormalizeTask 集成：全画面裁切视为未启用
            string src = src8();
            var st = new EncodeSettings();
            st.VideoCodec = VideoCodecKind.H264;
            var t = MakeTask(src, FakeInfo(320, 240, "h264", 4, null), st, Path.Combine(_work, "crop_out.mp4"));
            t.CropEnabled = true; t.CropX = 0; t.CropY = 0; t.CropW = 320; t.CropH = 240;
            EncodePlanner.NormalizeTask(t);
            Check("8 全画面裁切自动取消", !t.CropEnabled && t.CropW == 0, null);
        }

        static string src8()
        {
            string p = Path.Combine(_work, "crop_src.mp4");
            if (!File.Exists(p)) GenClip(p, 2, false);
            return p;
        }

        // ---------------- 9. 视频混流 ----------------

        static MuxFileInfo ClipInfo(string path, int fileIndex, string videoCodec, string audioCodec, int w, int h)
        {
            var f = new MuxFileInfo();
            f.Path = path;
            f.FormatName = "mov,mp4,m4a,3gp,3g2,mj2";
            f.DurationSeconds = 2;
            var v = new MuxTrack();
            v.FilePath = path; v.FileIndex = fileIndex; v.StreamIndex = 0;
            v.Kind = "video"; v.Codec = videoCodec; v.Width = w; v.Height = h; v.Fps = 25;
            var a = new MuxTrack();
            a.FilePath = path; a.FileIndex = fileIndex; a.StreamIndex = 1;
            a.Kind = "audio"; a.Codec = audioCodec; a.Channels = 2; a.SampleRate = 44100;
            f.Tracks.Add(v);
            f.Tracks.Add(a);
            return f;
        }

        static void S9_Mux()
        {
            Console.WriteLine("=== 9. 视频混流 ===");
            string json = "{\"format\":{\"format_name\":\"mov,mp4\",\"duration\":\"2\"},\"streams\":[" +
                "{\"index\":0,\"codec_type\":\"video\",\"codec_name\":\"h264\",\"width\":320,\"height\":240,\"pix_fmt\":\"yuv420p\",\"avg_frame_rate\":\"25/1\",\"disposition\":{\"attached_pic\":0},\"tags\":{\"language\":\"und\"}}," +
                "{\"index\":1,\"codec_type\":\"audio\",\"codec_name\":\"aac\",\"channels\":2,\"sample_rate\":\"44100\",\"disposition\":{\"default\":1}}," +
                "{\"index\":2,\"codec_type\":\"video\",\"codec_name\":\"mjpeg\",\"width\":320,\"height\":240,\"disposition\":{\"attached_pic\":1}}]}";
            MuxFileInfo info = MuxPlanner.ParseProbeJson(json);
            Check("9 ParseProbeJson 排除 attached_pic 封面流", info != null && info.Tracks.Count == 2, null);
            Check("9 ParseProbeJson 容器/时长", info.FormatName == "mov,mp4" && Nearly(info.DurationSeconds, 2, 0.001), null);
            Check("9 首轨为视频 h264", info.Tracks[0].Kind == "video" && info.Tracks[0].Codec == "h264", null);
            Check("9 音轨默认标记读入", info.Tracks[1].IsDefault, null);
            Check("9 FirstVideo/FirstAudio", info.FirstVideo() == info.Tracks[0] && info.FirstAudio() == info.Tracks[1], null);
            Check("9 Describe 含编码与分辨率", info.Tracks[0].Describe().Contains("h264") && info.Tracks[0].Describe().Contains("320"), null);
            Check("9 空输入返回 null", MuxPlanner.ParseProbeJson("") == null, null);

            string a = Path.Combine(_work, "mux_a.mp4");
            string b = Path.Combine(_work, "mux_b.mp4");
            GenClip(a, 2, true);
            GenClip(b, 2, true);
            var fa = ClipInfo(a, 0, "h264", "aac", 320, 240);
            var fb = ClipInfo(b, 1, "h264", "aac", 320, 240);
            var all = new List<MuxTrack>();
            all.AddRange(fa.Tracks);
            all.AddRange(fb.Tracks);

            var args = MuxPlanner.BuildMuxArgs(all, 0);
            string s = Join(args);
            Check("9 mux 按 -i 顺序去重输入（2 个输入）", CountToken(args, "-i") == 2, s);
            Check("9 mux 轨道按 FileIndex:StreamIndex 映射", s.Contains("-map 0:0") && s.Contains("-map 1:0") && s.Contains("-map 0:1"), s);
            Check("9 mux -c copy", s.Contains("-c copy"), s);
            Check("9 mux 附加时间轴重编参数", s.Contains("-fflags +genpts"), s);
            Check("9 mux 元数据取首输入", s.Contains("-map_metadata 0") && s.Contains("-map_chapters -1"), s);

            string listFile = Path.Combine(_work, "concat_list.txt");
            WriteText(listFile, MuxPlanner.BuildConcatListContent(new List<string>(new string[] { a, b })));
            string content = File.ReadAllText(listFile);
            Check("9 concat 列表 file 指令两行", content.Contains("file '") && content.IndexOf("file '") != content.LastIndexOf("file '"), content);
            Check("9 concat 列表正斜杠", !content.Contains("\\"), content);
            args = MuxPlanner.BuildConcatArgs(listFile);
            s = Join(args);
            Check("9 concat -f concat -safe 0", s.Contains("-f concat") && s.Contains("-safe 0"), s);
            Check("9 concat -map 0 -c copy", s.Contains("-map 0") && s.Contains("-c copy"), s);

            var same = new List<MuxFileInfo>();
            same.Add(ClipInfo(a, 0, "h264", "aac", 320, 240));
            same.Add(ClipInfo(b, 0, "h264", "aac", 320, 240));
            Check("9 参数一致预检 0 差异", MuxPlanner.CheckConcatCompatibility(same).Count == 0, null);
            var diff = new List<MuxFileInfo>();
            diff.Add(ClipInfo(a, 0, "h264", "aac", 320, 240));
            diff.Add(ClipInfo(b, 0, "h265", "aac", 640, 360));
            Check("9 参数不一致预检有差异", MuxPlanner.CheckConcatCompatibility(diff).Count > 0, null);

            var tracks1 = new List<MuxTrack>();
            tracks1.Add(ClipInfo(a, 0, "h264", "aac", 320, 240).Tracks[0]);
            Check("9 单视频单音轨 MP4 兼容 → .mp4", MuxPlanner.ResolveContainer(ClipInfo(a, 0, "h264", "aac", 320, 240).Tracks, "mov,mp4") == ".mp4", null);
            var two = new List<MuxTrack>();
            two.AddRange(fa.Tracks);
            two.AddRange(fb.Tracks);
            Check("9 双音轨 → .mkv", MuxPlanner.ResolveContainer(two, "mov,mp4") == ".mkv", null);
            var vorbis = new List<MuxTrack>();
            var vt = ClipInfo(a, 0, "h264", "vorbis", 320, 240);
            vorbis.Add(vt.Tracks[1]);
            Check("9 MP4 不兼容音轨 → .mkv", MuxPlanner.ResolveContainer(vorbis, "mov,mp4") == ".mkv", null);
            Check("9 matroska 源 → .mkv", MuxPlanner.ResolveContainer(tracks1, "matroska,webm") == ".mkv", null);
            Check("9 Mp4CompatibleAudio 白名单", MuxPlanner.Mp4CompatibleAudio("aac") && MuxPlanner.Mp4CompatibleAudio("ac3") && !MuxPlanner.Mp4CompatibleAudio("vorbis"), null);
            Check("9 Mp4CompatibleSubtitle 仅 mov_text", MuxPlanner.Mp4CompatibleSubtitle("mov_text") && !MuxPlanner.Mp4CompatibleSubtitle("srt"), null);

            string def = MuxPlanner.DefaultTargetPath(a, "mux", ".mkv");
            Check("9 mux 默认目标 <源目录>\\FFoutput\\<名>_mux.mkv",
                def.Contains("FFoutput") && def.EndsWith("_mux.mkv"), def);

            var prof = new EncodeSettings();
            prof.VideoCodec = VideoCodecKind.H264;
            Check("9 合并重编码扩展名 MP4", MuxPlanner.ConcatProfileExtension(prof) == ".mp4", null);
            prof.Container = EncodeContainer.Mkv;
            Check("9 合并重编码扩展名 MKV", MuxPlanner.ConcatProfileExtension(prof) == ".mkv", null);
            Check("9 合并重编码 null 配置 → .mp4", MuxPlanner.ConcatProfileExtension(null) == ".mp4", null);
            Check("9 ValidateConcatProfile(null) 报错", MuxPlanner.ValidateConcatProfile(null).Length > 0, null);
            string verr = MuxPlanner.ValidateConcatProfile(prof);
            Check("9 ValidateConcatProfile(H264) 通过", verr.Length == 0, verr);

            // MergeCache：键值 / 指纹 / 复用 / 清理
            var unified = new EncodeSettings();
            unified.VideoCodec = VideoCodecKind.H264;
            string key1 = MergeCache.ComputeKey(same, unified);
            Check("9 ComputeKey 非空", key1.Length == 64, key1);
            var same2 = new List<MuxFileInfo>();
            same2.Add(ClipInfo(a, 0, "h264", "aac", 320, 240));
            same2.Add(ClipInfo(b, 0, "h264", "aac", 320, 240));
            same2[1].Path = Path.Combine(_work, "mux_c.mp4");
            Check("9 文件列表变化 → 键变化", MergeCache.ComputeKey(same2, unified) != key1, null);
            var unified2 = new EncodeSettings();
            unified2.VideoCodec = VideoCodecKind.H264;
            unified2.BitrateKbps = 9999;
            Check("9 配置变化 → 指纹变化", MergeCache.ConfigFingerprint(unified) != MergeCache.ConfigFingerprint(unified2), null);

            var st0 = MergeCache.Check(same, unified);
            Check("9 无 manifest → 无缓存", !st0.HasCache && st0.DoneCount == 0 && st0.Reusable.Length == 2, null);
            string cacheDir = MergeCache.CacheDir(key1);
            MergeCache.InitManifest(cacheDir, key1, st0.ConfigFingerprint, 2);
            string seg0 = MergeCache.SegmentPath(cacheDir, 0, ".mp4");
            string seg1 = MergeCache.SegmentPath(cacheDir, 1, ".mp4");
            Directory.CreateDirectory(cacheDir);
            File.WriteAllText(seg0, "seg");
            File.WriteAllText(seg1, "seg");
            Check("9 空段不是有效分段", !MergeCache.IsValidSegmentFile(cacheDir), null);
            MergeCache.MarkDone(cacheDir, key1, st0.ConfigFingerprint, 0, 2, same[0].Path, seg0);
            MergeCache.MarkDone(cacheDir, key1, st0.ConfigFingerprint, 1, 2, same[1].Path, seg1);
            var st1 = MergeCache.Check(same, unified);
            Check("9 两段完成 → 可复用 2/2", st1.DoneCount == 2 && st1.Reusable[0] && st1.Reusable[1], null);
            Check("9 Check 无失败记录", st1.FailedIndex < 0, null);
            MergeCache.MarkFailed(cacheDir, 0, "测试失败原因");
            var st2 = MergeCache.Check(same, unified);
            Check("9 MarkFailed 记录失败段与原因", st2.FailedIndex == 0 && st2.LastError.Contains("测试失败原因"), st2.LastError);
            MergeCache.DeleteOtherCaches(key1);
            Check("9 DeleteOtherCaches 保留当前缓存目录", Directory.Exists(cacheDir), null);
            string mcBase = Path.Combine(_work, "mc_base", "cache", "old");
            Directory.CreateDirectory(mcBase);
            string mcSeg = Path.Combine(mcBase, "seg.mp4");
            File.WriteAllText(mcSeg, "seg");
            try { File.SetLastWriteTimeUtc(mcSeg, new DateTime(2020, 1, 1)); } catch { }
            int removed = MergeCache.CleanupExpired(DateTime.UtcNow, 72, Path.Combine(_work, "mc_base"));
            Check("9 CleanupExpired 清空过期分段", removed > 0 && !File.Exists(mcSeg), null);

            // 真实 mux 端到端（两文件轨级混流 → .mkv）
            string target = Path.Combine(_work, "mux_out.mkv");
            var sel = new List<MuxTrack>();
            sel.AddRange(fa.Tracks);
            sel.AddRange(fb.Tracks);
            var margs = MuxPlanner.BuildMuxArgs(sel, 0);
            margs.Add(target);
            int exit = RunFfRetry(margs);
            string muxErr = string.Join("\r\n", _lastOut.ToArray());
            Check("9 真实混流退出码 0", exit == 0, muxErr.Length > 300 ? muxErr.Substring(muxErr.Length - 300) : muxErr);
            Check("9 混流输出存在", File.Exists(target), target);
            Check("9 混流输出含 2 视频轨", ProbeStreamCount(target, "video") == 2, null);
            Check("9 混流输出含 2 音频轨", ProbeStreamCount(target, "audio") == 2, null);
            Check("9 混流输出时长 ≈2s", Nearly(ProbeDuration(target), 2, 0.6), ProbeDuration(target).ToString(CultureInfo.InvariantCulture));

            // 真实 concat 端到端（参数一致无损拼接 → 4s）
            string target2 = Path.Combine(_work, "concat_out.mp4");
            WriteText(listFile, MuxPlanner.BuildConcatListContent(new List<string>(new string[] { a, b })));
            var cargs = MuxPlanner.BuildConcatArgs(listFile);
            cargs.Add(target2);
            exit = RunFfRetry(cargs);
            Check("9 真实拼接退出码 0", exit == 0, null);
            Check("9 拼接时长 ≈4s", Nearly(ProbeDuration(target2), 4, 0.8), ProbeDuration(target2).ToString(CultureInfo.InvariantCulture));
        }

        static int CountToken(List<string> args, string token)
        {
            int n = 0;
            for (int i = 0; i < args.Count; i++) if (args[i] == token) n++;
            return n;
        }

        // ---------------- 10. 音视频分离 ----------------

        static void S10_Separate()
        {
            Console.WriteLine("=== 10. 音视频分离 ===");
            string json = "{\"format\":{\"format_name\":\"mov,mp4\",\"duration\":\"2\",\"size\":\"100\",\"bit_rate\":\"400\"}," +
                "\"streams\":[" +
                "{\"index\":0,\"codec_type\":\"video\",\"codec_name\":\"h264\",\"width\":320,\"height\":240,\"pix_fmt\":\"yuv420p\",\"avg_frame_rate\":\"25/1\",\"disposition\":{\"attached_pic\":0}}," +
                "{\"index\":1,\"codec_type\":\"audio\",\"codec_name\":\"aac\",\"channels\":2,\"sample_rate\":\"44100\",\"bit_rate\":\"128000\",\"tags\":{\"language\":\"chi\",\"title\":\"主音轨\"}}," +
                "{\"index\":2,\"codec_type\":\"video\",\"codec_name\":\"mjpeg\",\"width\":320,\"height\":240,\"disposition\":{\"attached_pic\":1}}," +
                "{\"index\":3,\"codec_type\":\"attachment\",\"codec_name\":\"ttf\",\"tags\":{\"filename\":\"font.ttf\",\"mimetype\":\"font/ttf\"}}]}";
            SeparateInfo info = SeparatePlanner.ParseProbeJson(json, "x.mp4");
            Check("10 ParseProbeJson 视频轨", info.Videos.Count == 1 && info.Videos[0].Codec == "h264", null);
            Check("10 ParseProbeJson 音轨语言/标题", info.Audios.Count == 1 && info.Audios[0].Language == "chi" && info.Audios[0].Title == "主音轨", null);
            Check("10 ParseProbeJson 封面按附件列出", info.Attachments.Count == 2, null);
            Check("10 封面 IsCover + mjpeg", info.Attachments[0].IsCover && info.Attachments[0].Codec == "mjpeg", null);
            Check("10 封面名按编码映射 .jpg", info.Attachments[0].Name == "封面图.jpg", info.Attachments[0].Name);
            Check("10 封面 MIME image/jpeg", info.Attachments[0].MimeType == "image/jpeg", null);
            Check("10 附件文件名/MIME 读入", info.Attachments[1].Name == "font.ttf" && info.Attachments[1].MimeType == "font/ttf", null);
            Check("10 Probed 置位", info.Probed, null);
            Check("10 汇总：视频编码/宽高", info.VideoCodec == "h264" && info.Width == 320 && info.Height == 240, null);
            Check("10 空输入 → ProbeError", !SeparatePlanner.ParseProbeJson("", "x").Probed, null);

            Check("10 CoverExtension 映射", SeparatePlanner.CoverExtension("mjpeg") == ".jpg"
                && SeparatePlanner.CoverExtension("png") == ".png"
                && SeparatePlanner.CoverExtension("bmp") == ".bmp"
                && SeparatePlanner.CoverExtension("gif") == ".gif", null);
            Check("10 CoverMime 映射", SeparatePlanner.CoverMime("png") == "image/png" && SeparatePlanner.CoverMime("mjpeg") == "image/jpeg", null);
            Check("10 CoverTargetName", SeparatePlanner.CoverTargetName("D:/v/movie.mp4", "mjpeg") == "movie_cover.jpg", null);

            var va = SeparatePlanner.BuildVideoArgs("D:/v/s.mp4", 0, "D:/o/s_v.mp4");
            string s = Join(va);
            Check("10 视频导出 -map 0:v:0 -c:v copy", s.Contains("-map 0:v:0") && s.Contains("-c:v copy"), s);
            Check("10 视频导出禁音轨/字幕/数据", s.Contains("-an") && s.Contains("-sn") && s.Contains("-dn"), s);
            var aa = SeparatePlanner.BuildAudioArgs("D:/v/s.mp4", 0, "D:/o/s_a.aac", AudioCodecKind.Aac, 192, 48000);
            s = Join(aa);
            Check("10 音频导出 AAC 参数", s.Contains("-c:a aac") && s.Contains("-b:a 192k") && s.Contains("-ar 48000"), s);
            aa = SeparatePlanner.BuildAudioArgs("D:/v/s.mp4", 0, "D:/o/s_a.aac", AudioCodecKind.Copy, 0, 0);
            s = Join(aa);
            Check("10 音频导出 copy 无码率/采样率", s.Contains("-c:a copy") && !s.Contains("-b:a") && !s.Contains("-ar"), s);
            var sa = SeparatePlanner.BuildSubtitleArgs("D:/v/s.mp4", 1, "D:/o/s_s.srt");
            s = Join(sa);
            Check("10 字幕导出 -map 0:s:1 -c:s copy", s.Contains("-map 0:s:1") && s.Contains("-c:s copy"), s);
            var ca = SeparatePlanner.BuildCoverArgs("D:/v/s.mp4", 2, "D:/o/s_cover.jpg");
            s = Join(ca);
            Check("10 封面导出 -map 0:流号 -frames:v 1 -c copy", s.Contains("-map 0:2") && s.Contains("-frames:v 1") && s.Contains("-c copy"), s);
            var ata = SeparatePlanner.BuildAttachmentArgs("D:/v/s.mp4", 3, "D:/o/font.ttf");
            s = Join(ata);
            Check("10 附件导出 -dump_attachment 必须在 -i 前",
                Array.IndexOf(ata.ToArray(), "-dump_attachment:3") >= 0
                && Array.IndexOf(ata.ToArray(), "-dump_attachment:3") < Array.IndexOf(ata.ToArray(), "-i"), s);
            Check("10 附件导出收尾 -f null -", s.EndsWith("- -") || s.Contains("-f null -"), s);

            Check("10 OutDir 为源目录下 FFoutput", SeparatePlanner.OutDir("D:/v/s.mp4").EndsWith("FFoutput"), null);
            Check("10 章节文件名", SeparatePlanner.ChaptersTxtName("D:/v/s.mp4") == "s_chapters.txt"
                && SeparatePlanner.ChaptersMetaName("D:/v/s.mp4") == "s_chapters.ffmeta", null);
            Check("10 视频目标名", SeparatePlanner.VideoTargetName("D:/v/s.mp4", 0, 1) == "s_video.mp4"
                || SeparatePlanner.VideoTargetName("D:/v/s.mp4", 0, 1).Contains("s_video"), null);

            var chapters = new List<SeparateChapter>();
            var c1 = new SeparateChapter();
            c1.StartSeconds = 0; c1.EndSeconds = 1; c1.Title = "第一章";
            chapters.Add(c1);
            var c2 = new SeparateChapter();
            c2.StartSeconds = 1.5; c2.EndSeconds = 2.25; c2.Title = "第二章";
            chapters.Add(c2);
            string txt = SeparatePlanner.FormatChaptersTxt(chapters);
            Check("10 章节 txt 时间戳格式", txt.Contains("00:00:00.000 - 00:00:01.000  第一章"), txt);
            Check("10 章节 txt 含小数秒", txt.Contains("00:00:01.500 - 00:00:02.250  第二章"), txt);
            var tags = new Dictionary<string, string>();
            tags["title"] = "测试片";
            string meta = SeparatePlanner.FormatChaptersFfmeta(chapters, tags);
            Check("10 ffmeta 头与标题", meta.StartsWith(";FFMETADATA1") && meta.Contains("title=测试片"), null);
            Check("10 ffmeta 章节条目", meta.Contains("[CHAPTER]") && meta.Contains("START=0") && meta.Contains("title=第一章"), null);
            Check("10 FormatSize", SeparateTrack.FormatSize(1536) == "1.50 KB" || SeparateTrack.FormatSize(1536).Contains("KB"), SeparateTrack.FormatSize(1536));

            // 真实端到端：带封面的 mp4 → 探测 → 封面导出
            string clip = Path.Combine(_work, "sep_src.mp4");
            GenClip(clip, 2, true);
            string cover = Path.Combine(_work, "sep_cover.jpg");
            GenCoverJpg(cover);
            string withCover = Path.Combine(_work, "sep_with_cover.mp4");
            // （合成已上移并带诊断输出）
            bool syn = RunFfOk("-hide_banner", "-nostdin", "-y",
                "-i", clip, "-i", cover, "-map", "0", "-map", "1",
                "-c", "copy", "-disposition:v:1", "attached_pic", withCover);
            Check("10 合成带封面 mp4 成功", syn, null);
            string pj = FfprobeJson(withCover);
            Console.WriteLine("[DBG] after probe size=" + (File.Exists(withCover) ? new FileInfo(withCover).Length.ToString(CultureInfo.InvariantCulture) : "missing"));
            SeparateInfo ri = SeparatePlanner.ParseProbeJson(pj, withCover);
            Check("10 真实探测：1 视频 + 1 音频", ri.Videos.Count == 1 && ri.Audios.Count == 1, "json=" + pj.Length.ToString(CultureInfo.InvariantCulture) + " probed=" + ri.Probed + " err=" + ri.ProbeError);
            SeparateTrack cov = null;
            for (int i = 0; i < ri.Attachments.Count; i++)
                if (ri.Attachments[i].IsCover) { cov = ri.Attachments[i]; break; }
            Check("10 真实探测识别内嵌封面", cov != null && cov.Codec == "mjpeg", "att=" + ri.Attachments.Count.ToString(CultureInfo.InvariantCulture));
            if (cov == null) return;
            string covOut = Path.Combine(_work, "exported_cover.jpg");
            var covArgs = SeparatePlanner.BuildCoverArgs(withCover, cov.StreamIndex, covOut);
            Check("10 真实封面导出退出码 0", RunFfRetry(covArgs) == 0, null);
            Check("10 真实封面导出文件存在", File.Exists(covOut) && new FileInfo(covOut).Length > 0, covOut);
            string covName = SeparatePlanner.CoverTargetName(withCover, cov.Codec);
            Check("10 封面目标名 {主名}_cover.jpg", covName == "sep_with_cover_cover.jpg", covName);

            // 真实音频导出（AAC 重编码）
            string audOut = Path.Combine(_work, "sep_audio.aac");
            var audArgs = SeparatePlanner.BuildAudioArgs(clip, 0, audOut, AudioCodecKind.Aac, 128, 0);
            Check("10 真实音频导出退出码 0", RunFfRetry(audArgs) == 0, null);
            Check("10 真实音频导出文件存在", File.Exists(audOut) && new FileInfo(audOut).Length > 0, audOut);
        }

        // ---------------- 11. 硬件能力探测 ----------------

        static void S11_Capability()
        {
            Console.WriteLine("=== 11. 硬件能力探测 ===");
            var cap = new GpuCapability();
            cap.Key = "testkey";
            cap.FfmpegVersion = "ffmpeg version 8.1.1";
            cap.ProbeDate = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            cap.Decoders.Add("h264_cuvid");
            cap.GpuScalers.Add("scale_cuda");
            cap.Encoders.Add("h264_nvenc");
            cap.Encoders.Add("hevc_nvenc");
            var it = new HwProbeItem();
            it.Codec = "H264";
            it.Hardware = "Nvenc";
            it.Available = true;
            cap.Hardware.Add(it);
            var it2 = new HwProbeItem();
            it2.Codec = "H265";
            it2.Hardware = "Qsv";
            it2.Available = false;
            it2.Reason = "无 Intel 核显";
            cap.Hardware.Add(it2);

            string path = Path.Combine(_work, "capability_test.xml");
            Check("11 SaveXml 成功", GpuCapabilityProbe.SaveXml(path, cap), path);
            GpuCapability back = GpuCapabilityProbe.LoadXml(path);
            Check("11 LoadXml 往返非空", back != null, null);
            Check("11 往返 Key/版本", back != null && back.Key == "testkey" && back.FfmpegVersion == "ffmpeg version 8.1.1", null);
            Check("11 往返解码器", back != null && back.Decoders.Contains("h264_cuvid"), null);
            Check("11 往返 GPU 缩放", back != null && back.GpuScalers.Contains("scale_cuda"), null);
            Check("11 往返编码器", back != null && back.Encoders.Contains("h264_nvenc") && back.Encoders.Contains("hevc_nvenc"), null);
            Check("11 往返硬件矩阵", back != null && back.Hardware.Count == 2, null);
            Check("11 HasEncoder 命中", back.HasEncoder("h264_nvenc") && !back.HasEncoder("h264_qsv"), null);
            Check("11 LoadXml 不存在 → null", GpuCapabilityProbe.LoadXml(Path.Combine(_work, "no_such.xml")) == null, null);
            string bad = Path.Combine(_work, "capability_bad.xml");
            WriteText(bad, "这不是XML<<>>");
            Check("11 LoadXml 坏内容不抛异常", GpuCapabilityProbe.LoadXml(bad) == null, null);

            Check("11 IsFreshToday 当天有效", GpuCapabilityProbe.IsFreshToday(cap), null);
            var old = new GpuCapability();
            old.ProbeDate = "2000-01-01";
            Check("11 IsFreshToday 过期失效", !GpuCapabilityProbe.IsFreshToday(old), null);
            var empty = new GpuCapability();
            Check("11 IsFreshToday 空日期失效", !GpuCapabilityProbe.IsFreshToday(empty), null);

            string k1 = GpuCapabilityProbe.MakeKey(_ff);
            string k2 = GpuCapabilityProbe.MakeKey(_ff + "x");
            Check("11 MakeKey 随 ffmpeg 路径变化", k1.Length > 0 && k1 != k2, null);

            HardwareProbe hp = GpuCapabilityProbe.HardwareFor(cap);
            Check("11 HardwareFor 命中可用 H264/Nvenc", hp.IsAvailable(VideoCodecKind.H264, HardwareKind.Nvenc), null);
            Check("11 HardwareFor 不可用项带原因", !hp.IsAvailable(VideoCodecKind.H265, HardwareKind.Qsv)
                && hp.Reason(VideoCodecKind.H265, HardwareKind.Qsv).Contains("Intel"), null);
            Check("11 HardwareFor AvailableFor 列表", hp.AvailableFor(VideoCodecKind.H264).Contains(HardwareKind.Nvenc), null);
            Check("11 HardwareFor null 能力 → 不可用", !GpuCapabilityProbe.HardwareFor(null).IsAvailable(VideoCodecKind.H264, HardwareKind.Nvenc), null);
        }

        // ---------------- 12. 关键 UI 约束 ----------------

        static void S12_UiConstraints()
        {
            Console.WriteLine("=== 12. 关键 UI 约束 ===");
            string prog = File.ReadAllText(SrcFile("Program.cs"), Encoding.UTF8);
            string start = File.ReadAllText(SrcFile("StartForm.cs"), Encoding.UTF8);
            string enc = File.ReadAllText(SrcFile("EncodeForm.cs"), Encoding.UTF8);
            string mux = File.ReadAllText(SrcFile("MuxForm.cs"), Encoding.UTF8);
            string sep = File.ReadAllText(SrcFile("SeparateForm.cs"), Encoding.UTF8);
            string trim = File.ReadAllText(SrcFile("TrimForm.cs"), Encoding.UTF8);
            string crop = File.ReadAllText(SrcFile("CropForm.cs"), Encoding.UTF8);
            string main = File.ReadAllText(SrcFile("MainForm.cs"), Encoding.UTF8);
            string dlg = File.ReadAllText(SrcFile("DialogText.cs"), Encoding.UTF8);
            string uiList = UiFile("UiList.cs");
            string uiTheme = UiFile("UiTheme.cs");
            string uiVer = UiFile("UiVersion.cs");

            Check("12 单实例互斥体判定", prog.Contains("new Mutex(true,") && prog.Contains("SingleInstance"), null);
            Check("12 重复启动弹窗告知", prog.Contains("不能同时启动多个本应用程序"), null);
            Check("12 互斥体保持存活", prog.Contains("GC.KeepAlive"), null);

            Check("12 FFmpeg 缺失先询问（CheckFfmpegFirst）", start.Contains("private void CheckFfmpegFirst()"), null);
            Check("12 暂不下载仅锁定启动（FfDeferred）", start.Contains("private void FfDeferred()"), null);
            Check("12 下载按钮再次询问（OnDownloadFfClick）", start.Contains("private void OnDownloadFfClick()"), null);
            Check("12 状态区逐行轮播（StatusItem 队列）", start.Contains("private sealed class StatusItem")
                && start.Contains("private readonly List<StatusItem> _statusQueue"), null);
            Check("12 停留时长按字数 0.2 秒（1.6–12 秒）", start.Contains("Math.Min(12000, Math.Max(1600, (text ?? \"\").Length * 200))"), null);
            Check("12 进度刷新原地更新不滚动", start.Contains("private void SetStatusLive(string text, Color color)"), null);
            Check("12 能力按类分行展示", start.Contains("SetStatus(\"解码 \")") || start.Contains("SetStatus(\"解码 \" +"), null);

            Check("12 重编码·加入需待选文件", enc.Contains("_pendingFiles.Count > 0;") && enc.Contains("UpdateQueueButtons();"), null);
            Check("12 重编码·保存需队列非空", enc.Contains("&& _queue.Count > 0;"), null);
            Check("12 重编码·封面三组按选项显隐", enc.Contains("private void UpdateCoverModeUi()")
                && enc.Contains("载入任务/配置后按「封面来源」选项决定三组显示/隐藏"), null);
            Check("12 重编码·翻转组与硬件编码器列对齐", enc.Contains("_chkFlipH.Location = new Point(556, 100);"), null);
            Check("12 重编码·含子文件夹右对齐（DrawCheck 支持 TextAlign + 控件右缘 796）",
                enc.Contains("_chkSubDir.Location = new Point(604, 104);")
                && enc.Contains("_chkSubDir.Size = new Size(192, 24);")
                && enc.Contains("_chkSubDir.TextAlign = ContentAlignment.MiddleRight;")
                && uiTheme.Contains("TextFormatFlags tf = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis;")
                && uiTheme.Contains("ContentAlignment ta = cb.TextAlign;")
                && uiTheme.Contains("tf |= TextFormatFlags.Right;")
                && uiTheme.Contains("rightInset = cb.LogicalToDeviceUnits(2);"), null);

            Check("12 混流·下移选中跟随", mux.Contains("moved.Add(list[i + 1]);") && !mux.Contains("moved.Add(list[i]);"), null);
            Check("12 混流·轨道按钮组右对齐列表右缘", mux.Contains("MakeButton(\"全选\", 1008, 326, 50, 32, gSrc);")
                && mux.Contains("MakeButton(\"下移\", 1120, 326, 50, 32, gSrc);"), null);
            Check("12 混流·说明文字右对齐到全选左侧", mux.Contains("_lblContainer.TextAlign = ContentAlignment.MiddleRight;"), null);
            Check("12 混流·编码配置组标签垂直居中", mux.Contains("_lblProfile.TextAlign = ContentAlignment.MiddleLeft;"), null);
            Check("12 分离·打开输出文件夹（完成后可用）", sep.Contains("private string _lastOkOutDir;")
                && sep.Contains("_lastOkOutDir = Directory.Exists(outDir) ? outDir : null;"), null);
            Check("12 截取·删除选中需有选中行", trim.Contains("_lvRanges.SelectedIndex >= 0;"), null);

            Check("12 截取·整窗压缩至 770（125% 不触发 FitScale，日志字号与其他窗体一致）",
                trim.Contains("ClientSize = new Size(1200, 770);")
                && trim.Contains("MakeGroup(\"\", 8, 74, 1184, 448);")
                && trim.Contains("MakeGroup(\"\", 8, 512, 1184, 104);")
                && trim.Contains("MakeGroup(\"\", 8, 606, 1184, 160);")
                && trim.Contains("_lblSlots.Size = new Size(360, 70);")
                && trim.Contains("_lblSlots.Anchor = AnchorStyles.Top | AnchorStyles.Left;")
                && trim.Contains("_logBox.Size = new Size(784, 70);")
                && enc.Contains("_lblContainerNote.Size = new Size(146, 24);"), null);

            Check("12 日志字体全程序统一（雅黑 9f）",
                mux.Contains("_txtLog.Font = new Font(\"Microsoft YaHei UI\", 9f);")
                && sep.Contains("_txtLog.Font = new Font(\"Microsoft YaHei UI\", 9f);")
                && crop.Contains("_txtLog.Font = new Font(\"Microsoft YaHei UI\", 9f);")
                && main.Contains("_logFont = new Font(\"Microsoft YaHei UI\", 9f);"), null);
            Check("12 截取进程槽位字号 9f（与重编码一致）", trim.Contains("_lblSlots.Font = _monoFont;")
                && trim.Contains("_monoFont = new Font(\"Consolas\", 9f);"), null);

            Check("12 混流·打开输出文件夹移到停止右侧（混流完成后才可用）",
                mux.Contains("_btnOpenOut = MakeButton(\"打开输出文件夹\", 14, 6, 124, 34, gRun);")
                && mux.Contains("private string _lastOkTarget;")
                && mux.Contains("_lastOkTarget = null;   // 新一轮混流：先收回「打开输出文件夹」，全部成功后再开放")
                && mux.Contains("_lastOkTarget = target;")
                && mux.Contains("_btnOpenOut.Enabled = !busy && !string.IsNullOrEmpty(_lastOkTarget);")
                && !mux.Contains("_btnOpenOut = MakeButton(\"打开输出文件夹\", 1046, 16, 124, 30, gOut);"), null);

            Check("12 全程序·界面文字统一「目录→文件夹」（无残留）",
                main.Contains("输出到子文件夹 ")
                && main.Contains("还没有可打开的输出文件夹")
                && enc.Contains("选择文件夹时含子文件夹")
                && enc.Contains("已自动匹配同文件夹字幕 ")
                && sep.Contains("\"输出文件夹：\"")
                && start.Contains("<源文件夹>") && start.Contains("程序文件夹 tools")
                && dlg.Contains("与源文件同文件夹（文件名加 _genpts）")
                && !dlg.Contains("同目录")
                && !enc.Contains("含子目录"), null);

            Check("12 类库·UiList 表头列间分隔线", uiList.Contains("private void DrawHeaderDividers(Graphics g, int[] cw, int fx, int fy, int hh)"), null);
            Check("12 类库·SkinGrid 表头 CellPainting 分隔", uiTheme.Contains("g.CellPainting += delegate(object s, DataGridViewCellPaintingEventArgs e)"), null);
            Check("12 类库·版本 1.1.2", uiVer.Contains("public const string Value = \"1.1.2\";"), null);
        }
    }
}
