using System;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;

namespace FixVideoTimeLine
{
    /// <summary>
    /// 运行日志：写入 &lt;exe目录&gt;\log\yyyy-MM-dd.log（每天一个文件，所有窗体共用当天文件）。
    /// UTF-8 无 BOM，逐行追加，含毫秒时间戳；跨零点自动切换到新一天的文件。
    /// 级别：INFO|STEP|OK|WARN|ERROR|FF|FFERR|DL|END
    /// Open/Close 只表示「当天文件内的一次运行会话」：Close 追加结束标记，不影响其他窗体继续追加当天文件。
    /// </summary>
    internal static class Log
    {
        private static readonly object Gate = new object();
        private static string _file;
        private static string _date;
        private static bool _ready;
        private static int _count;

        private static string Today()
        {
            return DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        private static string CurrentPath()
        {
            return Path.Combine(AppConfig.LogDir, Today() + ".log");
        }

        private static void EnsureDir()
        {
            string dir = AppConfig.LogDir;
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
        }

        private static void RefreshFile()
        {
            _date = Today();
            _file = CurrentPath();
        }

        private static string Line(string level, string text)
        {
            return string.Format(CultureInfo.InvariantCulture,
                "{0} [{1}] {2}", DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture), level, text);
        }

        private static void AppendLocked(string level, string text)
        {
            try
            {
                EnsureDir();
                File.AppendAllText(_file, Line(level, text) + "\r\n", new UTF8Encoding(false));
            }
            catch { }
        }

        private static void EndSessionLocked()
        {
            if (!_ready) return;
            RefreshFile();
            _count++;
            AppendLocked("END", string.Format(CultureInfo.InvariantCulture, "日志结束，共 {0} 行", _count));
            _ready = false;
        }

        /// <summary>当天日志文件路径（跨天自动变化）。</summary>
        public static string FilePath { get { lock (Gate) { return CurrentPath(); } } }

        public static bool IsReady { get { lock (Gate) { return _ready; } } }

        /// <summary>开始一次运行会话：确保当天日志文件可用并重置本条会话行数；同一天所有窗体写入同一个文件。</summary>
        public static void Open()
        {
            lock (Gate)
            {
                if (_ready) EndSessionLocked();
                RefreshFile();
                _count = 0;
                _ready = true;
                try { EnsureDir(); } catch { }
            }
        }

        /// <summary>写一行。</summary>
        public static void Write(string level, string text)
        {
            lock (Gate)
            {
                RefreshFile();
                if (!_ready) { _ready = true; _count = 0; }
                _count++;
                AppendLocked(level, text);
            }
        }

        public static void Info(string t) { Write("INFO", t); }
        public static void Step(string t) { Write("STEP", t); }
        public static void Ok(string t) { Write("OK", t); }
        public static void Warn(string t) { Write("WARN", t); }
        public static void Err(string t) { Write("ERROR", t); }
        public static void Ff(string t) { Write("FF", t); }
        public static void FfErr(string t) { Write("FFERR", t); }
        public static void Dl(string t) { Write("DL", t); }

        /// <summary>界面日志同步落盘：按文字语义颜色归入 INFO/OK/WARN/ERROR，写入当天日志文件。</summary>
        public static void Ui(Color color, string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            Write(UiLevel(color), text);
        }

        private static string UiLevel(Color c)
        {
            int r = c.R, g = c.G, b = c.B;
            if (r > 140 && r > g + 60 && r > b + 50) return "ERROR";
            if (g > r + 25 && g > 80) return "OK";
            if (r > 120 && b < 100 && r >= g - 20) return "WARN";
            return "INFO";
        }

        /// <summary>收尾：写结束标记（仅结束当前会话，当天文件仍可被下一次 Open/Write 继续追加）。</summary>
        public static void Close()
        {
            lock (Gate)
            {
                EndSessionLocked();
            }
        }
    }
}
