using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Xml;

namespace FixVideoTimeLine
{
    /// <summary>
    /// 合并重编码（参数不一致时按编码配置组统一重编码再 concat）的分段缓存。
    /// 目录：&lt;运行目录&gt;\cache\merge\&lt;任务指纹&gt;\，缓存格式版本变更、源文件变动或配置组参数变动都会使指纹变化，
    /// 旧目录在下次开始合并时自动删除。缓存与 temp 中超过 72 小时的文件在启动页打开时自动清理。
    /// </summary>
    internal static class MergeCache
    {
        /// <summary>缓存格式版本：编码参数构造逻辑变更时递增，使旧缓存整体失效。</summary>
        public const int Version = 1;

        internal class Entry
        {
            public int Index;
            public string SourcePath = "";
            public long SourceSize;
            public long SourceWriteUtcTicks;
            public string SegPath = "";
            public bool Done;
        }

        internal class Manifest
        {
            public string Key = "";
            public string ConfigFingerprint = "";
            public int SegmentCount;
            public int LastFailedIndex = -1;
            public string LastError = "";
            public List<Entry> Entries = new List<Entry>();
        }

        internal class CacheStatus
        {
            public string Key = "";
            public string Dir = "";
            public string ConfigFingerprint = "";
            public int SegCount;
            /// <summary>各段是否已缓存且有效（长度 = 段数）。</summary>
            public bool[] Reusable;
            public int DoneCount;
            /// <summary>上次失败段序号（0-based，-1 表示无记录）。</summary>
            public int FailedIndex = -1;
            public string LastError = "";
            public bool HasCache { get { return DoneCount > 0; } }
        }

        // ---------------- 路径 ----------------

        public static string CacheDir(string key)
        {
            return Path.Combine(AppConfig.MergeCacheRoot, key);
        }

        public static string SegmentPath(string cacheDir, int index, string ext)
        {
            return Path.Combine(cacheDir, "seg_" + index.ToString("000", CultureInfo.InvariantCulture) + ext);
        }

        private static string ManifestPath(string cacheDir)
        {
            return Path.Combine(cacheDir, "manifest.xml");
        }

        // ---------------- 指纹 ----------------

        /// <summary>
        /// 配置指纹：统一设置（BuildConcatReencodeSettings 结果）的规范 XML 的 SHA-256。
        /// 只用统一后的参数，来源文件本身的编码差异不影响复用（各段编码参数只由它决定）。
        /// 缓存格式版本（Version）参与指纹，编码参数构造逻辑变更时递增即可使旧缓存整体失效。
        /// </summary>
        public static string ConfigFingerprint(EncodeSettings unified)
        {
            if (unified == null) return "";
            XmlDocument doc = XmlStore.NewDoc("Config");
            XmlElement root = doc.DocumentElement;
            XmlStore.Elem(root, "CacheVersion", Version.ToString(CultureInfo.InvariantCulture));
            EncodeSettingsXml.Write(root, unified);
            return Sha256Hex(doc.OuterXml);
        }

        /// <summary>
        /// 任务指纹（缓存目录键）：源文件列表（顺序 + 规范化路径）与配置指纹的 SHA-256。
        /// 刻意不包含单个源文件的大小/修改时间：某一段源文件被修改时只让该段缓存失效（由 manifest 的逐段记录判定），
        /// 其余段落仍可复用；而文件列表、顺序或配置参数变化时整个任务指纹变化，旧缓存目录随之作废删除。
        /// </summary>
        public static string ComputeKey(List<MuxFileInfo> files, EncodeSettings unified)
        {
            if (files == null || files.Count == 0 || unified == null) return "";
            var sb = new StringBuilder();
            sb.Append("v").Append(Version.ToString(CultureInfo.InvariantCulture)).Append("\n");
            for (int i = 0; i < files.Count; i++)
            {
                string p = files[i].Path ?? "";
                try { p = Path.GetFullPath(p); } catch { }
                sb.Append(p.TrimEnd('\\', '/').ToUpperInvariant()).Append("\n");
            }
            sb.Append("cfg=").Append(ConfigFingerprint(unified)).Append("\n");
            return Sha256Hex(sb.ToString());
        }

