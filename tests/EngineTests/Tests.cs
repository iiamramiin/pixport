using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Pixport.Core;

namespace Pixport.Tests
{
    // ------------------------------------------------------------------ simulated phone

    sealed class FakeItem
    {
        public string Path;
        public byte[] Data;
        public DateTime? DeviceDate;
        public long? ReportedSize;
        public int FailFirstN;
        public bool AlwaysFail;
        public bool CutOffWithError;
        public bool ShortWithoutError;
        public bool Disconnect;
        public int Opens;
        public bool Deleted;
    }

    sealed class FakeDisconnect : Exception { public FakeDisconnect() : base("The device is not connected.") { } }

    sealed class FakeSession : IDeviceSession
    {
        public readonly List<FakeItem> Items = new List<FakeItem>();
        public bool Alive = true;
        public Action<DeviceFile> OnOpen;
        public int ThrowDuringScanAfter = -1;
        /// <summary>What happened, in order: "list FOLDER", "copy NAME", "listing done".</summary>
        public readonly List<string> Events = new List<string>();
        private int foldersTotal, foldersDone;

        public string DisplayName => "Test iPhone";
        public double ListingFraction => foldersTotal == 0 ? 0 : (double)foldersDone / foldersTotal;

        public IEnumerable<DeviceFile> EnumerateFiles(CancellationToken ct, bool newestFoldersFirst)
        {
            // Like the real phone: one folder at a time, folders in name order (reversed for "newest first").
            var folders = Items.GroupBy(i => i.Path.Substring(0, i.Path.LastIndexOf('\\'))).OrderBy(g => g.Key, StringComparer.Ordinal).ToList();
            if (newestFoldersFirst) folders.Reverse();
            foldersTotal = folders.Count;
            foldersDone = 0;
            int n = 0;
            foreach (var folder in folders)
            {
                Events.Add("list " + folder.Key.Substring(folder.Key.LastIndexOf('\\') + 1));
                foreach (var it in folder.Where(x => !x.Deleted))
                {
                    if (ThrowDuringScanAfter >= 0 && n++ >= ThrowDuringScanAfter) { Alive = false; throw new FakeDisconnect(); }
                    yield return new DeviceFile(it.Path, null, it.ReportedSize ?? it.Data.Length, it.DeviceDate, it);
                }
                foldersDone++;
            }
            Events.Add("listing done");
        }

        public Stream OpenRead(DeviceFile file)
        {
            var it = (FakeItem)file.Handle;
            it.Opens++;
            Events.Add("copy " + file.Name);
            OnOpen?.Invoke(file);
            if (!Alive || it.Disconnect) { Alive = false; throw new FakeDisconnect(); }
            if (it.AlwaysFail || it.Opens <= it.FailFirstN)
            {
                if (OutOfStepAfterError && leftover == null) leftover = it.Data;
                throw new IOException("The system cannot read from the specified device.");
            }
            if (leftover != null)
            {
                var stale = leftover;
                leftover = it.Data;
                return new MemoryStream(stale, false);
            }
            if (it.CutOffWithError) return new FailingStream(it.Data, it.Data.Length / 2);
            if (it.ShortWithoutError) return new MemoryStream(it.Data, 0, it.Data.Length / 2, false);
            return new MemoryStream(it.Data, false);
        }

        /// <summary>Like iOS may do: deleting one part of a photo (IMG_0001.HEIC) also removes IMG_0001.MOV / IMG_E0001.HEIC.</summary>
        public bool DeleteRemovesWholeAsset = true;
        /// <summary>Like an iPhone with iCloud Photos on: deletes are refused.</summary>
        public bool RefuseDeletes;
        public int DeleteCalls;
        /// <summary>Like the real iPhone after an interrupted read: every later request returns the previous request's data.</summary>
        public bool OutOfStepAfterError;
        private byte[] leftover;

        public bool TryDelete(DeviceFile file, out string error)
        {
            DeleteCalls++;
            error = null;
            var it = (FakeItem)file.Handle;
            Events.Add("delete " + file.Name);
            if (!Alive) { error = "not connected"; return false; }
            if (RefuseDeletes) { error = "Access denied"; return false; }
            it.Deleted = true;
            if (DeleteRemovesWholeAsset)
            {
                string Num(string path) { var stem = System.IO.Path.GetFileNameWithoutExtension(path); int i = stem.Length; while (i > 0 && char.IsDigit(stem[i - 1])) i--; return stem.Substring(i); }
                string Dir(string path) => path.Substring(0, path.LastIndexOf('\\'));
                foreach (var other in Items)
                    if (Dir(other.Path) == Dir(it.Path) && Num(other.Path) == Num(it.Path)) other.Deleted = true;
            }
            return true;
        }

        public bool IsDisconnectError(Exception error) => error is FakeDisconnect;
        public bool IsAlive() => Alive;
        public void Dispose() { }
    }

    sealed class FailingStream : Stream
    {
        private readonly byte[] data; private readonly int failAt; private int pos;
        public FailingStream(byte[] data, int failAt) { this.data = data; this.failAt = failAt; }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (pos >= failAt) throw new IOException("Transfer interrupted.");
            int n = Math.Min(count, failAt - pos);
            Array.Copy(data, pos, buffer, offset, n);
            pos += n;
            return n;
        }
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => data.Length; public override long Position { get => pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    }

    sealed class SyncProgress : IProgress<BackupProgress>
    {
        public readonly List<BackupProgress> Reports = new List<BackupProgress>();
        public void Report(BackupProgress value) => Reports.Add(value);
    }

    // ------------------------------------------------------------------ tests

    static class Program
    {
        static int failures, checks;
        static string assets;
        const string Dcim = @"\Internal Storage\DCIM\";

        static void Check(bool ok, string what)
        {
            checks++;
            if (!ok) { failures++; Console.WriteLine("   FAIL: " + what); }
        }

        static void Eq<T>(T expected, T actual, string what) =>
            Check(EqualityComparer<T>.Default.Equals(expected, actual), $"{what}: expected <{expected}> got <{actual}>");

        static byte[] A(string name) => File.ReadAllBytes(Path.Combine(assets, name));

