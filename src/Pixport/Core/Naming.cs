using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace Pixport.Core
{
    public enum MediaKind { Photo, Video, Sidecar, Other }

    public enum ContentFilter { PhotosAndVideos = 0, PhotosOnly = 1, VideosOnly = 2 }

    public enum FolderLayout { ByMonth = 0, ByDay = 1, SameAsDevice = 2, SingleFolder = 3 }

    public static class MediaKinds
    {
        private static readonly HashSet<string> PhotoExt = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { ".heic", ".heif", ".hif", ".jpg", ".jpeg", ".png", ".gif", ".dng", ".tif", ".tiff", ".webp", ".bmp" };

        private static readonly HashSet<string> VideoExt = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { ".mov", ".mp4", ".m4v", ".avi", ".3gp", ".hevc", ".mkv" };

        // .AAE files only hold Apple Photos edit instructions; they're useless on Windows.
        private static readonly HashSet<string> SidecarExt = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { ".aae" };

        public static MediaKind Classify(string fileName)
        {
            var ext = Path.GetExtension(fileName ?? string.Empty);
            if (PhotoExt.Contains(ext)) return MediaKind.Photo;
            if (VideoExt.Contains(ext)) return MediaKind.Video;
            if (SidecarExt.Contains(ext)) return MediaKind.Sidecar;
            return MediaKind.Other;
        }

        public static bool Include(ContentFilter filter, MediaKind kind)
        {
            switch (kind)
            {
                case MediaKind.Photo: return filter != ContentFilter.VideosOnly;
                case MediaKind.Video: return filter != ContentFilter.PhotosOnly;
                case MediaKind.Other: return filter == ContentFilter.PhotosAndVideos;
                default: return false; // sidecars
            }
        }
    }

    /// <summary>A date plus how precise it is (a folder name like "202405__" only gives a month).</summary>
    public struct BestDate
    {
        public BestDate(DateTime? value, bool monthOnly) { Value = value; MonthOnly = monthOnly; }
        public DateTime? Value { get; }
        public bool MonthOnly { get; }
    }

    public static class Naming
    {
        public const string UnknownDateFolder = "Unknown date";

        private static readonly Regex FolderMonth = new Regex(@"^(?<y>(19|20)\d{2})(?<m>0[1-9]|1[0-2])", RegexOptions.CultureInvariant);

        public static bool IsPlausible(DateTime? d)
        {
            if (!d.HasValue) return false;
            var v = d.Value;
            return v.Year >= 1990 && v <= DateTime.Now.AddDays(2);
        }

        /// <summary>
        /// Picks the best date: the photo's own metadata, then the device's date, then the iPhone folder name
        /// (newer iOS versions name folders like "202405__").
        /// </summary>
        public static BestDate Choose(DateTime? fromFileMetadata, DeviceFile file)
        {
            if (IsPlausible(fromFileMetadata)) return new BestDate(fromFileMetadata, false);
            if (IsPlausible(file.DeviceDate)) return new BestDate(file.DeviceDate, false);
            var fromFolder = DateFromFolderName(file.ParentFolderName);
            if (fromFolder.HasValue) return new BestDate(fromFolder, true);
            return new BestDate(null, false);
        }

        public static DateTime? DateFromFolderName(string folderName)
        {
            if (string.IsNullOrEmpty(folderName)) return null;
            var m = FolderMonth.Match(folderName);
            if (!m.Success) return null;
            var d = new DateTime(int.Parse(m.Groups["y"].Value, CultureInfo.InvariantCulture),
                                 int.Parse(m.Groups["m"].Value, CultureInfo.InvariantCulture), 1);
            return IsPlausible(d) ? d : (DateTime?)null;
        }

        /// <summary>Folder (relative to the backup root) a file goes into.</summary>
        public static string RelativeFolder(FolderLayout layout, BestDate date, DeviceFile file)
        {
            var inv = CultureInfo.InvariantCulture;
            switch (layout)
            {
                case FolderLayout.ByMonth:
                    if (!date.Value.HasValue) return UnknownDateFolder;
                    return Path.Combine(date.Value.Value.ToString("yyyy", inv), date.Value.Value.ToString("yyyy-MM", inv));

                case FolderLayout.ByDay:
                    if (!date.Value.HasValue) return UnknownDateFolder;
                    var d = date.Value.Value;
                    return date.MonthOnly
                        ? Path.Combine(d.ToString("yyyy", inv), d.ToString("yyyy-MM", inv))
                        : Path.Combine(d.ToString("yyyy", inv), d.ToString("yyyy-MM-dd", inv));

                case FolderLayout.SameAsDevice:
                    var folder = SanitizeName(file.ParentFolderName);
                    return string.IsNullOrEmpty(folder) || folder == "_" ? "Other" : folder;

                default:
                    return string.Empty;
            }
        }

        public static string SanitizeName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "_";
            var invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(name.Length);
            foreach (var c in name)
            {
                bool bad = c < 32 || Array.IndexOf(invalid, c) >= 0 || c == '\\' || c == '/' || c == ':' || c == '*' ||
                           c == '?' || c == '"' || c == '<' || c == '>' || c == '|';
                sb.Append(bad ? '_' : c);
            }
            var s = sb.ToString().Trim().TrimEnd('.');
            if (s.Length == 0) return "_";
            // Reserved Windows device names
            var stem = Path.GetFileNameWithoutExtension(s).ToUpperInvariant();
            if (stem == "CON" || stem == "PRN" || stem == "AUX" || stem == "NUL" ||
                Regex.IsMatch(stem, "^(COM|LPT)[1-9]$", RegexOptions.CultureInvariant))
            {
                s = "_" + s;
            }
            return s;
        }

        /// <summary>"IMG_0001.HEIC" -> "IMG_0001 (2).HEIC"</summary>
        public static string NumberedName(string fileName, int number)
        {
            var ext = Path.GetExtension(fileName);
            var stem = Path.GetFileNameWithoutExtension(fileName);
            return string.Format(CultureInfo.InvariantCulture, "{0} ({1}){2}", stem, number, ext);
        }

        public static string FormatBytes(long bytes)
        {
            var inv = CultureInfo.CurrentCulture;
            if (bytes < 1024) return bytes.ToString("N0", inv) + " bytes";
            double v = bytes / 1024.0;
            if (v < 1024) return v.ToString("N0", inv) + " KB";
            v /= 1024;
            if (v < 1024) return v.ToString(v < 10 ? "N1" : "N0", inv) + " MB";
            v /= 1024;
            return v.ToString(v < 100 ? "N1" : "N0", inv) + " GB";
        }

        public static string FormatDuration(TimeSpan t)
        {
            if (t.TotalSeconds < 60) return "less than a minute";
            if (t.TotalMinutes < 60)
            {
                int m = (int)Math.Ceiling(t.TotalMinutes);
                return m == 1 ? "1 minute" : m + " minutes";
            }
            int h = (int)t.TotalHours;
            int mins = t.Minutes;
            return h + (h == 1 ? " hour" : " hours") + (mins > 0 ? " " + mins + " min" : "");
        }

        public static string Plural(int n, string singular, string plural = null)
        {
            return n.ToString("N0", CultureInfo.CurrentCulture) + " " + (n == 1 ? singular : (plural ?? singular + "s"));
        }
    }
}
