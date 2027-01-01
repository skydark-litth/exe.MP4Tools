using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using FormNewUI;

namespace FixVideoTimeLine
{
    /// <summary>
    /// 启动页「选择功能」六个卡片的单色线性图标（24×24 网格，绘制算法与原 WinTheme.DrawTileIcon 一致）。
    /// FormNewUI 类库不再内置业务图标，改由宿主用 UiTheme.MakeTile(button, UiTileIconPainter) 传入。
    /// </summary>
    internal static class AppIcons
    {
        public static readonly UiTileIconPainter Timeline = delegate(Graphics g, Rectangle r, Color color) { Draw(g, r, color, 0); };
        public static readonly UiTileIconPainter Encode = delegate(Graphics g, Rectangle r, Color color) { Draw(g, r, color, 1); };
        public static readonly UiTileIconPainter Trim = delegate(Graphics g, Rectangle r, Color color) { Draw(g, r, color, 2); };
        public static readonly UiTileIconPainter Crop = delegate(Graphics g, Rectangle r, Color color) { Draw(g, r, color, 3); };
        public static readonly UiTileIconPainter Mux = delegate(Graphics g, Rectangle r, Color color) { Draw(g, r, color, 4); };
        public static readonly UiTileIconPainter Separate = delegate(Graphics g, Rectangle r, Color color) { Draw(g, r, color, 5); };

        private static void Draw(Graphics g, Rectangle r, Color color, int icon)
        {
            if (r.Width <= 0) return;
            float k = r.Width / 24f;
            float lw = (float)(g.DpiX / 96.0 * 1.8);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (Pen p = new Pen(color, lw))
            {
                p.StartCap = LineCap.Round; p.EndCap = LineCap.Round; p.LineJoin = LineJoin.Round;
                float ox = r.Left, oy = r.Top;
                Action<float, float, float, float> line = delegate(float x1, float y1, float x2, float y2)
                {
                    g.DrawLine(p, ox + x1 * k, oy + y1 * k, ox + x2 * k, oy + y2 * k);
                };
                Action<float, float, float, float> rect = delegate(float x, float y, float w2, float h2)
                {
                    GraphicsPath gp = UiTheme.RoundedPath(new Rectangle((int)Math.Round(ox + x * k), (int)Math.Round(oy + y * k),
                        (int)Math.Round(w2 * k), (int)Math.Round(h2 * k)), (int)Math.Round(2.5f * k));
                    try { g.DrawPath(p, gp); } finally { gp.Dispose(); }
                };
                Action<float, float, float> circle = delegate(float cx, float cy, float rad)
                {
                    g.DrawEllipse(p, ox + (cx - rad) * k, oy + (cy - rad) * k, rad * 2 * k, rad * 2 * k);
                };

                switch (icon)
                {
                    case 0:   // 时间轴：主轨 + 3 个节点 + 首尾刻度
                        line(3, 12, 21, 12);
                        circle(7, 12, 2.2f); circle(12, 12, 2.2f); circle(17, 12, 2.2f);
                        line(7, 6, 7, 9); line(17, 15, 17, 18);
                        break;
                    case 1:   // 重编码：胶片框 + 两侧齿孔竖线
                        rect(3, 5, 18, 14);
                        line(8, 5, 8, 19); line(16, 5, 16, 19);
                        line(3, 10, 8, 10); line(16, 10, 21, 10);
                        line(3, 14, 8, 14); line(16, 14, 21, 14);
                        break;
                    case 2:   // 截取：剪刀
                        circle(6.5f, 7, 2.6f); circle(6.5f, 17, 2.6f);
                        line(20, 5, 8.8f, 15.2f); line(20, 19, 8.8f, 8.8f);
                        break;
                    case 3:   // 裁切：两个交错的直角框
                        line(7, 3, 7, 17); line(7, 17, 21, 17);
                        line(3, 7, 15, 7); line(15, 7, 15, 21);
                        break;
                    case 4:   // 混流：三层叠放
                        line(12, 3, 3, 8); line(3, 8, 12, 13); line(12, 13, 21, 8); line(21, 8, 12, 3);
                        line(3, 12, 12, 17); line(12, 17, 21, 12);
                        line(3, 16, 12, 21); line(12, 21, 21, 16);
                        break;
                    case 5:   // 分离：竖线 + 左右箭头
                        line(12, 3, 12, 21);
                        line(8, 7, 4, 12); line(4, 12, 8, 17);
                        line(16, 7, 20, 12); line(20, 12, 16, 17);
                        break;
                }
            }
        }
    }
}
