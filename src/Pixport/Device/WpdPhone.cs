using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using MediaDevices;
using Pixport.Core;

namespace Pixport.Device
{
    /// <summary>A phone Windows can see (not yet connected).</summary>
    public sealed class PhoneInfo
    {
        public PhoneInfo(string id, string name, string model)
        {
            Id = id; Name = name; Model = model;
        }

        public string Id { get; }
        public string Name { get; }
        public string Model { get; }

        public override string ToString() =>
            string.IsNullOrEmpty(Model) || string.Equals(Model, Name, StringComparison.OrdinalIgnoreCase) ? Name : Name + "  (" + Model + ")";
    }

    public static class WpdPhones
    {
        private const string AppleUsbVendorId = "vid_05ac";

        /// <summary>Lists connected iPhones / iPads. Call on the device thread.</summary>
        public static List<PhoneInfo> List()
        {
            var result = new List<PhoneInfo>();
            foreach (var d in MediaDevice.GetDevices())
            {
                string id = d.DeviceId ?? string.Empty;
                string friendly = d.FriendlyName ?? string.Empty;
                string desc = d.Description ?? string.Empty;
                string maker = d.Manufacturer ?? string.Empty;

                bool isApple = Has(id, AppleUsbVendorId) || Has(maker, "Apple") ||
                               Has(desc, "iPhone") || Has(desc, "iPad") || Has(friendly, "iPhone") || Has(friendly, "iPad");
                if (!isApple) continue;

                string name = !string.IsNullOrWhiteSpace(friendly) ? friendly.Trim()
                            : !string.IsNullOrWhiteSpace(desc) ? desc.Trim() : "iPhone";
                result.Add(new PhoneInfo(id, name, desc.Trim()));
            }
            return result;
        }

        private static bool Has(string s, string part) => s.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    /// <summary>A read-only connection to an iPhone through Windows Portable Devices.</summary>
    public sealed class WpdPhoneSession : IDeviceSession
    {
        private MediaDevice device;
        private readonly ILog log;

        private WpdPhoneSession(MediaDevice device, string displayName, ILog log)
        {
            this.device = device;
            this.log = log ?? NullLog.Instance;
            DisplayName = displayName;
        }

        public string DisplayName { get; }

        /// <summary>
        /// Connects read-only, or read/write when <paramref name="allowDelete"/> (Move mode). Call on the device thread.
        /// </summary>
        public static WpdPhoneSession Open(PhoneInfo phone, ILog log, bool allowDelete = false)
        {
            log = log ?? NullLog.Instance;
            var device = MediaDevice.CreateFresh(phone.Id);
            if (allowDelete)
            {
                device.Connect(MediaDeviceAccess.GenericRead | MediaDeviceAccess.GenericWrite);
                log.Info($"Connected to '{phone.Name}' with permission to delete (Move mode).");
                return new WpdPhoneSession(device, phone.Name, log);
            }
            try
            {
                // Copy mode is read-only: nothing on the phone can be changed.
                device.Connect(MediaDeviceAccess.GenericRead);
            }
            catch (Exception first)
            {
                log.Warn("Read-only connect failed (" + first.Message + "); retrying with default access.");
                device = MediaDevice.CreateFresh(phone.Id);
                device.Connect();
            }

            string model = null;
            try { model = device.Model; } catch (Exception) { }
            log.Info($"Connected to '{phone.Name}' (model {model ?? phone.Model}).");
            return new WpdPhoneSession(device, phone.Name, log);
        }

        private int foldersFound, foldersRead;

        public double ListingFraction => foldersFound == 0 ? 0 : Math.Min(1.0, (double)foldersRead / foldersFound);

        public IEnumerable<DeviceFile> EnumerateFiles(CancellationToken ct, bool newestFoldersFirst)
        {
            // Depth-first, one folder at a time. iPhone folders ("100APPLE", "202105__", "202105_a", ...) are
            // visited in name order, which is roughly date order; reversed for "newest first".
            var pending = new Stack<MediaDirectoryInfo>();
            pending.Push(device.GetRootDirectory());
            foldersFound = 1;
            foldersRead = 0;
            while (pending.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var dir = pending.Pop();
                var subDirs = new List<MediaDirectoryInfo>();
                foreach (var entry in dir.EnumerateFileSystemInfos())
                {
                    if (entry is MediaFileInfo file)
                    {
                        yield return ToDeviceFile(file);
                    }
                    else if (entry is MediaDirectoryInfo sub)
                    {
                        subDirs.Add(sub);
                    }
                }
                foldersRead++;
                subDirs.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
                if (newestFoldersFirst) subDirs.Reverse();
                foldersFound += subDirs.Count;
                for (int i = subDirs.Count - 1; i >= 0; i--) pending.Push(subDirs[i]);
            }
        }

        private static DeviceFile ToDeviceFile(MediaFileInfo f)
        {
            DateTime? date = null;
            foreach (var candidate in new[] { SafeDate(() => f.DateAuthored), SafeDate(() => f.CreationTime), SafeDate(() => f.LastWriteTime) })
            {
                if (Naming.IsPlausible(candidate)) { date = candidate; break; }
            }
            long size = f.Length > long.MaxValue ? long.MaxValue : (long)f.Length;
            return new DeviceFile(f.FullName, f.Name, size, date, f);
        }

        private static DateTime? SafeDate(Func<DateTime?> get)
        {
            try { return get(); } catch (Exception) { return null; }
        }

        public Stream OpenRead(DeviceFile file)
        {
            return ((MediaFileInfo)file.Handle).OpenRead();
        }

        public bool IsDisconnectError(Exception error)
        {
            for (var e = error; e != null; e = e.InnerException)
            {
                if (e is NotConnectedException || e is InvalidComObjectException) return true;
                switch ((uint)e.HResult)
                {
                    case 0x8007048F: // ERROR_DEVICE_NOT_CONNECTED
                    case 0x800701B1: // ERROR_NO_SUCH_DEVICE
                    case 0x80070015: // ERROR_NOT_READY
                    case 0x802A0002: // E_WPD_DEVICE_NOT_OPEN
                    case 0x802A0006: // E_WPD_DEVICE_IS_HUNG
                    case 0x800706BA: // RPC_S_SERVER_UNAVAILABLE
                    case 0x800706BE: // RPC_S_CALL_FAILED
                    case 0x80010108: // RPC_E_DISCONNECTED
                        return true;
                }
            }
            return false;
        }

        public bool TryDelete(DeviceFile file, out string error)
        {
            error = null;
            var info = (MediaFileInfo)file.Handle;
            try
            {
                int hr = info.DeleteFromDevice();
                if (!info.ExistsOnDevice()) return true;
                error = hr != 0 ? "the iPhone refused (error 0x" + hr.ToString("X8") + ")" : "the item is still on the iPhone";
                return false;
            }
            catch (Exception ex)
            {
                // Already gone, e.g. removed together with the other part of a Live Photo?
                if (!info.ExistsOnDevice()) return true;
                error = ex.Message;
                return false;
            }
        }

        public bool IsAlive()
        {
            try
            {
                foreach (var _ in device.GetRootDirectory().EnumerateDirectories()) break;
                return true;
            }
            catch (Exception ex)
            {
                log.Warn("Phone is not answering: " + ex.Message);
                return false;
            }
        }

        public void Dispose()
        {
            var d = device;
            device = null;
            if (d == null) return;
            try { d.Disconnect(); }
            catch (Exception ex) { log.Warn("Disconnect: " + ex.Message); }
        }
    }
}
