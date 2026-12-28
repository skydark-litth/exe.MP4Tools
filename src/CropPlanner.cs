using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;

namespace FixVideoTimeLine
{
    /// <summary>裁切交接请求（画面区域，源像素坐标）。</summary>
    internal class CropRequest
    {
        public string SourcePath = "";
        public int X;
        public int Y;
        public int W;
        public int H;

        public CropRequest Clone()
        {
            var c = new CropRequest();
            c.SourcePath = SourcePath;
            c.X = X; c.Y = Y; c.W = W; c.H = H;
            return c;
        }
    }

    /// <summary>视频裁切纯逻辑：坐标归一、比例内接、cropdetect 解析、crop 滤镜、目标路径、预览坐标映射。</summary>
    internal static class CropPlanner
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        /// <summary>偶数化（向下取整，最小 2）。H.264/H.265 yuv420p 只要求宽高为偶数，x/y 不要求。</summary>
        public static int MakeEven(int v)
        {
            if (v < 2) return 2;
            return v - (v % 2);
        }

        /// <summary>
        /// 归一裁切区域：宽高取偶并钳制到 [2, 源宽/源高]，x/y 钳制到 [0, 源宽-宽]/[0, 源高-高]。
        /// 源尺寸未知（≤0）时仅对宽高取偶、x/y 不小于 0。
        /// </summary>
        public static void NormalizeCrop(int srcW, int srcH, int x, int y, int w, int h,
            out int ox, out int oy, out int ow, out int oh)
        {
            ow = MakeEven(w);
            oh = MakeEven(h);
            if (srcW > 0 && ow > srcW) ow = MakeEven(srcW);
            if (srcH > 0 && oh > srcH) oh = MakeEven(srcH);
            if (ow < 2) ow = 2;
            if (oh < 2) oh = 2;
            ox = x < 0 ? 0 : x;
            oy = y < 0 ? 0 : y;
            if (srcW > 0 && ox + ow > srcW) ox = srcW - ow;
            if (srcH > 0 && oy + oh > srcH) oy = srcH - oh;
            if (ox < 0) ox = 0;
            if (oy < 0) oy = 0;
        }

        /// <summary>选区是否等于原始全画面（未实际裁切）。</summary>
        public static bool IsFullFrame(int srcW, int srcH, int x, int y, int w, int h)
        {
            return srcW > 0 && srcH > 0 && x <= 0 && y <= 0 && w >= srcW && h >= srcH;
        }

        /// <summary>比例下拉值（宽:高）；0 表示「原画幅」不锁定。</summary>
        public static double AspectOfIndex(int index)
        {
            if (index == 1) return 16.0 / 9.0;
            if (index == 2) return 9.0 / 16.0;
            if (index == 3) return 4.0 / 3.0;
            if (index == 4) return 3.0 / 4.0;
            if (index == 5) return 1.0;
            if (index == 6) return 21.0 / 9.0;
            return 0;
        }

        /// <summary>
        /// 以 (centerX, centerY) 为中心，取源画面内宽高比为 aspect 的最大内接矩形；
        /// 结果按 NormalizeCrop 取偶并钳制（偶数化会带来不足 2px 的比例误差，以偶数为准）。
        /// </summary>
        public static void FitAspect(int srcW, int srcH, double centerX, double centerY, double aspect,
            out int ox, out int oy, out int ow, out int oh)
        {
            ox = 0; oy = 0; ow = 0; oh = 0;
            if (srcW <= 0 || srcH <= 0 || aspect <= 0) return;
            double w = srcW, h = srcW / aspect;
            if (h > srcH) { h = srcH; w = srcH * aspect; }
            int iw = (int)Math.Round(w);
            int ih = (int)Math.Round(h);
            int x = (int)Math.Round(centerX - iw / 2.0);
            int y = (int)Math.Round(centerY - ih / 2.0);
            NormalizeCrop(srcW, srcH, x, y, iw, ih, out ox, out oy, out ow, out oh);
            // 若因偶数化/钳制缩小了区域，重新按中心归位
            if (ox + ow > srcW) ox = srcW - ow;
            if (oy + oh > srcH) oy = srcH - oh;
            if (ox < 0) ox = 0;
            if (oy < 0) oy = 0;
        }

        /// <summary>按当前比例约束，从「拖拽起始选区」和「当前鼠标源坐标」计算新选区（保持对角为锚点）。</summary>
        public static void ResizeWithAspect(int srcW, int srcH, double aspect,
            int startX, int startY, int startW, int startH,
            int corner, int mx, int my,
            out int ox, out int oy, out int ow, out int oh)
        {
            ox = startX; oy = startY; ow = startW; oh = startH;
            if (aspect <= 0 || srcW <= 0 || srcH <= 0) return;
            int ax = (corner & 1) != 0 ? startX : startX + startW; // 对角锚点 x
            int ay = (corner & 2) != 0 ? startY : startY + startH; // 对角锚点 y
            double dx = Math.Abs(mx - ax);
            double dy = Math.Abs(my - ay);
            double w = dx, h = dy;
            if (w / aspect > h) h = w / aspect;
            else w = h * aspect;
            int nw = (int)Math.Round(w);
            int nh = (int)Math.Round(h);
            int nx = (corner & 1) != 0 ? ax : ax - nw;
            int ny = (corner & 2) != 0 ? ay : ay - nh;
            NormalizeCrop(srcW, srcH, nx, ny, nw, nh, out ox, out oy, out ow, out oh);
        }

