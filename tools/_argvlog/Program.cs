using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace FfmpegArgvWrapper
{
    internal static class Program
    {
        private static int Main()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string logPath = ResolveLogPath(baseDir);
            string realExe = Path.Combine(baseDir, "ffmpeg.real.exe");

            string raw = Environment.CommandLine ?? string.Empty;
            string args = ExtractArguments(raw);
            string[] argv = Environment.GetCommandLineArgs();
            int pid = Process.GetCurrentProcess().Id;

            StringBuilder sb = new StringBuilder();
            sb.Append("==== ").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff")).Append(" pid=").Append(pid).AppendLine(" ====");
            sb.Append("cwd=").Append(Environment.CurrentDirectory).AppendLine();
            sb.Append("raw=").Append(raw).AppendLine();
            sb.Append("args=").Append(args).AppendLine();
            sb.Append("argv[").Append(argv.Length).Append("]=").AppendLine();
            for (int i = 0; i < argv.Length; i++)
                sb.Append("  [").Append(i).Append("]=[").Append(argv[i]).AppendLine("]");
            AppendLog(logPath, sb.ToString());

            Stopwatch sw = Stopwatch.StartNew();
            int exitCode = -1;
            try
            {
                if (!File.Exists(realExe))
                {
                    AppendLog(logPath, "---- pid=" + pid + " error=real ffmpeg not found: " + realExe + Environment.NewLine);
                    return 127;
                }

                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = realExe;
                psi.Arguments = args;
                psi.UseShellExecute = false;
                psi.WorkingDirectory = Environment.CurrentDirectory;

                using (Process p = Process.Start(psi))
                {
                    p.WaitForExit();
                    exitCode = p.ExitCode;
                }
            }
            catch (Exception ex)
            {
                AppendLog(logPath, "---- pid=" + pid + " error=" + ex.ToString().Replace("\r", " ").Replace("\n", " ") + Environment.NewLine);
                return 127;
            }
            finally
            {
                sw.Stop();
                AppendLog(logPath, "---- " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " pid=" + pid + " exit=" + exitCode + " elapsed_ms=" + sw.ElapsedMilliseconds + Environment.NewLine);
            }
            return exitCode;
        }

        private static string ExtractArguments(string raw)
        {
            if (string.IsNullOrEmpty(raw))
                return string.Empty;
            int i;
            if (raw[0] == '"')
            {
                i = raw.IndexOf('"', 1);
                if (i < 0)
                    return string.Empty;
                i++;
            }
            else
            {
                i = raw.IndexOf(' ');
                if (i < 0)
                    return string.Empty;
            }
            while (i < raw.Length && (raw[i] == ' ' || raw[i] == '\t'))
                i++;
            return i < raw.Length ? raw.Substring(i) : string.Empty;
        }

        private static string ResolveLogPath(string baseDir)
        {
            string p = Path.Combine(baseDir, "ffmpeg_wrapper.log");
            try
            {
                using (FileStream fs = new FileStream(p, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { }
                return p;
            }
            catch
            {
                string t = Path.Combine(Path.GetTempPath(), "ffmpeg_wrapper.log");
                return t;
            }
        }

        private static void AppendLog(string path, string text)
        {
            byte[] bytes = new UTF8Encoding(false).GetBytes(text);
            for (int attempt = 0; attempt < 20; attempt++)
            {
                try
                {
                    using (FileStream fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                    {
                        fs.Write(bytes, 0, bytes.Length);
                    }
                    return;
                }
                catch (IOException)
                {
                    Thread.Sleep(50);
                }
                catch (UnauthorizedAccessException)
                {
                    Thread.Sleep(50);
                }
            }
        }
    }
}
