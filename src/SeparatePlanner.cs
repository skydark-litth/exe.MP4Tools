using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace FixVideoTimeLine
{
    /// <summary>音视频分离中的一条可导出轨道（视频 / 音频 / 字幕）。</summary>
    internal class SeparateTrack
    {
        public string Kind = "";       // video / audio / subtitle
        public int Index;              // 同类型序号（0 起，对应 -map 0:v:N / 0:a:N / 0:s:N）
        public int StreamIndex;        // ffprobe 全局流号（用于附件/描述）
        public string Codec = "";
        public string PixelFormat = "";
        public int Width;
        public int Height;
        public double Fps;
        public int Channels;
        public int SampleRate;
        public long BitRate;
        public string Language = "";
        public string Title = "";
        public bool IsDefault;
        public bool Selected = true;
        /// <summary>内嵌封面图（attached_pic）标记：按附件列出，导出为图片文件。</summary>
        public bool IsCover;
        /// <summary>非流式轨道（章节 / 附件）使用：显示文本或文件名。</summary>
        public string Name = "";
        public string MimeType = "";
        public long SizeBytes;

        public string Describe()
        {
            string head = Kind == "video" ? "视频轨"
                : (Kind == "audio" ? "音频轨" : (Kind == "subtitle" ? "字幕轨" : (Kind == "chapter" ? "章节" : "附件")));
            if (Kind == "video" || Kind == "audio" || Kind == "subtitle")
                head += " #" + (Index + 1).ToString(CultureInfo.InvariantCulture);
            string s = head + " · " + (Codec.Length > 0 ? Codec : "未知");
            if (Kind == "video")
            {
                if (Width > 0 && Height > 0)
                    s += " · " + Width.ToString(CultureInfo.InvariantCulture) + "×" + Height.ToString(CultureInfo.InvariantCulture);
                if (Fps > 0) s += " · " + Fps.ToString("0.###", CultureInfo.InvariantCulture) + "fps";
                if (!string.IsNullOrEmpty(PixelFormat)) s += " · " + PixelFormat;
            }
            else if (Kind == "audio")
            {
                if (Channels > 0) s += " · " + Channels.ToString(CultureInfo.InvariantCulture) + "ch";
                if (SampleRate > 0) s += " · " + SampleRate.ToString(CultureInfo.InvariantCulture) + "Hz";
                if (BitRate > 0) s += " · " + MediaInfo.FormatBitrate(BitRate);
            }
            else if (Kind == "subtitle" && IsDefault) s += " · 默认";
            else if (Kind == "attachment")
            {
                s = "附件 · " + (Name.Length > 0 ? Name : "未命名");
                if (MimeType.Length > 0) s += " · " + MimeType;
                if (SizeBytes > 0) s += " · " + FormatSize(SizeBytes);
            }
            if (Language.Length > 0) s += " · " + Language;
            if (Title.Length > 0) s += " · " + Title;
            return s;
        }

        public static string FormatSize(long bytes)
        {
            if (bytes >= 1048576) return string.Format(CultureInfo.InvariantCulture, "{0:0.00} MB", bytes / 1048576.0);
            if (bytes >= 1024) return string.Format(CultureInfo.InvariantCulture, "{0:0.0} KB", bytes / 1024.0);
            return bytes.ToString(CultureInfo.InvariantCulture) + " B";
        }
    }

    /// <summary>章节（起止时间 + 标题）。</summary>
    internal class SeparateChapter
    {
        public double StartSeconds;
        public double EndSeconds;
        public string Title = "";
    }

    /// <summary>一个源文件的分离探测结果。</summary>
    internal class SeparateInfo
    {
        public string Path = "";
        public string FormatName = "";
        public string FormatLongName = "";
        public double DurationSeconds;
        public long SizeBytes;
        public long BitRate;
        public string VideoCodec = "";
        public int Width;
        public int Height;
        public double Fps;
        public string PixelFormat = "";
        public bool Probed;
        public string ProbeError = "";
        public bool HasChapters;
        public Dictionary<string, string> FormatTags = new Dictionary<string, string>();
        public List<SeparateTrack> Videos = new List<SeparateTrack>();
        public List<SeparateTrack> Audios = new List<SeparateTrack>();
        public List<SeparateTrack> Subtitles = new List<SeparateTrack>();
        public List<SeparateChapter> Chapters = new List<SeparateChapter>();
        public List<SeparateTrack> Attachments = new List<SeparateTrack>();

        public List<SeparateTrack> TracksOf(string kind)
        {
            if (kind == "video") return Videos;
            if (kind == "audio") return Audios;
            if (kind == "subtitle") return Subtitles;
            return new List<SeparateTrack>();
        }

        /// <summary>两行摘要（与裁切窗口一致的摘要风格）。</summary>
        public string SummaryLine1()
        {
            string fmt = string.IsNullOrEmpty(FormatName) ? "未知" : FormatName;
            if (!string.IsNullOrEmpty(FormatLongName) && !string.Equals(FormatLongName, FormatName, StringComparison.OrdinalIgnoreCase))
                fmt = FormatLongName + "（" + fmt + "）";
            return "容器格式：" + fmt;
        }

        public string SummaryLine2()
        {
            var parts = new List<string>();
            parts.Add("时长 " + FormatDuration(DurationSeconds));
            if (SizeBytes > 0) parts.Add("大小 " + (SizeBytes / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture) + " MB");
            if (BitRate > 0) parts.Add("总码率 " + MediaInfo.FormatBitrate(BitRate));
            if (Videos.Count > 0)
            {
                parts.Add("视频 " + (VideoCodec.Length > 0 ? VideoCodec : "未知") + " " + Width + "×" + Height);
                if (Fps > 0) parts.Add(Fps.ToString("0.###", CultureInfo.InvariantCulture) + " fps");
            }
            else parts.Add("无视频");
            parts.Add("音频 " + Audios.Count.ToString(CultureInfo.InvariantCulture));
            parts.Add("字幕 " + Subtitles.Count.ToString(CultureInfo.InvariantCulture));
            if (Chapters.Count > 0) parts.Add("章节 " + Chapters.Count.ToString(CultureInfo.InvariantCulture));
            if (Attachments.Count > 0) parts.Add("附件 " + Attachments.Count.ToString(CultureInfo.InvariantCulture));
            return string.Join(" · ", parts.ToArray());
        }

        public static string FormatDuration(double sec)
        {
            if (sec <= 0) return "--:--:--";
            int s = (int)Math.Round(sec);
            return (s / 3600).ToString("00", CultureInfo.InvariantCulture) + ":"
                + ((s / 60) % 60).ToString("00", CultureInfo.InvariantCulture) + ":"
                + (s % 60).ToString("00", CultureInfo.InvariantCulture);
        }
    }

    /// <summary>音视频分离纯逻辑：探测解析、类型与扩展名映射、命令构造、输出命名、章节格式化。</summary>
    internal static class SeparatePlanner
    {
        public const string KindVideo = "video";
        public const string KindAudio = "audio";
        public const string KindSubtitle = "subtitle";
        public const string KindChapter = "chapter";
        public const string KindAttachment = "attachment";

        // ---------------- 解析 ----------------

        public static string RunFfprobe(string ffprobeExe, string path)
        {
            var psi = new System.Diagnostics.ProcessStartInfo();
            psi.FileName = ffprobeExe;
            psi.Arguments = "-v error -print_format json -show_format -show_streams -show_chapters " + FixEngine.QuoteArg(path);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;
            using (var p = System.Diagnostics.Process.Start(psi))
            {
                string o = p.StandardOutput.ReadToEnd();
                p.StandardError.ReadToEnd();
                p.WaitForExit();
                return o;
            }
        }

        /// <summary>解析 ffprobe -show_format -show_streams -show_chapters 的 JSON 输出。</summary>
        public static SeparateInfo ParseProbeJson(string json, string path)
        {
            var info = new SeparateInfo();
            info.Path = path ?? "";
            if (string.IsNullOrEmpty(json)) { info.ProbeError = "未获取到探测输出"; return info; }
            int brace = json.IndexOf('{');
            if (brace < 0) { info.ProbeError = "探测输出不是有效 JSON"; return info; }
            Dictionary<string, object> root;
            try
            {
                var ser = new JavaScriptSerializer();
                ser.MaxJsonLength = int.MaxValue;
                root = ser.Deserialize<Dictionary<string, object>>(json.Substring(brace));
            }
            catch (Exception ex) { info.ProbeError = ex.Message; return info; }
            if (root == null) { info.ProbeError = "探测输出为空"; return info; }

            var fmt = DictGet(root, "format");
            if (fmt != null)
            {
                info.FormatName = StrVal(Get(fmt, "format_name"));
                info.FormatLongName = StrVal(Get(fmt, "format_long_name"));
                info.DurationSeconds = DoubleVal(Get(fmt, "duration"));
                info.SizeBytes = LongVal(Get(fmt, "size"));
                info.BitRate = LongVal(Get(fmt, "bit_rate"));
                if (info.BitRate <= 0 && info.SizeBytes > 0 && info.DurationSeconds > 0)
                    info.BitRate = (long)Math.Round(info.SizeBytes * 8.0 / info.DurationSeconds);
                var ftags = DictGet(fmt, "tags");
                if (ftags != null)
                {
                    foreach (KeyValuePair<string, object> kv in ftags)
                        info.FormatTags[kv.Key] = StrVal(kv.Value);
                }
            }

            // 章节
            var chSeq = Get(root, "chapters") as System.Collections.IEnumerable;
            var chapters = new List<object>();
            if (chSeq != null && !(chSeq is string))
                foreach (object o in chSeq) chapters.Add(o);
            for (int i = 0; i < chapters.Count; i++)
            {
                var c = chapters[i] as Dictionary<string, object>;
                if (c == null) continue;
                var ch = new SeparateChapter();
                ch.StartSeconds = DoubleVal(Get(c, "start_time"));
                ch.EndSeconds = DoubleVal(Get(c, "end_time"));
                var tags = DictGet(c, "tags");
                string title = tags != null ? StrVal(Get(tags, "title")) : "";
                if (string.IsNullOrEmpty(title)) title = "章节 " + (i + 1).ToString(CultureInfo.InvariantCulture);
                ch.Title = title;
                info.Chapters.Add(ch);
            }
            info.HasChapters = info.Chapters.Count > 0;

            // 流
            var stSeq = Get(root, "streams") as System.Collections.IEnumerable;
            var streams = new List<object>();
            if (stSeq != null && !(stSeq is string))
                foreach (object o in stSeq) streams.Add(o);
            int audioOrd = 0, subOrd = 0;
            for (int i = 0; i < streams.Count; i++)
            {
                var st = streams[i] as Dictionary<string, object>;
                if (st == null) continue;
                string type = StrVal(Get(st, "codec_type")).ToLowerInvariant();
                if (type == "video")
                {
                    var disp = DictGet(st, "disposition");
                    int attached = disp != null ? IntVal(Get(disp, "attached_pic"), 0) : 0;
                    if (attached == 1)
                    {
                        // 内嵌封面图（attached_pic）：按附件列出，可导出为图片文件
                        var ct = new SeparateTrack();
                        ct.Kind = KindAttachment;
                        ct.IsCover = true;
                        ct.Index = info.Attachments.Count;
                        ct.StreamIndex = IntVal(Get(st, "index"), -1);
                        ct.Codec = StrVal(Get(st, "codec_name")).ToLowerInvariant();
                        ct.Width = IntVal(Get(st, "width"), 0);
                        ct.Height = IntVal(Get(st, "height"), 0);
                        ct.Name = "封面图" + CoverExtension(ct.Codec);
                        ct.MimeType = CoverMime(ct.Codec);
                        ct.Title = "封面图";
                        info.Attachments.Add(ct);
                        continue;
                    }
                    var t = new SeparateTrack();
                    t.Kind = KindVideo;
                    t.Index = info.Videos.Count;
                    t.StreamIndex = IntVal(Get(st, "index"), -1);
                    t.Codec = StrVal(Get(st, "codec_name")).ToLowerInvariant();
                    t.Width = IntVal(Get(st, "width"), 0);
                    t.Height = IntVal(Get(st, "height"), 0);
                    t.PixelFormat = StrVal(Get(st, "pix_fmt")).ToLowerInvariant();
                    t.Fps = ParseRate(Get(st, "avg_frame_rate"));
                    if (t.Fps <= 0) t.Fps = ParseRate(Get(st, "r_frame_rate"));
                    var tags = DictGet(st, "tags");
                    if (tags != null) { t.Language = StrVal(Get(tags, "language")); t.Title = StrVal(Get(tags, "title")); }
                    info.Videos.Add(t);
                }
                else if (type == "audio")
                {
                    var t = new SeparateTrack();
                    t.Kind = KindAudio;
                    t.Index = audioOrd++;
                    t.StreamIndex = IntVal(Get(st, "index"), -1);
                    t.Codec = StrVal(Get(st, "codec_name")).ToLowerInvariant();
                    t.Channels = IntVal(Get(st, "channels"), 0);
                    t.SampleRate = IntVal(Get(st, "sample_rate"), 0);
                    t.BitRate = LongVal(Get(st, "bit_rate"));
                    var tags = DictGet(st, "tags");
                    if (tags != null) { t.Language = StrVal(Get(tags, "language")); t.Title = StrVal(Get(tags, "title")); }
                    info.Audios.Add(t);
                }
                else if (type == "subtitle")
                {
                    var t = new SeparateTrack();
                    t.Kind = KindSubtitle;
                    t.Index = subOrd++;
                    t.StreamIndex = IntVal(Get(st, "index"), -1);
                    t.Codec = StrVal(Get(st, "codec_name")).ToLowerInvariant();
                    var disp = DictGet(st, "disposition");
                    if (disp != null) t.IsDefault = IntVal(Get(disp, "default"), 0) != 0;
                    var tags = DictGet(st, "tags");
                    if (tags != null) { t.Language = StrVal(Get(tags, "language")); t.Title = StrVal(Get(tags, "title")); }
                    info.Subtitles.Add(t);
                }
                else if (type == "attachment")
                {
                    var t = new SeparateTrack();
                    t.Kind = KindAttachment;
                    t.Index = info.Attachments.Count;
                    t.StreamIndex = IntVal(Get(st, "index"), -1);
                    t.Codec = StrVal(Get(st, "codec_name")).ToLowerInvariant();
                    var tags = DictGet(st, "tags");
                    if (tags != null)
                    {
                        t.Name = StrVal(Get(tags, "filename"));
                        t.MimeType = StrVal(Get(tags, "mimetype"));
                        t.Title = StrVal(Get(tags, "title"));
                    }
                    bool hasSize = false;
                    t.SizeBytes = GetAttachmentSize(st, out hasSize);
                    info.Attachments.Add(t);
                }
            }
            if (info.Videos.Count > 0)
            {
                info.VideoCodec = info.Videos[0].Codec;
                info.Width = info.Videos[0].Width;
                info.Height = info.Videos[0].Height;
                info.Fps = info.Videos[0].Fps;
                info.PixelFormat = info.Videos[0].PixelFormat;
            }
            if (info.DurationSeconds <= 0)
            {
                for (int i = 0; i < streams.Count; i++)
                {
                    var st = streams[i] as Dictionary<string, object>;
                    if (st == null) continue;
                    double d = DoubleVal(Get(st, "duration"));
                    if (d > info.DurationSeconds) info.DurationSeconds = d;
                }
            }
            info.Probed = true;
            return info;
        }

        /// <summary>附件大小取 ffprobe stream 的 size / tags.size（缺失为 0）。</summary>
        private static long GetAttachmentSize(Dictionary<string, object> st, out bool hasSize)
        {
            long size = LongVal(Get(st, "size"));
            if (size <= 0)
            {
                var tags = DictGet(st, "tags");
                if (tags != null)
                {
                    string s = StrVal(Get(tags, "size"));
                    long v;
                    if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v)) size = v;
                }
            }
            hasSize = size > 0;
            return size;
        }

        // ---------------- 类型与扩展名映射 ----------------

        /// <summary>字幕扩展名：按源编码保持原样导出。</summary>
        public static string SubtitleExtension(string codec)
        {
            string c = (codec ?? "").ToLowerInvariant();
            if (c == "subrip" || c == "mov_text" || c == "text" || c == "srt") return ".srt";
            if (c == "ass" || c == "ssa") return ".ass";
            if (c == "webvtt") return ".vtt";
            if (c == "hdmv_pgs_subtitle" || c == "pgssub") return ".sup";
            if (c == "dvd_subtitle" || c == "dvdsub") return ".sub";
            if (c == "dvb_subtitle") return ".sub";
            if (c == "microdvd") return ".sub";
            return ".bin";
        }

        /// <summary>音频输出容器扩展名：copy 按源编码选择；AAC → .m4a；MP3 → .mp3。</summary>
        public static string AudioExtension(AudioCodecKind codec, string sourceCodec)
        {
            if (codec == AudioCodecKind.Aac) return ".m4a";
            if (codec == AudioCodecKind.Mp3) return ".mp3";
            string c = (sourceCodec ?? "").ToLowerInvariant();
            if (c == "aac" || c == "alac" || c == "ac3" || c == "eac3") return ".m4a";
            if (c == "mp3") return ".mp3";
            if (c == "opus") return ".opus";
            if (c == "vorbis") return ".ogg";
            if (c == "flac") return ".flac";
            if (c == "pcm_s16le" || c == "pcm_s24le" || c == "pcm_s32le" || c == "pcm_f32le" || c == "pcm_u8" || c == "pcm_mulaw" || c == "pcm_alaw") return ".wav";
            if (c == "dts" || c == "truehd" || c == "wmav1" || c == "wmav2") return ".mka";
            return ".mka";
        }

        public static string AudioCodecName(AudioCodecKind codec)
        {
            if (codec == AudioCodecKind.Aac) return "aac";
            if (codec == AudioCodecKind.Mp3) return "libmp3lame";
            return "copy";
        }

        // ---------------- 命令构造 ----------------

        private static void AppendHead(List<string> args)
        {
            args.Add("-hide_banner");
            args.Add("-nostdin");
            args.Add("-y");
        }

        /// <summary>纯视频导出命令：仅保留该视频轨，copy 无损，去掉音轨/字幕/数据轨/附件。</summary>
        public static List<string> BuildVideoArgs(string src, int videoIndex, string output)
        {
            var args = new List<string>();
            AppendHead(args);
            args.Add("-i"); args.Add(src);
            args.Add("-map"); args.Add("0:v:" + videoIndex.ToString(CultureInfo.InvariantCulture));
            args.Add("-c:v"); args.Add("copy");
            args.Add("-an"); args.Add("-sn"); args.Add("-dn");
            args.Add("-map_metadata"); args.Add("0");
            args.Add("-map_chapters"); args.Add("-1");
            args.Add(output);
            return args;
        }

        /// <summary>音频导出命令：copy 或 AAC/MP3；码率/采样率仅在非 copy 时生效。</summary>
        public static List<string> BuildAudioArgs(string src, int audioIndex, string output,
            AudioCodecKind codec, int bitrateKbps, int sampleRateHz)
        {
            var args = new List<string>();
            AppendHead(args);
            args.Add("-i"); args.Add(src);
            args.Add("-map"); args.Add("0:a:" + audioIndex.ToString(CultureInfo.InvariantCulture));
            args.Add("-vn"); args.Add("-sn"); args.Add("-dn");
            if (codec == AudioCodecKind.Copy)
            {
                args.Add("-c:a"); args.Add("copy");
            }
            else
            {
                args.Add("-c:a"); args.Add(AudioCodecName(codec));
                if (bitrateKbps > 0) { args.Add("-b:a"); args.Add(bitrateKbps.ToString(CultureInfo.InvariantCulture) + "k"); }
                if (sampleRateHz > 0) { args.Add("-ar"); args.Add(sampleRateHz.ToString(CultureInfo.InvariantCulture)); }
            }
            args.Add("-map_metadata"); args.Add("0");
            args.Add("-map_chapters"); args.Add("-1");
            args.Add(output);
            return args;
        }

        /// <summary>字幕导出命令：保持源字幕编码原样导出为独立文件。</summary>
        public static List<string> BuildSubtitleArgs(string src, int subtitleIndex, string output)
        {
            var args = new List<string>();
            AppendHead(args);
            args.Add("-i"); args.Add(src);
            args.Add("-map"); args.Add("0:s:" + subtitleIndex.ToString(CultureInfo.InvariantCulture));
            args.Add("-c:s"); args.Add("copy");
            args.Add("-vn"); args.Add("-an"); args.Add("-dn");
            args.Add("-map_chapters"); args.Add("-1");
            args.Add(output);
            return args;
        }

        /// <summary>封面图扩展名：按源流编码映射（mjpeg→jpg，其余常见图片编码取自身扩展名）。</summary>
        public static string CoverExtension(string codec)
        {
            if (codec == "png") return ".png";
            if (codec == "bmp") return ".bmp";
            if (codec == "gif") return ".gif";
            return ".jpg";
        }

        /// <summary>封面图 MIME 类型。</summary>
        public static string CoverMime(string codec)
        {
            if (codec == "png") return "image/png";
            if (codec == "bmp") return "image/bmp";
            if (codec == "gif") return "image/gif";
            return "image/jpeg";
        }

        /// <summary>封面图输出名：{主名}_cover{扩展名}。</summary>
        public static string CoverTargetName(string src, string codec)
        {
            return Stem(src) + "_cover" + CoverExtension(codec);
        }

        /// <summary>封面图导出命令：attached_pic 是视频流（-dump_attachment 不适用），单流复制为图片文件。</summary>
        public static List<string> BuildCoverArgs(string src, int streamIndex, string output)
        {
            var args = new List<string>();
            AppendHead(args);
            args.Add("-i"); args.Add(src);
            args.Add("-map"); args.Add("0:" + streamIndex.ToString(CultureInfo.InvariantCulture));
            args.Add("-frames:v"); args.Add("1");
            args.Add("-c"); args.Add("copy");
            args.Add(output);
            return args;
        }

        /// <summary>附件导出命令：-dump_attachment:N 是输入选项，必须在 -i 之前；随后映射全部流输出到 null。</summary>
        public static List<string> BuildAttachmentArgs(string src, int streamIndex, string output)
        {
            var args = new List<string>();
            AppendHead(args);
            args.Add("-dump_attachment:" + streamIndex.ToString(CultureInfo.InvariantCulture)); args.Add(output);
            args.Add("-i"); args.Add(src);
            args.Add("-map"); args.Add("0");
            args.Add("-c"); args.Add("copy");
            args.Add("-f"); args.Add("null");
            args.Add("-");
            return args;
        }

        // ---------------- 输出命名 ----------------

        private static string Stem(string src)
        {
            string stem = Path.GetFileNameWithoutExtension(src ?? "");
            return string.IsNullOrEmpty(stem) ? "output" : stem;
        }

        public static string OutDir(string src)
        {
            string dir = Path.GetDirectoryName(src ?? "");
            if (string.IsNullOrEmpty(dir)) dir = ".";
            return Path.Combine(dir, AppConfig.OutSubDir);
        }

        /// <summary>视频输出名：单轨 {stem}_video{ext}；多轨 {stem}_video_{1-based}{ext}，扩展名沿用源容器。</summary>
        public static string VideoTargetName(string src, int index, int totalSameKind)
        {
            string ext = Path.GetExtension(src ?? "");
            if (string.IsNullOrEmpty(ext)) ext = ".mp4";
            string baseName = Stem(src) + "_video" + (totalSameKind > 1 ? "_" + (index + 1).ToString(CultureInfo.InvariantCulture) : "") + ext;
            return baseName;
        }

        public static string AudioTargetName(string src, int index, int totalSameKind, string ext)
        {
            return Stem(src) + "_audio" + (totalSameKind > 1 ? "_" + (index + 1).ToString(CultureInfo.InvariantCulture) : "") + ext;
        }

        public static string SubtitleTargetName(string src, int index, int totalSameKind, string ext)
        {
            return Stem(src) + "_subtitle" + (totalSameKind > 1 ? "_" + (index + 1).ToString(CultureInfo.InvariantCulture) : "") + ext;
        }

        public static string ChaptersTxtName(string src) { return Stem(src) + "_chapters.txt"; }
        public static string ChaptersMetaName(string src) { return Stem(src) + "_chapters.ffmeta"; }

        public static string AttachmentTargetName(string src, int index, string attachmentName)
        {
            string safe = SanitizeFileName(attachmentName);
            if (string.IsNullOrEmpty(safe)) safe = "file" + (index + 1).ToString(CultureInfo.InvariantCulture);
            return Stem(src) + "_attachment_" + (index + 1).ToString(CultureInfo.InvariantCulture) + "_" + safe;
        }

        public static string SanitizeFileName(string name)
        {
            if (string.IsNullOrEmpty(name)) return "";
            var sb = new StringBuilder();
            char[] bad = { '<', '>', ':', '"', '/', '\\', '|', '?', '*' };
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                bool isBad = c < 32;
                for (int k = 0; k < bad.Length; k++) if (c == bad[k]) { isBad = true; break; }
                sb.Append(isBad ? '_' : c);
            }
            string s = sb.ToString().Trim();
            if (s.EndsWith(".", StringComparison.Ordinal)) s = s.TrimEnd('.');
            return s;
        }

        /// <summary>目标文件重名避让：已存在则加 _1/_2。</summary>
        public static string ResolveTarget(string path)
        {
            return OutputPlanner.ResolveConflictPath(path);
        }

        // ---------------- 章节格式化 ----------------

        /// <summary>人读章节表：每行 HH:MM:SS.mmm - HH:MM:SS.mmm  标题。</summary>
        public static string FormatChaptersTxt(List<SeparateChapter> chapters)
        {
            var sb = new StringBuilder();
            if (chapters == null) return "";
            for (int i = 0; i < chapters.Count; i++)
            {
                SeparateChapter c = chapters[i];
                sb.Append(FormatTimestamp(c.StartSeconds)).Append(" - ").Append(FormatTimestamp(c.EndSeconds)).Append("  ").Append(c.Title ?? "").Append("\r\n");
            }
            return sb.ToString();
        }

        public static string FormatTimestamp(double seconds)
        {
            if (seconds < 0) seconds = 0;
            long ms = (long)Math.Round(seconds * 1000.0);
            long h = ms / 3600000; ms %= 3600000;
            long m = ms / 60000; ms %= 60000;
            long s = ms / 1000; ms %= 1000;
            return h.ToString("00", CultureInfo.InvariantCulture) + ":" + m.ToString("00", CultureInfo.InvariantCulture) + ":"
                + s.ToString("00", CultureInfo.InvariantCulture) + "." + ms.ToString("000", CultureInfo.InvariantCulture);
        }

        /// <summary>ffmetadata：;FFMETADATA1 + [CHAPTER] 段（TIMEBASE=1/1000、START、END、title），可被 ffmpeg 直接导入。</summary>
        public static string FormatChaptersFfmeta(List<SeparateChapter> chapters, Dictionary<string, string> formatTags)
        {
            var sb = new StringBuilder();
            sb.Append(";FFMETADATA1\r\n");
            if (formatTags != null)
            {
                foreach (KeyValuePair<string, string> kv in formatTags)
                {
                    if (string.IsNullOrEmpty(kv.Key) || string.IsNullOrEmpty(kv.Value)) continue;
                    string key = kv.Key.ToLowerInvariant();
                    if (key == "encoder" || key == "duration" || key == "size" || key == "bit_rate") continue;
                    sb.Append(EscapeFfmeta(kv.Key)).Append("=").Append(EscapeFfmeta(kv.Value)).Append("\r\n");
                }
            }
            if (chapters != null)
            {
                for (int i = 0; i < chapters.Count; i++)
                {
                    SeparateChapter c = chapters[i];
                    long start = (long)Math.Round(c.StartSeconds * 1000.0);
                    long end = (long)Math.Round(c.EndSeconds * 1000.0);
                    sb.Append("[CHAPTER]\r\n");
                    sb.Append("TIMEBASE=1/1000\r\n");
                    sb.Append("START=").Append(start.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
                    sb.Append("END=").Append(end.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
                    sb.Append("title=").Append(EscapeFfmeta(c.Title ?? "")).Append("\r\n");
                }
            }
            return sb.ToString();
        }

        private static string EscapeFfmeta(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace("\\", "\\\\").Replace("=", "\\=").Replace(";", "\\;").Replace("#", "\\#").Replace("\r", "").Replace("\n", "\\\n");
        }

        // ---------------- JSON 工具 ----------------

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
            return int.TryParse(Convert.ToString(o, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out v) ? v : def;
        }

        private static long LongVal(object o)
        {
            if (o == null) return 0;
            long v;
            if (long.TryParse(Convert.ToString(o, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out v)) return v;
            double d;
            return double.TryParse(Convert.ToString(o, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out d) ? (long)d : 0;
        }

        private static double DoubleVal(object o)
        {
            if (o == null) return 0;
            double v;
            return double.TryParse(Convert.ToString(o, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : 0;
        }

        /// <summary>解析 "30000/1001" 形式的帧率。</summary>
        private static double ParseRate(object o)
        {
            string s = StrVal(o);
            if (string.IsNullOrEmpty(s)) return 0;
            int slash = s.IndexOf('/');
            if (slash > 0)
            {
                double a, b;
                if (double.TryParse(s.Substring(0, slash), NumberStyles.Float, CultureInfo.InvariantCulture, out a)
                    && double.TryParse(s.Substring(slash + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out b) && b > 0)
                    return a / b;
                return 0;
            }
            double v;
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : 0;
        }
    }
}
