using System;
using System.Globalization;
using System.IO;
using System.Xml;

namespace FixVideoTimeLine
{
    /// <summary>
    /// 跨次启动记住的界面选项（上次选择），保存在程序目录 ui_config.xml：
    /// 视频时间轴修复「包含子文件夹」；视频重编码文件页「选择文件夹时含子目录 / 覆盖原文件 / 目标已存在时跳过」；
    /// 视频截取「步长 / 模式（无损复制或精确重编码）/ 并发数」。
    /// </summary>
    internal static class UiPrefs
    {
        public const string FileName = "ui_config.xml";

        // 视频时间轴修复
        public static bool FixIncludeSubfolders = false;
        // 视频重编码（文件页）
        public static bool EncodeFolderSubdir = true;
        public static bool EncodeOverwrite = false;
        public static bool EncodeSkipExists = false;
        // 视频截取
        public static int TrimStepIndex = 2;      // 0=0.01s 1=0.05s 2=0.1s 3=1s 4=2s 5=5s
        public static bool TrimExactMode = false; // false=无损复制 true=精确重编码
        public static int TrimConcurrency = 2;    // 1..5

        private static bool _loaded;

        public static string FilePath
        {
            get { return Path.Combine(AppConfig.Root, FileName); }
        }

        public static void EnsureLoaded()
        {
            if (_loaded) return;
            _loaded = true;
            LoadFrom(FilePath);
        }

        public static void ResetDefaults()
        {
            FixIncludeSubfolders = false;
            EncodeFolderSubdir = true;
            EncodeOverwrite = false;
            EncodeSkipExists = false;
            TrimStepIndex = 2;
            TrimExactMode = false;
            TrimConcurrency = 2;
        }

        public static void Sanitize()
        {
            if (TrimStepIndex < 0 || TrimStepIndex > 5) TrimStepIndex = 2;
            if (TrimConcurrency < 1) TrimConcurrency = 1;
            if (TrimConcurrency > 5) TrimConcurrency = 5;
        }

        public static void Load()
        {
            LoadFrom(FilePath);
        }

        public static void LoadFrom(string path)
        {
            ResetDefaults();
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    XmlDocument doc = XmlStore.LoadDoc(path);
                    XmlElement root = doc.DocumentElement;
                    if (root != null && root.Name == "UiConfig")
                    {
                        FixIncludeSubfolders = XmlStore.Bool(root, "FixIncludeSubfolders", FixIncludeSubfolders);
                        EncodeFolderSubdir = XmlStore.Bool(root, "EncodeFolderSubdir", EncodeFolderSubdir);
                        EncodeOverwrite = XmlStore.Bool(root, "EncodeOverwrite", EncodeOverwrite);
                        EncodeSkipExists = XmlStore.Bool(root, "EncodeSkipExists", EncodeSkipExists);
                        TrimStepIndex = XmlStore.Int(root, "TrimStepIndex", TrimStepIndex);
                        TrimExactMode = XmlStore.Bool(root, "TrimExactMode", TrimExactMode);
                        TrimConcurrency = XmlStore.Int(root, "TrimConcurrency", TrimConcurrency);
                    }
                }
            }
            catch { ResetDefaults(); }
            Sanitize();
        }

        /// <summary>保存到程序目录 ui_config.xml；失败时静默忽略（界面偏好不影响主流程）。</summary>
        public static void Save()
        {
            SaveTo(FilePath);
        }

        public static void SaveTo(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path)) return;
                Sanitize();
                XmlDocument doc = XmlStore.NewDoc("UiConfig");
                XmlElement root = doc.DocumentElement;
                XmlStore.Elem(root, "FixIncludeSubfolders", FixIncludeSubfolders ? "true" : "false");
                XmlStore.Elem(root, "EncodeFolderSubdir", EncodeFolderSubdir ? "true" : "false");
                XmlStore.Elem(root, "EncodeOverwrite", EncodeOverwrite ? "true" : "false");
                XmlStore.Elem(root, "EncodeSkipExists", EncodeSkipExists ? "true" : "false");
                XmlStore.Elem(root, "TrimStepIndex", TrimStepIndex.ToString(CultureInfo.InvariantCulture));
                XmlStore.Elem(root, "TrimExactMode", TrimExactMode ? "true" : "false");
                XmlStore.Elem(root, "TrimConcurrency", TrimConcurrency.ToString(CultureInfo.InvariantCulture));
                XmlStore.SaveAtomic(doc, path);
            }
            catch { }
        }
    }
}
