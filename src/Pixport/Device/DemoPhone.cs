using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using Pixport.Core;

namespace Pixport.Device
{
    /// <summary>
    /// A simulated iPhone for trying the app without a phone: run "Pixport.exe --demo".
    /// It "contains" small placeholder JPEG files spread over a few months.
    /// </summary>
    public sealed class DemoPhoneSession : IDeviceSession
    {
        public static readonly PhoneInfo Phone = new PhoneInfo("demo", "Demo iPhone", "Simulated - no real phone");
        private const int Count = 60;

        public string DisplayName => Phone.Name;

        private double listed;

        public double ListingFraction => listed;

        public IEnumerable<DeviceFile> EnumerateFiles(CancellationToken ct, bool newestFoldersFirst)
        {
            // Like a real iPhone: one folder per month ("202503__"), listed in name order (or reversed).
            var start = new DateTime(DateTime.Now.Year - 1, 3, 14, 9, 30, 0);
            HashSet<int> gone;
            lock (deleted) gone = new HashSet<int>(deleted);
            var items = Enumerable.Range(1, Count).Where(i => !gone.Contains(i)).Select(i => new { Index = i, Date = start.AddDays(i * 5.3) }).ToList();
            var folders = items.GroupBy(x => x.Date.ToString("yyyyMM", CultureInfo.InvariantCulture) + "__").OrderBy(g => g.Key, StringComparer.Ordinal).ToList();
            if (newestFoldersFirst) folders.Reverse();
            int done = 0;
            foreach (var folder in folders)
            {
                foreach (var x in folder)
                {
                    ct.ThrowIfCancellationRequested();
                    Thread.Sleep(40); // reading the list from a phone takes a while
                    string name = x.Index % 7 == 0 ? $"IMG_{x.Index:0000}.MOV" : $"IMG_{x.Index:0000}.JPG";
                    yield return new DeviceFile(@"\Internal Storage\DCIM\" + folder.Key + @"\" + name, name, Payload(x.Index).Length, x.Date, x.Index);
                }
                listed = (double)++done / folders.Count;
            }
        }

        public Stream OpenRead(DeviceFile file)
        {
            Thread.Sleep(120); // pretend the cable is slow so the progress is visible
            return new MemoryStream(Payload((int)file.Handle), false);
        }

        private static byte[] Payload(int i)
        {
            // Tiny structurally-complete JPEG-like file (SOI ... EOI), different size per item.
            var data = new byte[20000 + i * 1500];
            data[0] = 0xFF; data[1] = 0xD8;
            data[data.Length - 2] = 0xFF; data[data.Length - 1] = 0xD9;
            return data;
        }

        // Items "deleted" in Move mode stay gone from the demo phone until the app is restarted.
        private static readonly HashSet<int> deleted = new HashSet<int>();

        public bool TryDelete(DeviceFile file, out string error)
        {
            error = null;
            lock (deleted) deleted.Add((int)file.Handle);
            return true;
        }

        public bool IsDisconnectError(Exception error) => false;
        public bool IsAlive() => true;
        public void Dispose() { }
    }
}
