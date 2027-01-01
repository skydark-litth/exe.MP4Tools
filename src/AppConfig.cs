using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

namespace FixVideoTimeLine
{
    /// <summary>输出方式。</summary>
    internal enum OutputMode
    {
        /// <summary>输出到源目录下的 FFoutput 子目录，源文件不动（默认、推荐）。</summary>
        SubDirectory,

        /// <summary>输出到源文件所在的同一目录，主文件名追加 _genpts 后缀，源文件不动。</summary>
        SameDirectory,

        /// <summary>先写同目录临时文件，成功后原子替换原文件（破坏性，不可恢复）。</summary>
        Overwrite
    }

    /// <summary>全局配置：路径、扩展名、下载来源等常量。</summary>
    internal static class AppConfig
    {
        public const string AppName = "视频处理小工具";
        public const string AppVer = "3.23";

        /// <summary>二级功能窗口的标题名（视频时间轴修复）。</summary>
        public const string FixFeatureName = "视频时间轴修复";

        /// <summary>二级功能窗口的标题名（视频重编码）。</summary>
        public const string EncodeFeatureName = "视频重编码";

        /// <summary>二级功能窗口的标题名（视频截取）。</summary>
        public const string TrimFeatureName = "视频截取";

        /// <summary>二级功能窗口的标题名（视频裁切）。</summary>
        public const string CropFeatureName = "视频裁切";

        /// <summary>二级功能窗口的标题名（视频混流）。</summary>
        public const string MuxFeatureName = "视频混流";

        /// <summary>二级功能窗口的标题名（音视频分离）。</summary>
        public const string SeparateFeatureName = "音视频分离";

        /// <summary>各功能统一的默认输出子目录名：&lt;源目录&gt;\FFoutput\&lt;输出文件&gt;。</summary>
        public const string OutSubDir = "FFoutput";

        /// <summary>编码默认输出子目录名（与全局统一目录同源）。</summary>
        public const string EncodeOutSubDir = OutSubDir;

        /// <summary>截取无损复制默认输出子目录名（与全局统一目录同源）。</summary>
        public const string TrimOutSubDir = OutSubDir;

        /// <summary>编码配置组文件名（位于运行目录）。</summary>
        public const string EncodeConfigFile = "encode_config.xml";

        /// <summary>队列保存文件名（位于运行目录，手工保存/读取）。</summary>
        public const string QueueFile = "queue.xml";

        /// <summary>同目录输出时追加到主文件名的后缀：a.mp4 -&gt; a_genpts.mp4。</summary>
        public const string OutFileSuffix = "_genpts";

        /// <summary>覆盖模式临时文件标记（历史版本命名，仅用于识别旧残留）。</summary>
        public const string WorkingMark = ".__genpts_tmp_";

        /// <summary>临时文件统一根目录名（位于运行目录下）：&lt;运行目录&gt;\temp\。</summary>
        public const string TempDirName = "temp";

        /// <summary>合并重编码分段缓存根目录名（位于运行目录下）：&lt;运行目录&gt;\cache\merge\。</summary>
        public const string CacheDirName = "cache";

        /// <summary>分段缓存保留时长（小时）：启动页启动时清理超过此时长的缓存与临时文件。</summary>
        public const int CacheMaxAgeHours = 72;

        /// <summary>覆盖提交失败时保留修复结果的目录名（位于运行目录下）：&lt;运行目录&gt;\recovery\。</summary>
        public const string RecoveryDirName = "recovery";

        /// <summary>认定为视频的扩展名（小写，含点）：常见容器 + 可解码裸流/广播与摄像机格式。</summary>
        public static readonly string[] VideoExt = new string[]
        {
            ".mp4", ".mkv", ".mov", ".avi", ".flv", ".wmv", ".m4v", ".ts", ".mts",
            ".m2ts", ".mpg", ".mpeg", ".rmvb", ".rm", ".webm", ".3gp", ".vob", ".asf",
            ".f4v", ".3g2", ".divx", ".ogv", ".ogm", ".mxf", ".mk3d", ".mpv", ".mvi",
            ".evo", ".vro", ".tod", ".rec", ".gxf", ".nut",
            ".m1v", ".m2v", ".dv", ".y4m", ".ivf", ".h264", ".264", ".h265", ".hevc"
        };