        static string NewDest()
        {
            var d = Path.Combine(Path.GetTempPath(), "pb-test-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(d);
            return d;
        }

        static BackupResult Run(FakeSession s, string dest, Action<BackupOptions> tweak = null, CancellationToken ct = default, SyncProgress progress = null)
        {
            var o = new BackupOptions { Destination = dest, RetryDelay = TimeSpan.FromMilliseconds(5) };
            tweak?.Invoke(o);
            return new BackupEngine(new ConsoleLog()).Run(s, o, progress, ct);
        }

        static string P(string dest, params string[] parts) => Path.Combine(new[] { dest }.Concat(parts).ToArray());

        static List<string> AllFiles(string dest) => Directory.GetFiles(dest, "*", SearchOption.AllDirectories)
            .Where(f => !f.Contains(BackupEngine.StateFolderName)).Select(f => Path.GetRelativePath(dest, f)).OrderBy(x => x).ToList();

        static FakeSession StandardPhone()
        {
            var s = new FakeSession();
            s.Items.Add(new FakeItem { Path = Dcim + @"100APPLE\IMG_0001.JPG", Data = A("jpeg_exif.jpg") });
            s.Items.Add(new FakeItem { Path = Dcim + @"100APPLE\IMG_0002.HEIC", Data = A("heic_exif.heic") });
            s.Items.Add(new FakeItem { Path = Dcim + @"100APPLE\IMG_0002.AAE", Data = new byte[] { 60, 63, 120 } });
            s.Items.Add(new FakeItem { Path = Dcim + @"100APPLE\IMG_0003.MOV", Data = A("video.mov") });
            s.Items.Add(new FakeItem { Path = Dcim + @"100APPLE\IMG_0004.PNG", Data = A("png_nodate.png"), DeviceDate = new DateTime(2020, 1, 15, 14, 0, 0) });
            s.Items.Add(new FakeItem { Path = Dcim + @"202405__\IMG_0005.JPG", Data = A("jpeg_nodate.jpg") });
            s.Items.Add(new FakeItem { Path = Dcim + @"100APPLE\IMG_0006.JPG", Data = A("jpeg_nodate.jpg").Concat(new byte[] { 0 }).ToArray(), DeviceDate = new DateTime(1, 1, 1) });
            s.Items.Add(new FakeItem { Path = Dcim + @"100APPLE\IMG_0007.JPG", Data = A("jpeg_exif_le.jpg") });
            s.Items.Add(new FakeItem { Path = Dcim + @"100APPLE\IMG_0008.MOV", Data = A("video_2005.mov") });
            s.Items.Add(new FakeItem { Path = Dcim + @"100APPLE\IMG_0009.MP4", Data = A("video_faststart.mp4") });
            return s;
        }

        /// <summary>10 photos of exactly 10,000 bytes each; the phone lists them out of date order.</summary>
        static FakeSession TimelinePhone()
        {
            var dates = new[] { "2021-01", "2023-05", "2021-06", "2024-02", "2022-03", "2025-07", "2022-11", "2026-01", "2023-01", "2024-09" };
            var baseData = A("jpeg_nodate.jpg");
            var s = new FakeSession();
            for (int i = 0; i < dates.Length; i++)
            {
                var data = new byte[10_000];
                Array.Copy(baseData, data, Math.Min(baseData.Length, data.Length));
                var parts = dates[i].Split('-');
                s.Items.Add(new FakeItem
                {
                    Path = Dcim + $@"100APPLE\IMG_{i + 1:0000}.JPG",
                    Data = data,
                    DeviceDate = new DateTime(int.Parse(parts[0]), int.Parse(parts[1]), 10),
                });
            }
            return s;
        }

        /// <summary>12 photos of 10,000 bytes, two per month folder (2021 and 2026), folders added out of order.</summary>
        static FakeSession MonthFolderPhone()
        {
            var months = new[] { "202105", "202601", "202101", "202611", "202103", "202605" };
            var baseData = A("jpeg_nodate.jpg");
            var s = new FakeSession();
            foreach (var m in months)
            {
                int year = int.Parse(m.Substring(0, 4)), month = int.Parse(m.Substring(4, 2));
                foreach (var day in new[] { 5, 20 })
                {
                    var data = new byte[10_000];
                    Array.Copy(baseData, data, baseData.Length);
                    int n = (year - 2021) * 100 + month * 2 + (day == 5 ? 0 : 1) + 99; // unique, e.g. IMG_0101.JPG
                    s.Items.Add(new FakeItem
                    {
                        Path = Dcim + m + @"__\IMG_" + n.ToString("0000") + ".JPG",
                        Data = data,
                        DeviceDate = new DateTime(year, month, day),
                    });
                }
            }
            return s;
        }

        static void Test(string name, Action body)
        {
            int before = failures;
            Console.WriteLine("-- " + name);
            try { body(); }
            catch (Exception ex) { failures++; Console.WriteLine("   FAIL (exception): " + ex); }
            if (failures == before) Console.WriteLine("   ok");
        }

        static int Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--dates")
            {
                // Ad-hoc check against real camera files: EngineTests --dates file1 file2 ...
                foreach (var f in args.Skip(1))
                    Console.WriteLine($"{Path.GetFileName(f),-26} {MediaInspector.TryReadDateTaken(f)?.ToString("yyyy:MM:dd HH:mm:ss") ?? "(none)"}  complete={MediaInspector.LooksComplete(f)}");
                return 0;
            }
            assets = Path.Combine(AppContext.BaseDirectory, "assets");
            Console.WriteLine("Local time zone: " + TimeZoneInfo.Local.Id);

            Test("MediaInspector reads dates from real files", () =>
            {
                Eq(new DateTime(2021, 7, 4, 10, 30, 0), MediaInspector.TryReadDateTaken(Path.Combine(assets, "jpeg_exif.jpg")), "JPEG EXIF (big-endian)");
                Eq(new DateTime(2016, 9, 28, 18, 18, 5), MediaInspector.TryReadDateTaken(Path.Combine(assets, "jpeg_exif_le.jpg")), "JPEG EXIF (little-endian)");
                Eq(new DateTime(2022, 12, 25, 8, 15, 0), MediaInspector.TryReadDateTaken(Path.Combine(assets, "heic_exif.heic")), "HEIC EXIF");
                Eq(new DateTime(2023, 3, 10, 12, 0, 0, DateTimeKind.Utc).ToLocalTime(), MediaInspector.TryReadDateTaken(Path.Combine(assets, "video.mov")), "MOV mvhd");
                Eq(new DateTime(2024, 1, 20, 23, 30, 0, DateTimeKind.Utc).ToLocalTime(), MediaInspector.TryReadDateTaken(Path.Combine(assets, "video_faststart.mp4")), "MP4 mvhd (faststart)");
                Eq(new DateTime(2005, 8, 11, 14, 3, 54, DateTimeKind.Utc).ToLocalTime(), MediaInspector.TryReadDateTaken(Path.Combine(assets, "video_2005.mov")), "MOV from 2005");
                Eq((DateTime?)null, MediaInspector.TryReadDateTaken(Path.Combine(assets, "png_nodate.png")), "PNG has no date");
                Eq((DateTime?)null, MediaInspector.TryReadDateTaken(Path.Combine(assets, "jpeg_nodate.jpg")), "JPEG without EXIF");
                Eq((DateTime?)null, MediaInspector.TryReadDateTaken(Path.Combine(assets, "heic_nodate.heic")), "HEIC without EXIF");

                // Garbage / truncated inputs must not throw
                var tmp = Path.GetTempFileName();
                foreach (var a in Directory.GetFiles(assets))
                {
                    var bytes = File.ReadAllBytes(a);
                    for (int cut = 0; cut < bytes.Length; cut += Math.Max(1, bytes.Length / 37))
                    {
                        File.WriteAllBytes(tmp, bytes.Take(cut).ToArray());
                        MediaInspector.TryReadDateTaken(tmp);
                        MediaInspector.LooksComplete(tmp);
                    }
                    var rnd = new Random(42);
                    for (int i = 0; i < 30; i++)
                    {
                        var copy = (byte[])bytes.Clone();
                        for (int k = 0; k < 8; k++) copy[rnd.Next(copy.Length)] = (byte)rnd.Next(256);
                        File.WriteAllBytes(tmp, copy);
                        MediaInspector.TryReadDateTaken(tmp);
                        MediaInspector.LooksComplete(tmp);
                    }
                }
                File.Delete(tmp);
            });

            Test("MediaInspector completeness check", () =>
            {
                var tmp = Path.GetTempFileName();
                foreach (var name in new[] { "jpeg_exif.jpg", "jpeg_exif_le.jpg", "heic_exif.heic", "video.mov", "video_faststart.mp4", "video_2005.mov" })
                {
                    var bytes = A(name);
                    Check(MediaInspector.LooksComplete(Path.Combine(assets, name)), name + " should look complete");
                    File.WriteAllBytes(tmp, bytes.Take(bytes.Length / 2).ToArray());
                    Check(!MediaInspector.LooksComplete(tmp), name + " cut in half should look incomplete");
                    File.WriteAllBytes(tmp, bytes.Take(bytes.Length - 3).ToArray());
                    Check(!MediaInspector.LooksComplete(tmp), name + " missing 3 bytes should look incomplete");
                }
                File.Delete(tmp);
            });

            Test("Naming helpers", () =>
            {
                Eq("_CON.JPG", Naming.SanitizeName("CON.JPG"), "reserved name");
                Eq("a_b.jpg", Naming.SanitizeName("a:b.jpg"), "invalid char");
                Eq("IMG_0001 (2).HEIC", Naming.NumberedName("IMG_0001.HEIC", 2), "numbered");
                Eq(new DateTime(2024, 5, 1), Naming.DateFromFolderName("202405__"), "iOS month folder");
                Eq((DateTime?)null, Naming.DateFromFolderName("100APPLE"), "classic folder has no date");
                Eq(MediaKind.Sidecar, MediaKinds.Classify("IMG_0001.AAE"), "AAE is sidecar");
                Eq(MediaKind.Photo, MediaKinds.Classify("IMG_0001.heic"), "heic is photo");
                Eq(MediaKind.Video, MediaKinds.Classify("IMG_0001.MOV"), "mov is video");
            });

            string dest1 = NewDest();
            Test("Fresh backup sorts into Year\\Year-Month folders", () =>
            {
                var s = StandardPhone();
                var progress = new SyncProgress();
                var r = Run(s, dest1, progress: progress);
                Eq(BackupOutcome.Completed, r.Outcome, "outcome");
                Eq(9, r.Found, "found (AAE excluded)");
                Eq(9, r.Copied, "copied");
                Eq(0, r.Failed, "failed");
                string mov = new DateTime(2023, 3, 10, 12, 0, 0, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM");
                string mp4 = new DateTime(2024, 1, 20, 23, 30, 0, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM");
                string movOld = new DateTime(2005, 8, 11, 14, 3, 54, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM");
                var expected = new[]
                {
                    P("2021", "2021-07", "IMG_0001.JPG"),
                    P("2022", "2022-12", "IMG_0002.HEIC"),
                    P(mov.Substring(0, 4), mov, "IMG_0003.MOV"),
                    P("2020", "2020-01", "IMG_0004.PNG"),
                    P("2024", "2024-05", "IMG_0005.JPG"),
                    P(Naming.UnknownDateFolder, "IMG_0006.JPG"),
                    P("2016", "2016-09", "IMG_0007.JPG"),
                    P(movOld.Substring(0, 4), movOld, "IMG_0008.MOV"),
                    P(mp4.Substring(0, 4), mp4, "IMG_0009.MP4"),
                }.Select(x => x.TrimStart(Path.DirectorySeparatorChar)).OrderBy(x => x).ToList();
                var actual = AllFiles(dest1);
                Check(expected.SequenceEqual(actual), "files:\n      expected " + string.Join(", ", expected) + "\n      actual   " + string.Join(", ", actual));
                foreach (var it in s.Items.Where(i => !i.Path.EndsWith(".AAE")))
                {
                    var name = it.Path.Substring(it.Path.LastIndexOf('\\') + 1);
                    var match = Directory.GetFiles(dest1, name, SearchOption.AllDirectories).Single();
                    Check(File.ReadAllBytes(match).SequenceEqual(it.Data), "content identical: " + name);
                }
                Eq(new DateTime(2021, 7, 4, 10, 30, 0), File.GetLastWriteTime(Path.Combine(dest1, "2021", "2021-07", "IMG_0001.JPG")), "file date set from EXIF");
                Check(Directory.GetFiles(dest1, "*.part", SearchOption.AllDirectories).Length == 0, "no temp files left");
                var idx = File.ReadAllLines(Path.Combine(dest1, BackupEngine.StateFolderName, BackupIndex.FileName)).Where(l => !l.StartsWith("#")).ToList();
                Eq(9, idx.Count, "index entries");
                var last = progress.Reports.Last();
                Eq(BackupStage.Finished, last.Stage, "last progress stage");
                Eq(last.BytesToCopy, last.BytesDone, "progress reaches 100%");
                Check(progress.Reports.Any(p => p.Stage == BackupStage.Scanning), "scanning progress reported");
            });

            Test("Second run copies nothing new", () =>
            {
                var r = Run(StandardPhone(), dest1);
                Eq(BackupOutcome.Completed, r.Outcome, "outcome");
                Eq(0, r.Copied, "copied");
                Eq(9, r.AlreadyBackedUp, "already backed up");
            });

            Test("New photo on the phone: only that one is copied", () =>
            {
                var s = StandardPhone();
                s.Items.Add(new FakeItem { Path = Dcim + @"100APPLE\IMG_0010.JPG", Data = A("jpeg_exif.jpg").Concat(new byte[] { 0, 0 }).ToArray() });
                var r = Run(s, dest1);
                Eq(1, r.Copied, "copied");
                Eq(9, r.AlreadyBackedUp, "already backed up");
            });

            Test("Deleted index: existing files are recognised, not duplicated", () =>
            {
                File.Delete(Path.Combine(dest1, BackupEngine.StateFolderName, BackupIndex.FileName));
                var s = StandardPhone();
                var r = Run(s, dest1);
                Eq(0, r.Copied, "copied");
                Eq(9, r.AlreadyBackedUp, "already backed up");
                Eq(10, AllFiles(dest1).Count, "no duplicates created");
                Eq(0, s.Items.Single(i => i.Path.EndsWith("IMG_0004.PNG")).Opens, "PNG with matching device date not even downloaded");
            });

            Test("'Only new' off: user-deleted backup files are copied again", () =>
            {
                File.Delete(Path.Combine(dest1, "2021", "2021-07", "IMG_0001.JPG"));
                var r1 = Run(StandardPhone(), dest1);
                Eq(0, r1.Copied, "only-new on: deleted file stays deleted");
                var r2 = Run(StandardPhone(), dest1, o => o.OnlyNew = false);
                Eq(1, r2.Copied, "only-new off: restored");
                Check(File.Exists(Path.Combine(dest1, "2021", "2021-07", "IMG_0001.JPG")), "file restored");
                Eq(10, AllFiles(dest1).Count, "still no duplicates");
            });

            Test("Same name, different photo: kept side by side", () =>
            {
                var d = NewDest();
                var s = new FakeSession();
                s.Items.Add(new FakeItem { Path = Dcim + @"100APPLE\IMG_0001.JPG", Data = A("jpeg_exif.jpg") });
                s.Items.Add(new FakeItem { Path = Dcim + @"101APPLE\IMG_0001.JPG", Data = A("jpeg_exif_le.jpg") });
                var r = Run(s, d, o => o.Layout = FolderLayout.SingleFolder);
                Eq(2, r.Copied, "copied");
                Check(AllFiles(d).SequenceEqual(new[] { "IMG_0001 (2).JPG", "IMG_0001.JPG" }), "names: " + string.Join(", ", AllFiles(d)));
            });

            Test("Other layouts", () =>
            {
                var d = NewDest();
                Run(StandardPhone(), d, o => o.Layout = FolderLayout.SameAsDevice);
                Check(File.Exists(P(d, "100APPLE", "IMG_0001.JPG")), "same-as-device: 100APPLE");
                Check(File.Exists(P(d, "202405__", "IMG_0005.JPG")), "same-as-device: 202405__");
                var d2 = NewDest();
                Run(StandardPhone(), d2, o => o.Layout = FolderLayout.ByDay);
                Check(File.Exists(P(d2, "2021", "2021-07-04", "IMG_0001.JPG")), "by day");
                Check(File.Exists(P(d2, "2024", "2024-05", "IMG_0005.JPG")), "by day falls back to month for folder-only dates");
            });

            Test("Filters", () =>
            {
                var d = NewDest();
                var r = Run(StandardPhone(), d, o => o.Filter = ContentFilter.PhotosOnly);
                Eq(6, r.Copied, "photos only");
                Check(!AllFiles(d).Any(f => f.EndsWith(".MOV") || f.EndsWith(".MP4")), "no videos");
                var d2 = NewDest();
                var r2 = Run(StandardPhone(), d2, o => o.Filter = ContentFilter.VideosOnly);
                Eq(3, r2.Copied, "videos only");
            });

            Test("Temporary errors are retried", () =>
            {
                var d = NewDest();
                var s = new FakeSession();
                var it = new FakeItem { Path = Dcim + @"100APPLE\IMG_0001.JPG", Data = A("jpeg_exif.jpg"), FailFirstN = 2 };
                s.Items.Add(it);
                var r = Run(s, d);
                Eq(1, r.Copied, "copied after retries");
                Eq(3, it.Opens, "attempts");
            });

            Test("A file that always fails doesn't stop the rest, and is retried next time", () =>
            {
                var d = NewDest();
                var s = StandardPhone();
                var bad = s.Items.Single(i => i.Path.EndsWith("IMG_0003.MOV"));
                bad.AlwaysFail = true;
                var r = Run(s, d);
                Eq(BackupOutcome.Completed, r.Outcome, "outcome");
                Eq(8, r.Copied, "copied");
                Eq(1, r.Failed, "failed");
                Check(r.FailedItems.Single().Contains("IMG_0003.MOV"), "failed item listed");
                bad.AlwaysFail = false;
                var r2 = Run(s, d);
                Eq(1, r2.Copied, "retried on next run");
                Eq(0, r2.Failed, "no failures on next run");
            });

            Test("Interrupted transfer never leaves a partial file", () =>
            {
                var d = NewDest();
                var s = new FakeSession();
                s.Items.Add(new FakeItem { Path = Dcim + @"100APPLE\IMG_0001.MOV", Data = A("video.mov"), CutOffWithError = true });
                s.Items.Add(new FakeItem { Path = Dcim + @"100APPLE\IMG_0002.JPG", Data = A("jpeg_exif.jpg"), ShortWithoutError = true });
                var r = Run(s, d);
                Eq(2, r.Failed, "both failed (the second stops the run)");
                Eq(BackupOutcome.DeviceLost, r.Outcome, "stopped at the short file");
                Eq(0, AllFiles(d).Count, "nothing written");
                Eq(0, Directory.GetFiles(d, "*.part", SearchOption.AllDirectories).Length, "no temp files");
            });

            Test("Size differs from what the phone listed: never accepted, the run stops", () =>
            {
                var d = NewDest();
                var s = new FakeSession();
                var data = A("jpeg_exif.jpg");
                s.Items.Add(new FakeItem { Path = Dcim + @"100APPLE\IMG_0001.HEIC", Data = data, ReportedSize = data.Length + 5000 });
                s.Items.Add(new FakeItem { Path = Dcim + @"100APPLE\IMG_0002.JPG", Data = A("jpeg_exif_le.jpg") });
                var r = Run(s, d);
                Eq(BackupOutcome.DeviceLost, r.Outcome, "stopped");
                Eq(0, r.Copied, "nothing copied");
                Eq(0, AllFiles(d).Count, "nothing saved");
                Check(r.Message.Contains("didn't match"), "message: " + r.Message);
            });

            Test("Phone unplugged mid-backup: stops cleanly, resumes later", () =>
            {
                var d = NewDest();
                var s = StandardPhone();
                s.Items.Single(i => i.Path.EndsWith("IMG_0003.MOV")).Disconnect = true; // copy order: 0004(dated), 0001, 0002, 0003...
                var r = Run(s, d);
                Eq(BackupOutcome.DeviceLost, r.Outcome, "outcome");
                Eq(3, r.Copied, "copied before unplug");
                var s2 = StandardPhone();
                var r2 = Run(s2, d);
                Eq(BackupOutcome.Completed, r2.Outcome, "second run outcome");
                Eq(6, r2.Copied, "rest copied");
                Eq(3, r2.AlreadyBackedUp, "first three skipped");
                Eq(9, AllFiles(d).Count, "all present, no duplicates");
            });

            Test("Phone unplugged while listing files", () =>
            {
                var s = StandardPhone();
                s.ThrowDuringScanAfter = 4;
                var r = Run(s, NewDest());
                Eq(BackupOutcome.DeviceLost, r.Outcome, "outcome");
                Eq(0, r.Copied, "nothing copied");
            });

            Test("Cancel: stops after the current file, resumes later", () =>
            {
                var d = NewDest();
                var s = StandardPhone();
                var cts = new CancellationTokenSource();
                int opened = 0;
                s.OnOpen = f => { if (++opened == 3) cts.Cancel(); };
                var r = Run(s, d, ct: cts.Token);
                Eq(BackupOutcome.Cancelled, r.Outcome, "outcome");
                Eq(3, r.Copied, "the file being copied when Stop was pressed is finished, then it stops");
                Eq(3, AllFiles(d).Count, "files present");
                Eq(0, Directory.GetFiles(d, "*.part", SearchOption.AllDirectories).Length, "no temp files");
                var r2 = Run(StandardPhone(), d);
                Eq(6, r2.Copied, "rest copied on resume");
            });

            Test("Too many failures in a row: gives up", () =>
            {
                var s = new FakeSession();
                for (int i = 0; i < 40; i++)
                    s.Items.Add(new FakeItem { Path = Dcim + $@"100APPLE\IMG_{i:0000}.JPG", Data = A("jpeg_exif.jpg"), AlwaysFail = true });
                var r = Run(s, NewDest(), o => { o.MaxAttempts = 1; o.MaxConsecutiveFailures = 10; });
                Eq(BackupOutcome.DeviceLost, r.Outcome, "outcome");
                Eq(10, r.Failed, "stopped after 10");
            });

            Test("Not enough disk space: nothing copied", () =>
            {
                var d = NewDest();
                var r = Run(StandardPhone(), d, o => o.FreeSpaceProvider = _ => 1000);
                Eq(BackupOutcome.NotEnoughSpace, r.Outcome, "outcome");
                Eq(0, AllFiles(d).Count, "nothing written");
                Check(r.Message.Contains("free"), "message mentions free space");
            });

            Test("Empty / locked phone", () =>
            {
                var r = Run(new FakeSession(), NewDest());
                Eq(BackupOutcome.NothingFound, r.Outcome, "outcome");
            });

            Test("Index survives a half-written last line", () =>
            {
                var d = NewDest();
                var s = new FakeSession();
                s.Items.Add(new FakeItem { Path = Dcim + @"100APPLE\IMG_0001.JPG", Data = A("jpeg_exif.jpg") });
                Run(s, d);
                var idxPath = Path.Combine(d, BackupEngine.StateFolderName, BackupIndex.FileName);
                File.AppendAllText(idxPath, "IMG_9999.JPG|12");   // simulated crash mid-write
                s.Items.Add(new FakeItem { Path = Dcim + @"100APPLE\IMG_0002.JPG", Data = A("jpeg_exif_le.jpg") });
                var r = Run(s, d);
                Eq(1, r.Copied, "copied");
                var lines = File.ReadAllLines(idxPath).Where(l => !l.StartsWith("#")).ToList();
                Check(lines.Any(l => l.StartsWith("IMG_0002.JPG|")), "new entry on its own line");
                Eq(3, lines.Count, "line count (incl. the broken one)");
                var r2 = Run(s, d);
                Eq(0, r2.Copied, "nothing copied on third run");
            });

            Test("Unwritable destination is reported", () =>
            {
                var d = NewDest();
                var blocker = Path.Combine(d, "file-not-folder");
                File.WriteAllText(blocker, "x");
                var r = Run(StandardPhone(), Path.Combine(blocker, "sub"));
                Eq(BackupOutcome.Failed, r.Outcome, "outcome");
                Check(r.Message.StartsWith("Can't write"), "message: " + r.Message);
            });

            // ---------------------------------------------------------- partial backups

            Test("Partial: oldest 50% by size, copied oldest first", () =>
            {
                var d = NewDest();
                var s = TimelinePhone();
                var opened = new List<string>();
                s.OnOpen = f => opened.Add(f.Name);
                var r = Run(s, d, o => { o.Amount = BackupAmount.Percentage; o.Percent = 50; });
                Eq(BackupOutcome.Completed, r.Outcome, "outcome");
                var sel = r.Selection;
                Check(sel.ListingComplete, "whole phone read");
                Eq(10, sel.TotalItems, "total items");
                Eq(100_000L, sel.TotalBytes, "total bytes");
                Eq(5, sel.TakenItems, "covered items");
                Eq(50_000L, sel.TakenBytes, "covered bytes");
                Eq(new DateTime(2021, 1, 10), sel.TakenFrom, "covered from");
                Eq(new DateTime(2023, 1, 10), sel.TakenTo, "covered to");
                Eq(new DateTime(2026, 1, 10), sel.TotalTo, "library ends");
                Eq(5, sel.LeftItems, "left for later");
                Eq(5, r.Copied, "copied");
                Check(opened.SequenceEqual(new[] { "IMG_0001.JPG", "IMG_0003.JPG", "IMG_0005.JPG", "IMG_0007.JPG", "IMG_0009.JPG" }),
                      "copied oldest first: " + string.Join(", ", opened));
                Check(sel.Describe().Contains("oldest 50%"), "description: " + sel.Describe());
                if (Environment.GetEnvironmentVariable("PB_SHOW_PREVIEW") == "1") Console.WriteLine(sel.Describe());

                // Later, on the same folder: the newest 50% fills in exactly the rest...
                var r2 = Run(TimelinePhone(), d, o => { o.Amount = BackupAmount.Percentage; o.Percent = 50; o.NewestFirst = true; });
                Eq(5, r2.Copied, "newest 50% copies the other half");
                Eq(10, AllFiles(d).Count, "whole library present");
                // ...and "everything" then has nothing left to do.
                var r3 = Run(TimelinePhone(), d);
                Eq(0, r3.Copied, "everything: nothing left");
                Eq(10, r3.AlreadyBackedUp, "everything: all already backed up");
            });

            Test("Partial: newest 30%, copied newest first", () =>
            {
                var s = TimelinePhone();
                var opened = new List<string>();
                s.OnOpen = f => opened.Add(f.Name);
                var r = Run(s, NewDest(), o => { o.Amount = BackupAmount.Percentage; o.Percent = 30; o.NewestFirst = true; });
                Eq(3, r.Copied, "copied");
                Check(opened.SequenceEqual(new[] { "IMG_0008.JPG", "IMG_0006.JPG", "IMG_0010.JPG" }), "newest first: " + string.Join(", ", opened));
                Eq(new DateTime(2024, 9, 10), r.Selection.TakenFrom, "range starts");
                Eq(new DateTime(2026, 1, 10), r.Selection.TakenTo, "range ends");
                Eq(7, r.Selection.LeftItems, "left for later");
            });

            Test("Partial: as much as fits, oldest first, then continues", () =>
            {
                var d = NewDest();
                var r = Run(TimelinePhone(), d, o => { o.Amount = BackupAmount.AsMuchAsFits; o.SpaceReserveBytes = 0; o.FreeSpaceProvider = _ => 35_000; });
                Eq(BackupOutcome.Completed, r.Outcome, "outcome");
                Eq(3, r.Copied, "3 x 10 KB fit in 35 KB");
                Check(r.Selection.StoppedBecauseFull, "stopped because full");
                Check(File.Exists(P(d, "2021", "2021-01", "IMG_0001.JPG")) && File.Exists(P(d, "2022", "2022-03", "IMG_0005.JPG")), "oldest three copied");
                // Next time (same free space again, e.g. after moving files away): already-copied items don't use space.
                var r2 = Run(TimelinePhone(), d, o => { o.Amount = BackupAmount.AsMuchAsFits; o.SpaceReserveBytes = 0; o.FreeSpaceProvider = _ => 35_000; });
                Eq(3, r2.Copied, "next three");
                Eq(3, r2.AlreadyBackedUp, "first three skipped");
                Eq(6, r2.Selection.TakenItems, "coverage continues the timeline");
                Eq(new DateTime(2023, 5, 10), r2.Selection.TakenTo, "now up to May 2023");
            });

            Test("Partial: as much as fits respects the safety reserve", () =>
            {
                var r = Run(TimelinePhone(), NewDest(), o => { o.Amount = BackupAmount.AsMuchAsFits; o.SpaceReserveBytes = 20_000; o.FreeSpaceProvider = _ => 55_000; });
                Eq(3, r.Copied, "55 KB free - 20 KB reserve = room for 3");
            });

            Test("Partial: 100% is everything; a tiny % still takes one item", () =>
            {
                var r = Run(TimelinePhone(), NewDest(), o => { o.Amount = BackupAmount.Percentage; o.Percent = 100; });
                Eq(10, r.Copied, "100%");
                var r2 = Run(TimelinePhone(), NewDest(), o => { o.Amount = BackupAmount.Percentage; o.Percent = 1; });
                Eq(1, r2.Copied, "1% of 100 KB is less than one item, still takes the oldest one");
            });

            Test("Partial: a percentage too big for the drive copies what fits, then continues next time", () =>
            {
                var d = NewDest();
                var r = Run(TimelinePhone(), d, o => { o.Amount = BackupAmount.Percentage; o.Percent = 80; o.SpaceReserveBytes = 0; o.FreeSpaceProvider = _ => 50_000; });
                Eq(BackupOutcome.NotEnoughSpace, r.Outcome, "outcome");
                Eq(5, r.Copied, "copied until the drive was full");
                Eq(5, AllFiles(d).Count, "files written");
                var r2 = Run(TimelinePhone(), d, o => { o.Amount = BackupAmount.Percentage; o.Percent = 80; });
                Eq(BackupOutcome.Completed, r2.Outcome, "next run outcome");
                Eq(3, r2.Copied, "the rest of the oldest 80%");
            });

            // ---------------------------------------------------------- copying while reading

            Test("Copying starts long before the whole phone is read", () =>
            {
                var s = MonthFolderPhone();
                var r = Run(s, NewDest());
                Eq(BackupOutcome.Completed, r.Outcome, "outcome");
                Eq(12, r.Copied, "copied");
                if (Environment.GetEnvironmentVariable("PB_SHOW_PREVIEW") == "1") Console.WriteLine("      " + string.Join(" | ", s.Events));
                int firstCopy = s.Events.FindIndex(e => e.StartsWith("copy "));
                int lastFolder = s.Events.IndexOf("list 202611__");
                Check(firstCopy >= 0 && firstCopy < lastFolder, "first copy before the last folder is read: " + string.Join(" | ", s.Events));
                // (the phone starts listing folder 2 to find where folder 1 ends; folder 1 is copied before folder 3 is read)
                Check(s.Events.IndexOf("copy IMG_0101.JPG") < s.Events.IndexOf("list 202105__"), "first folder copied before the third is read");
            });

            Test("Percentage while reading: copies stay inside the final share", () =>
            {
                var s = MonthFolderPhone();
                var d = NewDest();
                var r = Run(s, d, o => { o.Amount = BackupAmount.Percentage; o.Percent = 50; });
                Eq(6, r.Copied, "50% of 12 equal items");
                Eq(new DateTime(2021, 1, 5), r.Selection.TakenFrom, "from");
                Eq(new DateTime(2021, 5, 20), r.Selection.TakenTo, "to (the oldest half: Jan-May 2021)");
                int firstCopy = s.Events.FindIndex(e => e.StartsWith("copy "));
                Check(firstCopy < s.Events.IndexOf("listing done"), "copying started before reading finished: " + string.Join(" | ", s.Events));
                Check(AllFiles(d).All(f => f.StartsWith("2021")), "only 2021 items: " + string.Join(", ", AllFiles(d)));
            });

            Test("Newest first: reads the newest folder first and copies it right away", () =>
            {
                var s = MonthFolderPhone();
                var r = Run(s, NewDest(), o => { o.Amount = BackupAmount.AsMuchAsFits; o.NewestFirst = true; o.SpaceReserveBytes = 0; o.FreeSpaceProvider = _ => 45_000; });
                Eq("list 202611__", s.Events[0], "first folder read");
                Eq(4, r.Copied, "4 x 10 KB fit in 45 KB");
                Eq(new DateTime(2026, 5, 5), r.Selection.TakenFrom, "from");
                Eq(new DateTime(2026, 11, 20), r.Selection.TakenTo, "to");
                Check(!s.Events.Contains("listing done"), "stopped reading once the drive was full");
            });

            Test("Everything: drive fills up mid-way, the next run continues", () =>
            {
                var d = NewDest();
                var r = Run(MonthFolderPhone(), d, o => { o.SpaceReserveBytes = 0; o.FreeSpaceProvider = _ => 35_000; });
                Eq(BackupOutcome.NotEnoughSpace, r.Outcome, "outcome");
                Eq(3, r.Copied, "copied what fit");
                Check(r.Message.Contains("full"), "message: " + r.Message);
                var r2 = Run(MonthFolderPhone(), d);
                Eq(BackupOutcome.Completed, r2.Outcome, "second run");
                Eq(9, r2.Copied, "the rest");
                Eq(12, AllFiles(d).Count, "all there, no duplicates");
            });

            // ---------------------------------------------------------- move (copy, check, delete)

            Test("Copy mode never deletes anything", () =>
            {
                var s = StandardPhone();
                Run(s, NewDest());
                Eq(0, s.DeleteCalls, "delete calls");
            });

            Test("Move: copies, checks and deletes the originals (edit sidecars are left alone)", () =>
            {
                var d = NewDest();
                var s = StandardPhone();
                var r = Run(s, d, o => o.DeleteFromPhone = true);
                Eq(BackupOutcome.Completed, r.Outcome, "outcome");
                Eq(9, r.Copied, "copied");
                Check(s.Items.Where(i => !i.Path.EndsWith(".AAE")).All(i => i.Deleted), "all photos/videos deleted from the phone");
                Check(r.DeletedFromPhone >= 8, "deleted count: " + r.DeletedFromPhone);
                int firstDelete = s.Events.FindIndex(e => e.StartsWith("delete "));
                int lastCopy = s.Events.FindLastIndex(e => e.StartsWith("copy "));
                Check(firstDelete > lastCopy, "deleting only starts after all copying is done");
                foreach (var it in s.Items.Where(i => !i.Path.EndsWith(".AAE")))
                {
                    var name = it.Path.Substring(it.Path.LastIndexOf('\\') + 1);
                    var copy = Directory.GetFiles(d, name, SearchOption.AllDirectories).Single();
                    Check(File.ReadAllBytes(copy).SequenceEqual(it.Data), "copy identical before delete: " + name);
                }
                var r2 = Run(s, d, o => o.DeleteFromPhone = true);
                Eq(BackupOutcome.NothingFound, r2.Outcome, "phone now only has the .AAE file -> nothing to back up");
            });

            Test("Move: a Live Photo whose video isn't copied stays on the phone (both parts)", () =>
            {
                var s = new FakeSession();
                s.Items.Add(new FakeItem { Path = Dcim + @"100APPLE\IMG_0001.HEIC", Data = A("heic_exif.heic") });
                s.Items.Add(new FakeItem { Path = Dcim + @"100APPLE\IMG_0001.MOV", Data = A("video.mov") });
                s.Items.Add(new FakeItem { Path = Dcim + @"100APPLE\IMG_0002.JPG", Data = A("jpeg_exif.jpg") });
                var r = Run(s, NewDest(), o => { o.DeleteFromPhone = true; o.Filter = ContentFilter.PhotosOnly; });
                Eq(2, r.Copied, "two photos copied");
                Check(!s.Items[0].Deleted && !s.Items[1].Deleted, "Live Photo kept on the phone");
                Check(s.Items[2].Deleted, "plain photo deleted");
                Eq(1, r.KeptIncompleteGroups, "reported as kept");
            });

            Test("Move: edited photo + original are deleted together only when both are copied", () =>
            {
                var s = new FakeSession();
                s.Items.Add(new FakeItem { Path = Dcim + @"100APPLE\IMG_0005.HEIC", Data = A("heic_exif.heic") });
                s.Items.Add(new FakeItem { Path = Dcim + @"100APPLE\IMG_E0005.HEIC", Data = A("heic_nodate.heic"), AlwaysFail = true });
                var r = Run(s, NewDest(), o => { o.DeleteFromPhone = true; o.MaxAttempts = 1; });
                Eq(1, r.Failed, "edited version failed to copy");
                Check(!s.Items[0].Deleted && !s.Items[1].Deleted, "neither version deleted");
            });

            Test("Move after an earlier Copy: old copies are re-checked against the phone, then deleted", () =>
            {
                var d = NewDest();
                var s = StandardPhone();
                Run(s, d); // plain copy first
                // The user deleted one copy from the backup folder, and another copy got corrupted (same size):
                File.Delete(P(d, "2021", "2021-07", "IMG_0001.JPG"));
                var heicCopy = P(d, "2022", "2022-12", "IMG_0002.HEIC");
                var bytes = File.ReadAllBytes(heicCopy); bytes[bytes.Length / 2] ^= 0xFF; File.WriteAllBytes(heicCopy, bytes);
                var r = Run(s, d, o => o.DeleteFromPhone = true);
                Eq(2, r.Copied, "the missing and the corrupted copy are copied again first");
                Check(File.Exists(P(d, "2021", "2021-07", "IMG_0001.JPG")), "missing copy restored");
                Check(File.ReadAllBytes(P(d, "2022", "2022-12", "IMG_0002 (2).HEIC")).SequenceEqual(s.Items.Single(i => i.Path.EndsWith("IMG_0002.HEIC")).Data),
                      "good copy saved next to the corrupted one");
                Check(File.Exists(heicCopy), "the user's (corrupted) file is left alone");
                Eq(0, r.KeptNoVerifiedCopy, "nothing kept for lack of a copy");
                Check(s.Items.Where(i => !i.Path.EndsWith(".AAE")).All(i => i.Deleted), "everything moved off the phone");
                Eq(9, r.DeletedFromPhone, "deleted");
            });

            Test("Move: iPhone refuses deletes (e.g. iCloud Photos on) -> stops trying, copies kept", () =>
            {
                var s = StandardPhone();
                s.RefuseDeletes = true;
                var r = Run(s, NewDest(), o => o.DeleteFromPhone = true);
                Eq(9, r.Copied, "copied");
                Eq(0, r.DeletedFromPhone, "deleted");
                Eq(3, s.DeleteCalls, "gave up after 3 refusals");
                Check(r.DeleteMessage != null && r.DeleteMessage.Contains("iCloud"), "message: " + r.DeleteMessage);
            });

            Test("Move: stopping or losing the phone deletes nothing", () =>
            {
                var s = StandardPhone();
                var cts = new CancellationTokenSource();
                int opened = 0;
                s.OnOpen = f => { if (++opened == 4) cts.Cancel(); };
                var r = Run(s, NewDest(), o => o.DeleteFromPhone = true, cts.Token);
                Eq(BackupOutcome.Cancelled, r.Outcome, "cancelled");
                Eq(0, s.DeleteCalls, "no deletes after Stop");

                var s2 = StandardPhone();
                s2.Items.Single(i => i.Path.EndsWith("IMG_0003.MOV")).Disconnect = true;
                var r2 = Run(s2, NewDest(), o => o.DeleteFromPhone = true);
                Eq(BackupOutcome.DeviceLost, r2.Outcome, "lost");
                Eq(0, s2.DeleteCalls, "no deletes after losing the phone");
            });

            Test("Move: same name and size but different photo is kept side by side, both deleted", () =>
            {
                var d = NewDest();
                var a = A("jpeg_exif.jpg");
                var b = (byte[])a.Clone(); b[b.Length / 2] ^= 0x55; // same size, different content
                var s = new FakeSession();
                s.Items.Add(new FakeItem { Path = Dcim + @"100APPLE\IMG_0001.JPG", Data = a });
                s.Items.Add(new FakeItem { Path = Dcim + @"101APPLE\IMG_0001.JPG", Data = b });
                // Index off: both share name+size, so only a byte-for-byte check can tell them apart.
                var r = Run(s, d, o => { o.DeleteFromPhone = true; o.OnlyNew = false; o.Layout = FolderLayout.SingleFolder; });
                Eq(2, r.Copied, "both copied");
                Check(AllFiles(d).SequenceEqual(new[] { "IMG_0001 (2).JPG", "IMG_0001.JPG" }), "both kept: " + string.Join(", ", AllFiles(d)));
                Check(File.ReadAllBytes(P(d, "IMG_0001 (2).JPG")).SequenceEqual(b), "second photo's content");
                Check(s.Items.All(i => i.Deleted), "both deleted from the phone");
            });

            Test("Move with a percentage: only the covered part is deleted", () =>
            {
                var s = TimelinePhone();
                var r = Run(s, NewDest(), o => { o.DeleteFromPhone = true; o.Amount = BackupAmount.Percentage; o.Percent = 30; });
                Eq(3, r.Copied, "copied");
                Eq(3, s.Items.Count(i => i.Deleted), "deleted");
                Check(s.Items.Where(i => i.Deleted).All(i => i.DeviceDate.Value.Year <= 2021 || i.DeviceDate.Value == new DateTime(2022, 3, 10)), "the oldest three");
            });

            // ---------------------------------------------------------- the bug seen on a real iPhone (12/05)

            Test("Phone out of step after a read error: stops, saves nothing wrong", () =>
            {
                var d = NewDest();
                var s = new FakeSession { OutOfStepAfterError = true };
                s.Items.Add(new FakeItem { Path = Dcim + @"202603_a\IMG_4846.JPG", Data = A("jpeg_exif.jpg"), DeviceDate = new DateTime(2026, 3, 9), FailFirstN = 2 });
                s.Items.Add(new FakeItem { Path = Dcim + @"202603_a\IMG_4845.JPG", Data = A("jpeg_exif_le.jpg"), DeviceDate = new DateTime(2026, 3, 8) });
                s.Items.Add(new FakeItem { Path = Dcim + @"202603_a\IMG_4844.JPG", Data = A("jpeg_nodate.jpg"), DeviceDate = new DateTime(2026, 3, 7) });
                var r = Run(s, d, o => { o.Amount = BackupAmount.Percentage; o.Percent = 100; o.NewestFirst = true; });
                Eq(BackupOutcome.DeviceLost, r.Outcome, "stopped");
                foreach (var f in Directory.GetFiles(d, "*.JPG", SearchOption.AllDirectories))
                {
                    var name = Path.GetFileName(f);
                    var original = s.Items.Single(i => i.Path.EndsWith(name)).Data;
                    Check(File.ReadAllBytes(f).SequenceEqual(original), "every saved file has its own content: " + name);
                }
                Check(!File.Exists(Directory.GetFiles(d, "IMG_4845.JPG", SearchOption.AllDirectories).FirstOrDefault() ?? "x"), "the out-of-step file was not saved");
                Check(r.Message.Contains("Unplug"), "tells the user what to do: " + r.Message);
            });

            Test("Phone out of step during a Move: nothing is deleted", () =>
            {
                var s = new FakeSession { OutOfStepAfterError = true };
                s.Items.Add(new FakeItem { Path = Dcim + @"202603_a\IMG_0001.JPG", Data = A("jpeg_exif.jpg"), DeviceDate = new DateTime(2026, 3, 1) });
                s.Items.Add(new FakeItem { Path = Dcim + @"202603_a\IMG_0002.JPG", Data = A("jpeg_exif_le.jpg"), DeviceDate = new DateTime(2026, 3, 2), FailFirstN = 1 });
                s.Items.Add(new FakeItem { Path = Dcim + @"202603_a\IMG_0003.JPG", Data = A("jpeg_nodate.jpg"), DeviceDate = new DateTime(2026, 3, 3) });
                var r = Run(s, NewDest(), o => o.DeleteFromPhone = true);
                Eq(BackupOutcome.DeviceLost, r.Outcome, "stopped");
                Eq(0, s.DeleteCalls, "nothing deleted");
            });

            Test("Move: items copied after a read error stay on the phone until re-checked next time", () =>
            {
                var d = NewDest();
                var s = StandardPhone(); // copy order: 0004 (dated), 0001, 0002, 0003, 0006...
                s.Items.Single(i => i.Path.EndsWith("IMG_0003.MOV")).FailFirstN = 1;
                var r = Run(s, d, o => o.DeleteFromPhone = true);
                Eq(BackupOutcome.Completed, r.Outcome, "completed");
                Eq(9, r.Copied, "all copied");
                Eq(3, r.DeletedFromPhone, "the three copied before the read error were removed");
                Eq(6, r.KeptAfterReadError, "the rest kept for now");
                var r2 = Run(s, d, o => o.DeleteFromPhone = true);
                Eq(0, r2.Copied, "nothing to copy next time");
                Eq(6, r2.DeletedFromPhone, "re-checked against the phone and removed");
                Check(s.Items.Where(i => !i.Path.EndsWith(".AAE")).All(i => i.Deleted), "everything moved");
            });

            Test("Ordering: by date, ties keep phone order, undated items last", () =>
            {
                var files = new List<DeviceFile>
                {
                    new DeviceFile(Dcim + @"100APPLE\A.JPG", null, 1, new DateTime(2022, 1, 1)),
                    new DeviceFile(Dcim + @"100APPLE\NODATE.JPG", null, 1, null),
                    new DeviceFile(Dcim + @"100APPLE\B.JPG", null, 1, new DateTime(2021, 1, 1)),
                    new DeviceFile(Dcim + @"100APPLE\C.JPG", null, 1, new DateTime(2022, 1, 1)),
                    new DeviceFile(Dcim + @"202301__\D.JPG", null, 1, null), // dated by its folder name
                };
                var oldest = LibrarySelector.Order(files, newestFirst: false).Select(f => f.Name).ToArray();
                var newest = LibrarySelector.Order(files, newestFirst: true).Select(f => f.Name).ToArray();
                Check(oldest.SequenceEqual(new[] { "B.JPG", "A.JPG", "C.JPG", "D.JPG", "NODATE.JPG" }), "oldest: " + string.Join(",", oldest));
                Check(newest.SequenceEqual(new[] { "D.JPG", "A.JPG", "C.JPG", "B.JPG", "NODATE.JPG" }), "newest: " + string.Join(",", newest));
            });

            Console.WriteLine();
            Console.WriteLine(failures == 0 ? $"ALL PASSED ({checks} checks)" : $"{failures} FAILURE(S) out of {checks} checks");
            return failures == 0 ? 0 : 1;
        }
    }

    sealed class ConsoleLog : ILog
    {
        public static bool Verbose = Environment.GetEnvironmentVariable("PB_VERBOSE") == "1";
        public void Info(string m) { if (Verbose) Console.WriteLine("      [info] " + m); }
        public void Warn(string m) { if (Verbose) Console.WriteLine("      [warn] " + m); }
        public void Error(string m, Exception e = null) { if (Verbose) Console.WriteLine("      [error] " + m + (e != null ? " " + e.Message : "")); }
    }
}
