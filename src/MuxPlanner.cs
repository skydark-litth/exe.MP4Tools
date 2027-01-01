using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace FixVideoTimeLine
{
    /// <summary>混流模式：轨级封装 / 多视频合并。</summary>
    internal enum MuxMode
    {
        Mux,
        Concat
    }

    /// <summary>单个媒体文件中的一条流（按 ffprobe 全局 stream index 标识）。</summary>
    internal class MuxTrack
    {
        public string FilePath = "";
        public int FileIndex;          // -i 的输入序号（0 起）
        public int StreamIndex;        // ffprobe 的全局 index（对应 -map FileIndex:StreamIndex）
        public string Kind = "";       // video / audio / subtitle / data
        public string Codec = "";
        public int Width;
        public int Height;
        public double Fps;
        public string PixFmt = "";
        public int Channels;
        public int SampleRate;
        public string Language = "";
        public string Title = "";
        public bool IsDefault;
        public bool Selected;      // 混流模式下是否勾选为输出轨

        public string Describe()
        {
            string head = Kind == "video" ? "视频轨"
                : (Kind == "audio" ? "音频轨" : (Kind == "subtitle" ? "字幕轨" : "数据轨"));
            head += " #" + (StreamIndex + 1).ToString(CultureInfo.InvariantCulture);
            string s = head + " · " + (Codec.Length > 0 ? Codec : "未知");
            if (Kind == "video")
            {
                if (Width > 0 && Height > 0)
                    s += " · " + Width.ToString(CultureInfo.InvariantCulture) + "×" + Height.ToString(CultureInfo.InvariantCulture);
                if (Fps > 0) s += " · " + Fps.ToString("0.###", CultureInfo.InvariantCulture) + "fps";
                if (PixFmt.Length > 0) s += " · " + PixFmt;
            }
            else if (Kind == "audio")
            {
                if (Channels > 0) s += " · " + Channels.ToString(CultureInfo.InvariantCulture) + "ch";
                if (SampleRate > 0) s += " · " + SampleRate.ToString(CultureInfo.InvariantCulture) + "Hz";
            }
            else if (Kind == "subtitle" && IsDefault) s += " · 默认";
            if (Language.Length > 0) s += " · " + Language;
            if (Title.Length > 0) s += " · " + Title;
            return s;
        }
    }

    /// <summary>一个源文件的探测结果。</summary>
    internal class MuxFileInfo
    {
        public string Path = "";
        public string FormatName = "";
        public double DurationSeconds;
        public List<MuxTrack> Tracks = new List<MuxTrack>();

        public MuxTrack FirstVideo()
        {
            for (int i = 0; i < Tracks.Count; i++)
                if (Tracks[i].Kind == "video") return Tracks[i];
            return null;
        }

        public MuxTrack FirstAudio()
        {
            for (int i = 0; i < Tracks.Count; i++)
                if (Tracks[i].Kind == "audio") return Tracks[i];
            return null;
        }
    }

    /// <summary>视频混流纯逻辑：流解析、命令构造、一致性预检、容器与输出路径。</summary>
    internal static class MuxPlanner
    {
        /// <summary>与修复引擎增强模式一致的时间轴重编参数（stream copy 下防时间轴异常）。</summary>
        public static readonly string[] TimelineArgs = new string[]
        {
            "-fflags", "+genpts",
            "-avoid_negative_ts", "make_zero",
            "-reset_timestamps", "1",
            "-ignore_unknown"
        };

        /// <summary>解析 ffprobe -print_format json -show_format -show_streams 的输出。</summary>
        public static MuxFileInfo ParseProbeJson(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            int brace = json.IndexOf('{');
            if (brace < 0) return null;
            var ser = new JavaScriptSerializer();
            ser.MaxJsonLength = int.MaxValue;
            var root = ser.Deserialize<Dictionary<string, object>>(json.Substring(brace));
            if (root == null) return null;

            var info = new MuxFileInfo();
            var fmt = DictGet(root, "format");
            if (fmt != null)
            {
                info.FormatName = StrVal(Get(fmt, "format_name"));
                info.DurationSeconds = DoubleVal(Get(fmt, "duration"));
            }
            var streamSeq = Get(root, "streams") as System.Collections.IEnumerable;
            var streams = new List<object>();
            if (streamSeq != null && !(streamSeq is string))
            {
                foreach (object o in streamSeq) streams.Add(o);
            }
            if (streams.Count > 0)
            {
                for (int i = 0; i < streams.Count; i++)
                {
                    var st = streams[i] as Dictionary<string, object>;
                    if (st == null) continue;
                    // 排除内嵌封面图（attached_pic）：与分离窗一致，封面不算视频轨
                    string kind0 = StrVal(Get(st, "codec_type")).ToLowerInvariant();
                    if (kind0 == "video")
                    {
                        var disp0 = DictGet(st, "disposition");
                        int attached0 = disp0 != null ? IntVal(Get(disp0, "attached_pic"), 0) : 0;
                        if (attached0 == 1) continue;
                    }
                    var t = new MuxTrack();
                    t.StreamIndex = IntVal(Get(st, "index"), -1);
                    t.Kind = StrVal(Get(st, "codec_type")).ToLowerInvariant();
                    t.Codec = StrVal(Get(st, "codec_name")).ToLowerInvariant();
                    t.Width = IntVal(Get(st, "width"), 0);
                    t.Height = IntVal(Get(st, "height"), 0);
                    t.PixFmt = StrVal(Get(st, "pix_fmt")).ToLowerInvariant();
                    t.Channels = IntVal(Get(st, "channels"), 0);
                    t.SampleRate = IntVal(Get(st, "sample_rate"), 0);
                    t.Fps = ParseRate(Get(st, "avg_frame_rate"));
                    if (t.Fps <= 0) t.Fps = ParseRate(Get(st, "r_frame_rate"));
                    var tags = DictGet(st, "tags");
                    if (tags != null)
                    {
                        t.Language = StrVal(Get(tags, "language"));
                        t.Title = StrVal(Get(tags, "title"));
                    }
                    var disposition = DictGet(st, "disposition");
                    if (disposition != null) t.IsDefault = IntVal(Get(disposition, "default"), 0) == 1;
                    if (info.DurationSeconds <= 0)
                    {
                        double d = DoubleVal(Get(st, "duration"));
                        if (d > info.DurationSeconds) info.DurationSeconds = d;
                    }
                    if (t.Kind == "video" || t.Kind == "audio" || t.Kind == "subtitle")
                        info.Tracks.Add(t);
                }
            }
            return info;
        }

        /// <summary>生成 concat demuxer 列表文件内容（UTF-8，路径转义）。</summary>
        public static string BuildConcatListContent(List<string> files)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < files.Count; i++)
            {
                string p = (files[i] ?? "").Replace("\\", "/").Replace("'", "'\\''");
                sb.Append("file '").Append(p).Append("'\r\n");
            }
            return sb.ToString();
        }

        /// <summary>按勾选顺序构造轨级混流命令（不含输出路径，由调用方追加）。</summary>
        public static List<string> BuildMuxArgs(List<MuxTrack> tracks, int metadataFileIndex)
        {
            var args = new List<string>();
            args.Add("-hide_banner");
            args.Add("-nostdin");
            args.Add("-y");
            var seen = new List<int>();
            for (int i = 0; i < tracks.Count; i++)
            {
                int fi = tracks[i].FileIndex;
                bool exists = false;
                for (int j = 0; j < seen.Count; j++) if (seen[j] == fi) { exists = true; break; }
                if (exists) continue;
                seen.Add(fi);
            }
            // 输入顺序按 FileIndex 升序，保证 -i 序号与 MuxTrack.FileIndex 一致
            seen.Sort();
            for (int i = 0; i < seen.Count; i++)
            {
                args.Add("-i");
                args.Add(tracks[IndexByFile(tracks, seen[i])].FilePath);
            }
            for (int i = 0; i < tracks.Count; i++)
            {
                args.Add("-map");
                args.Add(tracks[i].FileIndex.ToString(CultureInfo.InvariantCulture) + ":"
                    + tracks[i].StreamIndex.ToString(CultureInfo.InvariantCulture));
            }
            args.Add("-c");
            args.Add("copy");
            AppendTimelineArgs(args);
            args.Add("-map_metadata");
            args.Add(metadataFileIndex.ToString(CultureInfo.InvariantCulture));
            args.Add("-map_chapters");
            args.Add("-1");
            return args;
        }

        /// <summary>构造多视频合并命令（不含输出路径，由调用方追加）。</summary>
        public static List<string> BuildConcatArgs(string listFile)
        {
            var args = new List<string>();
            args.Add("-hide_banner");
            args.Add("-nostdin");
            args.Add("-y");
            args.Add("-f");
            args.Add("concat");
            args.Add("-safe");
            args.Add("0");
            args.Add("-i");
            args.Add(listFile);
            args.Add("-map");
            args.Add("0");
            args.Add("-c");
            args.Add("copy");
            AppendTimelineArgs(args);
            args.Add("-map_metadata");
            args.Add("0");
            args.Add("-map_chapters");
            args.Add("-1");
            return args;
        }

        private static void AppendTimelineArgs(List<string> args)
        {
            for (int i = 0; i < TimelineArgs.Length; i++) args.Add(TimelineArgs[i]);
        }

        private static int IndexByFile(List<MuxTrack> tracks, int fileIndex)
        {
            for (int i = 0; i < tracks.Count; i++)
                if (tracks[i].FileIndex == fileIndex) return i;
            return -1;
        }

        /// <summary>合并前一致性预检；返回差异项说明（空列表 = 可无损拼接）。</summary>
        public static List<string> CheckConcatCompatibility(List<MuxFileInfo> files)
        {
            var diffs = new List<string>();
            if (files == null || files.Count < 2) return diffs;
            MuxFileInfo first = files[0];
            MuxTrack rv = first.FirstVideo();
            MuxTrack ra = first.FirstAudio();
            for (int i = 1; i < files.Count; i++)
            {
                MuxFileInfo f = files[i];
                string tag = "第 " + (i + 1).ToString(CultureInfo.InvariantCulture) + " 个文件";
                MuxTrack v = f.FirstVideo();
                if (rv == null || v == null)
                {
                    if ((rv == null) != (v == null))
                        diffs.Add(tag + "与第 1 个文件的视频轨有无不一致");
                }
                else
                {
                    if (!Same(rv.Codec, v.Codec)) diffs.Add(tag + "视频编码不一致：" + rv.Codec + " vs " + v.Codec);
                    if (rv.Width != v.Width || rv.Height != v.Height)
                        diffs.Add(tag + "分辨率不一致：" + rv.Width + "×" + rv.Height + " vs " + v.Width + "×" + v.Height);
                    if (Math.Abs(rv.Fps - v.Fps) > 0.01)
                        diffs.Add(tag + "帧率不一致：" + FpsText(rv.Fps) + " vs " + FpsText(v.Fps));
                    if (!Same(rv.PixFmt, v.PixFmt)) diffs.Add(tag + "像素格式不一致：" + rv.PixFmt + " vs " + v.PixFmt);
                }
                MuxTrack a = f.FirstAudio();
                if (ra == null || a == null)
                {
                    if ((ra == null) != (a == null))
                        diffs.Add(tag + "与第 1 个文件的音轨有无不一致");
                }
                else
                {
                    if (!Same(ra.Codec, a.Codec)) diffs.Add(tag + "音频编码不一致：" + ra.Codec + " vs " + a.Codec);
                    if (ra.SampleRate != a.SampleRate)
                        diffs.Add(tag + "采样率不一致：" + ra.SampleRate + " vs " + a.SampleRate);
                    if (ra.Channels != a.Channels)
                        diffs.Add(tag + "声道数不一致：" + ra.Channels + " vs " + a.Channels);
                }
            }
            return diffs;
        }

        // ---------------- 合并重编码（参数不一致时按配置组统一参数） ----------------

        /// <summary>校验用于「合并重编码」的配置组是否可用；返回空串=可用，否则返回原因。</summary>
        public static string ValidateConcatProfile(EncodeSettings profile)
        {
            if (profile == null) return "未选择编码配置组";
            if (profile.VideoCodec == VideoCodecKind.Copy)
                return "该配置组为「复制视频流」，无法统一编码参数；请选择 H.264/H.265 的配置组";
            return "";
        }

        /// <summary>
        /// 从所选编码配置组推导「合并重编码」的统一参数：
        /// 分辨率/帧率若为「原始」则取首个文件的值并固定为 custom/固定帧率；字幕一律不处理；
        /// 位深固定 8bit（保证各段编码后像素格式一致）；音频统一为非 copy 编码、统一采样率。
        /// </summary>
        public static EncodeSettings BuildConcatReencodeSettings(EncodeSettings profile, MuxFileInfo first, out string error)
        {
            error = ValidateConcatProfile(profile);
            if (error.Length > 0) return null;
            EncodeSettings s = profile.Clone();
            MuxTrack v = first != null ? first.FirstVideo() : null;
            int w = v != null ? v.Width : 0;
            int h = v != null ? v.Height : 0;
            int tw, th;
            string baseMode = s.ResolutionMode;
            if ((baseMode == "original" || string.IsNullOrEmpty(baseMode)) && w > 0 && h > 0)
            {
                tw = MakeEvenMux(w); th = MakeEvenMux(h);
            }
            else
            {
                int n = baseMode == "1080p" ? 1080 : (baseMode == "720p" ? 720 : 480);
                if (w > 0 && h > 0)
                {
                    if (w >= h) { th = MakeEvenMux(n); tw = MakeEvenMux((int)Math.Round(w * (double)n / h)); }
                    else { tw = MakeEvenMux(n); th = MakeEvenMux((int)Math.Round(h * (double)n / w)); }
                }
                else { tw = s.CustomWidth > 0 ? MakeEvenMux(s.CustomWidth) : 1280; th = s.CustomHeight > 0 ? MakeEvenMux(s.CustomHeight) : 720; }
            }
            // 90°/270° 旋转后目标宽高互换，按旋转后画面统一各段分辨率
            if (EncodePlanner.RotationSwapsDimensions(s.RotationMode)) { int tmp = tw; tw = th; th = tmp; }
            s.ResolutionMode = "custom";
            s.CustomWidth = tw;
            s.CustomHeight = th;
            if (s.Fps <= 0 && v != null && v.Fps > 0.01) s.Fps = Math.Round(v.Fps, 3);
            s.DefaultSubtitleMode = SubtitleMode.None;
            s.BitDepthMode = BitDepthKind.Eight;
            if (s.DefaultAudioCodec == AudioCodecKind.Copy) s.DefaultAudioCodec = AudioCodecKind.Aac;
            if (s.DefaultAudioSampleRateHz <= 0)
            {
                MuxTrack a = first != null ? first.FirstAudio() : null;
                s.DefaultAudioSampleRateHz = (a != null && a.SampleRate >= 8000) ? a.SampleRate : 48000;
            }
            if (s.DefaultAudioBitrateKbps < 16) s.DefaultAudioBitrateKbps = 192;
            s.Sanitize();
            return s;
        }

        private static int MakeEvenMux(int v)
        {
            if (v < 2) v = 2;
            if (v > 16384) v = 16384;
            if ((v & 1) != 0) v++;
            return v;
        }

        /// <summary>输出容器扩展名（按配置组的容器设置）。</summary>
        public static string ConcatProfileExtension(EncodeSettings profile)
        {
            if (profile == null) return ".mp4";
            return profile.Container == EncodeContainer.Mkv ? ".mkv" : ".mp4";
        }

        /// <summary>按所选输出轨决定容器扩展名：默认跟随首个视频源，不兼容或轨数多时自动切 MKV。</summary>
        public static string ResolveContainer(List<MuxTrack> tracks, string firstFormatName)
        {
            int audioCount = 0, subCount = 0;
            for (int i = 0; i < tracks.Count; i++)
            {
                if (tracks[i].Kind == "audio")
                {
                    audioCount++;
                    if (!Mp4CompatibleAudio(tracks[i].Codec)) return ".mkv";
                }
                else if (tracks[i].Kind == "subtitle")
                {
                    subCount++;
                    if (!Mp4CompatibleSubtitle(tracks[i].Codec)) return ".mkv";
                }
            }
            if (audioCount > 1 || subCount > 0) return ".mkv";
            string ext = ExtForFormat(firstFormatName);
            return string.IsNullOrEmpty(ext) ? ".mp4" : ext;
        }

        public static bool Mp4CompatibleAudio(string codec)
        {
            string c = (codec ?? "").ToLowerInvariant();
            return c == "aac" || c == "mp3" || c == "alac" || c == "ac3" || c == "eac3";
        }

        public static bool Mp4CompatibleSubtitle(string codec)
        {
            string c = (codec ?? "").ToLowerInvariant();
            return c == "mov_text";
        }

        private static string ExtForFormat(string formatName)
        {
            string f = (formatName ?? "").ToLowerInvariant();
            if (f.Contains("matroska")) return ".mkv";
            if (f.Contains("mp4") || f.Contains("mov") || f.Contains("m4a")) return ".mp4";
            if (f.Contains("mpegts")) return ".ts";
            if (f.Contains("avi")) return ".avi";
            if (f.Contains("flv")) return ".flv";
            if (f.Contains("webm")) return ".webm";
            if (f.Contains("ogg")) return ".ogv";
            return "";
        }

        /// <summary>统一默认输出路径：&lt;源目录&gt;\FFoutput\&lt;主名&gt;_&lt;后缀&gt;&lt;扩展名&gt;。</summary>
        public static string DefaultTargetPath(string baseFile, string suffix, string ext)
        {
            string dir = Path.GetDirectoryName(baseFile);
            if (string.IsNullOrEmpty(dir)) dir = ".";
            string stem = Path.GetFileNameWithoutExtension(baseFile);
            if (string.IsNullOrEmpty(stem)) stem = "output";
            string outDir = Path.Combine(dir, AppConfig.OutSubDir);
            return Path.Combine(outDir, stem + "_" + suffix + ext);
        }

        public static string ResolveTarget(string targetPath)
        {
            return OutputPlanner.ResolveConflictPath(targetPath);
        }

        public static string FpsText(double fps)
        {
            return fps.ToString("0.###", CultureInfo.InvariantCulture);
        }

        private static bool Same(string a, string b)
        {
            return string.Equals(a ?? "", b ?? "", StringComparison.OrdinalIgnoreCase);
        }

        private static Dictionary<string, object> DictGet(Dictionary<string, object> d, string key)
        {
            if (d == null) return null;
            object v;
            return d.TryGetValue(key, out v) ? v as Dictionary<string, object> : null;
        }

        private static object Get(Dictionary<string, object> d, string key)
        {
            if (d == null) return null;
            object v;
            return d.TryGetValue(key, out v) ? v : null;
        }

        private static string StrVal(object o)
        {
            return o == null ? "" : Convert.ToString(o, CultureInfo.InvariantCulture);
        }

        private static int IntVal(object o, int def)
        {
            if (o == null) return def;
            int v;
            return int.TryParse(Convert.ToString(o, CultureInfo.InvariantCulture), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out v) ? v : def;
        }

        private static double DoubleVal(object o)
        {
            if (o == null) return 0;
            double v;
            return double.TryParse(Convert.ToString(o, CultureInfo.InvariantCulture), NumberStyles.Float,
                CultureInfo.InvariantCulture, out v) ? v : 0;
        }

        private static double ParseRate(object o)
        {
            string s = StrVal(o);
            if (string.IsNullOrEmpty(s) || s == "0/0") return 0;
            string[] parts = s.Split('/');
            if (parts.Length != 2) return DoubleVal(o);
            double d = DoubleVal(parts[1]);
            return d > 0 ? DoubleVal(parts[0]) / d : 0;
        }
    }
}
