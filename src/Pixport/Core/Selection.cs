using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Pixport.Core
{
    /// <summary>How much of the phone's library to back up.</summary>
    public enum BackupAmount
    {
        Everything = 0,

        /// <summary>A percentage of the library's total size, counted from the oldest or newest item.</summary>
        Percentage = 1,

        /// <summary>As many items as fit in the free space, counted from the oldest or newest item.</summary>
        AsMuchAsFits = 2,
    }

    /// <summary>Which stretch of the library a backup covered (filled in as the backup runs).</summary>
    public sealed class SelectionSummary
    {
        public BackupAmount Amount { get; set; }
        public int Percent { get; set; }
        public bool NewestFirst { get; set; }

        /// <summary>True when the whole phone was read (the totals below then cover the whole library).</summary>
        public bool ListingComplete { get; set; }

        /// <summary>True when the backup stopped because the drive was full.</summary>
        public bool StoppedBecauseFull { get; set; }

        public int TotalItems { get; set; }
        public long TotalBytes { get; set; }
        public DateTime? TotalFrom { get; set; }
        public DateTime? TotalTo { get; set; }

        /// <summary>Items covered by this backup: copied now, or already backed up earlier.</summary>
        public int TakenItems { get; set; }
        public long TakenBytes { get; set; }
        public DateTime? TakenFrom { get; set; }
        public DateTime? TakenTo { get; set; }

        /// <summary>Items read from the phone but not covered (-1 if the phone wasn't read to the end).</summary>
        public int LeftItems => ListingComplete ? TotalItems - TakenItems : -1;

        public void AddRead(DeviceFile f)
        {
            TotalItems++;
            TotalBytes += Math.Max(0, f.Size);
            Widen(LibrarySelector.SortDate(f), ref totalFrom, ref totalTo);
            TotalFrom = totalFrom; TotalTo = totalTo;
        }

        public void AddTaken(DeviceFile f)
        {
            TakenItems++;
            TakenBytes += Math.Max(0, f.Size);
            Widen(LibrarySelector.SortDate(f), ref takenFrom, ref takenTo);
            TakenFrom = takenFrom; TakenTo = takenTo;
        }

        private DateTime? totalFrom, totalTo, takenFrom, takenTo;

        private static void Widen(DateTime? d, ref DateTime? from, ref DateTime? to)
        {
            if (!d.HasValue) return;
            if (!from.HasValue || d < from) from = d;
            if (!to.HasValue || d > to) to = d;
        }

        /// <summary>"oldest 50%" / "newest items that fit" / "everything".</summary>
        public string ShortName
        {
            get
            {
                string end = NewestFirst ? "newest" : "oldest";
                switch (Amount)
                {
                    case BackupAmount.Percentage: return end + " " + Percent.ToString(CultureInfo.InvariantCulture) + "%";
                    case BackupAmount.AsMuchAsFits: return end + " items that fit";
                    default: return "everything";
                }
            }
        }

        public static string Range(DateTime? from, DateTime? to)
        {
            if (!from.HasValue || !to.HasValue) return "unknown dates";
            var c = CultureInfo.CurrentCulture;
            string a = from.Value.ToString("MMM yyyy", c), b = to.Value.ToString("MMM yyyy", c);
            return a == b ? a : a + " - " + b;
        }

        /// <summary>One or two sentences for the result screen.</summary>
        public string Describe()
        {
            string text = "This backup covered the " + ShortName + " of your library: " +
                          Naming.Plural(TakenItems, "item") + " (" + Naming.FormatBytes(TakenBytes) + "), taken " + Range(TakenFrom, TakenTo) + ".";
            if (StoppedBecauseFull) text += " The drive is now full.";
            if (LeftItems > 0) text += " " + Naming.Plural(LeftItems, "item is", "items are") + " left for a later backup.";
            else if (LeftItems < 0) text += " The rest is left for a later backup.";
            return text;
        }
    }

    /// <summary>Date ordering used for partial backups.</summary>
    public static class LibrarySelector
    {
        /// <summary>Date used for ordering: the phone's date, else the iPhone folder name (e.g. "202405__").</summary>
        public static DateTime? SortDate(DeviceFile file) => Naming.Choose(null, file).Value;

        /// <summary>
        /// Sorts items by date from the chosen end (ties keep the phone's order); items without a date always come last.
        /// </summary>
        public static List<DeviceFile> Order(IList<DeviceFile> files, bool newestFirst)
        {
            var dated = new List<Entry>();
            var undated = new List<DeviceFile>();
            for (int i = 0; i < files.Count; i++)
            {
                var d = SortDate(files[i]);
                if (d.HasValue) dated.Add(new Entry { File = files[i], Date = d.Value, Index = i });
                else undated.Add(files[i]);
            }
            var ordered = newestFirst
                ? dated.OrderByDescending(e => e.Date).ThenBy(e => e.Index).Select(e => e.File).ToList()
                : dated.OrderBy(e => e.Date).ThenBy(e => e.Index).Select(e => e.File).ToList();
            ordered.AddRange(undated);
            return ordered;
        }

        private sealed class Entry
        {
            public DeviceFile File;
            public DateTime Date;
            public int Index;
        }
    }
}
