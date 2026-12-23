using System;
using System.Windows.Forms;

namespace FixVideoTimeLine
{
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
