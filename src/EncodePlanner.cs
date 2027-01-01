using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Xml;
using System.Web.Script.Serialization;

namespace FixVideoTimeLine
{
    // ======================= 枚举与模型 =======================

    internal enum EncodeContainer { Mp4 = 0, Mkv = 1 }
    internal enum VideoCodecKind { H264 = 0, H265 = 1, Copy = 2 }
    internal enum HardwareKind { None = 0, Nvenc = 1, Qsv = 2, Amf = 3, Mf = 4 }
    internal enum AudioCodecKind { Copy = 0, Aac = 1, Mp3 = 2 }
    internal enum SubtitleMode { None = 0, Burn = 1, Soft = 2 }
    internal enum SubKind { External = 0, Embedded = 1 }

    /// <summary>队列任务状态标记位（唯一真源；Status 文本由它生成）。</summary>
    internal enum QueueItemState { NotStarted = 0, Encoding = 1, Done = 2, Failed = 3, Skipped = 4, Stopped = 5 }

    /// <summary>硬件解码方式；Auto 由能力探测结果自动挑选。</summary>
    internal enum DecodeModeKind
    {
        Auto = 0, Off = 1, Cuda = 2, Qsv = 3, D3d11va = 4, D3d12va = 5, Dxva2 = 6, Amf = 7
    }

    /// <summary>缩放/格式转换的执行位置。</summary>
    internal enum ScaleModeKind { Auto = 0, Cpu = 1, Gpu = 2 }

    /// <summary>输出位深；Auto 按源视频与所选编码链路自动推荐。</summary>
    internal enum BitDepthKind { Auto = 0, Eight = 8, Ten = 10 }

    /// <summary>视频旋转方向；None 为不旋转，180° 左右等价。</summary>
    internal enum RotationKind { None = 0, Right90 = 1, Right180 = 2, Left90 = 3, Left180 = 4 }

    /// <summary>单个「视频编码格式 × 硬件编码器」的真实探测结果。</summary>
    internal class HwProbeItem
    {
        public string Codec = "";
        public string Hardware = "";
        public bool Available;
        public string Reason = "";
    }

    /// <summary>本机硬件能力探测结果（启动页每天探测一次，写入程序目录 hardware_capability.xml）。</summary>
    internal class GpuCapability
    {
        public string Key = "";
        public string FfmpegVersion = "";
        public string ProbeDate = "";                           // 探测日期 yyyy-MM-dd（每天更新依据）
        public string ProbeTime = "";                           // 探测时间 yyyy-MM-dd HH:mm:ss
        public List<string> Decoders = new List<string>();      // 可用的 -hwaccel 名称
        public List<string> GpuScalers = new List<string>();    // 可用的 GPU 缩放滤镜
        public List<string> Encoders = new List<string>();      // 可用编码器名
        public List<string> TenBitEncoders = new List<string>();// 支持 10bit 输出的编码器
        public List<string> HwPresetList = new List<string>();  // 硬件编码器列表（描述用）
        public List<HwProbeItem> Hardware = new List<HwProbeItem>(); // 硬件编码器完整探测矩阵（可用性 + 失败原因）
        public string DescribeText = "";

