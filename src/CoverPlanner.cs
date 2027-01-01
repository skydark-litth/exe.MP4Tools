using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace FixVideoTimeLine
{
    /// <summary>封面来源：不使用 / 图片文件 / 视频中的某一帧（v2.6）。</summary>
    internal enum CoverMode { None = 0, Image = 1, Frame = 2 }

    /// <summary>封面任务级参数（随任务保存，不写入配置组；批量模板随批套用）。</summary>
    internal class CoverSpec
    {
        public CoverMode Mode = CoverMode.None;
        public string ImagePath = "";
        public double FrameSeconds = 0;

        public CoverSpec Clone()
        {
            var c = new CoverSpec();
            c.Mode = Mode;
            c.ImagePath = ImagePath;
            c.FrameSeconds = FrameSeconds;
            return c;
        }

        public void Sanitize()
        {
            if (Mode != CoverMode.None && Mode != CoverMode.Image && Mode != CoverMode.Frame) Mode = CoverMode.None;
            if (ImagePath == null) ImagePath = "";
            if (double.IsNaN(FrameSeconds) || double.IsInfinity(FrameSeconds) || FrameSeconds < 0) FrameSeconds = 0;
            if (FrameSeconds > 86400) FrameSeconds = 86400;
        }
    }

    /// <summary>封面计划：成片输出分辨率、归一化命令、容器侧映射参数（v2.6）。</summary>
    internal static class CoverPlanner
    {
        /// <summary>可识别的封面图片扩展名（小写，含点）。</summary>
        public static readonly string[] ImageExt = new string[] { ".jpg", ".jpeg", ".png", ".bmp" };

        public const string ImageFilter = "图片文件 (*.jpg;*.jpeg;*.png;*.bmp)|*.jpg;*.jpeg;*.png;*.bmp|JPEG 图片 (*.jpg;*.jpeg)|*.jpg;*.jpeg|PNG 图片 (*.png)|*.png|BMP 图片 (*.bmp)|*.bmp";

        /// <summary>JPEG 封面的编码质量（-q:v，1 最高；2 接近视觉无损）。</summary>
        public const string JpegQuality = "2";

        /// <summary>嵌入输出中的封面文件名（MKV 附件用）。</summary>
        public const string AttachmentNameJpg = "cover.jpg";
        public const string AttachmentNamePng = "cover.png";

        public static bool IsSupportedImage(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string ext = "";
            try { ext = Path.GetExtension(path).ToLowerInvariant(); } catch { }
            for (int i = 0; i < ImageExt.Length; i++) if (ImageExt[i] == ext) return true;
            return false;
        }

        /// <summary>封面校验：返回空串表示可用；否则返回原因（供界面提示与开始前拦截）。</summary>
        public static string Validate(EncodeTask task)
        {
            if (task == null || task.Cover == null || task.Cover.Mode == CoverMode.None) return "";
            if (task.Cover.Mode == CoverMode.Image)
            {
                if (string.IsNullOrEmpty(task.Cover.ImagePath)) return "未选择封面图片文件";
                if (!IsSupportedImage(task.Cover.ImagePath)) return "封面图片仅支持 jpg / jpeg / png / bmp";
                if (!File.Exists(task.Cover.ImagePath)) return "封面图片文件不存在：" + task.Cover.ImagePath;
                return "";
            }
            if (task.Cover.Mode == CoverMode.Frame)
            {
                if (task.SourceInfo == null || !task.SourceInfo.Probed) return "缺少源文件媒体信息，无法从视频取帧";
                if (string.IsNullOrEmpty(task.SourcePath) || !File.Exists(task.SourcePath)) return "源视频文件不存在";
                return "";
            }
            return "";
        }

        /// <summary>封面最终编码格式：JPEG（jpg 来源 / 视频取帧）或 PNG（png / bmp 来源，无损）。</summary>
        public static bool CoverIsPng(EncodeTask task)
        {
            if (task == null || task.Cover == null) return false;
            if (task.Cover.Mode == CoverMode.Frame) return false;
            string ext = "";
            try { ext = Path.GetExtension(task.Cover.ImagePath ?? "").ToLowerInvariant(); } catch { }
            return ext == ".png" || ext == ".bmp";
        }

        public static string AttachmentName(EncodeTask task)
        {
            return CoverIsPng(task) ? AttachmentNamePng : AttachmentNameJpg;
        }

        public static string AttachmentMime(EncodeTask task)
        {
            return CoverIsPng(task) ? "image/png" : "image/jpeg";
        }

        public static string ModeLabel(CoverMode m)
        {
            if (m == CoverMode.Image) return "图片文件";
            if (m == CoverMode.Frame) return "视频取帧";
            return "不使用";
        }

        /// <summary>
        /// 成片输出分辨率（封面强制转换的目标宽高）：与成片画面完全一致。
        /// 顺序：源宽高 → 旋转 90°/270° 交换 → 裁切任务取裁切尺寸 → 否则按缩放规则（原始/1080p/720p/480p/自定义）计算。
        /// 源尺寸未知返回 0×0（封面不缩放）。
        /// </summary>
        public static void ComputeOutputSize(EncodeTask task, out int w, out int h)
        {
            w = 0; h = 0;
            if (task == null) return;
            int srcW = task.SourceInfo != null ? task.SourceInfo.Width : 0;
            int srcH = task.SourceInfo != null ? task.SourceInfo.Height : 0;
            if (srcW <= 0 || srcH <= 0) return;
            RotationKind rot = task.Settings != null ? task.Settings.RotationMode : RotationKind.None;
            bool swap = EncodePlanner.RotationSwapsDimensions(rot);
            if (task.HasCrop)
            {
                // 成片滤镜链：裁切（源坐标）→ 旋转 → 不缩放，故先取裁切尺寸，再按旋转交换宽高
                w = Even(task.CropW);
                h = Even(task.CropH);
                if (swap) { int ctmp = w; w = h; h = ctmp; }
                return;
            }
            if (swap) { int tmp = srcW; srcW = srcH; srcH = tmp; }
            EncodeSettings st = task.Settings;
            string mode = st != null ? st.ResolutionMode : "original";
            if (string.IsNullOrEmpty(mode) || mode == "original") { w = srcW; h = srcH; return; }
            if (mode == "1080p" || mode == "720p" || mode == "480p")
            {
                int n = mode == "1080p" ? 1080 : (mode == "720p" ? 720 : 480);
                if (srcW >= srcH)
                {
                    h = Even(n);
                    w = Even((int)Math.Round(srcW * (double)n / srcH));
                }
                else
                {
                    w = Even(n);
                    h = Even((int)Math.Round(srcH * (double)n / srcW));
                }
                return;
            }
            int cw = st.CustomWidth;
            int ch = st.CustomHeight;
            if (cw <= 0 && ch <= 0) { w = srcW; h = srcH; return; }
            if (cw > 0 && ch <= 0)
            {
                w = Even(cw);
                h = Even((int)Math.Round(w * (double)srcH / srcW));
                return;
            }
            if (cw <= 0 && ch > 0)
            {
                h = Even(ch);
                w = Even((int)Math.Round(h * (double)srcW / srcH));
                return;
            }
            w = Even(cw);
            h = Even(ch);
        }

        private static int Even(int v)
        {
            if (v < 2) return 2;
            if (v > 16384) v = 16384;
            if ((v & 1) != 0) v++;
            if (v > 16384) v = 16384;
            return v;
        }

        /// <summary>取帧时间（源时间轴，秒）：超出时长钳制到末帧（留 0.1s 余量）。</summary>
        public static double EffectiveFrameSeconds(EncodeTask task)
        {
            double t = task != null && task.Cover != null ? task.Cover.FrameSeconds : 0;
            if (t < 0) t = 0;
            double dur = task != null && task.SourceInfo != null ? task.SourceInfo.DurationSeconds : 0;
            if (dur > 0)
            {
                double maxT = dur - 0.1;
                if (maxT < 0) maxT = 0;
                if (t > maxT) t = maxT;
            }
            return t;
        }

        /// <summary>
        /// 构造封面归一化命令（把图片文件或源视频某一帧转为目标分辨率与格式的封面文件）。
        /// 取帧应用当前旋转与裁切（与成片画面一致），不烧录字幕、不缩放之外的滤镜。
        /// 图片模式：单帧输入，按目标宽高直接拉伸（不保持宽高比）。
        /// </summary>
        public static List<string> BuildNormalizeArgs(EncodeTask task, string outPath)
        {
            var args = new List<string>();
            if (task == null || task.Cover == null || outPath == null) return args;
            args.Add("-hide_banner");
            args.Add("-nostdin");
            args.Add("-loglevel"); args.Add("error");
            args.Add("-y");
            bool png = CoverIsPng(task);
            if (task.Cover.Mode == CoverMode.Image)
            {
                args.Add("-i"); args.Add(task.Cover.ImagePath);
                args.Add("-frames:v"); args.Add("1");
            }
            else
            {
                double t = EffectiveFrameSeconds(task);
                args.Add("-ss"); args.Add(TrimPlanner.SecondsArg(t));
                args.Add("-i"); args.Add(task.SourcePath);
                args.Add("-frames:v"); args.Add("1");
            }
            int w, h;
            ComputeOutputSize(task, out w, out h);
            var vf = new List<string>();
            if (task.Cover.Mode == CoverMode.Frame)
            {
                // 取帧与成片画面一致：先旋转，再裁切（裁切坐标为源像素，旋转后坐标系不变时仅对不旋转/180°成立；
                // 为与成片滤镜链保持一致，顺序与 BuildCommand 相同：裁切 → 旋转 → 翻转 → 缩放）
                if (task.HasCrop) vf.Add(CropPlanner.BuildCropFilter(task.CropX, task.CropY, task.CropW, task.CropH));
                string rot = EncodePlanner.RotationFilter(task.Settings != null ? task.Settings.RotationMode : RotationKind.None);
                if (rot != null) vf.Add(rot);
                if (task.Settings != null && task.Settings.FlipHorizontal) vf.Add("hflip");
                if (task.Settings != null && task.Settings.FlipVertical) vf.Add("vflip");
            }
            if (w > 0 && h > 0) vf.Add(string.Format(CultureInfo.InvariantCulture, "scale={0}:{1}", w, h));
            if (vf.Count > 0) { args.Add("-vf"); args.Add(string.Join(",", vf.ToArray())); }
            args.Add("-frames:v"); args.Add("1");
            if (png)
            {
                args.Add("-c:v"); args.Add("png");
                args.Add("-pix_fmt"); args.Add("rgba");
            }
            else
            {
                args.Add("-c:v"); args.Add("mjpeg");
                args.Add("-q:v"); args.Add(JpegQuality);
                args.Add("-pix_fmt"); args.Add("yuvj420p");
            }
            args.Add("-f"); args.Add("image2");
            args.Add("-update"); args.Add("1");
            args.Add(outPath);
            return args;
        }

        /// <summary>
        /// 封面归一化临时文件路径（位于 temp 目录，编码结束后清理）。
        /// 以源文件临时名 + 封面扩展名命名，同一任务重试（硬件降级）复用同一路径。
        /// </summary>
        public static string NormalizedPath(EncodeTask task)
        {
            string hash = Path.GetFileNameWithoutExtension(OutputPlanner.TempFileName(task.SourcePath));
            string ext = CoverIsPng(task) ? ".png" : ".jpg";
            return Path.Combine(AppConfig.TempRoot, hash + "_cover.tmp" + ext);
        }

        /// <summary>封面失败/清理：删除归一化临时文件（忽略错误）。</summary>
        public static void DeleteNormalized(string path)
        {
            try { if (!string.IsNullOrEmpty(path) && File.Exists(path)) File.Delete(path); } catch { }
        }

        /// <summary>封面摘要文字（队列悬停提示 / 日志用）。</summary>
        public static string Summary(EncodeTask task)
        {
            if (task == null || task.Cover == null || task.Cover.Mode == CoverMode.None) return "";
            int w, h;
            ComputeOutputSize(task, out w, out h);
            string fmt = CoverIsPng(task) ? "PNG（无损）" : "JPEG q=2";
            string size = (w > 0 && h > 0) ? (w.ToString(CultureInfo.InvariantCulture) + "×" + h.ToString(CultureInfo.InvariantCulture)) : "原始尺寸";
            if (task.Cover.Mode == CoverMode.Image)
            {
                string name = "";
                try { name = Path.GetFileName(task.Cover.ImagePath ?? ""); } catch { }
                return "封面：图片 " + name + " → " + size + " " + fmt;
            }
            return "封面：视频取帧 " + TrimPlanner.FormatTime(EffectiveFrameSeconds(task)) + " → " + size + " " + fmt;
        }
    }
}