        /// <summary>
        /// 锁定比例下拖动单条边界：edge 1=上、2=右、3=下、4=左。
        /// 拖动边随鼠标移动，对边固定；另一维度以选区中线为锚对称伸缩，宽高按 aspect 等比并偶数化，
        /// 超出源画面时按边界上限反推另一维。结果经 NormalizeCrop 钳制。
        /// </summary>
        public static void ResizeEdgeWithAspect(int srcW, int srcH, double aspect,
            int startX, int startY, int startW, int startH, int edge, int mx, int my,
            out int ox, out int oy, out int ow, out int oh)
        {
            ox = startX; oy = startY; ow = startW; oh = startH;
            if (aspect <= 0 || srcW <= 0 || srcH <= 0) return;
            int left = startX, top = startY, right = startX + startW, bottom = startY + startH;
            int cx = left + startW / 2;
            int cy = top + startH / 2;
            int nw, nh, nx, ny;

            if (edge == 1 || edge == 3)
            {
                int h = edge == 1 ? (bottom - my) : (my - top);
                int maxH = edge == 1 ? bottom : (srcH - top);
                int maxW = 2 * Math.Min(cx, srcW - cx);
                if (h < 2) h = 2;
                if (maxW > 0 && (int)Math.Round(h * aspect) > maxW)
                {
                    int hLimit = MakeEven((int)Math.Round(MakeEven(maxW) / aspect));
                    if (h > hLimit) h = hLimit;
                }
                if (h > maxH) h = maxH;
                nh = MakeEven(h);
                if (nh < 2) nh = 2;
                nw = MakeEven((int)Math.Round(nh * aspect));
                if (nw < 2) nw = 2;
                if (maxW > 0 && nw > maxW)
                {
                    nw = MakeEven(maxW);
                    nh = MakeEven((int)Math.Round(nw / aspect));
                    if (nh < 2) nh = 2;
                }
                nx = (int)Math.Round(cx - nw / 2.0);
                ny = edge == 1 ? bottom - nh : top;
            }
            else
            {
                int w = edge == 4 ? (right - mx) : (mx - left);
                int maxW = edge == 4 ? right : (srcW - left);
                int maxH = 2 * Math.Min(cy, srcH - cy);
                if (w < 2) w = 2;
                if (maxH > 0 && (int)Math.Round(w / aspect) > maxH)
                {
                    int wLimit = MakeEven((int)Math.Round(MakeEven(maxH) * aspect));
                    if (w > wLimit) w = wLimit;
                }
                if (w > maxW) w = maxW;
                nw = MakeEven(w);
                if (nw < 2) nw = 2;
                nh = MakeEven((int)Math.Round(nw / aspect));
                if (nh < 2) nh = 2;
                if (maxH > 0 && nh > maxH)
                {
                    nh = MakeEven(maxH);
                    nw = MakeEven((int)Math.Round(nh * aspect));
                    if (nw < 2) nw = 2;
                }
                ny = (int)Math.Round(cy - nh / 2.0);
                nx = edge == 4 ? right - nw : left;
            }
            NormalizeCrop(srcW, srcH, nx, ny, nw, nh, out ox, out oy, out ow, out oh);
        }

        /// <summary>
        /// 按锁定比例强制约束选区尺寸（用于数值输入与兜底）：byHeight=true 以高为基准算宽，
        /// 否则以宽为基准算高；偶数化后若超出源画面则按另一维反推，再钳制位置。
        /// </summary>
        public static void ConstrainAspect(int srcW, int srcH, double aspect,
            int x, int y, int w, int h, bool byHeight,
            out int ox, out int oy, out int ow, out int oh)
        {
            int nw, nh;
            if (aspect <= 0)
            {
                NormalizeCrop(srcW, srcH, x, y, w, h, out ox, out oy, out ow, out oh);
                return;
            }
            if (byHeight)
            {
                nh = MakeEven(h);
                nw = MakeEven((int)Math.Round(nh * aspect));
            }
            else
            {
                nw = MakeEven(w);
                nh = MakeEven((int)Math.Round(nw / aspect));
            }
            if (nw < 2) nw = 2;
            if (nh < 2) nh = 2;
            if (srcW > 0 && nw > srcW)
            {
                nw = MakeEven(srcW);
                nh = MakeEven((int)Math.Round(nw / aspect));
            }
            if (srcH > 0 && nh > srcH)
            {
                nh = MakeEven(srcH);
                nw = MakeEven((int)Math.Round(nh * aspect));
            }
            if (nw < 2) nw = 2;
            if (nh < 2) nh = 2;
            NormalizeCrop(srcW, srcH, x, y, nw, nh, out ox, out oy, out ow, out oh);
        }

