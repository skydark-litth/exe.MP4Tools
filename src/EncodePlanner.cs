using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace FixVideoTimeLine
{
    // ======================= 枚举与模型 =======================

    internal enum EncodeContainer { Mp4 = 0, Mkv = 1 }
    internal enum VideoCodecKind { H264 = 0, H265 = 1 }
    internal enum HardwareKind { None = 0, Nvenc = 1, Qsv = 2, Amf = 3, Mf = 4 }
    internal enum AudioCodecKind { Copy = 0, Aac = 1, Mp3 = 2 }
    internal enum SubtitleMode { None = 0, Burn = 1, Soft = 2 }
    internal enum SubKind { External = 0, Embedded = 1 }

    internal class SubtitleStyle
    {
        public string FontName = "微软雅黑";
        public int FontSize = 24;
        public int PrimaryColor = 0xFFFFFF;
        public int OutlineColor = 0x000000;
        public double OutlineWidth = 1.0;
        public double Shadow = 1.0;
        public int Alignment = 2;
        public int MarginL = 10;
        public int MarginR = 10;
        public int MarginV = 20;

        public SubtitleStyle Clone()
        {
            var s = new SubtitleStyle();
            s.FontName = FontName;
            s.FontSize = FontSize;
            s.PrimaryColor = PrimaryColor;
            s.OutlineColor = OutlineColor;
            s.OutlineWidth = OutlineWidth;
            s.Shadow = Shadow;
            s.Alignment = Alignment;
            s.MarginL = MarginL;
            s.MarginR = MarginR;
            s.MarginV = MarginV;
            return s;
        }

        public void Sanitize()
        {
            if (string.IsNullOrEmpty(FontName)) FontName = "微软雅黑";
            if (FontSize < 6) FontSize = 6;
            if (FontSize > 300) FontSize = 300;
            if (PrimaryColor < 0 || PrimaryColor > 0xFFFFFF) PrimaryColor = 0xFFFFFF;
            if (OutlineColor < 0 || OutlineColor > 0xFFFFFF) OutlineColor = 0x000000;
            if (OutlineWidth < 0) OutlineWidth = 0;
            if (OutlineWidth > 20) OutlineWidth = 20;
            if (Shadow < 0) Shadow = 0;
            if (Shadow > 20) Shadow = 20;
            if (Alignment < 1 || Alignment > 9) Alignment = 2;
            if (MarginL < 0) MarginL = 0;
            if (MarginR < 0) MarginR = 0;
            if (MarginV < 0) MarginV = 0;
        }
    }

    /// <summary>一个配置组（编码参数集合）。</summary>
    internal class EncodeSettings
    {
        public EncodeContainer Container = EncodeContainer.Mp4;
        public VideoCodecKind VideoCodec = VideoCodecKind.H265;
        public bool UseHardware = false;
        public HardwareKind Hardware = HardwareKind.None;
        public string ResolutionMode = "original";
        public int CustomWidth = 1280;
        public int CustomHeight = 720;
        public double Fps = 0;
        public int BitrateKbps = 2000;
        public string PresetSoftware = "medium";
        public string PresetHardware = "p4";
        public AudioCodecKind DefaultAudioCodec = AudioCodecKind.Copy;
        public int DefaultAudioBitrateKbps = 192;
        public SubtitleMode DefaultSubtitleMode = SubtitleMode.Burn;
        public SubtitleStyle SubtitleStyle = new SubtitleStyle();
        public int Concurrency = 2;

        public EncodeSettings Clone()
        {
            var s = new EncodeSettings();
            CopyTo(s);
            return s;
        }

        public void CopyTo(EncodeSettings s)
        {
            s.Container = Container;
            s.VideoCodec = VideoCodec;
            s.UseHardware = UseHardware;
            s.Hardware = Hardware;
            s.ResolutionMode = ResolutionMode;
            s.CustomWidth = CustomWidth;
            s.CustomHeight = CustomHeight;
            s.Fps = Fps;
            s.BitrateKbps = BitrateKbps;
            s.PresetSoftware = PresetSoftware;
            s.PresetHardware = PresetHardware;
            s.DefaultAudioCodec = DefaultAudioCodec;
            s.DefaultAudioBitrateKbps = DefaultAudioBitrateKbps;
            s.DefaultSubtitleMode = DefaultSubtitleMode;
            s.SubtitleStyle = SubtitleStyle != null ? SubtitleStyle.Clone() : new SubtitleStyle();
            s.Concurrency = Concurrency;
        }

        public void Sanitize()
        {
            if (Container != EncodeContainer.Mp4 && Container != EncodeContainer.Mkv) Container = EncodeContainer.Mp4;
            if (VideoCodec != VideoCodecKind.H264 && VideoCodec != VideoCodecKind.H265) VideoCodec = VideoCodecKind.H265;
            if (Hardware != HardwareKind.None && Hardware != HardwareKind.Nvenc && Hardware != HardwareKind.Qsv
                && Hardware != HardwareKind.Amf && Hardware != HardwareKind.Mf) Hardware = HardwareKind.None;
            if (string.IsNullOrEmpty(ResolutionMode)
                || (ResolutionMode != "original" && ResolutionMode != "1080p"
                    && ResolutionMode != "720p" && ResolutionMode != "480p" && ResolutionMode != "custom"))
                ResolutionMode = "original";
            if (CustomWidth < 0) CustomWidth = 0;
            if (CustomWidth > 16384) CustomWidth = 16384;
            if (CustomHeight < 0) CustomHeight = 0;
            if (CustomHeight > 16384) CustomHeight = 16384;
            if (Fps < 0 || Fps > 240) Fps = 0;
            if (BitrateKbps < 16) BitrateKbps = 16;
            if (BitrateKbps > 200000) BitrateKbps = 200000;
            if (!EncodePlanner.IsSoftwarePreset(PresetSoftware)) PresetSoftware = "medium";
            if (!EncodePlanner.IsHardwarePreset(PresetHardware)) PresetHardware = "p4";
            if (DefaultAudioBitrateKbps < 16) DefaultAudioBitrateKbps = 192;
            if (DefaultAudioBitrateKbps > 2000) DefaultAudioBitrateKbps = 2000;
            if (DefaultSubtitleMode != SubtitleMode.None && DefaultSubtitleMode != SubtitleMode.Burn
                && DefaultSubtitleMode != SubtitleMode.Soft) DefaultSubtitleMode = SubtitleMode.Burn;
            if (SubtitleStyle == null) SubtitleStyle = new SubtitleStyle();
            SubtitleStyle.Sanitize();
            if (Concurrency < 2) Concurrency = 2;
            if (Concurrency > 5) Concurrency = 5;
        }
    }

    internal class EncodeProfile
    {
        public string Name = "默认";
        public EncodeSettings Settings = new EncodeSettings();

        public EncodeProfile Clone()
        {
            var p = new EncodeProfile();
            p.Name = Name;
            p.Settings = Settings != null ? Settings.Clone() : new EncodeSettings();
            return p;
        }
    }

    internal class EncodeConfigStore
    {
        public List<EncodeProfile> Profiles = new List<EncodeProfile>();
        public string CurrentProfile = "默认";

        public static EncodeConfigStore CreateDefault()
        {
            var st = new EncodeConfigStore();
            var p = new EncodeProfile();
            p.Name = "默认";
            p.Settings = new EncodeSettings();
            p.Settings.Sanitize();
            st.Profiles.Add(p);
            st.CurrentProfile = "默认";
            return st;
        }

        public static EncodeConfigStore Load(string path)
        {
            EncodeConfigStore st = null;
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    string json = File.ReadAllText(path, Encoding.UTF8);
                    if (!string.IsNullOrEmpty(json))
                    {
                        var ser = new JavaScriptSerializer();
                        ser.MaxJsonLength = int.MaxValue;
                        st = ser.Deserialize<EncodeConfigStore>(json);
                    }
                }
            }
            catch { st = null; }
            if (st == null) st = CreateDefault();
            if (st.Profiles == null) st.Profiles = new List<EncodeProfile>();
            // 清洗并保证内置「默认」存在
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var cleaned = new List<EncodeProfile>();
            for (int i = 0; i < st.Profiles.Count; i++)
            {
                EncodeProfile p = st.Profiles[i];
                if (p == null) continue;
                if (string.IsNullOrEmpty(p.Name)) p.Name = "配置" + (i + 1).ToString(CultureInfo.InvariantCulture);
                p.Name = p.Name.Trim();
                if (p.Name.Length == 0) p.Name = "配置" + (i + 1).ToString(CultureInfo.InvariantCulture);
                if (seen.Contains(p.Name)) continue;
                seen.Add(p.Name);
                if (p.Settings == null) p.Settings = new EncodeSettings();
                p.Settings.Sanitize();
                cleaned.Add(p);
            }
            st.Profiles = cleaned;
            if (st.Find("默认") == null)
            {
                var d = new EncodeProfile();
                d.Name = "默认";
                d.Settings = new EncodeSettings();
                d.Settings.Sanitize();
                st.Profiles.Insert(0, d);
            }
            if (string.IsNullOrEmpty(st.CurrentProfile) || st.Find(st.CurrentProfile) == null)
                st.CurrentProfile = "默认";
            return st;
        }

        /// <summary>保存配置组为 JSON：先写临时文件再原子替换，失败向上抛出（不再静默吞异常）。</summary>
        public void Save(string path)
        {
            if (string.IsNullOrEmpty(path)) throw new ArgumentException("配置文件路径为空");
            var ser = new JavaScriptSerializer();
            ser.MaxJsonLength = int.MaxValue;
            string json = ser.Serialize(this);
            string tmp = path + ".tmp";
            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(tmp, json, new UTF8Encoding(false));
                if (File.Exists(path))
                {
                    try { File.Replace(tmp, path, null); }
                    catch (PlatformNotSupportedException) { File.Copy(tmp, path, true); TryDeleteFile(tmp); }
                    catch (NotSupportedException) { File.Copy(tmp, path, true); TryDeleteFile(tmp); }
                    catch (IOException)
                    {
                        // 部分文件系统不支持 Replace：回退为覆盖复制（仍保持旧文件可用直到新内容写完）
                        File.Copy(tmp, path, true);
                        TryDeleteFile(tmp);
                    }
                }
                else
                {
                    File.Move(tmp, path);
                }
            }
            catch
            {
                TryDeleteFile(tmp);
                throw;
            }
        }

        private static void TryDeleteFile(string p)
        {
            try { if (File.Exists(p)) File.Delete(p); } catch { }
        }

        public EncodeProfile Find(string name)
        {
            if (Profiles == null) return null;
            for (int i = 0; i < Profiles.Count; i++)
                if (string.Equals(Profiles[i].Name, name, StringComparison.Ordinal)) return Profiles[i];
            return null;
        }
    }

    // ---------------- 媒体探测结果 ----------------

    internal class AudioStreamInfo
    {
        public int Index;          // 在源文件音轨中的序号（0 起，对应 0:a:N）
        public string Codec = "";
        public string Profile = "";
        public int Channels;
        public string ChannelLayout = "";
        public int SampleRate;
        public long BitRate;       // bps，0 = 未知
        public string Language = "";
        public string Title = "";

        public string Describe()
        {
            string s = "音轨" + (Index + 1).ToString(CultureInfo.InvariantCulture)
                + " · " + (Codec.Length > 0 ? Codec : "未知");
            if (!string.IsNullOrEmpty(Profile)) s += "（" + Profile + "）";
            if (Channels > 0) s += " · " + Channels.ToString(CultureInfo.InvariantCulture) + "ch";
            if (!string.IsNullOrEmpty(ChannelLayout)) s += "（" + ChannelLayout + "）";
            if (SampleRate > 0) s += " · " + SampleRate.ToString(CultureInfo.InvariantCulture) + "Hz";
            s += " · " + MediaInfo.FormatBitrate(BitRate);
            if (!string.IsNullOrEmpty(Language)) s += " · " + Language;
            if (!string.IsNullOrEmpty(Title)) s += " · " + Title;
            return s;
        }
    }

    internal class SubtitleStreamInfo
    {
        public int Index;          // 在源文件字幕轨中的序号（0 起，对应 0:s:N）
        public string Codec = "";
        public string Language = "";
        public string Title = "";
        public bool IsDefault;

        public string Describe()
        {
            string s = "字幕轨" + (Index + 1).ToString(CultureInfo.InvariantCulture)
                + " · " + (Codec.Length > 0 ? Codec : "未知");
            if (IsDefault) s += " · 默认";
            if (!string.IsNullOrEmpty(Language)) s += " · " + Language;
            if (!string.IsNullOrEmpty(Title)) s += " · " + Title;
            return s;
        }
    }

    internal class MediaInfo
    {
        public bool Probed;
        public string ProbeError = "";
        public string FormatName = "";
        public string FormatLongName = "";
        public double DurationSeconds;
        public long SizeBytes;
        public long BitRate;       // 总码率 bps
        public string VideoCodec = "";
        public string VideoProfile = "";
        public int VideoLevel;
        public string PixFmt = "";
        public long VideoBitRate;  // bps，0 = 容器未提供
        public long FrameCount;
        public string ColorSpace = "";
        public string ColorTransfer = "";
        public string ColorPrimaries = "";
        public int Width;
        public int Height;
        public double Fps;
        public List<AudioStreamInfo> Audio = new List<AudioStreamInfo>();
        public List<SubtitleStreamInfo> Subtitles = new List<SubtitleStreamInfo>();

        /// <summary>码率（bps）统一显示：≥1 Mbps 显示 Mbps（附 kbps），否则 kbps；未知返回「未知」。</summary>
        public static string FormatBitrate(long bps)
        {
            if (bps <= 0) return "未知";
            if (bps >= 1000000)
                return string.Format(CultureInfo.InvariantCulture, "{0:0.00} Mbps（{1:N0} kbps）", bps / 1000000.0, bps / 1000.0);
            return string.Format(CultureInfo.InvariantCulture, "{0:N0} kbps", bps / 1000.0);
        }

        private static string LevelText(int level)
        {
            if (level <= 0) return "";
            return (level / 10).ToString(CultureInfo.InvariantCulture) + "." + (level % 10).ToString(CultureInfo.InvariantCulture);
        }

        public string Describe()
        {
            if (!Probed)
                return "未能读取媒体信息" + (string.IsNullOrEmpty(ProbeError) ? "" : "：" + ProbeError);
            var sb = new StringBuilder();
            string fmt = string.IsNullOrEmpty(FormatName) ? "未知" : FormatName;
            if (!string.IsNullOrEmpty(FormatLongName) && !string.Equals(FormatLongName, FormatName, StringComparison.OrdinalIgnoreCase))
                fmt = FormatLongName + "（" + fmt + "）";
            sb.AppendLine("容器格式：" + fmt);
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "时长：{0:hh\\:mm\\:ss\\.fff}（{1:N1} 秒）　大小：{2:N1} MB　总码率：{3}",
                TimeSpan.FromSeconds(Math.Max(0, DurationSeconds)), DurationSeconds, SizeBytes / 1048576.0,
                FormatBitrate(BitRate)));

            string v = "视频：" + (VideoCodec.Length > 0 ? VideoCodec : "无");
            string lv = LevelText(VideoLevel);
            if (!string.IsNullOrEmpty(VideoProfile) || lv.Length > 0)
                v += "（" + VideoProfile + (lv.Length > 0 ? "@" + lv : "") + "）";
            v += string.Format(CultureInfo.InvariantCulture, " · {0}×{1} · {2:0.###} fps", Width, Height, Fps);
            sb.AppendLine(v);

            var detail = new List<string>();
            if (!string.IsNullOrEmpty(PixFmt)) detail.Add("像素格式 " + PixFmt);
            if (VideoBitRate > 0) detail.Add("视频码率 " + FormatBitrate(VideoBitRate));
            else if (BitRate > 0)
            {
                long audioSum = 0;
                bool allKnown = true;
                for (int i = 0; i < Audio.Count; i++)
                {
                    if (Audio[i].BitRate > 0) audioSum += Audio[i].BitRate;
                    else allKnown = false;
                }
                long est = BitRate - audioSum;
                if (est > 0)
                    detail.Add("视频码率 约" + FormatBitrate(est) + (allKnown && audioSum > 0 ? "（总码率扣除音频估算）" : "（按总码率估算）"));
                else detail.Add("视频码率 未知");
            }
            else detail.Add("视频码率 未知");
            if (FrameCount > 0) detail.Add("帧数 " + FrameCount.ToString("N0", CultureInfo.InvariantCulture));
            var colors = new List<string>();
            if (!string.IsNullOrEmpty(ColorSpace)) colors.Add(ColorSpace);
            if (!string.IsNullOrEmpty(ColorPrimaries)) colors.Add("原色 " + ColorPrimaries);
            if (!string.IsNullOrEmpty(ColorTransfer)) colors.Add("传递 " + ColorTransfer);
            if (colors.Count > 0) detail.Add("色彩 " + string.Join(" / ", colors.ToArray()));
            if (detail.Count > 0) sb.AppendLine("　" + string.Join(" · ", detail.ToArray()));

            if (Audio.Count == 0) sb.AppendLine("音频轨（0）：无");
            else
            {
                sb.AppendLine("音频轨（" + Audio.Count.ToString(CultureInfo.InvariantCulture) + "）：");
                for (int i = 0; i < Audio.Count; i++) sb.AppendLine("　" + Audio[i].Describe());
            }
            if (Subtitles.Count == 0) sb.AppendLine("字幕轨（0）：无");
            else
            {
                sb.AppendLine("字幕轨（" + Subtitles.Count.ToString(CultureInfo.InvariantCulture) + "）：");
                for (int i = 0; i < Subtitles.Count; i++) sb.AppendLine("　" + Subtitles[i].Describe());
            }
            return sb.ToString();
        }
    }

    // ---------------- 任务模型 ----------------

    internal class AudioTrackPlan
    {
        public bool IsExternal;
        public int SourceIndex;        // 源内音轨序号（0 起）
        public string ExternalPath = "";
        public string DisplayName = "";
        public string SourceCodec = ""; // 源编码名（用于 MP4 copy 兼容判断）
        public bool Keep = true;
        public AudioCodecKind Codec = AudioCodecKind.Copy;
        public int BitrateKbps = 192;
        public int SourceSampleRate;   // 源音轨采样率（Hz，0=未知），用于判断是否改采样率
        public int SampleRateHz;       // 目标采样率（Hz，0=保持原始）
        public double OffsetSeconds = 0;
        public string Note = "";

        public AudioTrackPlan Clone()
        {
            var t = new AudioTrackPlan();
            t.IsExternal = IsExternal;
            t.SourceIndex = SourceIndex;
            t.ExternalPath = ExternalPath;
            t.DisplayName = DisplayName;
            t.SourceCodec = SourceCodec;
            t.Keep = Keep;
            t.Codec = Codec;
            t.BitrateKbps = BitrateKbps;
            t.SourceSampleRate = SourceSampleRate;
            t.SampleRateHz = SampleRateHz;
            t.OffsetSeconds = OffsetSeconds;
            t.Note = Note;
            return t;
        }
    }

    internal class SubtitleTrackPlan
    {
        public bool IsExternal;
        public int SourceIndex;        // 源内字幕轨序号（0 起）
        public string ExternalPath = "";
        public string DisplayName = "";
        public string SourceCodec = "";
        public bool Keep = true;
        public double OffsetSeconds = 0;
        public string Note = "";

        public SubtitleTrackPlan Clone()
        {
            var t = new SubtitleTrackPlan();
            t.IsExternal = IsExternal;
            t.SourceIndex = SourceIndex;
            t.ExternalPath = ExternalPath;
            t.DisplayName = DisplayName;
            t.SourceCodec = SourceCodec;
            t.Keep = Keep;
            t.OffsetSeconds = OffsetSeconds;
            t.Note = Note;
            return t;
        }
    }

    internal class EncodeTask
    {
        public string SourcePath = "";
        public string TargetPath = "";          // 期望目标路径（可能为自动生成）
        public bool TargetPathManual = false;
        public bool Overwrite = false;
        public bool SkipIfExists = false;
        public EncodeSettings Settings = new EncodeSettings();
        public MediaInfo SourceInfo = new MediaInfo();
        public List<AudioTrackPlan> AudioTracks = new List<AudioTrackPlan>();

        // 烧录字幕（单条）
        public SubKind BurnSourceKind = SubKind.External;
        public int BurnEmbeddedIndex = -1;
        public string BurnExternalPath = "";
        public double BurnOffsetSeconds = 0;

        // 软字幕（可多条，仅 MKV）
        public List<SubtitleTrackPlan> SoftSubtitles = new List<SubtitleTrackPlan>();

        // 规范化时产生的派生状态
        public bool AutoSwitchedToMkv = false;
        public string ContainerNote = "";
        public bool OverwriteDowngraded = false;
        public string EffectiveTargetPath = "";
        public string NormalizeWarning = "";
        public string HardwareNote = "";

        public EncodeTask Clone()
        {
            var t = new EncodeTask();
            t.SourcePath = SourcePath;
            t.TargetPath = TargetPath;
            t.TargetPathManual = TargetPathManual;
            t.Overwrite = Overwrite;
            t.SkipIfExists = SkipIfExists;
            t.Settings = Settings != null ? Settings.Clone() : new EncodeSettings();
            t.SourceInfo = CopyInfo(SourceInfo);
            if (AudioTracks != null)
                for (int i = 0; i < AudioTracks.Count; i++) t.AudioTracks.Add(AudioTracks[i].Clone());
            t.BurnSourceKind = BurnSourceKind;
            t.BurnEmbeddedIndex = BurnEmbeddedIndex;
            t.BurnExternalPath = BurnExternalPath;
            t.BurnOffsetSeconds = BurnOffsetSeconds;
            if (SoftSubtitles != null)
                for (int i = 0; i < SoftSubtitles.Count; i++) t.SoftSubtitles.Add(SoftSubtitles[i].Clone());
            t.AutoSwitchedToMkv = AutoSwitchedToMkv;
            t.ContainerNote = ContainerNote;
            t.OverwriteDowngraded = OverwriteDowngraded;
            t.EffectiveTargetPath = EffectiveTargetPath;
            t.NormalizeWarning = NormalizeWarning;
            t.HardwareNote = HardwareNote;
            return t;
        }

        public static MediaInfo CopyInfo(MediaInfo src)
        {
            var m = new MediaInfo();
            if (src == null) return m;
            m.Probed = src.Probed;
            m.ProbeError = src.ProbeError;
            m.FormatName = src.FormatName;
            m.FormatLongName = src.FormatLongName;
            m.DurationSeconds = src.DurationSeconds;
            m.SizeBytes = src.SizeBytes;
            m.BitRate = src.BitRate;
            m.VideoCodec = src.VideoCodec;
            m.VideoProfile = src.VideoProfile;
            m.VideoLevel = src.VideoLevel;
            m.PixFmt = src.PixFmt;
            m.VideoBitRate = src.VideoBitRate;
            m.FrameCount = src.FrameCount;
            m.ColorSpace = src.ColorSpace;
            m.ColorTransfer = src.ColorTransfer;
            m.ColorPrimaries = src.ColorPrimaries;
            m.Width = src.Width;
            m.Height = src.Height;
            m.Fps = src.Fps;
            if (src.Audio != null)
                for (int i = 0; i < src.Audio.Count; i++)
                {
                    AudioStreamInfo a = src.Audio[i];
                    var na = new AudioStreamInfo();
                    na.Index = a.Index; na.Codec = a.Codec; na.Profile = a.Profile;
                    na.Channels = a.Channels; na.ChannelLayout = a.ChannelLayout;
                    na.SampleRate = a.SampleRate; na.BitRate = a.BitRate;
                    na.Language = a.Language; na.Title = a.Title;
                    m.Audio.Add(na);
                }
            if (src.Subtitles != null)
                for (int i = 0; i < src.Subtitles.Count; i++)
                {
                    SubtitleStreamInfo s = src.Subtitles[i];
                    var ns = new SubtitleStreamInfo();
                    ns.Index = s.Index; ns.Codec = s.Codec; ns.Language = s.Language; ns.Title = s.Title;
                    ns.IsDefault = s.IsDefault;
                    m.Subtitles.Add(ns);
                }
            return m;
        }
    }

    // ---------------- 命令计划 ----------------

    internal class SubtitleExtract
    {
        public string Source = "";
        public int SubtitleIndex;
        public string Output = "";
        public string Format = "srt";
    }

    internal class EncodeCommand
    {
        public List<string> Args = new List<string>();
        public List<SubtitleExtract> Extracts = new List<SubtitleExtract>();
        public string WritePath = "";
        public string FinalPath = "";
        public bool DoOverwrite = false;
        public List<string> Warnings = new List<string>();
        public string VideoFilterSummary = "";
    }

    // ======================= 规划器（纯函数） =======================

    internal static class EncodePlanner
    {
        // ---------------- 标签与预设 ----------------

        private static int[] _bitratePresets;
        public static int[] BitratePresetsKbps()
        {
            if (_bitratePresets == null)
            {
                var a = new int[11];
                a[0] = 256; a[1] = 384; a[2] = 512; a[3] = 768; a[4] = 1000;
                a[5] = 1500; a[6] = 2000; a[7] = 2500; a[8] = 3000; a[9] = 4000;
                a[10] = 8000;
                _bitratePresets = a;
            }
            return _bitratePresets;
        }

        public static string[] BitratePresetLabels()
        {
            var list = new List<string>();
            int[] kb = BitratePresetsKbps();
            for (int i = 0; i < kb.Length; i++) list.Add(KbpsLabel(kb[i]));
            return list.ToArray();
        }

        // ---- 音轨码率 / 采样率下拉选项（可下拉选择，也可直接录入） ----

        private static int[] _audioBitratePresets;
        public static int[] AudioBitratePresetsKbps()
        {
            if (_audioBitratePresets == null)
            {
                var a = new int[12];
                a[0] = 64; a[1] = 96; a[2] = 112; a[3] = 128; a[4] = 160; a[5] = 192;
                a[6] = 224; a[7] = 256; a[8] = 320; a[9] = 384; a[10] = 448; a[11] = 512;
                _audioBitratePresets = a;
            }
            return _audioBitratePresets;
        }

        public static string[] AudioBitratePresetLabels()
        {
            int[] kb = AudioBitratePresetsKbps();
            string[] a = new string[kb.Length];
            for (int i = 0; i < kb.Length; i++) a[i] = kb[i].ToString(CultureInfo.InvariantCulture);
            return a;
        }

        private static int[] _sampleRatePresets;
        public static int[] SampleRatePresetsHz()
        {
            if (_sampleRatePresets == null)
            {
                var a = new int[14];
                a[0] = 0; a[1] = 8000; a[2] = 11025; a[3] = 12000; a[4] = 16000; a[5] = 22050;
                a[6] = 24000; a[7] = 32000; a[8] = 44100; a[9] = 48000; a[10] = 88200;
                a[11] = 96000; a[12] = 176400; a[13] = 192000;
                _sampleRatePresets = a;
            }
            return _sampleRatePresets;
        }

        /// <summary>采样率下拉标签：「原始」= 0（保持源采样率），其余为 Hz 数值。</summary>
        public static string[] SampleRatePresetLabels()
        {
            int[] v = SampleRatePresetsHz();
            string[] a = new string[v.Length];
            for (int i = 0; i < v.Length; i++) a[i] = v[i] > 0 ? v[i].ToString(CultureInfo.InvariantCulture) : "原始";
            return a;
        }

        public static string SampleRateLabel(int hz)
        {
            return hz > 0 ? hz.ToString(CultureInfo.InvariantCulture) : "原始";
        }

        /// <summary>解析采样率输入：空 / 「原始」/「原样」/ 0 = 0（保持原样）；
        /// 合法范围 8000–192000 Hz（整数）。</summary>
        public static bool TryParseSampleRate(string text, out int hz)
        {
            hz = 0;
            if (string.IsNullOrEmpty(text)) return true;
            string s = text.Trim();
            if (s.Length == 0 || s == "原始" || s == "原样" || s == "保持原样") return true;
            int v;
            if (!int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v)) return false;
            if (v == 0) { hz = 0; return true; }
            if (v < 8000 || v > 192000) return false;
            hz = v;
            return true;
        }

        public static string[] SoftwarePresetList()
        {
            return new string[] { "ultrafast", "superfast", "veryfast", "faster", "fast", "medium", "slow", "slower", "veryslow" };
        }

        public static string[] HardwarePresetList()
        {
            return new string[] { "p1", "p2", "p3", "p4", "p5", "p6", "p7" };
        }

        public static bool IsSoftwarePreset(string p)
        {
            string[] a = SoftwarePresetList();
            for (int i = 0; i < a.Length; i++) if (a[i] == p) return true;
            return false;
        }

        public static bool IsHardwarePreset(string p)
        {
            string[] a = HardwarePresetList();
            for (int i = 0; i < a.Length; i++) if (a[i] == p) return true;
            return false;
        }

        public static string KbpsLabel(int kbps)
        {
            if (kbps >= 1000)
            {
                double m = kbps / 1000.0;
                if (Math.Abs(m - Math.Round(m)) < 0.0005)
                    return m.ToString("0", CultureInfo.InvariantCulture) + "M";
                return m.ToString("0.###", CultureInfo.InvariantCulture) + "M";
            }
            return kbps.ToString(CultureInfo.InvariantCulture) + "k";
        }

        public static string AudioKbpsLabel(int kbps)
        {
            return kbps.ToString(CultureInfo.InvariantCulture) + "k";
        }

        /// <summary>编码后输出文件相对源文件的体积变化（百分比，正=增大、负=减小）。
        /// 源文件或输出大小未知时返回 0。</summary>
        public static double SizeDeltaPercent(long sourceBytes, long outputBytes)
        {
            if (sourceBytes <= 0 || outputBytes <= 0) return 0;
            return (outputBytes - sourceBytes) * 100.0 / sourceBytes;
        }

        /// <summary>体积变化完整描述：如「较源文件增加 12.3%」「较源文件减少 5.2%」「与源文件相同」；
        /// 大小未知时返回空字符串。</summary>
        public static string SizeDeltaText(long sourceBytes, long outputBytes)
        {
            if (sourceBytes <= 0 || outputBytes <= 0) return "";
            double pct = SizeDeltaPercent(sourceBytes, outputBytes);
            if (Math.Abs(pct) < 0.05) return "与源文件相同";
            return pct > 0
                ? "较源文件增加 " + pct.ToString("0.0", CultureInfo.InvariantCulture) + "%"
                : "较源文件减少 " + Math.Abs(pct).ToString("0.0", CultureInfo.InvariantCulture) + "%";
        }

        /// <summary>体积变化短标签（用于队列状态列）：如「+12.3%」「-5.2%」；大小未知返回空字符串。</summary>
        public static string SizeDeltaShort(long sourceBytes, long outputBytes)
        {
            if (sourceBytes <= 0 || outputBytes <= 0) return "";
            double pct = SizeDeltaPercent(sourceBytes, outputBytes);
            if (Math.Abs(pct) < 0.05) return "0.0%";
            return (pct > 0 ? "+" : "-") + Math.Abs(pct).ToString("0.0", CultureInfo.InvariantCulture) + "%";
        }

        public static string ContainerLabel(EncodeContainer c)
        {
            return c == EncodeContainer.Mkv ? "MKV" : "MP4";
        }

        public static string ContainerExtension(EncodeContainer c)
        {
            return c == EncodeContainer.Mkv ? ".mkv" : ".mp4";
        }

        public static string VideoCodecLabel(VideoCodecKind c)
        {
            return c == VideoCodecKind.H265 ? "H.265" : "H.264";
        }

        public static string HardwareLabel(HardwareKind h)
        {
            if (h == HardwareKind.Nvenc) return "NVENC";
            if (h == HardwareKind.Qsv) return "QSV";
            if (h == HardwareKind.Amf) return "AMF";
            if (h == HardwareKind.Mf) return "MediaFoundation";
            return "硬件";
        }

        public static string AudioCodecLabel(AudioCodecKind c)
        {
            if (c == AudioCodecKind.Aac) return "AAC";
            if (c == AudioCodecKind.Mp3) return "MP3";
            return "copy";
        }

        public static string SubtitleModeLabel(SubtitleMode m)
        {
            if (m == SubtitleMode.Burn) return "烧录（硬字幕）";
            if (m == SubtitleMode.Soft) return "MKV 软字幕";
            return "不处理";
        }

        public static string ResolutionLabel(string mode)
        {
            if (mode == "1080p") return "1080p";
            if (mode == "720p") return "720p";
            if (mode == "480p") return "480p";
            if (mode == "custom") return "自定义";
            return "原始分辨率";
        }

        public static string FpsLabel(double fps)
        {
            if (fps <= 0) return "原始帧率";
            return fps.ToString("0.###", CultureInfo.InvariantCulture) + " fps";
        }

        /// <summary>解析码率文本：支持 "2048"、"2048k"、"2M"、"1.5M"。</summary>
        public static bool TryParseKbps(string text, out int kbps)
        {
            kbps = 0;
            if (string.IsNullOrEmpty(text)) return false;
            string s = text.Trim().ToLowerInvariant().Replace(" ", "");
            if (s.Length == 0) return false;
            double mult = 1;
            if (s.EndsWith("kbps")) { s = s.Substring(0, s.Length - 4); }
            else if (s.EndsWith("k")) { s = s.Substring(0, s.Length - 1); }
            else if (s.EndsWith("mbps")) { s = s.Substring(0, s.Length - 4); mult = 1000; }
            else if (s.EndsWith("m")) { s = s.Substring(0, s.Length - 1); mult = 1000; }
            double v;
            if (!double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v)) return false;
            double r = v * mult;
            if (r < 8 || r > 200000) return false;
            kbps = (int)Math.Round(r);
            return kbps >= 8;
        }

        public static bool TryParseDouble(string text, double min, double max, out double v)
        {
            v = 0;
            if (string.IsNullOrEmpty(text)) return false;
            double t;
            if (!double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out t)) return false;
            if (t < min || t > max) return false;
            v = t;
            return true;
        }

        public static string ColorHex(int rgb)
        {
            return "#" + ((rgb >> 16) & 0xFF).ToString("X2", CultureInfo.InvariantCulture)
                + ((rgb >> 8) & 0xFF).ToString("X2", CultureInfo.InvariantCulture)
                + (rgb & 0xFF).ToString("X2", CultureInfo.InvariantCulture);
        }

        public static bool TryParseColorHex(string text, out int rgb)
        {
            rgb = 0;
            if (string.IsNullOrEmpty(text)) return false;
            string s = text.Trim();
            if (s.StartsWith("#")) s = s.Substring(1);
            if (s.Length != 6) return false;
            int v;
            if (!int.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out v)) return false;
            rgb = v & 0xFFFFFF;
            return true;
        }

        /// <summary>ASS 颜色：&amp;H00BBGGRR。</summary>
        public static string AssColor(int rgb)
        {
            int r = (rgb >> 16) & 0xFF;
            int g = (rgb >> 8) & 0xFF;
            int b = rgb & 0xFF;
            return string.Format(CultureInfo.InvariantCulture, "&H00{0:X2}{1:X2}{2:X2}", b, g, r);
        }

        public static bool IsTextSubtitleCodec(string codec)
        {
            if (string.IsNullOrEmpty(codec)) return true;
            string c = codec.ToLowerInvariant();
            if (c == "subrip" || c == "srt" || c == "ass" || c == "ssa" || c == "text"
                || c == "webvtt" || c == "mov_text" || c == "microdvd" || c == "sami" || c == "sami")
                return true;
            // 位图字幕
            if (c == "hdmv_pgs_subtitle" || c == "dvd_subtitle" || c == "dvb_subtitle" || c == "xsub")
                return false;
            return true;
        }

        /// <summary>MP4 可 copy 的音频编码（保守清单）；其它在 MP4 下必须转 AAC/MP3。</summary>
        public static bool IsMp4AudioCopyCompatible(string codec)
        {
            if (string.IsNullOrEmpty(codec)) return false;
            string c = codec.ToLowerInvariant();
            return c == "aac" || c == "mp3" || c == "mp2" || c == "ac3" || c == "eac3" || c == "alac";
        }

        public static bool IsMp4AudioCopyCompatible(AudioCodecKind codec, string sourceCodec)
        {
            if (codec != AudioCodecKind.Copy) return true;
            return IsMp4AudioCopyCompatible(sourceCodec);
        }

        // ---------------- 任务创建 / 规范化 ----------------

        public static EncodeTask CreateTask(string sourcePath, MediaInfo info, EncodeSettings settings)
        {
            var t = new EncodeTask();
            t.SourcePath = sourcePath;
            t.Settings = settings != null ? settings.Clone() : new EncodeSettings();
            t.Settings.Sanitize();
            t.SourceInfo = EncodeTask.CopyInfo(info);
            if (info != null && info.Audio != null)
            {
                for (int i = 0; i < info.Audio.Count; i++)
                {
                    AudioStreamInfo a = info.Audio[i];
                    var p = new AudioTrackPlan();
                    p.IsExternal = false;
                    p.SourceIndex = a.Index;
                    p.DisplayName = a.Describe();
                    p.SourceCodec = a.Codec;
                    p.Keep = true;
                    p.Codec = t.Settings.DefaultAudioCodec;
                    p.BitrateKbps = t.Settings.DefaultAudioBitrateKbps;
                    p.SourceSampleRate = a.SampleRate;
                    p.SampleRateHz = 0;
                    p.OffsetSeconds = 0;
                    t.AudioTracks.Add(p);
                }
            }
            if (info != null && info.Subtitles != null)
            {
                for (int i = 0; i < info.Subtitles.Count; i++)
                {
                    SubtitleStreamInfo s = info.Subtitles[i];
                    var sp = new SubtitleTrackPlan();
                    sp.IsExternal = false;
                    sp.SourceIndex = s.Index;
                    sp.DisplayName = s.Describe();
                    sp.SourceCodec = s.Codec;
                    sp.Keep = false;
                    if (!IsTextSubtitleCodec(s.Codec)) sp.Note = "位图字幕仅原样搬运，不支持偏移/样式";
                    t.SoftSubtitles.Add(sp);
                }
            }
            t.TargetPathManual = false;
            NormalizeTask(t);
            return t;
        }

        public static int KeptAudioCount(EncodeTask t)
        {
            int n = 0;
            if (t == null || t.AudioTracks == null) return 0;
            for (int i = 0; i < t.AudioTracks.Count; i++)
                if (t.AudioTracks[i].Keep) n++;
            return n;
        }

        public static int KeptSoftSubtitleCount(EncodeTask t)
        {
            if (t == null || t.SoftSubtitles == null) return 0;
            if (t.Settings == null || t.Settings.DefaultSubtitleMode != SubtitleMode.Soft) return 0;
            int n = 0;
            for (int i = 0; i < t.SoftSubtitles.Count; i++)
                if (t.SoftSubtitles[i].Keep) n++;
            return n;
        }

        /// <summary>是否必须使用 MKV（多音轨 / 软字幕）；给出原因文本。</summary>
        public static bool IsContainerLocked(EncodeTask t, out string reason)
        {
            reason = "";
            if (t == null) return false;
            int audio = KeptAudioCount(t);
            int subs = KeptSoftSubtitleCount(t);
            var parts = new List<string>();
            if (audio > 1) parts.Add("多音轨（" + audio.ToString(CultureInfo.InvariantCulture) + " 轨）");
            if (subs > 0) parts.Add("软字幕（" + subs.ToString(CultureInfo.InvariantCulture) + " 条）");
            if (parts.Count == 0) return false;
            reason = string.Join(" + ", parts.ToArray());
            return true;
        }

        /// <summary>
        /// 规范化任务：容器自动锁定、音轨 copy 兼容、覆盖降级、目标路径生成。
        /// 任何参数变更后都应调用一次，Result 直接可用。
        /// </summary>
        public static void NormalizeTask(EncodeTask t)
        {
            if (t == null) return;
            if (t.Settings == null) t.Settings = new EncodeSettings();
            t.Settings.Sanitize();
            if (t.AudioTracks == null) t.AudioTracks = new List<AudioTrackPlan>();
            if (t.SoftSubtitles == null) t.SoftSubtitles = new List<SubtitleTrackPlan>();
            t.NormalizeWarning = "";

            // 1) 容器自动锁定 MKV（多音轨 / 软字幕）
            string lockReason;
            bool locked = IsContainerLocked(t, out lockReason);
            string notes = "";
            if (locked)
            {
                if (t.Settings.Container == EncodeContainer.Mp4)
                {
                    t.Settings.Container = EncodeContainer.Mkv;
                    t.AutoSwitchedToMkv = true;
                }
                notes = "容器已自动切换为 MKV 并锁定：" + lockReason;
            }
            else
            {
                t.ContainerNote = "";
            }
            if (locked) t.ContainerNote = notes;
            else if (t.AutoSwitchedToMkv && t.Settings.Container == EncodeContainer.Mkv)
                t.ContainerNote = "已因多音轨/多字幕切换为 MKV（条件取消后不自动切回）";

            // 2) 音轨：偏移要求重编码；MP4 下不兼容的 copy 强制转 AAC
            var warns = new List<string>();
            EncodeContainer cont = t.Settings.Container;
            for (int i = 0; i < t.AudioTracks.Count; i++)
            {
                AudioTrackPlan a = t.AudioTracks[i];
                a.Note = "";
                if (a.BitrateKbps < 16) a.BitrateKbps = 192;
                if (double.IsNaN(a.OffsetSeconds) || double.IsInfinity(a.OffsetSeconds)) a.OffsetSeconds = 0;
                if (a.SampleRateHz != 0 && (a.SampleRateHz < 8000 || a.SampleRateHz > 192000)) a.SampleRateHz = 0;
                bool rateChange = a.SampleRateHz > 0 && a.SampleRateHz != a.SourceSampleRate;
                if (a.Codec == AudioCodecKind.Copy && Math.Abs(a.OffsetSeconds) > 0.0005)
                {
                    a.Codec = AudioCodecKind.Aac;
                    a.Note = "已设偏移，需重编码 → 已改为 AAC";
                }
                else if (a.Codec == AudioCodecKind.Copy && rateChange)
                {
                    a.Codec = AudioCodecKind.Aac;
                    a.Note = "已设采样率，需重编码 → 已改为 AAC";
                }
                else if (a.Codec == AudioCodecKind.Copy && cont == EncodeContainer.Mp4
                    && !IsMp4AudioCopyCompatible(a.SourceCodec))
                {
                    a.Codec = AudioCodecKind.Aac;
                    string sc = string.IsNullOrEmpty(a.SourceCodec) ? "未知编码" : a.SourceCodec;
                    a.Note = "MP4 不兼容 " + sc + "，已强制转 AAC";
                }
                if (a.IsExternal && !File.Exists(a.ExternalPath) && a.Keep)
                    a.Note = string.IsNullOrEmpty(a.Note) ? "外部音轨文件不存在" : a.Note + "；外部音轨文件不存在";
            }

            // 3) 软字幕：位图字幕不支持偏移；MP4 不允许软字幕
            if (t.Settings.DefaultSubtitleMode == SubtitleMode.Soft && cont == EncodeContainer.Mp4)
            {
                // 软字幕模式下只要有保留的软字幕就会锁 MKV；若一条都没保留则不改容器
                int keptSoft = 0;
                for (int i = 0; i < t.SoftSubtitles.Count; i++) if (t.SoftSubtitles[i].Keep) keptSoft++;
                if (keptSoft > 0)
                {
                    t.Settings.Container = EncodeContainer.Mkv;
                    t.AutoSwitchedToMkv = true;
                    t.ContainerNote = "容器已自动切换为 MKV 并锁定：软字幕（" + keptSoft.ToString(CultureInfo.InvariantCulture) + " 条）";
                    cont = EncodeContainer.Mkv;
                }
            }
            for (int i = 0; i < t.SoftSubtitles.Count; i++)
            {
                SubtitleTrackPlan sp = t.SoftSubtitles[i];
                if (double.IsNaN(sp.OffsetSeconds) || double.IsInfinity(sp.OffsetSeconds)) sp.OffsetSeconds = 0;
                if (!IsTextSubtitleCodec(sp.SourceCodec) && Math.Abs(sp.OffsetSeconds) > 0.0005)
                {
                    sp.OffsetSeconds = 0;
                    sp.Note = "位图字幕仅原样搬运，已忽略偏移";
                }
            }
            if (double.IsNaN(t.BurnOffsetSeconds) || double.IsInfinity(t.BurnOffsetSeconds)) t.BurnOffsetSeconds = 0;
            if (t.BurnSourceKind == SubKind.Embedded)
            {
                string bc = "";
                if (t.SourceInfo != null && t.BurnEmbeddedIndex >= 0 && t.BurnEmbeddedIndex < t.SourceInfo.Subtitles.Count)
                    bc = t.SourceInfo.Subtitles[t.BurnEmbeddedIndex].Codec;
                if (!IsTextSubtitleCodec(bc))
                    warns.Add("内嵌位图字幕不支持烧录，请改用文本字幕轨");
            }

            // 4) 目标路径与覆盖规则（所有用户可输入路径先校验，任何异常都回退默认输出路径）
            string contExt = ContainerExtension(t.Settings.Container);
            string srcDir = "";
            string srcStem = "";
            string srcExt = "";
            try
            {
                srcDir = Path.GetDirectoryName(t.SourcePath);
                srcStem = Path.GetFileNameWithoutExtension(t.SourcePath);
                srcExt = Path.GetExtension(t.SourcePath);
            }
            catch { }
            if (string.IsNullOrEmpty(srcDir)) srcDir = ".";
            if (string.IsNullOrEmpty(srcExt)) srcExt = contExt;
            srcExt = srcExt.ToLowerInvariant();
            string defaultTarget = "";
            try { defaultTarget = Path.Combine(Path.Combine(srcDir, AppConfig.EncodeOutSubDir), srcStem + contExt); }
            catch { defaultTarget = ""; }

            t.OverwriteDowngraded = false;
            string target = defaultTarget;
            if (t.TargetPathManual && !string.IsNullOrEmpty(t.TargetPath))
            {
                string normalized;
                string vErr;
                if (TryValidateTargetPath(t.TargetPath, out normalized, out vErr))
                {
                    target = normalized;
                    try
                    {
                        string tExt = Path.GetExtension(target).ToLowerInvariant();
                        if (!string.Equals(tExt, contExt, StringComparison.OrdinalIgnoreCase))
                        {
                            if (string.IsNullOrEmpty(tExt)) target = target + contExt;
                            else target = Path.Combine(Path.GetDirectoryName(target) ?? srcDir,
                                Path.GetFileNameWithoutExtension(target) + contExt);
                        }
                    }
                    catch
                    {
                        target = defaultTarget;
                        t.TargetPathManual = false;
                        warns.Add("目标路径无法解析，已恢复默认输出路径");
                    }
                }
                else
                {
                    t.TargetPathManual = false;
                    target = defaultTarget;
                    warns.Add("目标路径无效（" + vErr + "），已恢复默认输出路径");
                }
            }

            bool useOverwrite = t.Overwrite;
            try
            {
                if (useOverwrite)
                {
                    if (!string.Equals(srcExt, contExt, StringComparison.OrdinalIgnoreCase))
                    {
                        // 覆盖原文件要求容器与源扩展名一致，否则改为同目录输出新文件
                        t.OverwriteDowngraded = true;
                        useOverwrite = false;
                        target = Path.Combine(srcDir, srcStem + contExt);
                        warns.Add("覆盖原文件不可用：容器 " + ContainerLabel(t.Settings.Container)
                            + " 与源扩展名 " + srcExt + " 不一致，已改为同目录输出新文件，源文件保留");
                    }
                    else
                    {
                        target = t.SourcePath;
                    }
                }
                else
                {
                    // 非覆盖模式下目标绝不能等于源文件
                    if (string.Equals(target, t.SourcePath, StringComparison.OrdinalIgnoreCase))
                    {
                        target = Path.Combine(srcDir, srcStem + "_enc" + contExt);
                        warns.Add("目标路径与源文件相同，已改为同目录加 _enc 后缀");
                    }
                }
            }
            catch
            {
                t.OverwriteDowngraded = t.Overwrite;
                useOverwrite = false;
                target = defaultTarget;
                warns.Add("输出路径处理异常，已恢复默认输出路径");
            }
            t.TargetPath = target;
            t.EffectiveTargetPath = target;
            string warnStr = string.Join("；", warns.ToArray());
            if (!string.IsNullOrEmpty(t.HardwareNote))
                warnStr = warnStr.Length > 0 ? (t.HardwareNote + "；" + warnStr) : t.HardwareNote;
            t.NormalizeWarning = warnStr;
        }

        /// <summary>源文件去重键：规范化为完整路径并统一大小写（Windows 文件系统不区分大小写）。</summary>
        public static string SourceKey(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            try { return Path.GetFullPath(path).TrimEnd('\\', '/').ToUpperInvariant(); }
            catch { return path.Trim().TrimEnd('\\', '/').ToUpperInvariant(); }
        }

        /// <summary>路径的直接父目录名是否为重编码默认输出目录 encoded。</summary>
        public static bool IsInEncodeOutDir(string path)
        {
            return InputScanner.IsDirectChildOfSubdir(path, AppConfig.EncodeOutSubDir);
        }

        /// <summary>
        /// 校验并规范化手动填写的目标路径：
        /// 必须为绝对路径，拒绝非法字符（&lt;&gt;"|*? 与控制字符）、空路径、无法规范化的路径。
        /// </summary>
        public static bool TryValidateTargetPath(string raw, out string normalized, out string error)
        {
            normalized = "";
            error = "";
            if (string.IsNullOrEmpty(raw)) { error = "路径为空"; return false; }
            string s = raw.Trim().Trim('"');
            if (s.Length == 0) { error = "路径为空"; return false; }

            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c < 32) { error = "包含控制字符"; return false; }
                if (c == '<' || c == '>' || c == '"' || c == '|' || c == '*' || c == '?')
                {
                    error = "包含非法字符 " + c.ToString();
                    return false;
                }
            }

            try
            {
                if (!Path.IsPathRooted(s)) { error = "请输入完整路径（如 X:\\文件夹\\输出.mp4）"; return false; }
                string full = Path.GetFullPath(s);
                if (string.IsNullOrEmpty(full)) { error = "路径无法解析"; return false; }
                string root = Path.GetPathRoot(full);
                if (string.IsNullOrEmpty(root)) { error = "缺少盘符或根路径"; return false; }
                // 逐段检查非法文件名字符（Windows 盘符冒号仅允许出现在根前缀）
                string rest = full.Substring(root.Length);
                if (rest.IndexOf(':') >= 0) { error = "包含非法字符 :"; return false; }
                normalized = full;
                return true;
            }
            catch (Exception ex)
            {
                error = "路径格式无效（" + ex.Message + "）";
                return false;
            }
        }

        /// <summary>队列开始执行时解析目标路径冲突：已存在或已被排队中的其他任务占用时自动加 &lt;em&gt;_1/_2&lt;/em&gt;。</summary>
        public static string ResolveRunTarget(EncodeTask t, HashSet<string> reserved)
        {
            if (t == null) return "";
            bool useOverwrite = t.Overwrite && !t.OverwriteDowngraded;
            string desired = t.EffectiveTargetPath;
            if (string.IsNullOrEmpty(desired)) desired = t.TargetPath;
            if (useOverwrite) return desired;
            if (reserved == null) reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string cand = desired;
            if (!reserved.Contains(cand) && !File.Exists(cand))
            {
                reserved.Add(cand);
                return cand;
            }
            string dir = "";
            string stem = "";
            string ext = "";
            try
            {
                dir = Path.GetDirectoryName(desired);
                stem = Path.GetFileNameWithoutExtension(desired);
                ext = Path.GetExtension(desired);
            }
            catch { }
            for (int i = 1; i < 10000; i++)
            {
                cand = Path.Combine(dir ?? "", stem + "_" + i.ToString(CultureInfo.InvariantCulture) + ext);
                if (!reserved.Contains(cand) && !File.Exists(cand))
                {
                    reserved.Add(cand);
                    return cand;
                }
            }
            cand = Path.Combine(dir ?? "", stem + "_" + Guid.NewGuid().ToString("N") + ext);
            reserved.Add(cand);
            return cand;
        }

        // ---------------- 摘要 ----------------

        public static string VideoSummary(EncodeTask t)
        {
            if (t == null) return "";
            var s = new List<string>();
            s.Add(VideoCodecLabel(t.Settings.VideoCodec) + (t.Settings.UseHardware ? " 硬" + HardwareLabel(t.Settings.Hardware) : " 软"));
            if (t.Settings.ResolutionMode != "original")
            {
                if (t.Settings.ResolutionMode == "custom")
                    s.Add(t.Settings.CustomWidth.ToString(CultureInfo.InvariantCulture) + "×"
                        + t.Settings.CustomHeight.ToString(CultureInfo.InvariantCulture));
                else s.Add(t.Settings.ResolutionMode);
            }
            if (t.Settings.Fps > 0) s.Add(t.Settings.Fps.ToString("0.###", CultureInfo.InvariantCulture) + "fps");
            s.Add(KbpsLabel(t.Settings.BitrateKbps));
            return string.Join(" ", s.ToArray());
        }

        public static string AudioSubSummary(EncodeTask t)
        {
            if (t == null) return "";
            var s = new List<string>();
            int a = KeptAudioCount(t);
            s.Add("音轨" + a.ToString(CultureInfo.InvariantCulture));
            SubtitleMode m = t.Settings.DefaultSubtitleMode;
            if (m == SubtitleMode.Burn)
            {
                bool has = (t.BurnSourceKind == SubKind.External && !string.IsNullOrEmpty(t.BurnExternalPath))
                    || (t.BurnSourceKind == SubKind.Embedded && t.BurnEmbeddedIndex >= 0);
                s.Add(has ? "烧录" : "无字幕");
            }
            else if (m == SubtitleMode.Soft)
            {
                int c = KeptSoftSubtitleCount(t);
                s.Add(c > 0 ? "软字幕×" + c.ToString(CultureInfo.InvariantCulture) : "无字幕");
            }
            else s.Add("无字幕");
            return string.Join(" / ", s.ToArray());
        }

        public static string TaskSummaryLine(EncodeTask t)
        {
            if (t == null) return "";
            return VideoSummary(t) + " | " + AudioSubSummary(t) + " | "
                + ContainerLabel(t.Settings.Container)
                + (t.Overwrite && !t.OverwriteDowngraded ? " 覆盖" : "");
        }

        // ---------------- FFmpeg 参数构造 ----------------

        public static string SubtitlesFilterPathEscape(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            string p = path.Replace("\\", "/");
            p = p.Replace(":", "\\:");
            p = p.Replace("'", "\\'");
            return p;
        }

        public static string BuildForceStyle(SubtitleStyle st)
        {
            if (st == null) st = new SubtitleStyle();
            string font = string.IsNullOrEmpty(st.FontName) ? "微软雅黑" : st.FontName;
            font = font.Replace("'", "").Replace(",", " ").Replace(":", " ");
            return string.Format(CultureInfo.InvariantCulture,
                "FontName={0},FontSize={1},PrimaryColour={2},OutlineColour={3},Outline={4},Shadow={5},Alignment={6},MarginL={7},MarginR={8},MarginV={9}",
                font, st.FontSize, AssColor(st.PrimaryColor), AssColor(st.OutlineColor),
                st.OutlineWidth.ToString("0.###", CultureInfo.InvariantCulture),
                st.Shadow.ToString("0.###", CultureInfo.InvariantCulture),
                st.Alignment, st.MarginL, st.MarginR, st.MarginV);
        }

        public static string VideoEncoderName(VideoCodecKind codec, bool hardware, HardwareKind hw)
        {
            if (!hardware) return codec == VideoCodecKind.H265 ? "libx265" : "libx264";
            if (hw == HardwareKind.Nvenc) return codec == VideoCodecKind.H265 ? "hevc_nvenc" : "h264_nvenc";
            if (hw == HardwareKind.Qsv) return codec == VideoCodecKind.H265 ? "hevc_qsv" : "h264_qsv";
            if (hw == HardwareKind.Amf) return codec == VideoCodecKind.H265 ? "hevc_amf" : "h264_amf";
            if (hw == HardwareKind.Mf) return codec == VideoCodecKind.H265 ? "hevc_mf" : "h264_mf";
            return codec == VideoCodecKind.H265 ? "libx265" : "libx264";
        }

        private static string QsvPresetName(string p)
        {
            if (p == "p1") return "veryfast";
            if (p == "p2") return "faster";
            if (p == "p3") return "fast";
            if (p == "p4") return "medium";
            if (p == "p5") return "slow";
            if (p == "p6") return "slower";
            if (p == "p7") return "veryslow";
            return "medium";
        }

        private static string AmfQualityName(string p)
        {
            if (p == "p1" || p == "p2") return "speed";
            if (p == "p6" || p == "p7") return "quality";
            return "balanced";
        }

        private static int MakeEven(int v)
        {
            if (v < 2) return 2;
            if (v > 16384) v = 16384;
            if ((v & 1) != 0) v++;
            if (v > 16384) v = 16384;
            return v;
        }

        /// <summary>返回 scale 滤镜字符串；无需缩放返回 null。</summary>
        public static string BuildScaleFilter(EncodeTask task)
        {
            EncodeSettings st = task.Settings;
            if (string.IsNullOrEmpty(st.ResolutionMode) || st.ResolutionMode == "original") return null;
            int srcW = task.SourceInfo != null ? task.SourceInfo.Width : 0;
            int srcH = task.SourceInfo != null ? task.SourceInfo.Height : 0;

            if (st.ResolutionMode == "1080p" || st.ResolutionMode == "720p" || st.ResolutionMode == "480p")
            {
                int n = st.ResolutionMode == "1080p" ? 1080 : (st.ResolutionMode == "720p" ? 720 : 480);
                if (srcW > 0 && srcH > 0)
                {
                    int w, h;
                    if (srcW >= srcH)
                    {
                        h = MakeEven(n);
                        w = MakeEven((int)Math.Round(srcW * (double)n / srcH));
                    }
                    else
                    {
                        w = MakeEven(n);
                        h = MakeEven((int)Math.Round(srcH * (double)n / srcW));
                    }
                    if (w == srcW && h == srcH) return null;
                    return string.Format(CultureInfo.InvariantCulture, "scale={0}:{1}", w, h);
                }
                return "scale=-2:" + n.ToString(CultureInfo.InvariantCulture);
            }

            // custom
            int cw = st.CustomWidth;
            int ch = st.CustomHeight;
            if (cw <= 0 && ch <= 0) return null;
            if (cw > 0 && ch <= 0)
            {
                if (srcW > 0 && srcH > 0)
                {
                    int w = MakeEven(cw);
                    int h = MakeEven((int)Math.Round(w * (double)srcH / srcW));
                    if (w == srcW && h == srcH) return null;
                    return string.Format(CultureInfo.InvariantCulture, "scale={0}:{1}", w, h);
                }
                return "scale=" + MakeEven(cw).ToString(CultureInfo.InvariantCulture) + ":-2";
            }
            if (cw <= 0 && ch > 0)
            {
                if (srcW > 0 && srcH > 0)
                {
                    int h = MakeEven(ch);
                    int w = MakeEven((int)Math.Round(h * (double)srcW / srcH));
                    if (w == srcW && h == srcH) return null;
                    return string.Format(CultureInfo.InvariantCulture, "scale={0}:{1}", w, h);
                }
                return "scale=-2:" + MakeEven(ch).ToString(CultureInfo.InvariantCulture);
            }
            int fw = MakeEven(cw);
            int fh = MakeEven(ch);
            if (srcW > 0 && srcH > 0 && fw == srcW && fh == srcH) return null;
            return string.Format(CultureInfo.InvariantCulture, "scale={0}:{1}", fw, fh);
        }

        private static string SubtitleExt(string format)
        {
            return format == "ass" ? ".ass" : ".srt";
        }

        private static string ExtractSubtitleFile(EncodeTask task, int subIndex, string tag, List<SubtitleExtract> extracts)
        {
            string codec = "";
            if (task.SourceInfo != null && subIndex >= 0 && subIndex < task.SourceInfo.Subtitles.Count)
                codec = task.SourceInfo.Subtitles[subIndex].Codec;
            string format = "srt";
            string c = (codec ?? "").ToLowerInvariant();
            if (c == "ass" || c == "ssa") format = "ass";
            string hash = Path.GetFileNameWithoutExtension(OutputPlanner.TempFileName(task.SourcePath));
            string outPath = Path.Combine(AppConfig.TempRoot, hash + "_" + tag + ".tmp" + SubtitleExt(format));
            var ex = new SubtitleExtract();
            ex.Source = task.SourcePath;
            ex.SubtitleIndex = subIndex;
            ex.Output = outPath;
            ex.Format = format;
            extracts.Add(ex);
            return outPath;
        }

        /// <summary>
        /// 构造一次完整 ffmpeg 命令。任务需先 NormalizeTask 且 EffectiveTargetPath 已确定为本次实际目标。
        /// </summary>
        public static EncodeCommand BuildCommand(EncodeTask task, bool forceSoftware)
        {
            var cmd = new EncodeCommand();
            if (task == null) return cmd;
            if (task.Settings == null) task.Settings = new EncodeSettings();
            EncodeSettings st = task.Settings;
            EncodeContainer container = st.Container;
            bool hardware = st.UseHardware && !forceSoftware && st.Hardware != HardwareKind.None;

            bool useOverwrite = task.Overwrite && !task.OverwriteDowngraded;
            string finalPath = task.EffectiveTargetPath;
            if (string.IsNullOrEmpty(finalPath)) finalPath = task.TargetPath;
            cmd.FinalPath = finalPath;
            cmd.DoOverwrite = useOverwrite;
            cmd.WritePath = useOverwrite ? OutputPlanner.WorkingPath(task.SourcePath, OutputMode.Overwrite) : finalPath;

            var args = cmd.Args;
            args.Add("-hide_banner");
            args.Add("-nostdin");
            args.Add("-y");
            args.Add("-i"); args.Add(task.SourcePath);

            // ---- 外部音轨输入 ----
            var keptAudio = new List<AudioTrackPlan>();
            var audioInputs = new List<int>(); // 每个保留音轨对应的外部输入序号（内部音轨为 -1）
            int nextInput = 1;
            if (task.AudioTracks != null)
            {
                for (int i = 0; i < task.AudioTracks.Count; i++)
                {
                    AudioTrackPlan a = task.AudioTracks[i];
                    if (!a.Keep) continue;
                    keptAudio.Add(a);
                    if (a.IsExternal)
                    {
                        args.Add("-i"); args.Add(a.ExternalPath);
                        audioInputs.Add(nextInput);
                        nextInput++;
                    }
                    else audioInputs.Add(-1);
                }
            }

            // ---- 视频滤镜（缩放 + 烧录字幕） ----
            var vf = new List<string>();
            string scale = BuildScaleFilter(task);
            if (scale != null) vf.Add(scale);

            bool doBurn = st.DefaultSubtitleMode == SubtitleMode.Burn;
            if (doBurn)
            {
                string burnPath = null;
                if (task.BurnSourceKind == SubKind.External)
                {
                    if (!string.IsNullOrEmpty(task.BurnExternalPath)) burnPath = task.BurnExternalPath;
                }
                else
                {
                    if (task.BurnEmbeddedIndex >= 0)
                    {
                        string codec = "";
                        if (task.SourceInfo != null && task.BurnEmbeddedIndex < task.SourceInfo.Subtitles.Count)
                            codec = task.SourceInfo.Subtitles[task.BurnEmbeddedIndex].Codec;
                        if (!IsTextSubtitleCodec(codec))
                        {
                            cmd.Warnings.Add("内嵌位图字幕不支持烧录，已跳过烧录");
                            doBurn = false;
                        }
                        else
                        {
                            burnPath = ExtractSubtitleFile(task, task.BurnEmbeddedIndex, "burn", cmd.Extracts);
                        }
                    }
                }
                if (doBurn && !string.IsNullOrEmpty(burnPath))
                {
                    string esp = SubtitlesFilterPathEscape(burnPath);
                    string ext = "";
                    try { ext = Path.GetExtension(burnPath).ToLowerInvariant(); } catch { }
                    bool isAss = ext == ".ass" || ext == ".ssa";
                    string subFilter = "subtitles=filename='" + esp + "'";
                    if (!isAss) subFilter += ":force_style='" + BuildForceStyle(st.SubtitleStyle) + "'";
                    double delay = task.BurnOffsetSeconds;
                    if (Math.Abs(delay) > 0.0005)
                    {
                        // 目标：字幕延后 delay 秒（负=提前）。给视频帧加 -delay 的位移。
                        double shift = -delay;
                        string pre = "setpts=PTS" + (shift >= 0 ? "+" : "-")
                            + Math.Abs(shift).ToString("0.###", CultureInfo.InvariantCulture) + "/TB";
                        string post = "setpts=PTS" + (shift >= 0 ? "-" : "+")
                            + Math.Abs(shift).ToString("0.###", CultureInfo.InvariantCulture) + "/TB";
                        vf.Add(pre);
                        vf.Add(subFilter);
                        vf.Add(post);
                    }
                    else vf.Add(subFilter);
                }
            }

            // ---- 音频滤镜（偏移） ----
            var filterParts = new List<string>();
            if (vf.Count > 0)
            {
                filterParts.Add("[0:v:0]" + string.Join(",", vf.ToArray()) + "[vout]");
                cmd.VideoFilterSummary = string.Join(",", vf.ToArray());
            }
            var audioMapRefs = new List<string>();
            var audioCodecs = new List<AudioCodecKind>();
            var audioBitrates = new List<int>();
            var audioSampleRates = new List<int>();
            for (int k = 0; k < keptAudio.Count; k++)
            {
                AudioTrackPlan a = keptAudio[k];
                string inRef = a.IsExternal
                    ? audioInputs[k].ToString(CultureInfo.InvariantCulture) + ":a:0"
                    : "0:a:" + a.SourceIndex.ToString(CultureInfo.InvariantCulture);
                AudioCodecKind codec = a.Codec;
                int kbps = a.BitrateKbps > 0 ? a.BitrateKbps : 192;
                int sampleRate = a.SampleRateHz > 0 ? a.SampleRateHz : 0;
                if (codec == AudioCodecKind.Copy && Math.Abs(a.OffsetSeconds) > 0.0005)
                {
                    codec = AudioCodecKind.Aac;
                    cmd.Warnings.Add("音轨偏移需要重编码，已按 AAC 处理");
                }
                if (codec == AudioCodecKind.Copy && sampleRate > 0 && sampleRate != a.SourceSampleRate)
                {
                    codec = AudioCodecKind.Aac;
                    cmd.Warnings.Add("音轨采样率需要重编码，已按 AAC 处理");
                }
                if (codec == AudioCodecKind.Copy && container == EncodeContainer.Mp4
                    && !IsMp4AudioCopyCompatible(a.SourceCodec))
                {
                    codec = AudioCodecKind.Aac;
                    cmd.Warnings.Add("MP4 不兼容 " + a.SourceCodec + "，已强制转 AAC");
                }
                if (Math.Abs(a.OffsetSeconds) > 0.0005)
                {
                    string label = "a" + k.ToString(CultureInfo.InvariantCulture);
                    string chain;
                    if (a.OffsetSeconds > 0)
                    {
                        long ms = (long)Math.Round(a.OffsetSeconds * 1000.0);
                        if (ms < 1) ms = 1;
                        chain = "adelay=" + ms.ToString(CultureInfo.InvariantCulture) + ":all=1";
                    }
                    else
                    {
                        chain = "atrim=start=" + Math.Abs(a.OffsetSeconds).ToString("0.###", CultureInfo.InvariantCulture)
                            + ",asetpts=PTS-STARTPTS";
                    }
                    filterParts.Add("[" + inRef + "]" + chain + "[" + label + "]");
                    audioMapRefs.Add("[" + label + "]");
                }
                else
                {
                    audioMapRefs.Add(inRef);
                }
                audioCodecs.Add(codec);
                audioBitrates.Add(kbps);
                if (codec == AudioCodecKind.Copy) sampleRate = 0; // copy 不能改采样率
                audioSampleRates.Add(sampleRate);
            }

            // ---- 软字幕输入 ----
            var softMapRefs = new List<string>();
            var softExtracts = new List<SubtitleExtract>();
            if (st.DefaultSubtitleMode == SubtitleMode.Soft && container == EncodeContainer.Mkv && task.SoftSubtitles != null)
            {
                for (int i = 0; i < task.SoftSubtitles.Count; i++)
                {
                    SubtitleTrackPlan sp = task.SoftSubtitles[i];
                    if (!sp.Keep) continue;
                    double off = sp.OffsetSeconds;
                    if (!IsTextSubtitleCodec(sp.SourceCodec)) off = 0;
                    if (sp.IsExternal)
                    {
                        if (string.IsNullOrEmpty(sp.ExternalPath)) { cmd.Warnings.Add("外部软字幕路径为空，已跳过"); continue; }
                        if (Math.Abs(off) > 0.0005)
                        {
                            args.Add("-itsoffset"); args.Add(off.ToString("0.###", CultureInfo.InvariantCulture));
                        }
                        args.Add("-i"); args.Add(sp.ExternalPath);
                        softMapRefs.Add(nextInput.ToString(CultureInfo.InvariantCulture) + ":s:0");
                        nextInput++;
                    }
                    else
                    {
                        if (Math.Abs(off) > 0.0005)
                        {
                            string tmp = ExtractSubtitleFile(task, sp.SourceIndex, "soft" + i.ToString(CultureInfo.InvariantCulture), cmd.Extracts);
                            args.Add("-itsoffset"); args.Add(off.ToString("0.###", CultureInfo.InvariantCulture));
                            args.Add("-i"); args.Add(tmp);
                            softMapRefs.Add(nextInput.ToString(CultureInfo.InvariantCulture) + ":s:0");
                            nextInput++;
                        }
                        else
                        {
                            softMapRefs.Add("0:s:" + sp.SourceIndex.ToString(CultureInfo.InvariantCulture));
                        }
                    }
                }
            }

            if (filterParts.Count > 0)
            {
                args.Add("-filter_complex");
                args.Add(string.Join(";", filterParts.ToArray()));
            }

            // ---- 映射 ----
            if (vf.Count > 0) { args.Add("-map"); args.Add("[vout]"); }
            else { args.Add("-map"); args.Add("0:v:0"); }

            for (int k = 0; k < audioMapRefs.Count; k++)
            {
                args.Add("-map"); args.Add(audioMapRefs[k]);
            }
            for (int j = 0; j < softMapRefs.Count; j++)
            {
                args.Add("-map"); args.Add(softMapRefs[j]);
            }

            // ---- 视频编码参数 ----
            string enc = VideoEncoderName(st.VideoCodec, hardware, st.Hardware);
            args.Add("-c:v"); args.Add(enc);
            if (st.VideoCodec == VideoCodecKind.H265 && container == EncodeContainer.Mp4)
            {
                args.Add("-tag:v"); args.Add("hvc1");
            }
            if (hardware)
            {
                if (st.Hardware == HardwareKind.Nvenc)
                {
                    string p = IsHardwarePreset(st.PresetHardware) ? st.PresetHardware : "p4";
                    args.Add("-preset"); args.Add(p);
                }
                else if (st.Hardware == HardwareKind.Qsv)
                {
                    string p = IsHardwarePreset(st.PresetHardware) ? st.PresetHardware : "p4";
                    args.Add("-preset"); args.Add(QsvPresetName(p));
                }
                else if (st.Hardware == HardwareKind.Amf)
                {
                    string p = IsHardwarePreset(st.PresetHardware) ? st.PresetHardware : "p4";
                    args.Add("-quality"); args.Add(AmfQualityName(p));
                }
                // MediaFoundation 无通用速度预设，不传
            }
            else
            {
                string p = IsSoftwarePreset(st.PresetSoftware) ? st.PresetSoftware : "medium";
                args.Add("-preset"); args.Add(p);
            }
            int br = st.BitrateKbps;
            if (br < 16) br = 16;
            string brStr = br.ToString(CultureInfo.InvariantCulture) + "k";
            args.Add("-b:v"); args.Add(brStr);
            args.Add("-maxrate"); args.Add(brStr);
            args.Add("-bufsize"); args.Add((br * 2).ToString(CultureInfo.InvariantCulture) + "k");
            if (st.Fps > 0)
            {
                args.Add("-r"); args.Add(st.Fps.ToString("0.###", CultureInfo.InvariantCulture));
            }

            // ---- 音频编码参数 ----
            for (int k = 0; k < audioCodecs.Count; k++)
            {
                string idx = ":" + k.ToString(CultureInfo.InvariantCulture);
                AudioCodecKind codec = audioCodecs[k];
                if (codec == AudioCodecKind.Copy)
                {
                    args.Add("-c:a" + idx); args.Add("copy");
                }
                else if (codec == AudioCodecKind.Mp3)
                {
                    args.Add("-c:a" + idx); args.Add("libmp3lame");
                    args.Add("-b:a" + idx); args.Add(audioBitrates[k].ToString(CultureInfo.InvariantCulture) + "k");
                }
                else
                {
                    args.Add("-c:a" + idx); args.Add("aac");
                    args.Add("-b:a" + idx); args.Add(audioBitrates[k].ToString(CultureInfo.InvariantCulture) + "k");
                }
                if (codec != AudioCodecKind.Copy && audioSampleRates[k] > 0)
                {
                    args.Add("-ar:a" + idx); args.Add(audioSampleRates[k].ToString(CultureInfo.InvariantCulture));
                }
            }

            // ---- 软字幕编码参数 ----
            for (int j = 0; j < softMapRefs.Count; j++)
            {
                args.Add("-c:s:" + j.ToString(CultureInfo.InvariantCulture)); args.Add("copy");
            }

            args.Add(cmd.WritePath);
            return cmd;
        }

        /// <summary>构造字幕抽取命令（嵌入文本字幕 → 临时 srt/ass）。</summary>
        public static List<string> BuildExtractArgs(SubtitleExtract ex)
        {
            var a = new List<string>();
            a.Add("-hide_banner");
            a.Add("-nostdin");
            a.Add("-y");
            a.Add("-i"); a.Add(ex.Source);
            a.Add("-map"); a.Add("0:s:" + ex.SubtitleIndex.ToString(CultureInfo.InvariantCulture));
            a.Add("-c:s"); a.Add("copy");
            a.Add("-f"); a.Add(ex.Format == "ass" ? "ass" : "srt");
            a.Add(ex.Output);
            return a;
        }
    }
}
