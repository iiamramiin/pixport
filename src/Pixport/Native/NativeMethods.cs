using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Pixport.Native
{
    internal static class NativeMethods
    {
        // ---------------------------------------------------------------- keep the PC awake

        [Flags]
        private enum ExecutionState : uint
        {
            Continuous = 0x80000000,
            SystemRequired = 0x00000001,
        }

        [DllImport("kernel32.dll")]
        private static extern ExecutionState SetThreadExecutionState(ExecutionState esFlags);

        /// <summary>Stops Windows from going to sleep while a backup runs (call on the thread doing the work).</summary>
        public static IDisposable PreventSleep()
        {
            try { SetThreadExecutionState(ExecutionState.Continuous | ExecutionState.SystemRequired); }
            catch (Exception) { }
            return new Restore();
        }

        private sealed class Restore : IDisposable
        {
            public void Dispose()
            {
                try { SetThreadExecutionState(ExecutionState.Continuous); }
                catch (Exception) { }
            }
        }

        // ---------------------------------------------------------------- free space (works for network paths too)

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetDiskFreeSpaceEx(string directoryName, out ulong freeBytesAvailable,
                                                      out ulong totalNumberOfBytes, out ulong totalNumberOfFreeBytes);

        /// <summary>Free bytes available to this user at <paramref name="folder"/> (or its nearest existing parent).</summary>
        public static long? GetFreeSpace(string folder)
        {
            try
            {
                string dir = Path.GetFullPath(folder);
                while (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    dir = Path.GetDirectoryName(dir);
                }
                if (string.IsNullOrEmpty(dir)) return null;
                if (!dir.EndsWith("\\", StringComparison.Ordinal)) dir += "\\";
                if (GetDiskFreeSpaceEx(dir, out ulong free, out _, out _))
                {
                    return free > long.MaxValue ? long.MaxValue : (long)free;
                }
            }
            catch (Exception)
            {
            }
            return null;
        }
    }
}
