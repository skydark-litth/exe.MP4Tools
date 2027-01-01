using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace FixVideoTimeLine
{
    /// <summary>一个截取区间（源时间轴，秒）。</summary>
    internal class TrimRange
    {
        public double StartSeconds;
        public double EndSeconds;

        public double Duration
        {
            get
            {
                double d = EndSeconds - StartSeconds;
                return d < 0 ? 0 : d;
            }
        }

        public TrimRange Clone()
        {
            var r = new TrimRange();
            r.StartSeconds = StartSeconds;
            r.EndSeconds = EndSeconds;
            return r;
        }
    }

    /// <summary>截取窗口交给「视频重编码」窗口的区间请求。</summary>
    internal class TrimRequest
    {
        public string SourcePath = "";
        public double StartSeconds;
        public double EndSeconds;
    }

    /// <summary>某时间点前后最近的关键帧（秒）；无对应关键帧时对应 Has* 为 false。</summary>
    internal class KeyframeInfo
    {
        public double Prev;
        public double Next;
        public bool HasPrev;
        public bool HasNext;
    }

    /// <summary>视频截取纯逻辑：时间解析/格式化、区间校验、关键帧解析与查找、无损复制参数、目标路径、队列去重键。</summary>
    internal static class TrimPlanner
    {
        /// <summary>最短截取区间（秒）。</summary>
        public const double MinDuration = 0.1;

        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        /// <summary>解析时间文本：HH:MM:SS[.mmm]、MM:SS[.mmm]、SS[.mmm]；全角冒号按半角处理；负数/非法返回 false。</summary>
        public static bool TryParseTime(string text, out double seconds)
        {
            seconds = 0;
            if (string.IsNullOrEmpty(text)) return false;
            string s = text.Trim();
            if (s.Length == 0) return false;
            s = s.Replace('：', ':');
            string[] parts = s.Split(':');
            if (parts.Length > 3) return false;
            double total = 0;
            for (int i = 0; i < parts.Length; i++)
            {
                string p = parts[i].Trim();
                if (p.Length == 0) return false;
                bool last = i == parts.Length - 1;
                if (!last)
                {
                    int iv;
                    if (!int.TryParse(p, NumberStyles.None, Inv, out iv)) return false;
                    if (iv >= 60) return false;
                    total = total * 60 + iv;
                }
                else
                {
                    double v;
                    if (!double.TryParse(p, NumberStyles.AllowDecimalPoint, Inv, out v)) return false;
                    if (double.IsNaN(v) || double.IsInfinity(v) || v < 0) return false;
                    if (parts.Length > 1 && v >= 60) return false;
                    total = total * 60 + v;
                }
            }
            if (double.IsNaN(total) || double.IsInfinity(total) || total < 0) return false;
            seconds = total;
            return true;
        }

        private static long SecondsToMs(double sec)
        {
            if (double.IsNaN(sec) || double.IsInfinity(sec) || sec <= 0) return 0;
            double ms = Math.Round(sec * 1000.0, MidpointRounding.AwayFromZero);
            if (ms > 359999999.0) ms = 359999999.0;
            return (long)ms;
        }

        /// <summary>格式化为 HH:MM:SS 或 HH:MM:SS.mmm（毫秒为 0 时省略小数）。</summary>
        public static string FormatTime(double seconds)
        {
            long ms = SecondsToMs(seconds);
            long h = ms / 3600000;
            long m = (ms % 3600000) / 60000;
            long s = (ms % 60000) / 1000;
            long r = ms % 1000;
            string b = h.ToString("00", Inv) + ":" + m.ToString("00", Inv) + ":" + s.ToString("00", Inv);
            if (r > 0) b += "." + r.ToString("000", Inv);
            return b;
        }

        /// <summary>文件名用时间标签：HH_MM_SS 或 HH_MM_SS_mmm（时间内部用下划线，减号只留给「开始-结束」分隔）。</summary>
        public static string FormatTimeTag(double seconds)
        {
            long ms = SecondsToMs(seconds);
            long h = ms / 3600000;
            long m = (ms % 3600000) / 60000;
            long s = (ms % 60000) / 1000;
            long r = ms % 1000;
            string b = h.ToString("00", Inv) + "_" + m.ToString("00", Inv) + "_" + s.ToString("00", Inv);
            if (r > 0) b += "_" + r.ToString("000", Inv);
            return b;
        }

        /// <summary>传给 ffmpeg 的秒数字符串（最多 6 位小数，去掉多余 0）。</summary>
        public static string SecondsArg(double seconds)
        {
            if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0) seconds = 0;
            return seconds.ToString("0.######", Inv);
        }

        /// <summary>按秒数相对移动预览位置（前为负、后为正）：钳制到 [0, 总时长] 并保留 3 位小数。</summary>
        public static double SeekTime(double current, double deltaSeconds, double duration)
        {
            double t = current + deltaSeconds;
            if (double.IsNaN(t) || double.IsInfinity(t)) t = 0;
            if (t < 0) t = 0;
            if (duration > 0 && t > duration) t = duration;
            return Math.Round(t, 3);
        }

        /// <summary>开始 + 时长 → 结束时间（时长非正时返回开始时间）。</summary>
        public static double EndFromStartDuration(double start, double duration)
        {
            if (duration <= 0) return start;
            return start + duration;
        }

        /// <summary>开始/结束 → 时长（结束不晚于开始时返回 0）。</summary>
        public static double DurationFromStartEnd(double start, double end)
        {
            double d = end - start;
            return d > 0 ? d : 0;
        }

        /// <summary>校验区间：开始非负且小于总时长、结束晚于开始且不超总时长（容差 0.05s）、时长不小于 MinDuration。</summary>
        public static bool ValidateRange(double start, double end, double total, out string error)
        {
            error = "";
            if (double.IsNaN(start) || double.IsNaN(end) || double.IsInfinity(start) || double.IsInfinity(end))
            {
                error = "时间无效";
                return false;
            }
            if (start < 0)
            {
                error = "开始时间不能为负";
                return false;
            }
            if (total > 0 && start >= total)
            {
                error = "开始时间超出视频时长（" + FormatTime(total) + "）";
                return false;
            }
            if (end <= start)
            {
                error = "结束时间必须大于开始时间";
                return false;
            }
            if (total > 0 && end > total + 0.05)
            {
                error = "结束时间超出视频时长（" + FormatTime(total) + "）";
                return false;
            }
            if (end - start < MinDuration - 1e-9)
            {
                error = "区间过短（至少 0.1 秒）";
                return false;
            }
            return true;
        }

        /// <summary>解析 ffprobe -of csv=p=0 输出的关键帧时间（每行一个时间，可能带尾随逗号）；排序去重。</summary>
        public static List<double> ParseKeyframes(string text)
        {
            var raw = new List<double>();
            if (!string.IsNullOrEmpty(text))
            {
                string[] lines = text.Split(new string[] { "\r\n", "\n", "\r" }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < lines.Length; i++)
                {
                    string ln = lines[i].Trim().TrimEnd(',');
                    if (ln.Length == 0) continue;
                    double v;
                    if (!double.TryParse(ln, NumberStyles.Float, Inv, out v)) continue;
                    if (double.IsNaN(v) || double.IsInfinity(v) || v < -0.0005) continue;
                    raw.Add(v < 0 ? 0 : v);
                }
            }
            raw.Sort();
            var list = new List<double>();
            for (int i = 0; i < raw.Count; i++)
            {
                if (list.Count == 0 || Math.Abs(raw[i] - list[list.Count - 1]) > 0.0001) list.Add(raw[i]);
            }
            return list;
        }

        /// <summary>查找时间点前后最近的关键帧：Prev = 不大于 t 的最后一个关键帧，Next = 不小于 t 的第一个关键帧。</summary>
        public static KeyframeInfo FindNearestKeyframes(List<double> keys, double t)
        {
            var info = new KeyframeInfo();
            if (keys == null || keys.Count == 0) return info;
            for (int i = 0; i < keys.Count; i++)
            {
                double k = keys[i];
                if (k <= t + 0.0005)
                {
                    info.Prev = k;
                    info.HasPrev = true;
                }
            }
            for (int i = 0; i < keys.Count; i++)
            {
                double k = keys[i];
                if (k >= t - 0.0005)
                {
                    info.Next = k;
                    info.HasNext = true;
                    break;
                }
            }
            return info;
        }

        /// <summary>
        /// 无损复制截取参数：-ss 放在第一个 -i 之前（输入定位），-t 放在输出选项位（只限制输出时长，不误限外部输入）。
        /// </summary>
        public static List<string> BuildCopyArgs(string src, string outPath, double start, double end)
        {
            var a = new List<string>();
            a.Add("-hide_banner");
            a.Add("-nostdin");
            a.Add("-y");
            a.Add("-ss");
            a.Add(SecondsArg(start));
            a.Add("-i");
            a.Add(src);
            a.Add("-t");
            a.Add(SecondsArg(DurationFromStartEnd(start, end)));
            a.Add("-map");
            a.Add("0");
            a.Add("-c");
            a.Add("copy");
            a.Add("-map_metadata");
            a.Add("0");
            a.Add("-map_chapters");
            a.Add("-1");
            a.Add(outPath);
            return a;
        }

        /// <summary>默认目标路径：&lt;源目录&gt;\trimmed\&lt;原名&gt;_&lt;开始tag&gt;-&lt;结束tag&gt;&lt;ext&gt;。</summary>
        public static string DefaultTargetPath(string src, double start, double end, string ext)
        {
            string dir = "";
            string stem = "";
            string srcExt = "";
            try
            {
                dir = Path.GetDirectoryName(src);
                stem = Path.GetFileNameWithoutExtension(src);
                srcExt = Path.GetExtension(src);
            }
            catch { }
            if (string.IsNullOrEmpty(dir)) dir = ".";
            if (string.IsNullOrEmpty(ext)) ext = srcExt;
            if (string.IsNullOrEmpty(ext)) ext = ".mp4";
            string name = (stem ?? "") + "_" + FormatTimeTag(start) + "-" + FormatTimeTag(end) + ext;
            try { return Path.Combine(Path.Combine(dir, AppConfig.TrimOutSubDir), name); }
            catch { return name; }
        }

        /// <summary>目标路径冲突避让：已被占用或已存在时依次追加 _1/_2…（不覆盖已有文件）。</summary>
        public static string ResolveTarget(string desired, HashSet<string> reserved)
        {
            if (string.IsNullOrEmpty(desired)) return "";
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
                cand = Path.Combine(dir ?? "", stem + "_" + i.ToString(Inv) + ext);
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

        /// <summary>
        /// 队列去重键：无截取时等同 EncodePlanner.SourceKey（保持原行为）；
        /// 有截取时追加 |开始|时长，同一源文件不同区间可分别入队。
        /// </summary>
        public static string QueueKey(EncodeTask t)
        {
            if (t == null) return "";
            string k = EncodePlanner.SourceKey(t.SourcePath);
            if (t.HasTrim)
            {
                k += "|" + t.TrimStartSeconds.ToString("0.###", Inv)
                    + "|" + t.TrimDurationSeconds.ToString("0.###", Inv);
            }
            if (t.HasCrop)
            {
                k += "|crop|" + t.CropX.ToString(Inv) + "," + t.CropY.ToString(Inv)
                    + "," + t.CropW.ToString(Inv) + "," + t.CropH.ToString(Inv);
            }
            return k;
        }
    }
}