        private static string Sha256Hex(string text)
        {
            using (var sha = SHA256.Create())
            {
                byte[] d = sha.ComputeHash(Encoding.UTF8.GetBytes(text ?? ""));
                var sb = new StringBuilder(64);
                for (int i = 0; i < d.Length; i++) sb.Append(d[i].ToString("x2"));
                return sb.ToString();
            }
        }

        // ---------------- manifest ----------------

        public static bool IsValidSegmentFile(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
                return new FileInfo(path).Length > 0;
            }
            catch { return false; }
        }

        /// <summary>检查某段缓存是否可复用：manifest 标记完成、文件存在非空、源文件未变动、配置与任务指纹一致。</summary>
        private static bool IsReusable(Manifest m, Entry e, List<MuxFileInfo> files, string expectedKey, string cfgFp)
        {
            if (m == null || e == null || !e.Done) return false;
            if (e.Index < 0 || e.Index >= files.Count) return false;
            if (!string.Equals(e.SourcePath, files[e.Index].Path ?? "", StringComparison.OrdinalIgnoreCase)) return false;
            long len = 0, ticks = 0;
            try
            {
                if (!File.Exists(e.SourcePath)) return false;
                var fi = new FileInfo(e.SourcePath);
                len = fi.Length;
                ticks = fi.LastWriteTimeUtc.Ticks;
            }
            catch { return false; }
            if (len != e.SourceSize || ticks != e.SourceWriteUtcTicks) return false;
            if (!string.Equals(m.ConfigFingerprint, cfgFp, StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.Equals(m.Key, expectedKey, StringComparison.OrdinalIgnoreCase)) return false;
            if (!IsValidSegmentFile(e.SegPath)) return false;
            return true;
        }

        public static Manifest LoadManifest(string cacheDir)
        {
            string mp = ManifestPath(cacheDir);
            if (!File.Exists(mp)) return null;
            try
            {
                var doc = new XmlDocument();
                doc.Load(mp);
                XmlElement root = doc.DocumentElement;
                if (root == null || root.Name != "MergeCache") return null;
                var m = new Manifest();
                m.Key = XmlStore.Str(root, "Key", "");
                m.ConfigFingerprint = XmlStore.Str(root, "ConfigFingerprint", "");
                m.SegmentCount = XmlStore.Int(root, "SegmentCount", 0);
                m.LastFailedIndex = XmlStore.Int(root, "LastFailedIndex", -1);
                m.LastError = XmlStore.Str(root, "LastError", "");
                XmlElement ent = XmlStore.Child(root, "Entries");
                if (ent != null)
                {
                    for (int i = 0; i < ent.ChildNodes.Count; i++)
                    {
                        XmlElement se = ent.ChildNodes[i] as XmlElement;
                        if (se == null || se.Name != "Entry") continue;
                        var e = new Entry();
                        e.Index = XmlStore.Int(se, "Index", -1);
                        e.SourcePath = XmlStore.Str(se, "SourcePath", "");
                        e.SourceSize = XmlStore.Long(se, "SourceSize", 0);
                        e.SourceWriteUtcTicks = XmlStore.Long(se, "SourceWriteUtcTicks", 0);
                        e.SegPath = XmlStore.Str(se, "SegPath", "");
                        e.Done = XmlStore.Bool(se, "Done", false);
                        m.Entries.Add(e);
                    }
                }
                return m;
            }
            catch { return null; }
        }

        public static void SaveManifest(string cacheDir, Manifest m)
        {
            if (m == null || string.IsNullOrEmpty(cacheDir)) return;
            try
            {
                if (!Directory.Exists(cacheDir)) Directory.CreateDirectory(cacheDir);
                XmlDocument doc = XmlStore.NewDoc("MergeCache");
                XmlElement root = doc.DocumentElement;
                XmlStore.Elem(root, "Key", m.Key);
                XmlStore.Elem(root, "ConfigFingerprint", m.ConfigFingerprint);
                XmlStore.Elem(root, "SegmentCount", m.SegmentCount.ToString(CultureInfo.InvariantCulture));
                XmlStore.Elem(root, "LastFailedIndex", m.LastFailedIndex.ToString(CultureInfo.InvariantCulture));
                XmlStore.Elem(root, "LastError", m.LastError ?? "");
                XmlElement ent = XmlStore.Elem(root, "Entries", null);
                var sorted = new List<Entry>(m.Entries);
                sorted.Sort(delegate(Entry a, Entry b) { return a.Index.CompareTo(b.Index); });
                for (int i = 0; i < sorted.Count; i++)
                {
                    Entry e = sorted[i];
                    XmlElement se = XmlStore.Elem(ent, "Entry", null);
                    XmlStore.Elem(se, "Index", e.Index.ToString(CultureInfo.InvariantCulture));
                    XmlStore.Elem(se, "SourcePath", e.SourcePath ?? "");
                    XmlStore.Elem(se, "SourceSize", e.SourceSize.ToString(CultureInfo.InvariantCulture));
                    XmlStore.Elem(se, "SourceWriteUtcTicks", e.SourceWriteUtcTicks.ToString(CultureInfo.InvariantCulture));
                    XmlStore.Elem(se, "SegPath", e.SegPath ?? "");
                    XmlStore.Elem(se, "Done", e.Done ? "true" : "false");
                }
                XmlStore.SaveAtomic(doc, ManifestPath(cacheDir));
            }
            catch { }
        }

        // ---------------- 查询 / 删除 ----------------

        /// <summary>按当前文件列表与统一配置检查缓存可复用情况。</summary>
        public static CacheStatus Check(List<MuxFileInfo> files, EncodeSettings unified)
        {
            var st = new CacheStatus();
            st.ConfigFingerprint = unified != null ? ConfigFingerprint(unified) : "";
            st.Key = ComputeKey(files, unified);
            if (string.IsNullOrEmpty(st.Key) || files == null) return st;
            st.Dir = CacheDir(st.Key);
            int n = files.Count;
            st.SegCount = n;
            st.Reusable = new bool[n];
            Manifest m = LoadManifest(st.Dir);
            if (m == null) return st;
            for (int i = 0; i < n; i++)
            {
                Entry e = null;
                for (int k = 0; k < m.Entries.Count; k++)
                    if (m.Entries[k].Index == i) { e = m.Entries[k]; break; }
                if (IsReusable(m, e, files, st.Key, st.ConfigFingerprint))
                {
                    st.Reusable[i] = true;
                    st.DoneCount++;
                }
            }
            st.FailedIndex = m.LastFailedIndex;
            st.LastError = m.LastError;
            return st;
        }

        /// <summary>记录某段已完成（更新 manifest，段文件保留在缓存目录）。</summary>
        public static void MarkDone(string cacheDir, string key, string configFp, int index, int total,
            string sourcePath, string segPath)
        {
            if (string.IsNullOrEmpty(cacheDir) || index < 0) return;
            Manifest m = LoadManifest(cacheDir);
            if (m == null)
            {
                m = new Manifest();
                m.Key = key ?? "";
                m.ConfigFingerprint = configFp ?? "";
            }
            m.SegmentCount = total;
            m.LastFailedIndex = -1;
            m.LastError = "";
            Entry e = null;
            for (int k = 0; k < m.Entries.Count; k++)
                if (m.Entries[k].Index == index) { e = m.Entries[k]; break; }
            if (e == null) { e = new Entry(); e.Index = index; m.Entries.Add(e); }
            e.SourcePath = sourcePath ?? "";
            e.SegPath = segPath ?? "";
            e.Done = true;
            try
            {
                if (File.Exists(sourcePath))
                {
                    var fi = new FileInfo(sourcePath);
                    e.SourceSize = fi.Length;
                    e.SourceWriteUtcTicks = fi.LastWriteTimeUtc.Ticks;
                }
            }
            catch { }
            SaveManifest(cacheDir, m);
        }

        /// <summary>首次使用该缓存目录时写入 manifest 骨架（记录任务指纹与配置指纹）。</summary>
        public static void InitManifest(string cacheDir, string key, string configFp, int total)
        {
            if (string.IsNullOrEmpty(cacheDir)) return;
            if (LoadManifest(cacheDir) != null) return;
            var m = new Manifest();
            m.Key = key ?? "";
            m.ConfigFingerprint = configFp ?? "";
            m.SegmentCount = total;
            SaveManifest(cacheDir, m);
        }

        /// <summary>记录某段失败或停止（保留已完成段，下次据此提示并可续跑）。</summary>
        public static void MarkFailed(string cacheDir, int index, string error)
        {
            if (string.IsNullOrEmpty(cacheDir)) return;
            Manifest m = LoadManifest(cacheDir);
            if (m == null) return;
            m.LastFailedIndex = index;
            m.LastError = error ?? "";
            SaveManifest(cacheDir, m);
        }

        /// <summary>删除一个缓存目录（忽略占用等异常）。</summary>
        public static void DeleteDir(string dir)
        {
            if (string.IsNullOrEmpty(dir)) return;
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }

        /// <summary>
        /// 开始合并前调用：删除 cache\merge 下所有与当前指纹不同的旧任务缓存目录（配置组参数/源文件列表/顺序变化时自动清理）。
        /// </summary>
        public static void DeleteOtherCaches(string keepKey)
        {
            string root = AppConfig.MergeCacheRoot;
            if (!Directory.Exists(root)) return;
            string[] dirs;
            try { dirs = Directory.GetDirectories(root); }
            catch { return; }
            for (int i = 0; i < dirs.Length; i++)
            {
                string name = "";
                try { name = Path.GetFileName(dirs[i].TrimEnd('\\', '/')); } catch { }
                if (!string.IsNullOrEmpty(keepKey) && string.Equals(name, keepKey, StringComparison.OrdinalIgnoreCase)) continue;
                DeleteDir(dirs[i]);
            }
        }

        /// <summary>
        /// 启动页打开时调用：清理 cache 与 temp 中超过 maxAge 小时的文件（含临时文件），删除因此变空的目录。
        /// 返回删除的文件数。正在使用的文件可能被占用而跳过。
        /// </summary>
        public static int CleanupExpired(DateTime nowUtc, int maxAgeHours)
        {
            return CleanupExpired(nowUtc, maxAgeHours, AppConfig.Root);
        }

        /// <summary>同上，以指定的运行目录为基准（cache / temp 均位于该目录下；供回归测试隔离使用）。</summary>
        public static int CleanupExpired(DateTime nowUtc, int maxAgeHours, string baseDir)
        {
            int removed = 0;
            if (string.IsNullOrEmpty(baseDir)) return 0;
            string[] roots = new string[]
            {
                Path.Combine(baseDir, AppConfig.CacheDirName),
                Path.Combine(baseDir, AppConfig.TempDirName)
            };
            for (int r = 0; r < roots.Length; r++)
            {
                string root = roots[r];
                if (!Directory.Exists(root)) continue;
                string[] files;
                try { files = Directory.GetFiles(root, "*", SearchOption.AllDirectories); }
                catch { continue; }
                bool any = false;
                for (int i = 0; i < files.Length; i++)
                {
                    try
                    {
                        DateTime t = File.GetLastWriteTimeUtc(files[i]);
                        if (nowUtc - t <= TimeSpan.FromHours(maxAgeHours)) continue;
                        FileAttributes attr = File.GetAttributes(files[i]);
                        if ((attr & FileAttributes.ReadOnly) != 0)
                            File.SetAttributes(files[i], attr & ~FileAttributes.ReadOnly);
                        File.Delete(files[i]);
                        removed++;
                        any = true;
                    }
                    catch { }
                }
                if (any) RemoveEmptyDirsDeep(root);
            }
            return removed;
        }

        private static void RemoveEmptyDirsDeep(string dir)
        {
            string[] sub;
            try { sub = Directory.GetDirectories(dir); }
            catch { return; }
            for (int i = 0; i < sub.Length; i++)
            {
                RemoveEmptyDirsDeep(sub[i]);
                try
                {
                    if (Directory.GetFileSystemEntries(sub[i]).Length == 0) Directory.Delete(sub[i], false);
                }
                catch { }
            }
        }
    }
}
