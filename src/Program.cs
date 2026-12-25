using System;
using System.Drawing;
using System.Windows.Forms;

namespace FixVideoTimeLine
{
    /// <summary>加载嵌入程序集的统一主图标（与 exe 桌面图标同源，供标题栏与任务栏使用）。</summary>
    internal static class AppIcon
    {
        public static Icon Load()
        {
            try
            {
                using (var stream = typeof(AppIcon).Assembly.GetManifestResourceStream("FixVideoTimeLine.app.ico"))
                {
                    if (stream != null) return new Icon(stream);
                }
            }
            catch { }
            try { return Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
            catch { return null; }
        }
    }

    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
            {
                try
                {
                    Log.Open();
                    Log.Err("未处理异常：" + e.ExceptionObject);
                    Log.Close();
                }
                catch { }
            };

            Application.ThreadException += delegate(object s, System.Threading.ThreadExceptionEventArgs e)
            {
                MessageBox.Show(e.Exception.Message, AppConfig.AppName,
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            };

            try
            {
                // 启动页为软件主界面；功能窗口（MainForm 等）为二级窗口，由启动页按钮打开
                Application.Run(new StartForm());
            }
            finally
            {
                Log.Close();
            }
        }
    }
}