        /// <summary>可烧录（文本）字幕扩展名（小写，含点）。.sub 需内容判读排除 VobSub 位图。</summary>
        public static readonly string[] SubtitleBurnExt = new string[]
        {
            ".ass", ".ssa", ".srt", ".vtt", ".smi", ".sami", ".mpl2",
            ".jss", ".pjs", ".stl", ".sub", ".mks"
        };

        /// <summary>字幕文件对话框过滤器（自动匹配与手动选择共用同一批格式）。</summary>
        public static string SubtitleFileFilter
        {
            get
            {
                var parts = new List<string>();
                for (int i = 0; i < SubtitleBurnExt.Length; i++) parts.Add("*" + SubtitleBurnExt[i]);
                return "字幕文件|" + string.Join(";", parts.ToArray())
                    + "|所有文件|*.*";
            }
        }

        /// <summary>修复策略固定：先增强，失败自动降级基础。</summary>
        public static readonly string[] FixModes = new string[] { "Strong", "Basic" };

        // ---- 下载来源 ----
        public const string GithubRepo = "BtbN/FFmpeg-Builds";
        public const string GyanDevZip = "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip";

        /// <summary>完整版（full_build）FFmpeg 的 zip 直链，GitHub 上的 gyan.dev 构建镜像。
        /// gyan.dev 官方只提供 full 的 .7z，程序用 ZipFile 解不了；镜像的 .zip 可直接解压。
        /// 这是带版本号的直链——ffmpeg 发布新版后需同步更新版本号与文件名。</summary>
        public const string FullBuildZip =
            "https://github.com/GyanD/codexffmpeg/releases/download/9.1/ffmpeg-9.1-full_build.zip";

        public const string FfmpegOrgPage = "https://ffmpeg.org/download.html";

        public const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64)";

        /// <summary>exe 所在目录（部署根目录）。</summary>
        public static string Root
        {
            get
            {
                string p = null;
                try
                {
                    Assembly asm = Assembly.GetEntryAssembly();
                    if (asm != null && !string.IsNullOrEmpty(asm.Location))
                    {
                        p = Path.GetDirectoryName(asm.Location);
                    }
                }
                catch { }
                if (string.IsNullOrEmpty(p))
                {
                    p = AppDomain.CurrentDomain.BaseDirectory;
                }
                return p;
            }
        }

        public static string ToolsDir { get { return Path.Combine(Root, "tools"); } }
        public static string FfmpegDir { get { return Path.Combine(ToolsDir, "ffmpeg"); } }
        public static string LogDir { get { return Path.Combine(Root, "log"); } }

        /// <summary>临时文件统一根目录：&lt;运行目录&gt;\temp。</summary>
        public static string TempRoot { get { return Path.Combine(Root, TempDirName); } }

        /// <summary>合并重编码分段缓存根目录：&lt;运行目录&gt;\cache\merge。</summary>
        public static string MergeCacheRoot { get { return Path.Combine(Path.Combine(Root, CacheDirName), "merge"); } }

        /// <summary>覆盖提交失败时保留修复结果的目录：&lt;运行目录&gt;\recovery。</summary>
        public static string RecoveryDir { get { return Path.Combine(Root, RecoveryDirName); } }

        public static bool IsVideoExt(string path)
        {
            string ext = Path.GetExtension(path);
            if (string.IsNullOrEmpty(ext)) return false;
            ext = ext.ToLowerInvariant();
            for (int i = 0; i < VideoExt.Length; i++)
            {
                if (VideoExt[i] == ext) return true;
            }
            return false;
        }
    }
}