        public bool HasDecoder(string s)
        {
            for (int i = 0; i < Decoders.Count; i++)
                if (string.Equals(Decoders[i], s, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
        public bool HasScaler(string s)
        {
            for (int i = 0; i < GpuScalers.Count; i++)
                if (string.Equals(GpuScalers[i], s, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
        public bool HasEncoder(string s)
        {
            for (int i = 0; i < Encoders.Count; i++)
                if (string.Equals(Encoders[i], s, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
        public bool HasTenBitEncoder(string s)
        {
            for (int i = 0; i < TenBitEncoders.Count; i++)
                if (string.Equals(TenBitEncoders[i], s, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
        public string Describe()
        {
            if (!string.IsNullOrEmpty(DescribeText)) return DescribeText;
            List<string> enc = Encoders.Count > 0 ? Encoders : HwPresetList;
            return "硬件解码：" + (Decoders.Count > 0 ? string.Join("、", Decoders.ToArray()) : "无")
                + " ｜ GPU 缩放：" + (GpuScalers.Count > 0 ? string.Join("、", GpuScalers.ToArray()) : "无")
                + " ｜ 硬件编码：" + (enc.Count > 0 ? string.Join("、", enc.ToArray()) : "无");
        }
    }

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
        public int DefaultAudioSampleRateHz = 0;   // 0 = 保持源采样率（原始）
        public SubtitleMode DefaultSubtitleMode = SubtitleMode.Burn;
        public SubtitleStyle SubtitleStyle = new SubtitleStyle();
        public int Concurrency = 2;
        public DecodeModeKind DecodeMode = DecodeModeKind.Auto;
        public ScaleModeKind ScaleMode = ScaleModeKind.Auto;
        public BitDepthKind BitDepthMode = BitDepthKind.Auto;
        public RotationKind RotationMode = RotationKind.None;
        public bool FlipHorizontal = false;
        public bool FlipVertical = false;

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
            s.DefaultAudioSampleRateHz = DefaultAudioSampleRateHz;
            s.DefaultSubtitleMode = DefaultSubtitleMode;
            s.SubtitleStyle = SubtitleStyle != null ? SubtitleStyle.Clone() : new SubtitleStyle();
            s.Concurrency = Concurrency;
            s.DecodeMode = DecodeMode;
            s.ScaleMode = ScaleMode;
            s.BitDepthMode = BitDepthMode;
            s.RotationMode = RotationMode;
            s.FlipHorizontal = FlipHorizontal;
            s.FlipVertical = FlipVertical;
        }

        public void Sanitize()
        {
            if (Container != EncodeContainer.Mp4 && Container != EncodeContainer.Mkv) Container = EncodeContainer.Mp4;
            if (VideoCodec != VideoCodecKind.H264 && VideoCodec != VideoCodecKind.H265
                && VideoCodec != VideoCodecKind.Copy) VideoCodec = VideoCodecKind.H265;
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
            if (DefaultAudioSampleRateHz != 0 && (DefaultAudioSampleRateHz < 8000 || DefaultAudioSampleRateHz > 192000))
                DefaultAudioSampleRateHz = 0;
            if (DefaultSubtitleMode != SubtitleMode.None && DefaultSubtitleMode != SubtitleMode.Burn
                && DefaultSubtitleMode != SubtitleMode.Soft) DefaultSubtitleMode = SubtitleMode.Burn;
            if (SubtitleStyle == null) SubtitleStyle = new SubtitleStyle();
            SubtitleStyle.Sanitize();
            if (Concurrency < 1) Concurrency = 1;
            if (Concurrency > 5) Concurrency = 5;
            if (DecodeMode != DecodeModeKind.Auto && DecodeMode != DecodeModeKind.Off
                && DecodeMode != DecodeModeKind.Cuda && DecodeMode != DecodeModeKind.Qsv
                && DecodeMode != DecodeModeKind.D3d11va && DecodeMode != DecodeModeKind.D3d12va
                && DecodeMode != DecodeModeKind.Dxva2 && DecodeMode != DecodeModeKind.Amf)
                DecodeMode = DecodeModeKind.Auto;
            if (ScaleMode != ScaleModeKind.Auto && ScaleMode != ScaleModeKind.Cpu && ScaleMode != ScaleModeKind.Gpu)
                ScaleMode = ScaleModeKind.Auto;
            if (BitDepthMode != BitDepthKind.Auto && BitDepthMode != BitDepthKind.Eight && BitDepthMode != BitDepthKind.Ten)
                BitDepthMode = BitDepthKind.Auto;
            if (RotationMode != RotationKind.None && RotationMode != RotationKind.Right90
                && RotationMode != RotationKind.Right180 && RotationMode != RotationKind.Left90
                && RotationMode != RotationKind.Left180) RotationMode = RotationKind.None;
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

    /// <summary>标准 XML 读写辅助：缩进 2 空格、UTF-8、临时文件原子替换；供配置组与队列共用。</summary>
    internal static class XmlStore
    {
        public static XmlDocument NewDoc(string rootName)
        {
            var doc = new XmlDocument();
            XmlElement root = doc.CreateElement(rootName);
            doc.AppendChild(root);
            return doc;
        }

        public static XmlElement Elem(XmlElement parent, string name, string value)
        {
            XmlElement e = parent.OwnerDocument.CreateElement(name);
            if (value != null) e.InnerText = value;
            parent.AppendChild(e);
            return e;
        }

        public static XmlElement Child(XmlElement parent, string name)
        {
            if (parent == null) return null;
            for (XmlNode n = parent.FirstChild; n != null; n = n.NextSibling)
            {
                XmlElement e = n as XmlElement;
                if (e != null && e.Name == name) return e;
            }
            return null;
        }

        public static List<XmlElement> Children(XmlElement parent, string name)
        {
            var list = new List<XmlElement>();
            if (parent == null) return list;
            for (XmlNode n = parent.FirstChild; n != null; n = n.NextSibling)
            {
                XmlElement e = n as XmlElement;
                if (e != null && e.Name == name) list.Add(e);
            }
            return list;
        }

        public static string Str(XmlElement p, string name, string def)
        {
            XmlElement e = Child(p, name);
            return e == null ? def : e.InnerText;
        }

        public static int Int(XmlElement p, string name, int def)
        {
            int v;
            return int.TryParse(Str(p, name, ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out v) ? v : def;
        }

        public static long Long(XmlElement p, string name, long def)
        {
            long v;
            return long.TryParse(Str(p, name, ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out v) ? v : def;
        }

        public static bool Bool(XmlElement p, string name, bool def)
        {
            bool v;
            return bool.TryParse(Str(p, name, ""), out v) ? v : def;
        }

        public static double Dbl(XmlElement p, string name, double def)
        {
            double v;
            return double.TryParse(Str(p, name, ""), NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : def;
        }

        public static T EnumVal<T>(XmlElement p, string name, T def) where T : struct
        {
            string s = Str(p, name, "");
            T v;
            if (s.Length > 0 && Enum.TryParse<T>(s, true, out v)) return v;
            return def;
        }

        public static string Num(double d)
        {
            return d.ToString("0.######", CultureInfo.InvariantCulture);
        }

        public static XmlDocument LoadDoc(string path)
        {
            var doc = new XmlDocument();
            doc.Load(path);
            return doc;
        }

        /// <summary>写入临时文件后原子替换；失败清理临时文件并向上抛出。</summary>
        public static void SaveAtomic(XmlDocument doc, string path)
        {
            if (doc == null || string.IsNullOrEmpty(path)) throw new ArgumentException("XML 保存路径为空");
            string tmp = path + ".tmp";
            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                var settings = new XmlWriterSettings();
                settings.Indent = true;
                settings.IndentChars = "  ";
                settings.Encoding = new UTF8Encoding(false);
                using (var w = XmlWriter.Create(tmp, settings)) doc.Save(w);
                if (File.Exists(path))
                {
                    try { File.Replace(tmp, path, null); }
                    catch (PlatformNotSupportedException) { File.Copy(tmp, path, true); TryDelete(tmp); }
                    catch (NotSupportedException) { File.Copy(tmp, path, true); TryDelete(tmp); }
                    catch (IOException) { File.Copy(tmp, path, true); TryDelete(tmp); }
                }
                else File.Move(tmp, path);
            }
            catch
            {
                TryDelete(tmp);
                throw;
            }
        }

        private static void TryDelete(string p)
        {
            try { if (File.Exists(p)) File.Delete(p); } catch { }
        }
    }

    /// <summary>EncodeSettings 的 XML 读写（枚举写名称，缺失字段取默认值，再由 Sanitize 归一）。</summary>
    internal static class EncodeSettingsXml
    {
        public static void Write(XmlElement parent, EncodeSettings s)
        {
            if (s == null) return;
            XmlElement e = XmlStore.Elem(parent, "Settings", null);
            XmlStore.Elem(e, "Container", s.Container.ToString());
            XmlStore.Elem(e, "VideoCodec", s.VideoCodec.ToString());
            XmlStore.Elem(e, "UseHardware", s.UseHardware ? "true" : "false");
            XmlStore.Elem(e, "Hardware", s.Hardware.ToString());
            XmlStore.Elem(e, "ResolutionMode", s.ResolutionMode);
            XmlStore.Elem(e, "CustomWidth", s.CustomWidth.ToString(CultureInfo.InvariantCulture));
            XmlStore.Elem(e, "CustomHeight", s.CustomHeight.ToString(CultureInfo.InvariantCulture));
            XmlStore.Elem(e, "Fps", XmlStore.Num(s.Fps));
            XmlStore.Elem(e, "BitrateKbps", s.BitrateKbps.ToString(CultureInfo.InvariantCulture));
            XmlStore.Elem(e, "PresetSoftware", s.PresetSoftware);
            XmlStore.Elem(e, "PresetHardware", s.PresetHardware);
            XmlStore.Elem(e, "DefaultAudioCodec", s.DefaultAudioCodec.ToString());
            XmlStore.Elem(e, "DefaultAudioBitrateKbps", s.DefaultAudioBitrateKbps.ToString(CultureInfo.InvariantCulture));
            XmlStore.Elem(e, "DefaultAudioSampleRateHz", s.DefaultAudioSampleRateHz.ToString(CultureInfo.InvariantCulture));
            XmlStore.Elem(e, "DefaultSubtitleMode", s.DefaultSubtitleMode.ToString());
            XmlStore.Elem(e, "Concurrency", s.Concurrency.ToString(CultureInfo.InvariantCulture));
            XmlStore.Elem(e, "DecodeMode", s.DecodeMode.ToString());
            XmlStore.Elem(e, "ScaleMode", s.ScaleMode.ToString());
            XmlStore.Elem(e, "BitDepthMode", s.BitDepthMode.ToString());
            XmlStore.Elem(e, "RotationMode", s.RotationMode.ToString());
            XmlStore.Elem(e, "FlipHorizontal", s.FlipHorizontal ? "true" : "false");
            XmlStore.Elem(e, "FlipVertical", s.FlipVertical ? "true" : "false");
            SubtitleStyle st = s.SubtitleStyle != null ? s.SubtitleStyle : new SubtitleStyle();
            XmlElement se = XmlStore.Elem(e, "SubtitleStyle", null);
            XmlStore.Elem(se, "FontName", st.FontName);
            XmlStore.Elem(se, "FontSize", st.FontSize.ToString(CultureInfo.InvariantCulture));
            XmlStore.Elem(se, "PrimaryColor", st.PrimaryColor.ToString(CultureInfo.InvariantCulture));
            XmlStore.Elem(se, "OutlineColor", st.OutlineColor.ToString(CultureInfo.InvariantCulture));
            XmlStore.Elem(se, "OutlineWidth", XmlStore.Num(st.OutlineWidth));
            XmlStore.Elem(se, "Shadow", XmlStore.Num(st.Shadow));
            XmlStore.Elem(se, "Alignment", st.Alignment.ToString(CultureInfo.InvariantCulture));
            XmlStore.Elem(se, "MarginL", st.MarginL.ToString(CultureInfo.InvariantCulture));
            XmlStore.Elem(se, "MarginR", st.MarginR.ToString(CultureInfo.InvariantCulture));
            XmlStore.Elem(se, "MarginV", st.MarginV.ToString(CultureInfo.InvariantCulture));
        }

        public static EncodeSettings Read(XmlElement parent)
        {
            var s = new EncodeSettings();
            XmlElement e = XmlStore.Child(parent, "Settings");
            if (e == null) return s;
            s.Container = XmlStore.EnumVal<EncodeContainer>(e, "Container", s.Container);
            s.VideoCodec = XmlStore.EnumVal<VideoCodecKind>(e, "VideoCodec", s.VideoCodec);
            s.UseHardware = XmlStore.Bool(e, "UseHardware", s.UseHardware);
            s.Hardware = XmlStore.EnumVal<HardwareKind>(e, "Hardware", s.Hardware);
            s.ResolutionMode = XmlStore.Str(e, "ResolutionMode", s.ResolutionMode);
            s.CustomWidth = XmlStore.Int(e, "CustomWidth", s.CustomWidth);
            s.CustomHeight = XmlStore.Int(e, "CustomHeight", s.CustomHeight);
            s.Fps = XmlStore.Dbl(e, "Fps", s.Fps);
            s.BitrateKbps = XmlStore.Int(e, "BitrateKbps", s.BitrateKbps);
            s.PresetSoftware = XmlStore.Str(e, "PresetSoftware", s.PresetSoftware);
            s.PresetHardware = XmlStore.Str(e, "PresetHardware", s.PresetHardware);
            s.DefaultAudioCodec = XmlStore.EnumVal<AudioCodecKind>(e, "DefaultAudioCodec", s.DefaultAudioCodec);
            s.DefaultAudioBitrateKbps = XmlStore.Int(e, "DefaultAudioBitrateKbps", s.DefaultAudioBitrateKbps);
            s.DefaultAudioSampleRateHz = XmlStore.Int(e, "DefaultAudioSampleRateHz", s.DefaultAudioSampleRateHz);
            s.DefaultSubtitleMode = XmlStore.EnumVal<SubtitleMode>(e, "DefaultSubtitleMode", s.DefaultSubtitleMode);
            s.Concurrency = XmlStore.Int(e, "Concurrency", s.Concurrency);
            s.DecodeMode = XmlStore.EnumVal<DecodeModeKind>(e, "DecodeMode", s.DecodeMode);
            s.ScaleMode = XmlStore.EnumVal<ScaleModeKind>(e, "ScaleMode", s.ScaleMode);
            s.BitDepthMode = XmlStore.EnumVal<BitDepthKind>(e, "BitDepthMode", s.BitDepthMode);
            s.RotationMode = XmlStore.EnumVal<RotationKind>(e, "RotationMode", s.RotationMode);
            s.FlipHorizontal = XmlStore.Bool(e, "FlipHorizontal", s.FlipHorizontal);
            s.FlipVertical = XmlStore.Bool(e, "FlipVertical", s.FlipVertical);
            XmlElement se = XmlStore.Child(e, "SubtitleStyle");
            if (se != null)
            {
                SubtitleStyle st = s.SubtitleStyle;
                st.FontName = XmlStore.Str(se, "FontName", st.FontName);
                st.FontSize = XmlStore.Int(se, "FontSize", st.FontSize);
                st.PrimaryColor = XmlStore.Int(se, "PrimaryColor", st.PrimaryColor);
                st.OutlineColor = XmlStore.Int(se, "OutlineColor", st.OutlineColor);
                st.OutlineWidth = XmlStore.Dbl(se, "OutlineWidth", st.OutlineWidth);
                st.Shadow = XmlStore.Dbl(se, "Shadow", st.Shadow);
                st.Alignment = XmlStore.Int(se, "Alignment", st.Alignment);
                st.MarginL = XmlStore.Int(se, "MarginL", st.MarginL);
                st.MarginR = XmlStore.Int(se, "MarginR", st.MarginR);
                st.MarginV = XmlStore.Int(se, "MarginV", st.MarginV);
            }
            return s;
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
                    XmlDocument doc = XmlStore.LoadDoc(path);
                    XmlElement root = doc.DocumentElement;
                    if (root != null && root.Name == "EncodeConfig")
                    {
                        st = new EncodeConfigStore();
                        st.CurrentProfile = XmlStore.Str(root, "CurrentProfile", "默认");
                        XmlElement profiles = XmlStore.Child(root, "Profiles");
                        List<XmlElement> pes = XmlStore.Children(profiles, "Profile");
                        for (int i = 0; i < pes.Count; i++)
                        {
                            var p = new EncodeProfile();
                            p.Name = XmlStore.Str(pes[i], "Name", "");
                            p.Settings = EncodeSettingsXml.Read(pes[i]);
                            st.Profiles.Add(p);
                        }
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

        /// <summary>保存配置组为标准 XML：先写临时文件再原子替换，失败向上抛出（不再静默吞异常）。</summary>
        public void Save(string path)
        {
            if (string.IsNullOrEmpty(path)) throw new ArgumentException("配置文件路径为空");
            XmlDocument doc = XmlStore.NewDoc("EncodeConfig");
            XmlElement root = doc.DocumentElement;
            XmlStore.Elem(root, "CurrentProfile", CurrentProfile);
            XmlElement profiles = XmlStore.Elem(root, "Profiles", null);
            for (int i = 0; i < Profiles.Count; i++)
            {
                EncodeProfile p = Profiles[i];
                if (p == null) continue;
                XmlElement pe = XmlStore.Elem(profiles, "Profile", null);
                XmlStore.Elem(pe, "Name", p.Name);
                EncodeSettingsXml.Write(pe, p.Settings);
            }
            XmlStore.SaveAtomic(doc, path);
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

    /// <summary>章节明细（ffprobe -show_chapters）。</summary>
    internal class ChapterInfo
    {
        public double StartSeconds;
        public double EndSeconds;
        public string Title = "";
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
        public string ColorRange = "";
        public string ChromaLocation = "";
        public string SampleAspectRatio = "";
        public string DisplayAspectRatio = "";
        public int ChapterCount;
        public List<ChapterInfo> Chapters = new List<ChapterInfo>();
        public Dictionary<string, string> FormatTags = new Dictionary<string, string>();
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
            if (ChapterCount > 0) sb.AppendLine("章节数：" + ChapterCount.ToString(CultureInfo.InvariantCulture));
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
        public long SourceBitRate;     // 源音轨码率（bps，0=未知）——仅用于界面展示原始信息
        public bool Keep = true;
        public AudioCodecKind Codec = AudioCodecKind.Copy;
        public int BitrateKbps = 192;
        public int SourceSampleRate;   // 源音轨采样率（Hz，0=未知），用于判断是否改采样率
        public int SampleRateHz;       // 目标采样率（Hz，0=保持原始）
        public int Channels;           // 目标声道数（0=不指定；仅合并重编码等场景强制统一）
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
            t.SourceBitRate = SourceBitRate;
            t.Keep = Keep;
            t.Codec = Codec;
            t.BitrateKbps = BitrateKbps;
            t.SourceSampleRate = SourceSampleRate;
            t.SampleRateHz = SampleRateHz;
            t.Channels = Channels;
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
        public bool DefaultFlag;       // 默认轨（disposition default）
        public bool ForcedFlag;        // 强制轨（disposition forced）
        public string TrackName = "";  // 轨道名称（title 元数据）
        public string Language = "";   // 语言（language 元数据）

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
            t.DefaultFlag = DefaultFlag;
            t.ForcedFlag = ForcedFlag;
            t.TrackName = TrackName;
            t.Language = Language;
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

        // 视频截取（来自「视频截取」窗口的精确重编码交接；0 = 不截取，整段处理）
        public double TrimStartSeconds = 0;
        public double TrimDurationSeconds = 0;
        public bool HasTrim { get { return TrimDurationSeconds > 0.0005; } }

        // 画面区域裁切（源像素坐标；仅裁切区域 ≠ 原始全画面时启用）
        public bool CropEnabled = false;
        public int CropX = 0;
        public int CropY = 0;
        public int CropW = 0;
        public int CropH = 0;
        public bool HasCrop { get { return CropEnabled && CropW > 0 && CropH > 0; } }
        public bool HasRotation { get { return Settings != null && Settings.RotationMode != RotationKind.None; } }
        public bool HasFlip { get { return Settings != null && (Settings.FlipHorizontal || Settings.FlipVertical); } }

        // 视频封面（v2.6，任务级设置，不写入配置组；随队列 XML 保存、随批量模板套用）
        public CoverSpec Cover = new CoverSpec();
        public bool HasCover { get { return Cover != null && Cover.Mode != CoverMode.None; } }

        // 规范化时产生的派生状态
        public bool AutoSwitchedToMkv = false;
        public string ContainerNote = "";
        public bool OverwriteDowngraded = false;
        public string EffectiveTargetPath = "";
        public string NormalizeWarning = "";
        public string HardwareNote = "";
        /// <summary>本机硬件能力快照（只读引用，不参与 Clone 深拷贝）。</summary>
        public GpuCapability Capability;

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
            t.TrimStartSeconds = TrimStartSeconds;
            t.TrimDurationSeconds = TrimDurationSeconds;
            t.CropEnabled = CropEnabled;
            t.CropX = CropX; t.CropY = CropY; t.CropW = CropW; t.CropH = CropH;
            t.Cover = Cover != null ? Cover.Clone() : new CoverSpec();
            t.AutoSwitchedToMkv = AutoSwitchedToMkv;
            t.ContainerNote = ContainerNote;
            t.OverwriteDowngraded = OverwriteDowngraded;
            t.EffectiveTargetPath = EffectiveTargetPath;
            t.NormalizeWarning = NormalizeWarning;
            t.HardwareNote = HardwareNote;
            t.Capability = Capability;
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
            m.ColorRange = src.ColorRange;
            m.ChromaLocation = src.ChromaLocation;
            m.SampleAspectRatio = src.SampleAspectRatio;
            m.DisplayAspectRatio = src.DisplayAspectRatio;
            m.ChapterCount = src.ChapterCount;
            m.Chapters = new List<ChapterInfo>(src.Chapters);
            if (src.FormatTags != null)
                foreach (KeyValuePair<string, string> kv in src.FormatTags) m.FormatTags[kv.Key] = kv.Value;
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
        /// <summary>true = 需要转码为目标字幕格式（如 .mks 内 ass 轨抽取为 srt 烧录时 copy 不支持跨格式）。</summary>
        public bool Transcode;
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
        public string GpuPathSummary = "";
        public int ResolvedBitDepth = 8;
        /// <summary>封面归一化临时文件路径（空串=本任务无封面）；由编码引擎在编码前生成、结束后清理。</summary>
        public string CoverPath = "";
    }

    /// <summary>一次编码的 GPU 链路计划（纯函数产物；命令构造、界面提示、日志共用，保证显示与实际一致）。</summary>
    internal class GpuPathPlan
    {
        public string Decode = "";            // -hwaccel 值；空 = 软件解码
        public string DecodeOutputFormat = "";// -hwaccel_output_format 值
        public string Scaler = "";            // GPU 缩放滤镜名（vpp_qsv / scale_cuda）；空 = CPU 缩放
        public bool NeedDownload = false;     // 硬件帧需 hwdownload 回内存
        public string Encoder = "";
        public int BitDepth = 8;
        public string PixFmt = "nv12";
        public bool SetPixFmt = false;
        public int Tier = 3;                  // 1=全GPU 2=硬编(含硬解混合) 3=全软
        public string Describe = "";
        public string Warning = "";
        public bool FpsPrefixed = false;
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

        /// <summary>音轨原始编码显示（未知时返回「未知」）。</summary>
        public static string AudioSourceCodecLabel(string codec)
        {
            return string.IsNullOrEmpty(codec) ? "未知" : codec.ToLowerInvariant();
        }

        /// <summary>音轨原始码率显示（bps → kbps / Mbps，未知返回「未知」）。</summary>
        public static string AudioSourceBitrateLabel(long bps)
        {
            if (bps <= 0) return "未知";
            if (bps >= 1000000)
                return (bps / 1000000.0).ToString("0.##", CultureInfo.InvariantCulture) + " Mbps";
            return Math.Round(bps / 1000.0).ToString("0", CultureInfo.InvariantCulture) + " kbps";
        }

        /// <summary>音轨原始采样率显示（Hz，未知返回「未知」）。</summary>
        public static string AudioSourceSampleRateLabel(int hz)
        {
            return hz > 0 ? hz.ToString(CultureInfo.InvariantCulture) + " Hz" : "未知";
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
            if (c == VideoCodecKind.Copy) return "复制视频流";
            return c == VideoCodecKind.H265 ? "H.265" : "H.264";
        }

        public static string RotationLabel(RotationKind r)
        {
            if (r == RotationKind.Right90) return "向右 90°";
            if (r == RotationKind.Right180) return "向右 180°";
            if (r == RotationKind.Left90) return "向左 90°";
            if (r == RotationKind.Left180) return "向左 180°";
            return "不旋转";
        }

        /// <summary>旋转对应的 FFmpeg 滤镜串；不旋转返回 null。右 90°=transpose=1（顺时针），左 90°=transpose=2（逆时针），180°=水平+垂直翻转。</summary>
        public static string RotationFilter(RotationKind r)
        {
            if (r == RotationKind.Right90) return "transpose=1";
            if (r == RotationKind.Left90) return "transpose=2";
            if (r == RotationKind.Right180 || r == RotationKind.Left180) return "hflip,vflip";
            return null;
        }

        /// <summary>90°/270° 旋转交换画面宽高。</summary>
        public static bool RotationSwapsDimensions(RotationKind r)
        {
            return r == RotationKind.Right90 || r == RotationKind.Left90;
        }

        /// <summary>视频翻转（镜像）标签：水平 / 垂直 / 水平+垂直 / 无。</summary>
        public static string FlipLabel(bool horizontal, bool vertical)
        {
            if (horizontal && vertical) return "水平+垂直";
            if (horizontal) return "水平";
            if (vertical) return "垂直";
            return "无";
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

        /// <summary>视频流复制到 MP4 时，源视频编码是否为 MP4 可承载的编码。</summary>
        public static bool IsMp4VideoCopyCompatible(string codec)
        {
            if (string.IsNullOrEmpty(codec)) return false;
            string c = codec.ToLowerInvariant();
            return c == "h264" || c == "avc" || c == "hevc" || c == "h265"
                || c == "mpeg4" || c == "mjpeg";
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
                    p.SourceBitRate = a.BitRate;
                    p.Keep = true;
                    p.Codec = t.Settings.DefaultAudioCodec;
                    p.BitrateKbps = t.Settings.DefaultAudioBitrateKbps;
                    p.SourceSampleRate = a.SampleRate;
                    p.SampleRateHz = t.Settings.DefaultAudioSampleRateHz;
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
            // 视频流复制时源编码与 MP4 不兼容 → 必须锁定 MKV（NormalizeTask 会自动切换）
            if (t.Settings != null && t.Settings.VideoCodec == VideoCodecKind.Copy
                && t.SourceInfo != null && !IsMp4VideoCopyCompatible(t.SourceInfo.VideoCodec))
                parts.Add("视频流复制：MP4 不兼容 " + (string.IsNullOrEmpty(t.SourceInfo.VideoCodec) ? "未知编码" : t.SourceInfo.VideoCodec));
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
            // 截取参数归一：非法值按不截取处理
            if (double.IsNaN(t.TrimStartSeconds) || double.IsInfinity(t.TrimStartSeconds) || t.TrimStartSeconds < 0) t.TrimStartSeconds = 0;
            if (double.IsNaN(t.TrimDurationSeconds) || double.IsInfinity(t.TrimDurationSeconds) || t.TrimDurationSeconds < 0.0005) t.TrimDurationSeconds = 0;
            // 裁切参数归一：宽高取偶、x/y 整数钳制；全画面视为未启用裁切
            if (t.CropEnabled)
            {
                int sw = t.SourceInfo != null ? t.SourceInfo.Width : 0;
                int sh = t.SourceInfo != null ? t.SourceInfo.Height : 0;
                int ox, oy, ow, oh;
                CropPlanner.NormalizeCrop(sw, sh, t.CropX, t.CropY, t.CropW, t.CropH, out ox, out oy, out ow, out oh);
                t.CropX = ox; t.CropY = oy; t.CropW = ow; t.CropH = oh;
                if (CropPlanner.IsFullFrame(sw, sh, ox, oy, ow, oh))
                {
                    t.CropEnabled = false;
                    t.CropX = 0; t.CropY = 0; t.CropW = 0; t.CropH = 0;
                }
            }
            else { t.CropX = 0; t.CropY = 0; t.CropW = 0; t.CropH = 0; }
            // 裁切/旋转/翻转必须重编码：仅当当前编码是 copy 时自动改为 H.265（Q4 选 A）；警告在 warns 建立后追加
            bool cropForcedH265 = t.HasCrop && t.Settings.VideoCodec == VideoCodecKind.Copy;
            bool rotationForcedH265 = t.HasRotation && t.Settings.VideoCodec == VideoCodecKind.Copy;
            bool flipForcedH265 = t.HasFlip && t.Settings.VideoCodec == VideoCodecKind.Copy;
            if (cropForcedH265 || rotationForcedH265 || flipForcedH265) t.Settings.VideoCodec = VideoCodecKind.H265;
            // 封面参数归一（任务级设置）；源尺寸未知（无媒体信息）时无法按成片分辨率转换，视为不使用封面
            if (t.Cover == null) t.Cover = new CoverSpec();
            t.Cover.Sanitize();
            bool coverDropped = t.Cover.Mode != CoverMode.None && (t.SourceInfo == null || !t.SourceInfo.Probed
                || t.SourceInfo.Width <= 0 || t.SourceInfo.Height <= 0);
            if (coverDropped) t.Cover.Mode = CoverMode.None;

            // 1) 容器自动锁定 MKV（多音轨 / 软字幕）；条件取消后自动切回 MP4
            string lockReason;
            bool locked = IsContainerLocked(t, out lockReason);
            if (locked)
            {
                if (t.Settings.Container == EncodeContainer.Mp4)
                {
                    t.Settings.Container = EncodeContainer.Mkv;
                    t.AutoSwitchedToMkv = true;
                }
                t.ContainerNote = "容器已自动切换为 MKV 并锁定：" + lockReason;
            }
            else
            {
                if (t.AutoSwitchedToMkv && t.Settings.Container == EncodeContainer.Mkv)
                {
                    // 之前因多音轨/软字幕自动切到 MKV，现在条件已取消（如只剩 1 条音轨）→ 自动切回 MP4
                    t.Settings.Container = EncodeContainer.Mp4;
                    t.AutoSwitchedToMkv = false;
                    t.ContainerNote = "多音轨/软字幕条件已取消，已自动切回 MP4";
                }
                else
                {
                    t.AutoSwitchedToMkv = false;
                    t.ContainerNote = "";
                }
            }

            // 2) 音轨：偏移要求重编码；MP4 下不兼容的 copy 强制转 AAC
            var warns = new List<string>();
            if (cropForcedH265) warns.Add("已启用画面裁切，视频编码由复制改为 H.265 重编码");
            if (rotationForcedH265) warns.Add("已启用视频旋转，视频编码由复制改为 H.265 重编码");
            if (flipForcedH265) warns.Add("已启用视频翻转，视频编码由复制改为 H.265 重编码");
            if (coverDropped) warns.Add("缺少源视频分辨率信息，无法转换封面，已忽略封面");
            if (t.Settings.VideoCodec == VideoCodecKind.Copy && t.Settings.DefaultSubtitleMode == SubtitleMode.Burn)
            {
                // 视频流直拷不重编码，烧录（需重渲染）不可能实现
                t.Settings.DefaultSubtitleMode = SubtitleMode.None;
                warns.Add("视频流复制不支持烧录字幕，已改为不处理");
            }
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
                            + " 与源扩展名 " + srcExt + " 不一致，已改为同文件夹输出新文件，源文件保留");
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
                        warns.Add("目标路径与源文件相同，已改为同文件夹加 _enc 后缀");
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

        /// <summary>队列去重键：无截取时等同 SourceKey；有截取时追加区间（同源不同区间可分别入队）。</summary>
        public static string QueueKey(EncodeTask t)
        {
            return TrimPlanner.QueueKey(t);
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
            string prefix = "";
            if (t.HasTrim)
            {
                prefix += "截取 " + TrimPlanner.FormatTime(t.TrimStartSeconds) + "–"
                    + TrimPlanner.FormatTime(t.TrimStartSeconds + t.TrimDurationSeconds) + " ";
            }
            if (t.HasCrop)
            {
                prefix += "裁切 " + t.CropW.ToString(CultureInfo.InvariantCulture) + "×"
                    + t.CropH.ToString(CultureInfo.InvariantCulture) + "@("
                    + t.CropX.ToString(CultureInfo.InvariantCulture) + ","
                    + t.CropY.ToString(CultureInfo.InvariantCulture) + ") ";
            }
            if (t.HasRotation) prefix += "旋转 " + RotationLabel(t.Settings.RotationMode) + " ";
            if (t.HasFlip) prefix += "翻转 " + FlipLabel(t.Settings.FlipHorizontal, t.Settings.FlipVertical) + " ";
            if (t.HasCover) prefix += "封面 " + CoverPlanner.ModeLabel(t.Cover.Mode) + " ";
            if (t.Settings.VideoCodec == VideoCodecKind.Copy) return prefix + "视频流复制（不重编码）";
            return prefix + VideoSummaryCore(t);
        }

        private static string VideoSummaryCore(EncodeTask t)
        {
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

        // ---------------- GPU 链路计划（纯函数，命令/界面/日志共用） ----------------

        public static string DecodeHwaccelName(DecodeModeKind m)
        {
            if (m == DecodeModeKind.Cuda) return "cuda";
            if (m == DecodeModeKind.Qsv) return "qsv";
            if (m == DecodeModeKind.D3d11va) return "d3d11va";
            if (m == DecodeModeKind.D3d12va) return "d3d12va";
            if (m == DecodeModeKind.Dxva2) return "dxva2";
            if (m == DecodeModeKind.Amf) return "amf";
            return "";
        }

        public static DecodeModeKind DecodeModeFromHwaccel(string hw)
        {
            if (hw == "cuda") return DecodeModeKind.Cuda;
            if (hw == "qsv") return DecodeModeKind.Qsv;
            if (hw == "d3d11va") return DecodeModeKind.D3d11va;
            if (hw == "d3d12va") return DecodeModeKind.D3d12va;
            if (hw == "dxva2") return DecodeModeKind.Dxva2;
            if (hw == "amf") return DecodeModeKind.Amf;
            return DecodeModeKind.Auto;
        }

        public static string DecodeOutputFormat(string hw)
        {
            if (hw == "cuda") return "cuda";
            if (hw == "qsv") return "qsv";
            if (hw == "d3d11va") return "d3d11";
            if (hw == "d3d12va") return "d3d12";
            return ""; // dxva2/amf 硬件帧不保留，解码后自动回内存
        }

        /// <summary>源像素格式是否为 10bit 及以上。</summary>
        public static bool IsHighBitDepthPixFmt(string pix)
        {
            string p = (pix ?? "").ToLowerInvariant();
            return p.IndexOf("10", StringComparison.Ordinal) >= 0
                || p.IndexOf("12", StringComparison.Ordinal) >= 0
                || p.IndexOf("p016", StringComparison.Ordinal) >= 0;
        }

        /// <summary>烧录字幕等滤镜只能处理内存帧，命中时不能用全 GPU 缩放链。</summary>
        public static bool NeedsCpuVideoFilter(EncodeTask task)
        {
            if (task == null || task.Settings == null) return false;
            if (task.HasCrop) return true;   // crop 为 CPU 滤镜：硬件帧需 hwdownload
            if (task.HasRotation) return true;   // transpose/hflip/vflip 为 CPU 滤镜：硬件帧需 hwdownload
            if (task.HasFlip) return true;   // hflip/vflip 为 CPU 滤镜：硬件帧需 hwdownload
            if (task.Settings.DefaultSubtitleMode != SubtitleMode.Burn) return false;
            if (task.BurnSourceKind == SubKind.External) return !string.IsNullOrEmpty(task.BurnExternalPath);
            if (task.BurnEmbeddedIndex < 0) return false;
            string codec = "";
            if (task.SourceInfo != null && task.BurnEmbeddedIndex < task.SourceInfo.Subtitles.Count)
                codec = task.SourceInfo.Subtitles[task.BurnEmbeddedIndex].Codec ?? "";
            return IsTextSubtitleCodec(codec);
        }

        /// <summary>自动位深：按源像素格式与所选编码链路推荐 8/10bit，不锁定任何一档。</summary>
        public static int ResolveBitDepth(EncodeTask task, GpuCapability cap, bool forceSoftware)
        {
            EncodeSettings st = task.Settings;
            bool hardware = st.UseHardware && !forceSoftware && st.Hardware != HardwareKind.None;
            string enc = VideoEncoderName(st.VideoCodec, hardware, st.Hardware);
            bool wantTen = st.BitDepthMode == BitDepthKind.Ten;
            if (st.BitDepthMode == BitDepthKind.Auto)
                wantTen = task.SourceInfo != null && IsHighBitDepthPixFmt(task.SourceInfo.PixFmt);
            if (!wantTen) return 8;
            if (st.VideoCodec == VideoCodecKind.H264 && hardware) return 8; // H.264 硬件编码不支持 10bit
            if (enc == "libx265" || enc == "libx264") return 10;
            if (cap != null && cap.HasTenBitEncoder(enc)) return 10;
            if (cap == null && (enc == "hevc_qsv" || enc == "hevc_nvenc")) return 10;
            return 8;
        }

        /// <summary>按能力探测结果 + 设置 + 任务特征挑选实际链路。cap 为 null 表示探测未完成，保守走软解。</summary>
        /// <param name="tier">0=自动；2=降级：去掉硬解/GPU 缩放但保留硬件编码；3=全软（等同 forceSoftware）。</param>
        public static GpuPathPlan PlanGpuPath(EncodeTask task, GpuCapability cap, bool forceSoftware, int tier = 0)
        {
            if (tier == 3) forceSoftware = true;
            var plan = new GpuPathPlan();
            EncodeSettings st = task.Settings;
            if (st.VideoCodec == VideoCodecKind.Copy)
            {
                // 视频流直拷：不解码/不缩放/不编码，任何 GPU 链路都不参与
                plan.Encoder = "copy";
                plan.Tier = 3;
                plan.Describe = "视频流复制（-c:v copy，不重编码）";
                return plan;
            }
            bool hardware = st.UseHardware && !forceSoftware && st.Hardware != HardwareKind.None;
            plan.Encoder = VideoEncoderName(st.VideoCodec, hardware, st.Hardware);
            plan.BitDepth = ResolveBitDepth(task, cap, forceSoftware);
            bool cpuFilter = NeedsCpuVideoFilter(task);

            string want = DecodeHwaccelName(st.DecodeMode);
            if (st.DecodeMode == DecodeModeKind.Auto && cap != null)
            {
                // 优先与硬件编码器同家族，尽量组成「解码→缩放→编码」全 GPU 链
                if (st.Hardware == HardwareKind.Qsv && cap.HasDecoder("qsv")) want = "qsv";
                else if (st.Hardware == HardwareKind.Nvenc && cap.HasDecoder("cuda")) want = "cuda";
                else if (cap.HasDecoder("qsv")) want = "qsv";
                else if (cap.HasDecoder("cuda")) want = "cuda";
                else if (cap.HasDecoder("d3d11va")) want = "d3d11va";
                else if (cap.HasDecoder("d3d12va")) want = "d3d12va";
                else if (cap.HasDecoder("dxva2")) want = "dxva2";
            }
            if (tier >= 2) { want = ""; plan.Warning = "GPU 链路失败，已降级（软解 + 硬编码）"; }
            if (want.Length > 0 && (cap == null || !cap.HasDecoder(want)))
            {
                plan.Warning = "硬件解码 " + want + " 不可用，已改用软件解码";
                want = "";
            }
            if (want.Length > 0)
            {
                plan.Decode = want;
                plan.DecodeOutputFormat = DecodeOutputFormat(want);
            }

            bool gpuWanted = st.ScaleMode != ScaleModeKind.Cpu;
            if (!cpuFilter && gpuWanted && plan.Decode.Length > 0 && cap != null)
            {
                if (plan.Decode == "qsv" && cap.HasScaler("vpp_qsv")) plan.Scaler = "vpp_qsv";
                else if (plan.Decode == "cuda" && cap.HasScaler("scale_cuda")) plan.Scaler = "scale_cuda";
            }
            if (st.ScaleMode == ScaleModeKind.Gpu && plan.Scaler.Length == 0 && plan.Decode.Length > 0)
                plan.Warning = "当前链路无可用 GPU 缩放，已改用 CPU 缩放";

            // 硬件帧 + CPU 滤镜/CPU 缩放路径必须显式下载回内存
            if (plan.DecodeOutputFormat.Length > 0 && (cpuFilter || plan.Scaler.Length == 0))
                plan.NeedDownload = true;

            // CUDA 硬件帧不支持 fps 滤镜，用输出 -r 在编码前丢帧；其余链路一律 fps 前置
            plan.FpsPrefixed = !(plan.Scaler == "scale_cuda" && !plan.NeedDownload);

            plan.PixFmt = plan.BitDepth == 10
                ? (plan.Scaler.Length > 0 || hardware ? "p010le" : "yuv420p10le")
                : (hardware ? "nv12" : "yuv420p");
            plan.SetPixFmt = hardware && (plan.Encoder.IndexOf("qsv", StringComparison.Ordinal) >= 0
                || plan.Encoder.IndexOf("nvenc", StringComparison.Ordinal) >= 0
                || plan.Encoder.IndexOf("amf", StringComparison.Ordinal) >= 0)
                || plan.BitDepth == 10;
            if (!hardware && plan.BitDepth != 10) plan.SetPixFmt = false;

            if (plan.Decode.Length > 0 && plan.Scaler.Length > 0 && hardware) plan.Tier = 1;
            else if (hardware || plan.Decode.Length > 0) plan.Tier = 2;
            else plan.Tier = 3;

            string dec = plan.Decode.Length > 0 ? (plan.Decode + " 硬解") : "软件解码";
            string sc = plan.Scaler.Length > 0 ? (plan.Scaler + " GPU 缩放") : "CPU 缩放/滤镜";
            plan.Describe = dec + " → " + sc + " → " + plan.Encoder + "（" + plan.BitDepth.ToString(CultureInfo.InvariantCulture) + "bit）";
            return plan;
        }

        public static string VideoEncoderName(VideoCodecKind codec, bool hardware, HardwareKind hw)
        {
            if (codec == VideoCodecKind.Copy) return "copy";
            if (!hardware) return codec == VideoCodecKind.H265 ? "libx265" : "libx264";
            if (hw == HardwareKind.Nvenc) return codec == VideoCodecKind.H265 ? "hevc_nvenc" : "h264_nvenc";
            if (hw == HardwareKind.Qsv) return codec == VideoCodecKind.H265 ? "hevc_qsv" : "h264_qsv";
            if (hw == HardwareKind.Amf) return codec == VideoCodecKind.H265 ? "hevc_amf" : "h264_amf";
            if (hw == HardwareKind.Mf) return codec == VideoCodecKind.H265 ? "hevc_mf" : "h264_mf";
            return codec == VideoCodecKind.H265 ? "libx265" : "libx264";
        }

        /// <summary>GPU 缩放滤镜的目标格式（QSV vpp_qsv 用 p010，其余用 p010le/nv12）。</summary>
        private static string ScaleFormat(GpuPathPlan plan)
        {
            if (plan.BitDepth != 10) return "nv12";
            return plan.Scaler == "vpp_qsv" ? "p010" : "p010le";
        }

        /// <summary>把 CPU 版 scale=w:h 转成对应 GPU 缩放滤镜，保留宽高与格式转换。</summary>
        private static string ToGpuScaleFilter(string scale, GpuPathPlan plan)
        {
            string wh = scale != null && scale.StartsWith("scale=", StringComparison.Ordinal) ? scale.Substring(6) : "";
            string[] parts = wh.Split(':');
            string w = parts.Length > 0 ? parts[0] : "";
            string h = parts.Length > 1 ? parts[1] : "";
            if (plan.Scaler == "vpp_qsv")
                return "vpp_qsv=" + (w.Length > 0 ? "w=" + w + ":" : "")
                    + (h.Length > 0 ? "h=" + h + ":" : "") + "format=" + ScaleFormat(plan);
            return "scale_cuda=" + (w.Length > 0 ? "w=" + w + ":" : "")
                + (h.Length > 0 ? "h=" + h + ":" : "") + "format=" + ScaleFormat(plan);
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
            // 裁切任务直接按裁切区域尺寸输出，不做缩放（Q6 修订）
            if (task.HasCrop) return null;
            if (string.IsNullOrEmpty(st.ResolutionMode) || st.ResolutionMode == "original") return null;
            int srcW = task.SourceInfo != null ? task.SourceInfo.Width : 0;
            int srcH = task.SourceInfo != null ? task.SourceInfo.Height : 0;
            // 旋转 90°/270° 交换宽高：缩放滤镜在旋转之后执行，按旋转后画面方向计算
            if (RotationSwapsDimensions(st.RotationMode)) { int tmp = srcW; srcW = srcH; srcH = tmp; }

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

        /// <summary>是否为 .mks（Matroska 字幕集）文件。</summary>
        public static bool IsMksSubtitlePath(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            try { return string.Equals(Path.GetExtension(path), ".mks", StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        }

        /// <summary>
        /// 为 .mks 外部字幕构造抽取（烧录用）：按 mks 内文本轨编码生成临时 srt/ass；
        /// 含位图字幕（pgs/dvd/dvb/xsub）返回 false 并给出原因。codec 通过 ffprobe 读取第 0 条字幕轨的 codec_name。
        /// </summary>
        public static bool TryBuildMksBurnExtract(EncodeTask task, string mksPath, List<SubtitleExtract> extracts,
            out string burnPath, out string error)
        {
            burnPath = null;
            error = "";
            if (!IsMksSubtitlePath(mksPath)) { error = "不是 .mks 文件"; return false; }
            string codec = ProbeFirstSubtitleCodec(mksPath);
            if (codec.Length == 0)
            {
                error = "无法读取 .mks 内字幕轨（文件损坏或无字幕轨）";
                return false;
            }
            if (!IsTextSubtitleCodec(codec))
            {
                error = ".mks 内为位图字幕（" + codec + "），不支持烧录，仅可 MKV 软封装";
                return false;
            }
            string format = (codec == "ass" || codec == "ssa") ? "ass" : "srt";
            string hash = Path.GetFileNameWithoutExtension(OutputPlanner.TempFileName(task.SourcePath));
            string outPath = Path.Combine(AppConfig.TempRoot, hash + "_burnmks_" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp" + SubtitleExt(format));
            var ex = new SubtitleExtract();
            ex.Source = mksPath;
            ex.SubtitleIndex = 0;
            ex.Output = outPath;
            ex.Format = format;
            ex.Transcode = true;   // 跨容器/跨格式 copy 可能失败，统一转码
            extracts.Add(ex);
            burnPath = outPath;
            return true;
        }

        /// <summary>测试用：指定探测用的 ffmpeg.exe（生产环境留空，按 exe 目录自动查找）。</summary>
        public static string FfmpegExeHint = "";

        /// <summary>用 ffprobe（缺失时回退 ffmpeg -i 文本解析）读文件第 0 条字幕轨编码；失败返回空串。</summary>
        public static string ProbeFirstSubtitleCodec(string file)
        {
            string ff = "";
            try
            {
                if (!string.IsNullOrEmpty(FfmpegExeHint) && File.Exists(FfmpegExeHint)) ff = FfmpegExeHint;
                if (ff.Length == 0)
                {
                    string a = Path.Combine(AppConfig.FfmpegDir, "ffmpeg.exe");
                    string b = Path.Combine(AppConfig.Root, "ffmpeg.exe");
                    if (File.Exists(a)) ff = a;
                    else if (File.Exists(b)) ff = b;
                }
            }
            catch { }
            if (string.IsNullOrEmpty(ff)) return "";
            string dir = "";
            try { dir = Path.GetDirectoryName(ff); } catch { }
            string ffprobe = string.IsNullOrEmpty(dir) ? "" : Path.Combine(dir, "ffprobe.exe");
            try
            {
                if (ffprobe.Length > 0 && File.Exists(ffprobe))
                {
                    string args = "-v error -select_streams s:0 -show_entries stream=codec_name -of default=nw=1:nk=1 "
                        + FixEngine.QuoteArg(file);
                    int code;
                    string o = ReadProbeText(ffprobe, args, 15000, out code);
                    string c = (o ?? "").Trim().ToLowerInvariant();
                    if (IsCodecToken(c)) return c;
                }
                if (File.Exists(ff))
                {
                    string args = "-hide_banner -i " + FixEngine.QuoteArg(file);
                    int code;
                    string txt = ReadProbeText(ff, args, 15000, out code);
                    if (!string.IsNullOrEmpty(txt))
                    {
                        string[] lines = txt.Replace("\r", "").Split('\n');
                        for (int i = 0; i < lines.Length; i++)
                        {
                            string ln = lines[i].Trim();
                            int si = ln.IndexOf("Subtitle:", StringComparison.OrdinalIgnoreCase);
                            if (si < 0) continue;
                            string rest = ln.Substring(si + 9).Trim();
                            int sp = rest.IndexOf(' ');
                            string c = (sp > 0 ? rest.Substring(0, sp) : rest).Trim().ToLowerInvariant();
                            if (c.Length > 0) return c;
                        }
                    }
                }
            }
            catch { }
            return "";
        }

        /// <summary>codec 名只允许小写字母/数字/下划线（过滤 ffprobe 写入 stderr 的错误文本）。</summary>
        private static bool IsCodecToken(string s)
        {
            if (string.IsNullOrEmpty(s) || s.Length > 40) return false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_')) return false;
            }
            return true;
        }

        /// <summary>异步读取子进程 stdout+stderr 文本（避免管道缓冲区满导致死锁），超时强制结束。</summary>
        private static string ReadProbeText(string exe, string args, int timeoutMs, out int exitCode)
        {
            exitCode = -1;
            var psi = new System.Diagnostics.ProcessStartInfo();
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
            using (var p = new System.Diagnostics.Process())
            {
                p.StartInfo = psi;
                p.OutputDataReceived += delegate(object s, System.Diagnostics.DataReceivedEventArgs e)
                {
                    if (e.Data == null) return;
                    lock (gate) { outBuf.Append(e.Data).Append('\n'); }
                };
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
                    if (!p.WaitForExit(timeoutMs))
                    {
                        try { p.Kill(); } catch { }
                        try { p.WaitForExit(2000); } catch { }
                    }
                    else
                    {
                        try { exitCode = p.ExitCode; } catch { exitCode = -1; }
                    }
                    try { p.WaitForExit(); } catch { }
                }
                catch { return ""; }
                lock (gate) { return outBuf.ToString() + errBuf.ToString(); }
            }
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
        public static EncodeCommand BuildCommand(EncodeTask task, bool forceSoftware, int tier = 0)
        {
            var cmd = new EncodeCommand();
            if (task == null) return cmd;
            if (task.Settings == null) task.Settings = new EncodeSettings();
            EncodeSettings st = task.Settings;
            EncodeContainer container = st.Container;
            GpuPathPlan plan = PlanGpuPath(task, task.Capability, forceSoftware, tier);
            // 防御：裁切/旋转/翻转绝不能与视频流复制并存（NormalizeTask 已兜底，此处避免直接调用绕过）
            bool copyVideo = st.VideoCodec == VideoCodecKind.Copy && !task.HasCrop && !task.HasRotation && !task.HasFlip;
            if (task.HasCrop && st.VideoCodec == VideoCodecKind.Copy)
                cmd.Warnings.Add("已启用画面裁切，不能视频流复制；本次按 H.265 重编码执行");
            if (task.HasRotation && st.VideoCodec == VideoCodecKind.Copy)
                cmd.Warnings.Add("已启用视频旋转，不能视频流复制；本次按 H.265 重编码执行");
            if (task.HasFlip && st.VideoCodec == VideoCodecKind.Copy)
                cmd.Warnings.Add("已启用视频翻转，不能视频流复制；本次按 H.265 重编码执行");
            bool hardware = !copyVideo && plan.Encoder != "libx265" && plan.Encoder != "libx264";
            cmd.GpuPathSummary = plan.Describe;
            cmd.ResolvedBitDepth = plan.BitDepth;
            if (!string.IsNullOrEmpty(plan.Warning)) cmd.Warnings.Add(plan.Warning);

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
            // 硬件解码参数必须位于第一个 -i 之前；只对源视频输入生效
            if (plan.Decode.Length > 0) { args.Add("-hwaccel"); args.Add(plan.Decode); }
            if (plan.DecodeOutputFormat.Length > 0) { args.Add("-hwaccel_output_format"); args.Add(plan.DecodeOutputFormat); }
            // 全 GPU 链下滤镜线程无需占满 CPU
            if (plan.Tier == 1) { args.Add("-filter_threads"); args.Add("2"); args.Add("-filter_complex_threads"); args.Add("2"); }
            // 截取：-ss 必须在第一个 -i 之前（输入定位），只作用于源视频输入
            if (task.HasTrim) { args.Add("-ss"); args.Add(TrimPlanner.SecondsArg(task.TrimStartSeconds)); }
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

            // ---- 封面输入（v2.6）：归一化后的封面文件作为额外输入；MP4 走 attached_pic 视频流，MKV 走 -attach 附件 ----
            bool hasCover = task.HasCover && task.Cover != null && task.Cover.Mode != CoverMode.None;
            bool coverMp4 = hasCover && container == EncodeContainer.Mp4;
            bool coverMkv = hasCover && container == EncodeContainer.Mkv;
            int coverInput = -1;
            if (hasCover) cmd.CoverPath = CoverPlanner.NormalizedPath(task);
            if (coverMp4)
            {
                coverInput = nextInput;
                args.Add("-i"); args.Add(cmd.CoverPath);
                nextInput++;
            }

            // ---- 视频滤镜（硬件帧下载 → fps 前置 → 缩放 → 烧录字幕）；视频流复制时全部跳过 ----
            var vf = new List<string>();
            if (!copyVideo)
            {
            if (plan.NeedDownload) { vf.Add("hwdownload"); vf.Add("format=" + plan.PixFmt); }
            // 画面裁切：源像素坐标，在 fps / 缩放 / 字幕之前
            if (task.HasCrop) vf.Add(CropPlanner.BuildCropFilter(task.CropX, task.CropY, task.CropW, task.CropH));
            // 视频旋转：裁切之后、fps / 缩放 / 字幕之前（按旋转后画面缩放与烧录）
            string rotationFilter = RotationFilter(st.RotationMode);
            if (rotationFilter != null) vf.Add(rotationFilter);
            // 视频翻转（镜像）：旋转之后、fps / 缩放 / 字幕之前
            if (st.FlipHorizontal) vf.Add("hflip");
            if (st.FlipVertical) vf.Add("vflip");
            // 先丢帧再缩放：120fps → 30fps 可省掉 3/4 的缩放/滤镜工作量
            if (plan.FpsPrefixed && st.Fps > 0)
                vf.Add("fps=" + st.Fps.ToString("0.###", CultureInfo.InvariantCulture));
            string scale = BuildScaleFilter(task);
            if (scale != null) vf.Add(plan.Scaler.Length > 0 ? ToGpuScaleFilter(scale, plan) : scale);
            else if (plan.Scaler.Length > 0) vf.Add(plan.Scaler + "=format=" + ScaleFormat(plan));

            bool doBurn = st.DefaultSubtitleMode == SubtitleMode.Burn;
            if (doBurn)
            {
                string burnPath = null;
                if (task.BurnSourceKind == SubKind.External)
                {
                    if (!string.IsNullOrEmpty(task.BurnExternalPath))
                    {
                        if (IsMksSubtitlePath(task.BurnExternalPath))
                        {
                            string mksOut, mksErr;
                            if (TryBuildMksBurnExtract(task, task.BurnExternalPath, cmd.Extracts, out mksOut, out mksErr))
                                burnPath = mksOut;
                            else
                            {
                                cmd.Warnings.Add(mksErr + "，已跳过烧录");
                                doBurn = false;
                            }
                        }
                        else burnPath = task.BurnExternalPath;
                    }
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
                    // 截取后输出时间轴从 TrimStart 开始：字幕时间轴整体前移 TrimStart，再叠加延迟
                    double shift = (task.HasTrim ? task.TrimStartSeconds : 0) - delay;
                    if (Math.Abs(shift) > 0.0005)
                    {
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

            }

            // ---- 音频滤镜（偏移；视频流复制时仍可用） ----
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
            var audioChannels = new List<int>();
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
                audioChannels.Add(a.Channels);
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
                    // 截取后输出时间轴从 TrimStart 开始：外部/抽取字幕需减去 TrimStart 才能对齐
                    double trimOff = off - (task.HasTrim ? task.TrimStartSeconds : 0);
                    if (sp.IsExternal)
                    {
                        if (string.IsNullOrEmpty(sp.ExternalPath)) { cmd.Warnings.Add("外部软字幕路径为空，已跳过"); continue; }
                        if (Math.Abs(trimOff) > 0.0005)
                        {
                            args.Add("-itsoffset"); args.Add(trimOff.ToString("0.###", CultureInfo.InvariantCulture));
                        }
                        args.Add("-i"); args.Add(sp.ExternalPath);
                        softMapRefs.Add(nextInput.ToString(CultureInfo.InvariantCulture) + ":s:0");
                        nextInput++;
                    }
                    else
                    {
                        if (Math.Abs(trimOff) > 0.0005)
                        {
                            string tmp = ExtractSubtitleFile(task, sp.SourceIndex, "soft" + i.ToString(CultureInfo.InvariantCulture), cmd.Extracts);
                            args.Add("-itsoffset"); args.Add(trimOff.ToString("0.###", CultureInfo.InvariantCulture));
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
            // 软字幕逐轨元数据：轨道名称/语言（-metadata:s:s:N）；默认轨/强制轨用 -disposition:s:N，
            // 任一轨显式设置时对所有软字幕轨显式声明（未设置的写 0 清除，避免源 default 标记残留造成多默认轨）
            if (container == EncodeContainer.Mkv && softMapRefs.Count > 0 && task.SoftSubtitles != null)
            {
                int softOut = 0;
                bool anyFlag = false;
                for (int i = 0; i < task.SoftSubtitles.Count; i++)
                {
                    SubtitleTrackPlan sp = task.SoftSubtitles[i];
                    if (!sp.Keep) continue;
                    if (sp.IsExternal && string.IsNullOrEmpty(sp.ExternalPath)) continue;
                    if (sp.DefaultFlag || sp.ForcedFlag) anyFlag = true;
                    string sel = "-metadata:s:s:" + softOut.ToString(CultureInfo.InvariantCulture);
                    if (!string.IsNullOrEmpty(sp.TrackName)) { args.Add(sel); args.Add("title=" + sp.TrackName); }
                    if (!string.IsNullOrEmpty(sp.Language)) { args.Add(sel); args.Add("language=" + sp.Language); }
                    softOut++;
                }
                if (anyFlag)
                {
                    softOut = 0;
                    for (int i = 0; i < task.SoftSubtitles.Count; i++)
                    {
                        SubtitleTrackPlan sp = task.SoftSubtitles[i];
                        if (!sp.Keep) continue;
                        if (sp.IsExternal && string.IsNullOrEmpty(sp.ExternalPath)) continue;
                        string d = "";
                        if (sp.DefaultFlag) d += "default";
                        if (sp.ForcedFlag) d += (d.Length > 0 ? "+forced" : "forced");
                        args.Add("-disposition:s:" + softOut.ToString(CultureInfo.InvariantCulture));
                        args.Add(d.Length > 0 ? d : "0");
                        softOut++;
                    }
                }
            }
            // MP4 封面：作为第二条视频流映射并标记 attached_pic（写入 covr 原子）；MKV 封面在末尾用 -attach 作为附件
            if (coverMp4)
            {
                args.Add("-map"); args.Add(coverInput.ToString(CultureInfo.InvariantCulture) + ":v:0");
            }

            // ---- 视频编码参数 ----
            string enc = plan.Encoder;
            if ((task.HasCrop || task.HasRotation || task.HasFlip) && enc == "copy") enc = VideoEncoderName(VideoCodecKind.H265, hardware, st.Hardware);
            args.Add("-c:v"); args.Add(enc);
            if (plan.SetPixFmt) { args.Add("-pix_fmt"); args.Add(plan.PixFmt); }
            bool needHvc1 = container == EncodeContainer.Mp4
                && (st.VideoCodec == VideoCodecKind.H265
                    || (copyVideo && task.SourceInfo != null
                        && (task.SourceInfo.VideoCodec == "hevc" || task.SourceInfo.VideoCodec == "h265")));
            // 有封面流时 hvc1 只限定主视频流，避免作用到封面流导致封装报错
            if (needHvc1) { args.Add(coverMp4 ? "-tag:v:0" : "-tag:v"); args.Add("hvc1"); }
            if (copyVideo)
            {
                // 视频流直拷：不设预设、码率、帧率、像素格式
            }
            else if (hardware)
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
                    // 像素格式由 GPU 链路计划统一给出（QSV 对默认像素格式敏感，HEVC 尤其如此）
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
            if (!copyVideo)
            {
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
                if (codec != AudioCodecKind.Copy && audioChannels[k] > 0)
                {
                    args.Add("-ac:a" + idx); args.Add(audioChannels[k].ToString(CultureInfo.InvariantCulture));
                }
            }

            // ---- 软字幕编码参数 ----
            for (int j = 0; j < softMapRefs.Count; j++)
            {
                args.Add("-c:s:" + j.ToString(CultureInfo.InvariantCulture)); args.Add("copy");
            }

            // ---- 封面输出参数（v2.6） ----
            if (coverMp4)
            {
                // 封面流为第二条视频流（索引 1）：原样写入、标记 attached_pic
                args.Add("-c:v:1"); args.Add("copy");
                args.Add("-disposition:v:1"); args.Add("attached_pic");
            }
            else if (coverMkv)
            {
                // MKV 封面写成附件（带 mimetype 与 filename 元数据），不能走 attached_pic 视频流
                args.Add("-attach"); args.Add(cmd.CoverPath);
                args.Add("-metadata:s:t:0"); args.Add("mimetype=" + CoverPlanner.AttachmentMime(task));
                args.Add("-metadata:s:t:0"); args.Add("filename=" + CoverPlanner.AttachmentName(task));
            }

            AddSourceMetadata(args, cmd, task, keptAudio, container);
            // 截取：-t 放在输出选项位，只限制输出时长（外部音轨/字幕输入不受影响）
            if (task.HasTrim) { args.Add("-t"); args.Add(TrimPlanner.SecondsArg(task.TrimDurationSeconds)); }
            args.Add(cmd.WritePath);
            return cmd;
        }

        /// <summary>色彩参数白名单：只接受字母数字/下划线/连字符，避免源 metadata 破坏命令行。</summary>
        private static void AddColorArg(List<string> args, string opt, string value)
        {
            string v = (value ?? "").Trim();
            if (v.Length == 0 || v.Length > 32) return;
            for (int i = 0; i < v.Length; i++)
            {
                char c = v[i];
                if (!char.IsLetterOrDigit(c) && c != '_' && c != '-') return;
            }
            args.Add(opt); args.Add(v);
        }

        /// <summary>
        /// 按源文件参数显式写回色彩/章节/轨元数据。ffmpeg 默认会重写或丢失这些字段，
        /// 故这里「源里有才写、值原样」，不新增、不改写、不删除；无该字段时不下发参数。
        /// </summary>
        private static void AddSourceMetadata(List<string> args, EncodeCommand cmd, EncodeTask task,
            List<AudioTrackPlan> keptAudio, EncodeContainer container)
        {
            MediaInfo mi = task.SourceInfo;
            if (mi == null || !mi.Probed) return;
            AddColorArg(args, "-color_primaries", mi.ColorPrimaries);
            AddColorArg(args, "-color_trc", mi.ColorTransfer);
            AddColorArg(args, "-colorspace", mi.ColorSpace);
            AddColorArg(args, "-color_range", mi.ColorRange);
            args.Add("-map_metadata"); args.Add("0");
            // 截取后章节时间轴不再对应：丢弃章节
            if (task.HasTrim) { args.Add("-map_chapters"); args.Add("-1"); }
            else { args.Add("-map_chapters"); args.Add("0"); }
            for (int k = 0; k < keptAudio.Count; k++)
            {
                AudioTrackPlan a = keptAudio[k];
                if (a.IsExternal) continue;
                AudioStreamInfo si = null;
                if (mi.Audio != null)
                    for (int i = 0; i < mi.Audio.Count; i++)
                        if (mi.Audio[i].Index == a.SourceIndex) { si = mi.Audio[i]; break; }
                if (si == null) continue;
                string sel = "-metadata:s:a:" + k.ToString(CultureInfo.InvariantCulture);
                if (!string.IsNullOrEmpty(si.Language)) { args.Add(sel); args.Add("language=" + si.Language); }
                if (!string.IsNullOrEmpty(si.Title)) { args.Add(sel); args.Add("title=" + si.Title); }
            }
            if (container == EncodeContainer.Mp4) { args.Add("-movflags"); args.Add("+faststart"); }
            if (container == EncodeContainer.Mp4
                && (!string.IsNullOrEmpty(mi.ColorPrimaries) || !string.IsNullOrEmpty(mi.ColorTransfer)))
                cmd.Warnings.Add("色彩原色/传递特性已按源写回；MP4 容器可能无法完整读回（MKV 无此限制）");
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
            a.Add("-c:s"); a.Add(ex.Transcode ? (ex.Format == "ass" ? "ass" : "srt") : "copy");
            a.Add("-f"); a.Add(ex.Format == "ass" ? "ass" : "srt");
            a.Add(ex.Output);
            return a;
        }
            /// <summary>
        /// 批量统一：把「预览文件」（模板任务）上设置的音轨与字幕规则套用到同一批的其它任务。
        /// - 音轨：按轨位套用（第 i 轨 → 第 i 轨：保留/编码/码率/采样率/偏移）；目标文件音轨多于模板时，
        ///   多出的轨按默认保留（copy，不丢音轨）；模板里的外部音轨不套用。
        /// - 字幕：处理方式（不处理/烧录/软字幕）、烧录偏移、样式统一；外部字幕按各文件同目录自动匹配，
        ///   模板手动指定的外部字幕文件只用于模板本身。
        /// - 字幕模式与候选数冲突时严格按所选模式：烧录→取第 1 个候选；软字幕→全部候选；不处理→不挂字幕。
        /// </summary>
        public static void ApplyBatchTemplate(EncodeTask template, EncodeTask target)
        {
            if (template == null || target == null || target.Settings == null || template.Settings == null) return;
            if (string.Equals(template.SourcePath ?? "", target.SourcePath ?? "", StringComparison.OrdinalIgnoreCase)) return;
            EncodeSettings ts = template.Settings;
            EncodeSettings ds = target.Settings;
            ds.DefaultAudioCodec = ts.DefaultAudioCodec;
            ds.DefaultAudioBitrateKbps = ts.DefaultAudioBitrateKbps;
            ds.DefaultAudioSampleRateHz = ts.DefaultAudioSampleRateHz;
            ds.DefaultSubtitleMode = ts.DefaultSubtitleMode;
            ds.SubtitleStyle = ts.SubtitleStyle != null ? ts.SubtitleStyle.Clone() : new SubtitleStyle();
            ds.RotationMode = ts.RotationMode;
            ds.FlipHorizontal = ts.FlipHorizontal;
            ds.FlipVertical = ts.FlipVertical;
            // 封面：随批量模板套用（图片模式同批共用同一张图；取帧模式各文件在相同时刻各取各的帧）
            target.Cover = template.Cover != null ? template.Cover.Clone() : new CoverSpec();
            // 音轨：按轨位套用
            if (target.AudioTracks != null)
            {
                int ti = 0;
                for (int i = 0; i < target.AudioTracks.Count; i++)
                {
                    AudioTrackPlan d = target.AudioTracks[i];
                    if (d.IsExternal) continue;
                    AudioTrackPlan src = null;
                    if (template.AudioTracks != null)
                    {
                        while (ti < template.AudioTracks.Count)
                        {
                            AudioTrackPlan candTrack = template.AudioTracks[ti++];
                            if (!candTrack.IsExternal) { src = candTrack; break; }
                        }
                    }
                    if (src != null)
                    {
                        d.Keep = src.Keep;
                        d.Codec = src.Codec;
                        d.BitrateKbps = src.BitrateKbps;
                        d.SampleRateHz = src.SampleRateHz;
                        d.OffsetSeconds = src.OffsetSeconds;
                    }
                    else
                    {
                        d.Keep = true;
                        d.Codec = AudioCodecKind.Copy;
                        d.BitrateKbps = ds.DefaultAudioBitrateKbps;
                        d.SampleRateHz = ds.DefaultAudioSampleRateHz;
                        d.OffsetSeconds = 0;
                    }
                }
            }
            // 字幕：按所选模式 + 各文件同目录候选
            List<string> cand = SubtitleMatcher.FindSubtitleCandidates(target.SourcePath);
            if (ts.DefaultSubtitleMode == SubtitleMode.Burn)
            {
                target.BurnSourceKind = SubKind.External;
                target.BurnExternalPath = cand.Count > 0 ? cand[0] : "";
                target.BurnEmbeddedIndex = -1;
                target.BurnOffsetSeconds = template.BurnOffsetSeconds;
                // 烧录模式：清掉模板带来的外部软字幕（保留内嵌软字幕轨原状）
                if (target.SoftSubtitles != null)
                    for (int i = target.SoftSubtitles.Count - 1; i >= 0; i--)
                        if (target.SoftSubtitles[i].IsExternal) target.SoftSubtitles.RemoveAt(i);
            }
            else if (ts.DefaultSubtitleMode == SubtitleMode.Soft)
            {
                target.BurnExternalPath = "";
                if (target.SoftSubtitles != null)
                {
                    for (int i = 0; i < target.SoftSubtitles.Count; i++)
                    {
                        SubtitleTrackPlan sp = target.SoftSubtitles[i];
                        if (sp.IsExternal)
                        {
                            // 外部字幕按各文件匹配；偏移沿用模板的软字幕偏移（若模板无外部软字幕则用 0）
                            sp.Keep = true;
                            sp.OffsetSeconds = SoftOffsetOf(template, sp.ExternalPath);
                        }
                    }
                }
                for (int i = 0; i < cand.Count; i++)
                {
                    var sp = new SubtitleTrackPlan();
                    sp.IsExternal = true;
                    sp.ExternalPath = cand[i];
                    sp.SourceCodec = SubtitleMatcher.SubtitleCodecFromExt(Path.GetExtension(cand[i]));
                    sp.DisplayName = "外部：" + Path.GetFileName(cand[i]);
                    sp.Keep = true;
                    sp.OffsetSeconds = SoftOffsetOf(template, cand[i]);
                    target.SoftSubtitles.Add(sp);
                }
            }
            else
            {
                target.BurnExternalPath = "";
                target.BurnEmbeddedIndex = -1;
                target.BurnOffsetSeconds = template.BurnOffsetSeconds;
                if (target.SoftSubtitles != null)
                    for (int i = 0; i < target.SoftSubtitles.Count; i++)
                        target.SoftSubtitles[i].Keep = false;
            }
            EncodePlanner.NormalizeTask(target);
        }

        /// <summary>模板里软字幕的偏移：优先取同名外部字幕的偏移，其次取模板第 1 条外部软字幕偏移，否则 0。</summary>
        private static double SoftOffsetOf(EncodeTask template, string path)
        {
            if (template == null || template.SoftSubtitles == null) return 0;
            string name = "";
            try { name = Path.GetFileName(path ?? ""); } catch { }
            double first = 0; bool hasFirst = false;
            for (int i = 0; i < template.SoftSubtitles.Count; i++)
            {
                SubtitleTrackPlan sp = template.SoftSubtitles[i];
                if (sp == null || !sp.IsExternal) continue;
                if (!hasFirst) { first = sp.OffsetSeconds; hasFirst = true; }
                string tn = "";
                try { tn = Path.GetFileName(sp.ExternalPath ?? ""); } catch { }
                if (name.Length > 0 && string.Equals(tn, name, StringComparison.OrdinalIgnoreCase))
                    return sp.OffsetSeconds;
            }
            return hasFirst ? first : 0;
        }


}

    // ======================= 队列 XML（手工保存/读取） =======================

    internal class QueueSnapshotItem
    {
        public QueueItemState State = QueueItemState.NotStarted;
        public int Progress;
        public string DoneSuffix = "";
        public EncodeTask Task = new EncodeTask();
    }

    /// <summary>任务完整快照的 XML 读写（路径/设置/媒体信息/音轨计划/烧录与软字幕/派生状态）。</summary>
    internal static class TaskXml
    {
        public static void Write(XmlElement parent, EncodeTask t)
        {
            if (t == null) return;
            XmlElement e = XmlStore.Elem(parent, "Task", null);
            XmlStore.Elem(e, "SourcePath", t.SourcePath);
            XmlStore.Elem(e, "TargetPath", t.TargetPath);
            XmlStore.Elem(e, "TargetPathManual", t.TargetPathManual ? "true" : "false");
            XmlStore.Elem(e, "Overwrite", t.Overwrite ? "true" : "false");
            XmlStore.Elem(e, "SkipIfExists", t.SkipIfExists ? "true" : "false");
            XmlStore.Elem(e, "AutoSwitchedToMkv", t.AutoSwitchedToMkv ? "true" : "false");
            XmlStore.Elem(e, "ContainerNote", t.ContainerNote);
            XmlStore.Elem(e, "OverwriteDowngraded", t.OverwriteDowngraded ? "true" : "false");
            XmlStore.Elem(e, "EffectiveTargetPath", t.EffectiveTargetPath);
            XmlStore.Elem(e, "NormalizeWarning", t.NormalizeWarning);
            XmlStore.Elem(e, "HardwareNote", t.HardwareNote);
            XmlStore.Elem(e, "BurnSourceKind", t.BurnSourceKind.ToString());
            XmlStore.Elem(e, "BurnEmbeddedIndex", t.BurnEmbeddedIndex.ToString(CultureInfo.InvariantCulture));
            XmlStore.Elem(e, "BurnExternalPath", t.BurnExternalPath);
            XmlStore.Elem(e, "BurnOffsetSeconds", XmlStore.Num(t.BurnOffsetSeconds));
            XmlStore.Elem(e, "TrimStartSeconds", XmlStore.Num(t.TrimStartSeconds));
            XmlStore.Elem(e, "TrimDurationSeconds", XmlStore.Num(t.TrimDurationSeconds));
            XmlStore.Elem(e, "CropEnabled", t.CropEnabled ? "true" : "false");
            XmlStore.Elem(e, "CropX", t.CropX.ToString(CultureInfo.InvariantCulture));
            XmlStore.Elem(e, "CropY", t.CropY.ToString(CultureInfo.InvariantCulture));
            XmlStore.Elem(e, "CropW", t.CropW.ToString(CultureInfo.InvariantCulture));
            XmlStore.Elem(e, "CropH", t.CropH.ToString(CultureInfo.InvariantCulture));
            XmlStore.Elem(e, "CoverMode", (t.Cover != null ? t.Cover.Mode : CoverMode.None).ToString());
            XmlStore.Elem(e, "CoverImagePath", t.Cover != null ? t.Cover.ImagePath : "");
            XmlStore.Elem(e, "CoverFrameSeconds", XmlStore.Num(t.Cover != null ? t.Cover.FrameSeconds : 0));
            EncodeSettingsXml.Write(e, t.Settings);
            WriteMediaInfo(e, t.SourceInfo);
            WriteAudioTracks(e, t.AudioTracks);
            WriteSoft(e, t.SoftSubtitles);
        }

        public static EncodeTask Read(XmlElement parent)
        {
            var t = new EncodeTask();
            XmlElement e = XmlStore.Child(parent, "Task");
            if (e == null) return t;
            t.SourcePath = XmlStore.Str(e, "SourcePath", t.SourcePath);
            t.TargetPath = XmlStore.Str(e, "TargetPath", t.TargetPath);
            t.TargetPathManual = XmlStore.Bool(e, "TargetPathManual", t.TargetPathManual);
            t.Overwrite = XmlStore.Bool(e, "Overwrite", t.Overwrite);
            t.SkipIfExists = XmlStore.Bool(e, "SkipIfExists", t.SkipIfExists);
            t.AutoSwitchedToMkv = XmlStore.Bool(e, "AutoSwitchedToMkv", t.AutoSwitchedToMkv);
            t.ContainerNote = XmlStore.Str(e, "ContainerNote", t.ContainerNote);
            t.OverwriteDowngraded = XmlStore.Bool(e, "OverwriteDowngraded", t.OverwriteDowngraded);
            t.EffectiveTargetPath = XmlStore.Str(e, "EffectiveTargetPath", t.EffectiveTargetPath);
            t.NormalizeWarning = XmlStore.Str(e, "NormalizeWarning", t.NormalizeWarning);
            t.HardwareNote = XmlStore.Str(e, "HardwareNote", t.HardwareNote);
            t.BurnSourceKind = XmlStore.EnumVal<SubKind>(e, "BurnSourceKind", t.BurnSourceKind);
            t.BurnEmbeddedIndex = XmlStore.Int(e, "BurnEmbeddedIndex", t.BurnEmbeddedIndex);
            t.BurnExternalPath = XmlStore.Str(e, "BurnExternalPath", t.BurnExternalPath);
            t.BurnOffsetSeconds = XmlStore.Dbl(e, "BurnOffsetSeconds", t.BurnOffsetSeconds);
            t.TrimStartSeconds = XmlStore.Dbl(e, "TrimStartSeconds", t.TrimStartSeconds);
            t.TrimDurationSeconds = XmlStore.Dbl(e, "TrimDurationSeconds", t.TrimDurationSeconds);
            t.CropEnabled = XmlStore.Bool(e, "CropEnabled", t.CropEnabled);
            t.CropX = XmlStore.Int(e, "CropX", t.CropX);
            t.CropY = XmlStore.Int(e, "CropY", t.CropY);
            t.CropW = XmlStore.Int(e, "CropW", t.CropW);
            t.CropH = XmlStore.Int(e, "CropH", t.CropH);
            t.Cover = new CoverSpec();
            t.Cover.Mode = XmlStore.EnumVal<CoverMode>(e, "CoverMode", CoverMode.None);
            t.Cover.ImagePath = XmlStore.Str(e, "CoverImagePath", "");
            t.Cover.FrameSeconds = XmlStore.Dbl(e, "CoverFrameSeconds", 0);
            t.Cover.Sanitize();
            t.Settings = EncodeSettingsXml.Read(e);
            t.SourceInfo = ReadMediaInfo(e);
            t.AudioTracks = ReadAudioTracks(e);
            t.SoftSubtitles = ReadSoft(e);
            return t;
        }

        private static void WriteMediaInfo(XmlElement parent, MediaInfo m)
        {
            XmlElement e = XmlStore.Elem(parent, "SourceInfo", null);
            if (m == null) return;
            XmlStore.Elem(e, "Probed", m.Probed ? "true" : "false");
            XmlStore.Elem(e, "ProbeError", m.ProbeError);
            XmlStore.Elem(e, "FormatName", m.FormatName);
            XmlStore.Elem(e, "FormatLongName", m.FormatLongName);
            XmlStore.Elem(e, "DurationSeconds", XmlStore.Num(m.DurationSeconds));
            XmlStore.Elem(e, "SizeBytes", m.SizeBytes.ToString(CultureInfo.InvariantCulture));
            XmlStore.Elem(e, "BitRate", m.BitRate.ToString(CultureInfo.InvariantCulture));
            XmlStore.Elem(e, "VideoCodec", m.VideoCodec);
            XmlStore.Elem(e, "VideoProfile", m.VideoProfile);
            XmlStore.Elem(e, "VideoLevel", m.VideoLevel.ToString(CultureInfo.InvariantCulture));
            XmlStore.Elem(e, "PixFmt", m.PixFmt);
            XmlStore.Elem(e, "VideoBitRate", m.VideoBitRate.ToString(CultureInfo.InvariantCulture));
            XmlStore.Elem(e, "FrameCount", m.FrameCount.ToString(CultureInfo.InvariantCulture));
            XmlStore.Elem(e, "ColorSpace", m.ColorSpace);
            XmlStore.Elem(e, "ColorTransfer", m.ColorTransfer);
            XmlStore.Elem(e, "ColorPrimaries", m.ColorPrimaries);
            XmlStore.Elem(e, "ColorRange", m.ColorRange);
            XmlStore.Elem(e, "ChromaLocation", m.ChromaLocation);
            XmlStore.Elem(e, "SampleAspectRatio", m.SampleAspectRatio);
            XmlStore.Elem(e, "DisplayAspectRatio", m.DisplayAspectRatio);
            XmlStore.Elem(e, "ChapterCount", m.ChapterCount.ToString(CultureInfo.InvariantCulture));
            XmlStore.Elem(e, "Width", m.Width.ToString(CultureInfo.InvariantCulture));
            XmlStore.Elem(e, "Height", m.Height.ToString(CultureInfo.InvariantCulture));
            XmlStore.Elem(e, "Fps", XmlStore.Num(m.Fps));
            XmlElement tags = XmlStore.Elem(e, "FormatTags", null);
            if (m.FormatTags != null)
                foreach (KeyValuePair<string, string> kv in m.FormatTags)
                {
                    XmlElement tag = XmlStore.Elem(tags, "Tag", null);
                    tag.SetAttribute("Key", kv.Key);
                    tag.SetAttribute("Value", kv.Value ?? "");
                }
            XmlElement au = XmlStore.Elem(e, "AudioStreams", null);
            if (m.Audio != null)
                for (int i = 0; i < m.Audio.Count; i++)
                {
                    AudioStreamInfo a = m.Audio[i];
                    XmlElement ae = XmlStore.Elem(au, "AudioStream", null);
                    XmlStore.Elem(ae, "Index", a.Index.ToString(CultureInfo.InvariantCulture));
                    XmlStore.Elem(ae, "Codec", a.Codec);
                    XmlStore.Elem(ae, "Profile", a.Profile);
                    XmlStore.Elem(ae, "Channels", a.Channels.ToString(CultureInfo.InvariantCulture));
                    XmlStore.Elem(ae, "ChannelLayout", a.ChannelLayout);
                    XmlStore.Elem(ae, "SampleRate", a.SampleRate.ToString(CultureInfo.InvariantCulture));
                    XmlStore.Elem(ae, "BitRate", a.BitRate.ToString(CultureInfo.InvariantCulture));
                    XmlStore.Elem(ae, "Language", a.Language);
                    XmlStore.Elem(ae, "Title", a.Title);
                }
            XmlElement su = XmlStore.Elem(e, "SubtitleStreams", null);
            if (m.Subtitles != null)
                for (int i = 0; i < m.Subtitles.Count; i++)
                {
                    SubtitleStreamInfo si = m.Subtitles[i];
                    XmlElement se = XmlStore.Elem(su, "SubtitleStream", null);
                    XmlStore.Elem(se, "Index", si.Index.ToString(CultureInfo.InvariantCulture));
                    XmlStore.Elem(se, "Codec", si.Codec);
                    XmlStore.Elem(se, "Language", si.Language);
                    XmlStore.Elem(se, "Title", si.Title);
                    XmlStore.Elem(se, "IsDefault", si.IsDefault ? "true" : "false");
                }
        }

        private static MediaInfo ReadMediaInfo(XmlElement parent)
        {
            var m = new MediaInfo();
            XmlElement e = XmlStore.Child(parent, "SourceInfo");
            if (e == null) return m;
            m.Probed = XmlStore.Bool(e, "Probed", m.Probed);
            m.ProbeError = XmlStore.Str(e, "ProbeError", m.ProbeError);
            m.FormatName = XmlStore.Str(e, "FormatName", m.FormatName);
            m.FormatLongName = XmlStore.Str(e, "FormatLongName", m.FormatLongName);
            m.DurationSeconds = XmlStore.Dbl(e, "DurationSeconds", m.DurationSeconds);
            m.SizeBytes = XmlStore.Long(e, "SizeBytes", m.SizeBytes);
            m.BitRate = XmlStore.Long(e, "BitRate", m.BitRate);
            m.VideoCodec = XmlStore.Str(e, "VideoCodec", m.VideoCodec);
            m.VideoProfile = XmlStore.Str(e, "VideoProfile", m.VideoProfile);
            m.VideoLevel = XmlStore.Int(e, "VideoLevel", m.VideoLevel);
            m.PixFmt = XmlStore.Str(e, "PixFmt", m.PixFmt);
            m.VideoBitRate = XmlStore.Long(e, "VideoBitRate", m.VideoBitRate);
            m.FrameCount = XmlStore.Long(e, "FrameCount", m.FrameCount);
            m.ColorSpace = XmlStore.Str(e, "ColorSpace", m.ColorSpace);
            m.ColorTransfer = XmlStore.Str(e, "ColorTransfer", m.ColorTransfer);
            m.ColorPrimaries = XmlStore.Str(e, "ColorPrimaries", m.ColorPrimaries);
            m.ColorRange = XmlStore.Str(e, "ColorRange", m.ColorRange);
            m.ChromaLocation = XmlStore.Str(e, "ChromaLocation", m.ChromaLocation);
            m.SampleAspectRatio = XmlStore.Str(e, "SampleAspectRatio", m.SampleAspectRatio);
            m.DisplayAspectRatio = XmlStore.Str(e, "DisplayAspectRatio", m.DisplayAspectRatio);
            m.ChapterCount = XmlStore.Int(e, "ChapterCount", m.ChapterCount);
            m.Width = XmlStore.Int(e, "Width", m.Width);
            m.Height = XmlStore.Int(e, "Height", m.Height);
            m.Fps = XmlStore.Dbl(e, "Fps", m.Fps);
            XmlElement tags = XmlStore.Child(e, "FormatTags");
            List<XmlElement> tagList = XmlStore.Children(tags, "Tag");
            for (int i = 0; i < tagList.Count; i++)
            {
                string k = tagList[i].GetAttribute("Key");
                if (k.Length > 0) m.FormatTags[k] = tagList[i].GetAttribute("Value");
            }
            XmlElement au = XmlStore.Child(e, "AudioStreams");
            List<XmlElement> al = XmlStore.Children(au, "AudioStream");
            for (int i = 0; i < al.Count; i++)
            {
                var a = new AudioStreamInfo();
                a.Index = XmlStore.Int(al[i], "Index", i);
                a.Codec = XmlStore.Str(al[i], "Codec", a.Codec);
                a.Profile = XmlStore.Str(al[i], "Profile", a.Profile);
                a.Channels = XmlStore.Int(al[i], "Channels", a.Channels);
                a.ChannelLayout = XmlStore.Str(al[i], "ChannelLayout", a.ChannelLayout);
                a.SampleRate = XmlStore.Int(al[i], "SampleRate", a.SampleRate);
                a.BitRate = XmlStore.Long(al[i], "BitRate", a.BitRate);
                a.Language = XmlStore.Str(al[i], "Language", a.Language);
                a.Title = XmlStore.Str(al[i], "Title", a.Title);
                m.Audio.Add(a);
            }
            XmlElement su = XmlStore.Child(e, "SubtitleStreams");
            List<XmlElement> sl = XmlStore.Children(su, "SubtitleStream");
            for (int i = 0; i < sl.Count; i++)
            {
                var si = new SubtitleStreamInfo();
                si.Index = XmlStore.Int(sl[i], "Index", i);
                si.Codec = XmlStore.Str(sl[i], "Codec", si.Codec);
                si.Language = XmlStore.Str(sl[i], "Language", si.Language);
                si.Title = XmlStore.Str(sl[i], "Title", si.Title);
                si.IsDefault = XmlStore.Bool(sl[i], "IsDefault", si.IsDefault);
                m.Subtitles.Add(si);
            }
            return m;
        }

        private static void WriteAudioTracks(XmlElement parent, List<AudioTrackPlan> list)
        {
            XmlElement e = XmlStore.Elem(parent, "AudioTracks", null);
            if (list == null) return;
            for (int i = 0; i < list.Count; i++)
            {
                AudioTrackPlan a = list[i];
                XmlElement ae = XmlStore.Elem(e, "AudioTrack", null);
                XmlStore.Elem(ae, "IsExternal", a.IsExternal ? "true" : "false");
                XmlStore.Elem(ae, "SourceIndex", a.SourceIndex.ToString(CultureInfo.InvariantCulture));
                XmlStore.Elem(ae, "ExternalPath", a.ExternalPath);
                XmlStore.Elem(ae, "DisplayName", a.DisplayName);
                XmlStore.Elem(ae, "SourceCodec", a.SourceCodec);
                XmlStore.Elem(ae, "SourceBitRate", a.SourceBitRate.ToString(CultureInfo.InvariantCulture));
                XmlStore.Elem(ae, "Keep", a.Keep ? "true" : "false");
                XmlStore.Elem(ae, "Codec", a.Codec.ToString());
                XmlStore.Elem(ae, "BitrateKbps", a.BitrateKbps.ToString(CultureInfo.InvariantCulture));
                XmlStore.Elem(ae, "SourceSampleRate", a.SourceSampleRate.ToString(CultureInfo.InvariantCulture));
                XmlStore.Elem(ae, "SampleRateHz", a.SampleRateHz.ToString(CultureInfo.InvariantCulture));
                XmlStore.Elem(ae, "Channels", a.Channels.ToString(CultureInfo.InvariantCulture));
                XmlStore.Elem(ae, "OffsetSeconds", XmlStore.Num(a.OffsetSeconds));
                XmlStore.Elem(ae, "Note", a.Note);
            }
        }

        private static List<AudioTrackPlan> ReadAudioTracks(XmlElement parent)
        {
            var list = new List<AudioTrackPlan>();
            XmlElement e = XmlStore.Child(parent, "AudioTracks");
            List<XmlElement> al = XmlStore.Children(e, "AudioTrack");
            for (int i = 0; i < al.Count; i++)
            {
                var a = new AudioTrackPlan();
                a.IsExternal = XmlStore.Bool(al[i], "IsExternal", a.IsExternal);
                a.SourceIndex = XmlStore.Int(al[i], "SourceIndex", a.SourceIndex);
                a.ExternalPath = XmlStore.Str(al[i], "ExternalPath", a.ExternalPath);
                a.DisplayName = XmlStore.Str(al[i], "DisplayName", a.DisplayName);
                a.SourceCodec = XmlStore.Str(al[i], "SourceCodec", a.SourceCodec);
                a.SourceBitRate = XmlStore.Long(al[i], "SourceBitRate", a.SourceBitRate);
                a.Keep = XmlStore.Bool(al[i], "Keep", a.Keep);
                a.Codec = XmlStore.EnumVal<AudioCodecKind>(al[i], "Codec", a.Codec);
                a.BitrateKbps = XmlStore.Int(al[i], "BitrateKbps", a.BitrateKbps);
                a.SourceSampleRate = XmlStore.Int(al[i], "SourceSampleRate", a.SourceSampleRate);
                a.SampleRateHz = XmlStore.Int(al[i], "SampleRateHz", a.SampleRateHz);
                a.Channels = XmlStore.Int(al[i], "Channels", a.Channels);
                a.OffsetSeconds = XmlStore.Dbl(al[i], "OffsetSeconds", a.OffsetSeconds);
                a.Note = XmlStore.Str(al[i], "Note", a.Note);
                list.Add(a);
            }
            return list;
        }

        private static void WriteSoft(XmlElement parent, List<SubtitleTrackPlan> list)
        {
            XmlElement e = XmlStore.Elem(parent, "SoftSubtitles", null);
            if (list == null) return;
            for (int i = 0; i < list.Count; i++)
            {
                SubtitleTrackPlan sp = list[i];
                XmlElement se = XmlStore.Elem(e, "SubtitleTrack", null);
                XmlStore.Elem(se, "IsExternal", sp.IsExternal ? "true" : "false");
                XmlStore.Elem(se, "SourceIndex", sp.SourceIndex.ToString(CultureInfo.InvariantCulture));
                XmlStore.Elem(se, "ExternalPath", sp.ExternalPath);
                XmlStore.Elem(se, "DisplayName", sp.DisplayName);
                XmlStore.Elem(se, "SourceCodec", sp.SourceCodec);
                XmlStore.Elem(se, "Keep", sp.Keep ? "true" : "false");
                XmlStore.Elem(se, "OffsetSeconds", XmlStore.Num(sp.OffsetSeconds));
                XmlStore.Elem(se, "Note", sp.Note);
                XmlStore.Elem(se, "DefaultFlag", sp.DefaultFlag ? "true" : "false");
                XmlStore.Elem(se, "ForcedFlag", sp.ForcedFlag ? "true" : "false");
                XmlStore.Elem(se, "TrackName", sp.TrackName);
                XmlStore.Elem(se, "Language", sp.Language);
            }
        }

        private static List<SubtitleTrackPlan> ReadSoft(XmlElement parent)
        {
            var list = new List<SubtitleTrackPlan>();
            XmlElement e = XmlStore.Child(parent, "SoftSubtitles");
            List<XmlElement> sl = XmlStore.Children(e, "SubtitleTrack");
            for (int i = 0; i < sl.Count; i++)
            {
                var sp = new SubtitleTrackPlan();
                sp.IsExternal = XmlStore.Bool(sl[i], "IsExternal", sp.IsExternal);
                sp.SourceIndex = XmlStore.Int(sl[i], "SourceIndex", sp.SourceIndex);
                sp.ExternalPath = XmlStore.Str(sl[i], "ExternalPath", sp.ExternalPath);
                sp.DisplayName = XmlStore.Str(sl[i], "DisplayName", sp.DisplayName);
                sp.SourceCodec = XmlStore.Str(sl[i], "SourceCodec", sp.SourceCodec);
                sp.Keep = XmlStore.Bool(sl[i], "Keep", sp.Keep);
                sp.OffsetSeconds = XmlStore.Dbl(sl[i], "OffsetSeconds", sp.OffsetSeconds);
                sp.Note = XmlStore.Str(sl[i], "Note", sp.Note);
                sp.DefaultFlag = XmlStore.Bool(sl[i], "DefaultFlag", sp.DefaultFlag);
                sp.ForcedFlag = XmlStore.Bool(sl[i], "ForcedFlag", sp.ForcedFlag);
                sp.TrackName = XmlStore.Str(sl[i], "TrackName", sp.TrackName);
                sp.Language = XmlStore.Str(sl[i], "Language", sp.Language);
                list.Add(sp);
            }
            return list;
        }
    }

    /// <summary>队列 XML：手工保存到 queue.xml、手工读取；读取时校验并归一状态标记位。</summary>
    internal static class QueueXml
    {
        public static void Save(string path, List<QueueSnapshotItem> items, string version)
        {
            XmlDocument doc = XmlStore.NewDoc("EncodeQueue");
            XmlElement root = doc.DocumentElement;
            XmlStore.Elem(root, "Version", version);
            XmlStore.Elem(root, "SavedAt", DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture));
            XmlElement listNode = XmlStore.Elem(root, "Items", null);
            for (int i = 0; i < items.Count; i++)
            {
                QueueSnapshotItem it = items[i];
                if (it == null || it.Task == null) continue;
                XmlElement ie = XmlStore.Elem(listNode, "Item", null);
                XmlStore.Elem(ie, "State", it.State.ToString());
                XmlStore.Elem(ie, "Progress", it.Progress.ToString(CultureInfo.InvariantCulture));
                XmlStore.Elem(ie, "DoneSuffix", it.DoneSuffix ?? "");
                TaskXml.Write(ie, it.Task);
            }
            XmlStore.SaveAtomic(doc, path);
        }

        public static List<QueueSnapshotItem> Load(string path, out int badCount)
        {
            var list = new List<QueueSnapshotItem>();
            badCount = 0;
            XmlDocument doc = XmlStore.LoadDoc(path);
            XmlElement root = doc.DocumentElement;
            if (root == null || root.Name != "EncodeQueue") { badCount = 1; return list; }
            XmlElement items = XmlStore.Child(root, "Items");
            List<XmlElement> ies = XmlStore.Children(items, "Item");
            for (int i = 0; i < ies.Count; i++)
            {
                try
                {
                    var it = new QueueSnapshotItem();
                    it.State = XmlStore.EnumVal<QueueItemState>(ies[i], "State", QueueItemState.NotStarted);
                    // 读取时不可能仍在编码：归一为未开始，下次点开始即可继续
                    if (it.State == QueueItemState.Encoding) it.State = QueueItemState.NotStarted;
                    it.Progress = XmlStore.Int(ies[i], "Progress", 0);
                    it.DoneSuffix = XmlStore.Str(ies[i], "DoneSuffix", "");
                    it.Task = TaskXml.Read(ies[i]);
                    if (it.Task == null || string.IsNullOrEmpty(it.Task.SourcePath)
                        || it.Task.SourceInfo == null || !it.Task.SourceInfo.Probed
                        || !File.Exists(it.Task.SourcePath)) { badCount++; continue; }
                    list.Add(it);
                }
                catch { badCount++; }
            }
            return list;
        }
    }


    // ======================= 同目录字幕自动匹配（v2.2） =======================

    internal static class SubtitleMatcher
    {
        /// <summary>「高度相似」阈值：字幕名去掉源名主体后剩余字符数上限。</summary>
        public const int MaxExtraChars = 12;

        private class Candidate
        {
            public string Path = "";
            public int Extra;
        }

        public static bool IsBurnSubtitleExt(string ext)
        {
            if (string.IsNullOrEmpty(ext)) return false;
            string e = ext.ToLowerInvariant();
            for (int i = 0; i < AppConfig.SubtitleBurnExt.Length; i++)
                if (AppConfig.SubtitleBurnExt[i] == e) return true;
            return false;
        }

        /// <summary>软字幕计划用的源编码名（由扩展名推断）。</summary>
        public static string SubtitleCodecFromExt(string ext)
        {
            string e = (ext ?? "").ToLowerInvariant();
            if (e == ".ass") return "ass";
            if (e == ".ssa") return "ssa";
            if (e == ".vtt") return "webvtt";
            if (e == ".smi" || e == ".sami") return "sami";
            if (e == ".mpl2") return "mpl2";
            if (e == ".jss") return "jacosub";
            if (e == ".pjs") return "pjs";
            if (e == ".stl") return "stl";
            if (e == ".sub") return "microdvd";
            if (e == ".mks") return "mks";
            return "subrip";
        }

        /// <summary>
        /// .sub 有文本（MicroDVD/SubViewer）与位图（VobSub）两种；位图不能烧录，
        /// 这里读文件头判定：含 NUL 或可打印字符占比过低即视为位图并排除。
        /// </summary>
        public static bool IsTextSubtitleFile(string path)
        {
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    byte[] buf = new byte[4096];
                    int n = fs.Read(buf, 0, buf.Length);
                    if (n == 0) return false;
                    int printable = 0;
                    for (int i = 0; i < n; i++)
                    {
                        byte b = buf[i];
                        if (b == 0) return false;
                        if (b >= 32 || b == 10 || b == 13 || b == 9) printable++;
                    }
                    return printable * 10 >= n * 8;
                }
            }
            catch { return false; }
        }

        /// <summary>
        /// 同目录字幕候选（不递归）。规则：字幕文件名包含源名主体，
        /// 去掉主体后的剩余字符数 ≤ MaxExtraChars，且剩余部分不含其它视频文件名主体。
        /// 排序：剩余字符数升序、文件名字典序（完全一致 → 前缀标签 → 相似度依次靠前）。
        /// </summary>
        public static List<string> FindSubtitleCandidates(string videoPath)
        {
            var result = new List<string>();
            if (string.IsNullOrEmpty(videoPath)) return result;
            string dir = "";
            string stem = "";
            try
            {
                dir = Path.GetDirectoryName(videoPath);
                stem = Path.GetFileNameWithoutExtension(videoPath);
            }
            catch { return result; }
            if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(stem) || !Directory.Exists(dir)) return result;
            string stemLower = stem.ToLowerInvariant();
            string[] files;
            try { files = Directory.GetFiles(dir, "*.*", SearchOption.TopDirectoryOnly); }
            catch { return result; }

            // 同目录其它视频的主体名，用于防止把邻居视频的字幕吸进来
            var others = new List<string>();
            for (int i = 0; i < files.Length; i++)
            {
                if (!AppConfig.IsVideoExt(files[i])) continue;
                string os = "";
                try { os = Path.GetFileNameWithoutExtension(files[i]).ToLowerInvariant(); } catch { }
                if (os.Length >= 2 && os != stemLower) others.Add(os);
            }

            var list = new List<Candidate>();
            for (int i = 0; i < files.Length; i++)
            {
                string f = files[i];
                if (!IsBurnSubtitleExt(Path.GetExtension(f))) continue;
                string name = "";
                try { name = Path.GetFileNameWithoutExtension(f); } catch { }
                if (string.IsNullOrEmpty(name)) continue;
                string nameLower = name.ToLowerInvariant();
                int at = nameLower.IndexOf(stemLower, StringComparison.Ordinal);
                if (at < 0) continue;
                string extra = nameLower.Remove(at, stemLower.Length);
                if (extra.Length > MaxExtraChars) continue;
                bool clash = false;
                for (int k = 0; k < others.Count; k++)
                    if (extra.IndexOf(others[k], StringComparison.Ordinal) >= 0) { clash = true; break; }
                if (clash) continue;
                // VobSub 位图 .sub 不能烧录，也不适合单文件软封装
                if (string.Equals(Path.GetExtension(f), ".sub", StringComparison.OrdinalIgnoreCase)
                    && !IsTextSubtitleFile(f)) continue;
                // .mks 若只含位图字幕（PGS/DVD/DVB/XSUB）不能烧录也不适合软封装：直接排除
                if (EncodePlanner.IsMksSubtitlePath(f))
                {
                    string mc = EncodePlanner.ProbeFirstSubtitleCodec(f);
                    if (mc.Length > 0 && !EncodePlanner.IsTextSubtitleCodec(mc)) continue;
                }
                var c = new Candidate();
                c.Path = f;
                c.Extra = extra.Length;
                list.Add(c);
            }
            list.Sort(delegate(Candidate a, Candidate b)
            {
                if (a.Extra != b.Extra) return a.Extra.CompareTo(b.Extra);
                return string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
            });
            for (int i = 0; i < list.Count; i++) result.Add(list[i].Path);
            return result;
        }

        /// <summary>
        /// 自动挂载同目录字幕：唯一候选 → 外部烧录；多候选或 copy 模式 → 全部加入 MKV 软字幕
        /// （NormalizeTask 会因软字幕自动切 MKV 并锁定）。返回挂载的候选数。
        /// </summary>
        public static int AutoAttachSubtitles(EncodeTask t)
        {
            if (t == null || t.Settings == null) return 0;
            List<string> cand = FindSubtitleCandidates(t.SourcePath);
            if (cand.Count == 0) return 0;
            bool copy = t.Settings.VideoCodec == VideoCodecKind.Copy;
            if (cand.Count == 1 && !copy)
            {
                t.Settings.DefaultSubtitleMode = SubtitleMode.Burn;
                t.BurnSourceKind = SubKind.External;
                t.BurnExternalPath = cand[0];
            }
            else
            {
                t.Settings.DefaultSubtitleMode = SubtitleMode.Soft;
                for (int i = 0; i < cand.Count; i++)
                {
                    var sp = new SubtitleTrackPlan();
                    sp.IsExternal = true;
                    sp.ExternalPath = cand[i];
                    sp.SourceCodec = SubtitleCodecFromExt(Path.GetExtension(cand[i]));
                    sp.DisplayName = "外部：" + Path.GetFileName(cand[i]);
                    sp.Keep = true;
                    sp.OffsetSeconds = 0;
                    t.SoftSubtitles.Add(sp);
                }
            }
            EncodePlanner.NormalizeTask(t);
            return cand.Count;
        }
    }

}
