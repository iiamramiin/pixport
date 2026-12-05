using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Pixport.Core
{
    /// <summary>
    /// Remembers which phone files were already copied (stored in the backup folder, so it travels with it).
    /// A file is identified by its name + size on the phone; that survives iOS renumbering its DCIM folders.
    /// </summary>
    public sealed class BackupIndex : IDisposable
    {
        public const string FileName = "index.tsv";
        private readonly Dictionary<string, string> keys = new Dictionary<string, string>(StringComparer.Ordinal); // key -> relative path
        private StreamWriter writer;

        private BackupIndex() { }

        public int Count => keys.Count;

        public static string KeyFor(DeviceFile file) =>
            file.Name.ToUpperInvariant() + "|" + file.Size.ToString(CultureInfo.InvariantCulture);

        public static BackupIndex Open(string path)
        {
            var index = new BackupIndex();
            bool needsNewline = false;
            bool isNew = !File.Exists(path);
            if (!isNew)
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var reader = new StreamReader(fs, Encoding.UTF8))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        if (line.Length == 0 || line[0] == '#') continue;
                        int tab = line.IndexOf('\t');
                        // A line without a tab is a half-written last line from an interrupted run: ignore it.
                        if (tab > 0)
                        {
                            int tab2 = line.IndexOf('\t', tab + 1);
                            index.keys[line.Substring(0, tab)] = tab2 > tab ? line.Substring(tab + 1, tab2 - tab - 1) : line.Substring(tab + 1);
                        }
                    }
                    if (fs.Length > 0)
                    {
                        fs.Position = fs.Length - 1;
                        needsNewline = fs.ReadByte() != '\n';
                    }
                }
            }

            var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
            index.writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
            if (needsNewline) index.writer.WriteLine();
            if (isNew)
            {
                index.writer.WriteLine("# Pixport - list of items already copied to this folder.");
                index.writer.WriteLine("# Delete this file (or the whole .pixport folder) to copy everything again.");
            }
            return index;
        }

        public bool Contains(string key) => keys.ContainsKey(key);

        /// <summary>Where the item was saved, relative to the backup folder (null if unknown).</summary>
        public string PathOf(string key) => keys.TryGetValue(key, out var p) && !string.IsNullOrEmpty(p) ? p : null;

        /// <summary>Records where an item was saved. A new location replaces the old one (the last line wins).</summary>
        public void Add(string key, string relativePath)
        {
            relativePath = relativePath ?? string.Empty;
            if (keys.TryGetValue(key, out var existing) && string.Equals(existing, relativePath, StringComparison.OrdinalIgnoreCase)) return;
            keys[key] = relativePath;
            writer.WriteLine(key + "\t" + (relativePath ?? string.Empty).Replace('\t', ' ') + "\t" +
                             DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
        }

        public void Dispose()
        {
            writer?.Dispose();
            writer = null;
        }
    }

    public interface ILog
    {
        void Info(string message);
        void Warn(string message);
        void Error(string message, Exception error = null);
    }

    public sealed class NullLog : ILog
    {
        public static readonly NullLog Instance = new NullLog();
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message, Exception error = null) { }
    }

    /// <summary>Plain-text log file (opens in Notepad).</summary>
    public sealed class FileLog : ILog, IDisposable
    {
        private readonly object gate = new object();
        private StreamWriter writer;

        public FileLog(string path)
        {
            Path = path;
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
            writer = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(true))
            { AutoFlush = true };
        }

        public string Path { get; }

        public void Info(string message) => Write("INFO ", message);
        public void Warn(string message) => Write("WARN ", message);

        public void Error(string message, Exception error = null) =>
            Write("ERROR", error == null ? message : message + Environment.NewLine + "      " + Describe(error));

        public static string Describe(Exception e)
        {
            var sb = new StringBuilder();
            for (var x = e; x != null; x = x.InnerException)
            {
                if (sb.Length > 0) sb.Append(" -> ");
                sb.Append(x.GetType().Name).Append(" 0x").Append(x.HResult.ToString("X8", CultureInfo.InvariantCulture))
                  .Append(": ").Append(x.Message);
            }
            return sb.ToString();
        }

        private void Write(string level, string message)
        {
            lock (gate)
            {
                try
                {
                    writer?.WriteLine(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "  " + level + "  " + message);
                }
                catch (Exception)
                {
                    // Logging must never break a backup.
                }
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                writer?.Dispose();
                writer = null;
            }
        }
    }
}
