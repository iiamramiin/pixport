using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Pixport.Device
{
    /// <summary>
    /// One dedicated background thread for every Windows Portable Devices (COM) call.
    /// WPD objects are created and used on the same thread, so there is no cross-apartment
    /// marshalling and the UI thread never blocks on the phone.
    /// </summary>
    public sealed class DeviceThread : IDisposable
    {
        private readonly BlockingCollection<Action> queue = new BlockingCollection<Action>();
        private readonly Thread thread;

        public DeviceThread()
        {
            thread = new Thread(Loop) { IsBackground = true, Name = "Phone access" };
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
        }

        public Task<T> Run<T>(Func<T> work)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                queue.Add(() =>
                {
                    try { tcs.SetResult(work()); }
                    catch (Exception ex) { tcs.SetException(ex); }
                });
            }
            catch (InvalidOperationException ex)
            {
                tcs.SetException(ex); // already disposed
            }
            return tcs.Task;
        }

        private void Loop()
        {
            foreach (var work in queue.GetConsumingEnumerable())
            {
                work();
            }
        }

        public void Dispose()
        {
            queue.CompleteAdding();
        }
    }
}
