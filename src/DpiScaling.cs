using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace FixVideoTimeLine
{
    /// <summary>
    /// 纯代码窗体统一 DPI 缩放：以 96 DPI 为逻辑基准。
    /// 1) 窗体全部控件创建完成后按 DeviceDpi/96 一次性等比缩放控件与字体（.NET FW 4.8 在
    ///    AutoScaleMode=Dpi 下会把 AutoScaleDimensions 同步为当前 DPI，缩放因子恒为 1，故关闭自动缩放、显式 Scale）。
    /// 2) 缩放后若仍大于屏幕工作区，按“整体等比缩小（控件与字体一起）”适配到工作区，保证任意缩放比例
    ///    （100%~200% 及自定义）下窗体完整可见；不使用 AutoScroll —— 窗体开启 AutoScroll 后再缩小
    ///    客户区会让锚定 Bottom 的控件被 WinForms 摆到负坐标并撑高，工作区文字被顶出可视区。
    /// 3) 跨显示器 DPI 变化时按新旧比例重算。
    /// 自绘控件的内部像素常量统一用 S()/Sf() 按逻辑像素换算。
    /// </summary>
    internal static class DpiScaling
    {
        private sealed class FormState
        {
            public float Eff;          // 当前生效的总体缩放因子（相对 96 DPI 设计值）
            public int Dpi;            // 当前 DeviceDpi
            public Size DesignClient;  // 未缩放前的逻辑客户区
            public bool HasMin;
            public Size DesignMin;     // 未缩放的逻辑 MinimumSize
        }

        private static readonly Dictionary<Form, FormState> States = new Dictionary<Form, FormState>();

        public static void Apply(Form form)
        {
            if (form == null) return;
            form.AutoScaleMode = AutoScaleMode.None;
            form.AutoScroll = false;
            int dpi = form.DeviceDpi;
            if (dpi <= 0) dpi = 96;
            Size design = form.ClientSize;
            Size min = form.MinimumSize;
            float scale = dpi / 96f;
            float eff = FitScale(form, scale, design);
            ScaleForm(form, eff, eff / scale);

            var st = new FormState();
            st.Eff = eff;
            st.Dpi = dpi;
            st.DesignClient = design;
            st.HasMin = min != Size.Empty;
            st.DesignMin = min;
            ApplyMinimumSize(form, st);
            States[form] = st;
            // 高 DPI 下 WinForms 的 CenterScreen 仍按缩放前的窗口尺寸计算中心，窗口会向右下偏移（实测 125% 下偏移约 95px/57px）。
            // 改为 Manual + 窗口创建/显示后按实际尺寸显式居中，任何缩放比例都严格居中。
            if (form.StartPosition == FormStartPosition.CenterScreen)
            {
                form.StartPosition = FormStartPosition.Manual;
                if (form.IsHandleCreated) CenterOnScreen(form);
                else form.HandleCreated += delegate { CenterOnScreen(form); };
                form.Shown += delegate { CenterOnScreen(form); };
            }
            form.DpiChanged += delegate(object s, DpiChangedEventArgs e) { OnDpiChanged(form, e); };
            form.Disposed += delegate { States.Remove(form); };
        }

        /// <summary>
        /// 计算考虑工作区限制后的总体缩放因子：不超过 DeviceDpi/96，且缩放后窗口完整落在屏幕工作区内。
        /// </summary>
        private static float FitScale(Form form, float scale, Size designClient)
        {
            if (designClient.Width <= 0 || designClient.Height <= 0) return scale;
            Rectangle wa;
            try { wa = Screen.FromControl(form).WorkingArea; }
            catch { return scale; }
            if (wa.Width <= 0 || wa.Height <= 0) return scale;
            int chromeW = Math.Max(0, form.Width - form.ClientSize.Width);
            int chromeH = Math.Max(0, form.Height - form.ClientSize.Height);
            float maxW = (wa.Width - chromeW - 4) / (float)designClient.Width;
            float maxH = (wa.Height - chromeH - 4) / (float)designClient.Height;
            float max = Math.Min(maxW, maxH);
            if (max < 0.35f) max = 0.35f;
            return Math.Min(scale, max);
        }

        private static void ScaleForm(Form form, float boundScale, float fontRatio)
        {
            if (Math.Abs(fontRatio - 1f) > 0.002f) ScaleFonts(form, fontRatio);
            if (Math.Abs(boundScale - 1f) > 0.001f) form.Scale(new SizeF(boundScale, boundScale));
        }

        private static void ApplyMinimumSize(Form form, FormState st)
        {
            if (!st.HasMin) return;
            int mw = (int)Math.Round(st.DesignMin.Width * st.Eff);
            int mh = (int)Math.Round(st.DesignMin.Height * st.Eff);
            // 最小尺寸不得超过窗口当前实际尺寸，否则 WinForms 会把窗口重新撑大超出屏幕
            if (mw > form.Width) mw = form.Width;
            if (mh > form.Height) mh = form.Height;
            form.MinimumSize = new Size(Math.Max(0, mw), Math.Max(0, mh));
        }

        private static void OnDpiChanged(Form form, DpiChangedEventArgs e)
        {
            if (form == null || form.IsDisposed || form.Disposing) return;
            if (e.DeviceDpiOld <= 0 || e.DeviceDpiNew <= 0) return;
            FormState st;
            if (!States.TryGetValue(form, out st)) return;
            int dpiNew = e.DeviceDpiNew;
            float scaleNew = dpiNew / 96f;
            float effNew = FitScale(form, scaleNew, st.DesignClient);
            float boundRatio = effNew / st.Eff;
            float fontRatio = (effNew / scaleNew) / (st.Eff / st.Dpi);
            if (Math.Abs(boundRatio - 1f) > 0.001f || Math.Abs(fontRatio - 1f) > 0.002f)
            {
                ScaleForm(form, boundRatio, fontRatio);
                form.Invalidate(true);
            }
            st.Eff = effNew;
            st.Dpi = dpiNew;
            ApplyMinimumSize(form, st);
        }

        /// <summary>把窗体摆到所在显示器屏幕工作区的正中（按窗体实际窗口尺寸计算，含非客户区）。</summary>
        private static void CenterOnScreen(Form form)
        {
            if (form == null || form.IsDisposed || form.Disposing) return;
            if (!form.IsHandleCreated || form.WindowState != FormWindowState.Normal) return;
            Rectangle wa;
            try { wa = Screen.FromControl(form).WorkingArea; }
            catch { return; }
            int x = wa.Left + (wa.Width - form.Width) / 2;
            int y = wa.Top + (wa.Height - form.Height) / 2;
            if (x < wa.Left) x = wa.Left;
            if (y < wa.Top) y = wa.Top;
            try { form.Location = new Point(x, y); } catch { }
        }

        /// <summary>递归等比缩放窗体及全部控件的字体（先把原字体快照下来，避免继承字体被重复缩小）。</summary>
        private static void ScaleFonts(Control root, float ratio)
        {
            var order = new List<Control>();
            CollectControls(root, order);
            // 必须先快照全部原字体：设置父控件字体会影响尚未设置自身字体的子控件的 Font 读取结果
            var orig = new Font[order.Count];
            for (int i = 0; i < order.Count; i++) orig[i] = order[i].Font;
            var cache = new Dictionary<Font, Font>();
            for (int i = 0; i < order.Count; i++)
            {
                Control c = order[i];
                Font f = orig[i];
                if (f == null) continue;
                Font nf;
                if (!cache.TryGetValue(f, out nf))
                {
                    float ns = f.Size * ratio;
                    if (ns < 4f) ns = 4f;
                    try { nf = new Font(f.FontFamily, ns, f.Style, f.Unit, f.GdiCharSet, f.GdiVerticalFont); }
                    catch { nf = f; }
                    cache[f] = nf;
                }
                if (!ReferenceEquals(nf, f)) { try { c.Font = nf; } catch { } }
            }
        }

        private static void CollectControls(Control parent, List<Control> list)
        {
            list.Add(parent);
            for (int i = 0; i < parent.Controls.Count; i++) CollectControls(parent.Controls[i], list);
        }

        /// <summary>逻辑像素 → 当前设备像素（整数四舍五入）。</summary>
        public static int S(Control c, double logical)
        {
            int dpi = c != null ? c.DeviceDpi : 96;
            return (int)Math.Round(logical * dpi / 96.0);
        }

        /// <summary>逻辑像素 → 当前设备像素（浮点，用于画笔宽度）。</summary>
        public static float Sf(Control c, double logical)
        {
            int dpi = c != null ? c.DeviceDpi : 96;
            return (float)(logical * dpi / 96.0);
        }
    }
}
