using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Pixport.Core;

namespace Pixport
{
    /// <summary>Remembered choices, stored as a small text file in %AppData%.</summary>
    internal sealed class AppSettings
    {
        public const string AppName = "Pixport";

        public string Destination { get; set; }
        public FolderLayout Layout { get; set; } = FolderLayout.ByMonth;
        public ContentFilter Filter { get; set; } = ContentFilter.PhotosAndVideos;
        public bool OnlyNew { get; set; } = true;
        public BackupAmount Amount { get; set; } = BackupAmount.Everything;
        public int Percent { get; set; } = 50;
        public bool NewestFirst { get; set; }

        public static string DataFolder =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppName);

        public static string LogFolder =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppName, "Logs");

        private static string FilePath => Path.Combine(DataFolder, "settings.txt");

        public static string DefaultDestination =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "iPhone Backup");

        public static AppSettings Load()
        {
            var s = new AppSettings { Destination = DefaultDestination };
            try
            {
                if (!File.Exists(FilePath)) return s;
                var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var line in File.ReadAllLines(FilePath, Encoding.UTF8))
                {
                    int eq = line.IndexOf('=');
                    if (eq > 0) values[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
                }
                if (values.TryGetValue("Destination", out var d) && !string.IsNullOrWhiteSpace(d) && Path.IsPathRooted(d)) s.Destination = d;
                if (values.TryGetValue("Layout", out var l) && Enum.TryParse(l, out FolderLayout layout) && Enum.IsDefined(typeof(FolderLayout), layout)) s.Layout = layout;
                if (values.TryGetValue("Filter", out var f) && Enum.TryParse(f, out ContentFilter filter) && Enum.IsDefined(typeof(ContentFilter), filter)) s.Filter = filter;
                if (values.TryGetValue("OnlyNew", out var o) && bool.TryParse(o, out var onlyNew)) s.OnlyNew = onlyNew;
                if (values.TryGetValue("Amount", out var a) && Enum.TryParse(a, out BackupAmount amount) && Enum.IsDefined(typeof(BackupAmount), amount)) s.Amount = amount;
                if (values.TryGetValue("Percent", out var pc) && int.TryParse(pc, NumberStyles.Integer, CultureInfo.InvariantCulture, out var percent)) s.Percent = Math.Max(1, Math.Min(100, percent));
                if (values.TryGetValue("NewestFirst", out var nf) && bool.TryParse(nf, out var newestFirst)) s.NewestFirst = newestFirst;
            }
            catch (Exception)
            {
                // Broken settings file: just use defaults.
            }
            return s;
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(DataFolder);
                File.WriteAllLines(FilePath, new[]
                {
                    "Destination=" + Destination,
                    "Layout=" + Layout.ToString(),
                    "Filter=" + Filter.ToString(),
                    "OnlyNew=" + OnlyNew.ToString(CultureInfo.InvariantCulture),
                    "Amount=" + Amount.ToString(),
                    "Percent=" + Percent.ToString(CultureInfo.InvariantCulture),
                    "NewestFirst=" + NewestFirst.ToString(CultureInfo.InvariantCulture),
                }, new UTF8Encoding(false));
            }
            catch (Exception)
            {
                // Not being able to remember settings is not worth bothering the user about.
            }
        }

        /// <summary>Creates a new log file path and removes old logs (keeps the newest 30).</summary>
        public static string NewLogPath()
        {
            try
            {
                Directory.CreateDirectory(LogFolder);
                var old = new DirectoryInfo(LogFolder).GetFiles("Backup *.txt").OrderByDescending(f => f.Name).Skip(29);
                foreach (var f in old)
                {
                    try { f.Delete(); } catch (Exception) { }
                }
            }
            catch (Exception)
            {
            }
            return Path.Combine(LogFolder, "Backup " + DateTime.Now.ToString("yyyy-MM-dd HH.mm.ss", CultureInfo.InvariantCulture) + ".txt");
        }
    }
}
