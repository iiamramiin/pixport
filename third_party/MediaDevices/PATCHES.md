# Local patches to MediaDevices 1.10 (MIT, https://github.com/Bassman2/MediaDevices, tag 1.10)

Source is compiled directly into Pixport.exe. Changes, all marked `PATCH` in code:

1. `Internal/StreamWrapper.cs` - `Read` rethrows transfer errors. The original returned 0,
   which looks like end-of-file and can silently truncate a copied file. (An error after the
   full announced size was received is still treated as end-of-file, for drivers that signal EOF that way.)
2. `Internal/PropVariantFacade.cs` - `ToDate` accepts `VT_FILETIME` values.
3. `Internal/Item.cs` - one unreadable property no longer aborts a whole folder listing.
4. `MediaDevice.cs` - `CreateFresh(deviceId)` factory (uncached device object per session),
   and a clear `InvalidOperationException` when WPD isn't available (e.g. Windows "N" editions).
5. `Internal/Item.cs`, `MediaFileInfo.cs` - `DeleteFromDevice()` deletes one file directly (no path lookup) and returns the
   device's own per-object result, and `ExistsOnDevice()` checks whether it is still there. The original `Delete()`
   ignored the result collection, so a delete the phone refused looked like a success.