        /// <summary>解析 ffmpeg cropdetect 输出中最后一条 crop=W:H:X:Y；无匹配返回 false。</summary>
        public static bool TryParseCropDetect(string text, out int w, out int h, out int x, out int y)
        {
            w = 0; h = 0; x = 0; y = 0;
            if (string.IsNullOrEmpty(text)) return false;
            string[] lines = text.Replace("\r", "").Split('\n');
            bool found = false;
            for (int i = 0; i < lines.Length; i++)
            {
                string ln = lines[i];
                int k = ln.IndexOf("crop=", StringComparison.OrdinalIgnoreCase);
                if (k < 0) continue;
                string rest = ln.Substring(k + 5).Trim();
                int comma1 = rest.IndexOf(':');
                if (comma1 <= 0) continue;
                int comma2 = rest.IndexOf(':', comma1 + 1);
                if (comma2 <= 0) continue;
                int comma3 = rest.IndexOf(':', comma2 + 1);
                if (comma3 < 0) continue;
                int pw, ph, px, py;
                if (!int.TryParse(rest.Substring(0, comma1).Trim(), NumberStyles.Integer, Inv, out pw)) continue;
                if (!int.TryParse(rest.Substring(comma1 + 1, comma2 - comma1 - 1).Trim(), NumberStyles.Integer, Inv, out ph)) continue;
                if (!int.TryParse(rest.Substring(comma2 + 1, comma3 - comma2 - 1).Trim(), NumberStyles.Integer, Inv, out px)) continue;
                if (!int.TryParse(rest.Substring(comma3 + 1).Trim(), NumberStyles.Integer, Inv, out py)) continue;
                w = pw; h = ph; x = px; y = py;
                found = true;
            }
            return found;
        }

        /// <summary>构造 ffmpeg crop 滤镜参数（源像素坐标）。</summary>
        public static string BuildCropFilter(int x, int y, int w, int h)
        {
            return "crop=" + w.ToString(Inv) + ":" + h.ToString(Inv) + ":"
                + x.ToString(Inv) + ":" + y.ToString(Inv);
        }

        /// <summary>默认目标路径：&lt;源目录&gt;\encoded\&lt;原名&gt;_crop_&lt;宽&gt;x&lt;高&gt;.&lt;容器扩展名&gt;。</summary>
        public static string DefaultTargetPath(string sourcePath, int w, int h, string ext)
        {
            string dir = "";
            string stem = "";
            try
            {
                dir = Path.GetDirectoryName(sourcePath ?? "") ?? "";
                stem = Path.GetFileNameWithoutExtension(sourcePath ?? "") ?? "";
            }
            catch { }
            if (string.IsNullOrEmpty(ext)) ext = ".mp4";
            if (ext[0] != '.') ext = "." + ext;
            string outDir = string.IsNullOrEmpty(dir) ? AppConfig.EncodeOutSubDir : Path.Combine(dir, AppConfig.EncodeOutSubDir);
            return Path.Combine(outDir, stem + "_crop_" + w.ToString(Inv) + "x" + h.ToString(Inv) + ext);
        }

        /// <summary>Zoom 显示时图片在控件内的矩形（letterbox）。</summary>
        public static Rectangle ImageDisplayRect(int imgW, int imgH, int boxW, int boxH)
        {
            if (imgW <= 0 || imgH <= 0 || boxW <= 0 || boxH <= 0) return Rectangle.Empty;
            double scale = Math.Min((double)boxW / imgW, (double)boxH / imgH);
            int w = Math.Max(1, (int)Math.Round(imgW * scale));
            int h = Math.Max(1, (int)Math.Round(imgH * scale));
            return new Rectangle((boxW - w) / 2, (boxH - h) / 2, w, h);
        }

        /// <summary>控件坐标 → 源像素坐标；越界钳制到 [0, 源尺寸]。</summary>
        public static void ControlToImage(int cx, int cy, Rectangle disp, int imgW, int imgH,
            out int ix, out int iy)
        {
            if (disp.Width <= 0 || disp.Height <= 0) { ix = 0; iy = 0; return; }
            double fx = (double)(cx - disp.X) / disp.Width * imgW;
            double fy = (double)(cy - disp.Y) / disp.Height * imgH;
            ix = (int)Math.Round(fx);
            iy = (int)Math.Round(fy);
            if (ix < 0) ix = 0; if (ix > imgW) ix = imgW;
            if (iy < 0) iy = 0; if (iy > imgH) iy = imgH;
        }

        /// <summary>源像素坐标 → 控件坐标。</summary>
        public static void ImageToControl(int ix, int iy, Rectangle disp, int imgW, int imgH,
            out int cx, out int cy)
        {
            if (imgW <= 0 || imgH <= 0) { cx = disp.X; cy = disp.Y; return; }
            cx = disp.X + (int)Math.Round((double)ix / imgW * disp.Width);
            cy = disp.Y + (int)Math.Round((double)iy / imgH * disp.Height);
        }
    }
}
