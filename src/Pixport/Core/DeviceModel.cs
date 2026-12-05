using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace Pixport.Core
{
    /// <summary>A file found on the phone.</summary>
    public sealed class DeviceFile
    {
        public DeviceFile(string sourcePath, string name, long size, DateTime? deviceDate, object handle = null)
        {
            SourcePath = sourcePath ?? throw new ArgumentNullException(nameof(sourcePath));
            Name = string.IsNullOrEmpty(name) ? GetLastSegment(sourcePath) : name;
            Size = size;
            DeviceDate = deviceDate;
            Handle = handle;
            ParentPath = GetParent(sourcePath);
            ParentFolderName = GetLastSegment(ParentPath);
        }

        /// <summary>Full path on the device, e.g. \Internal Storage\DCIM\100APPLE\IMG_0001.HEIC</summary>
        public string SourcePath { get; }

        /// <summary>File name, e.g. IMG_0001.HEIC</summary>
        public string Name { get; }

        /// <summary>Size reported by the device, in bytes.</summary>
        public long Size { get; }

        /// <summary>Date reported by the device (may be missing or unreliable).</summary>
        public DateTime? DeviceDate { get; }

        /// <summary>Name of the folder that contains the file on the device, e.g. 100APPLE.</summary>
        public string ParentFolderName { get; }

        /// <summary>Full path of the containing folder on the device, e.g. \Internal Storage\DCIM\100APPLE.</summary>
        public string ParentPath { get; }

        /// <summary>Opaque object the device session uses to open the file.</summary>
        public object Handle { get; }

        public override string ToString() => SourcePath;

        private static string GetParent(string path)
        {
            var p = path.TrimEnd('\\', '/');
            int i = p.LastIndexOfAny(new[] { '\\', '/' });
            return i <= 0 ? string.Empty : p.Substring(0, i);
        }

        private static string GetLastSegment(string path)
        {
            var p = (path ?? string.Empty).TrimEnd('\\', '/');
            int i = p.LastIndexOfAny(new[] { '\\', '/' });
            return i < 0 ? p : p.Substring(i + 1);
        }
    }

    /// <summary>An open connection to a phone. All calls happen on the device thread.</summary>
    public interface IDeviceSession : IDisposable
    {
        string DisplayName { get; }

        /// <summary>
        /// Walks every file on the device lazily, one folder at a time (all files of a folder are returned together).
        /// Folders are visited in name order - for iPhones that is roughly date order ("100APPLE", "202105__", ...) -
        /// or in reverse name order when <paramref name="newestFoldersFirst"/> is true.
        /// </summary>
        IEnumerable<DeviceFile> EnumerateFiles(CancellationToken cancellationToken, bool newestFoldersFirst);

        /// <summary>Rough share (0..1) of the device's folders listed so far.</summary>
        double ListingFraction { get; }

        /// <summary>Opens a file for reading. The stream must throw on transfer errors.</summary>
        Stream OpenRead(DeviceFile file);

        /// <summary>True if the error means the device is gone (unplugged, locked out, etc.).</summary>
        bool IsDisconnectError(Exception error);

        /// <summary>Quick check whether the device still answers.</summary>
        bool IsAlive();

        /// <summary>
        /// Deletes a file from the device. Returns true if it is gone afterwards (including when it had already been
        /// removed together with another part of the same photo); false with a reason otherwise.
        /// </summary>
        bool TryDelete(DeviceFile file, out string error);
    }
}
