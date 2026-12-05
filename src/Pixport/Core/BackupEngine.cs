using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;

namespace Pixport.Core
{
    public sealed class BackupOptions
    {
        public string Destination { get; set; }
        public FolderLayout Layout { get; set; } = FolderLayout.ByMonth;
        public ContentFilter Filter { get; set; } = ContentFilter.PhotosAndVideos;

        /// <summary>Skip items copied by an earlier backup into this folder (even if since moved or deleted).</summary>
        public bool OnlyNew { get; set; } = true;

        public int MaxAttempts { get; set; } = 3;
        public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(1);

        /// <summary>Give up after this many failures in a row (the phone is probably locked or gone).</summary>
        public int MaxConsecutiveFailures { get; set; } = 25;

        /// <summary>Always leave this much space free on the destination drive (Windows needs room too).</summary>
        public long SpaceReserveBytes { get; set; } = 2L * 1024 * 1024 * 1024;

        /// <summary>Returns free bytes for a folder, or null if unknown.</summary>
        public Func<string, long?> FreeSpaceProvider { get; set; }

        /// <summary>Back up everything, a percentage of the library (by size), or as much as fits.</summary>
        public BackupAmount Amount { get; set; } = BackupAmount.Everything;

        /// <summary>For <see cref="BackupAmount.Percentage"/>: 1-100 % of the library's total size.</summary>
        public int Percent { get; set; } = 50;

        /// <summary>For partial backups: start from the newest items instead of the oldest.</summary>
        public bool NewestFirst { get; set; }

        /// <summary>
        /// "Move" instead of "Copy": after the backup, delete from the phone every item whose copy in the backup folder
        /// was checked byte-for-byte during this run. Live Photos / edited photos are only deleted when all their parts are safe.
        /// </summary>
        public bool DeleteFromPhone { get; set; }
    }

    public enum BackupAction { Copying, Checking, Deleting }

    public enum BackupStage { Connecting, Scanning, Copying, Deleting, Finished }

    /// <summary>Immutable progress snapshot.</summary>
    public sealed class BackupProgress
    {
        public BackupStage Stage { get; set; }

        /// <summary>Files read from the phone so far (all types).</summary>
        public int Scanned { get; set; }

        /// <summary>True once the whole phone has been read.</summary>
        public bool ListingComplete { get; set; }

        /// <summary>Rough share (0..1) of the phone that has been read.</summary>
        public double ListingFraction { get; set; }

        /// <summary>Items to copy in total; only known once <see cref="ListingComplete"/> (else 0).</summary>
        public int ToCopy { get; set; }
        public long BytesToCopy { get; set; }

        /// <summary>Items handled so far (copied, failed, or found identical in the backup folder).</summary>
        public int Processed { get; set; }
        public int Copied { get; set; }
        public int Failed { get; set; }
        public int AlreadyBackedUp { get; set; }
        public long BytesDone { get; set; }
        public long BytesCopied { get; set; }

        public string CurrentItem { get; set; }
        public DateTime? CurrentItemDate { get; set; }
        public BackupAction CurrentAction { get; set; }
        public TimeSpan CopyElapsed { get; set; }

        /// <summary>Move mode: items already in the backup that were re-read from the phone and compared.</summary>
        public int Checked { get; set; }

        /// <summary>Move mode, deleting stage: items to delete from the phone and items deleted so far.</summary>
        public int ToDelete { get; set; }
        public int Deleted { get; set; }

        /// <summary>Estimated overall progress, 0..1.</summary>
        public double Fraction { get; set; }
    }

    public enum BackupOutcome { Completed, NothingFound, Cancelled, DeviceLost, NotEnoughSpace, Failed }

    public sealed class BackupResult
    {
        public BackupOutcome Outcome { get; set; }

        /// <summary>Matching photos/videos read from the phone (the whole library if the phone was read to the end).</summary>
        public int Found { get; set; }
        public int Copied { get; set; }
        public int AlreadyBackedUp { get; set; }
        public int Failed { get; set; }
        public long BytesCopied { get; set; }
        public long? BytesFree { get; set; }
        public string Message { get; set; }
        public List<string> FailedItems { get; } = new List<string>();
        public TimeSpan Elapsed { get; set; }

        /// <summary>What part of the library was covered (always filled in; Amount = Everything for full backups).</summary>
        public SelectionSummary Selection { get; set; }

        // ---- Move mode
        /// <summary>Items deleted from the phone after their copy was verified.</summary>
        public int DeletedFromPhone { get; set; }

        /// <summary>Verified items kept on the phone because another part of the same Live Photo / edited photo isn't backed up.</summary>
        public int KeptIncompleteGroups { get; set; }

        /// <summary>Items kept on the phone because their copy in the backup folder is missing or not identical.</summary>
        public int KeptNoVerifiedCopy { get; set; }

        /// <summary>Items the phone refused to delete.</summary>
        public int DeleteRefused { get; set; }

        /// <summary>Items copied after a read error in this run: kept on the phone until a later run re-checks them.</summary>
        public int KeptAfterReadError { get; set; }

        /// <summary>Why deleting stopped or didn't happen (null if all went well).</summary>
        public string DeleteMessage { get; set; }
    }

    /// <summary>
    /// Copies photos and videos from a device session to a folder.
    /// The phone is read one folder at a time and each folder is copied right after it has been read,
    /// so copying starts within seconds instead of after a full scan:
    /// read folder -> skip what's already backed up -> download each file to a temp file -> verify -> move into place -> remember it.
    /// Safe to stop at any time; the next run continues where this one left off.
    /// </summary>
    public sealed class BackupEngine
    {
        public const string StateFolderName = ".pixport";
        private static readonly TimeSpan ReportInterval = TimeSpan.FromMilliseconds(150);

        private readonly ILog log;

        public BackupEngine(ILog log = null)
        {
            this.log = log ?? NullLog.Instance;
        }

        public BackupResult Run(IDeviceSession session, BackupOptions options, IProgress<BackupProgress> progress, CancellationToken ct)
        {
            if (session == null) throw new ArgumentNullException(nameof(session));
            if (options == null || string.IsNullOrWhiteSpace(options.Destination)) throw new ArgumentException("Destination is required.");

            var total = Stopwatch.StartNew();
            var result = new BackupResult();
            var state = new RunState { Progress = progress, Snapshot = new BackupProgress { Stage = BackupStage.Scanning } };
            string dest = Path.GetFullPath(options.Destination);

            log.Info($"Backup started: device '{session.DisplayName}' -> '{dest}' (layout {options.Layout}, filter {options.Filter}, " +
                     $"only new {options.OnlyNew}, amount {options.Amount}{(options.Amount == BackupAmount.Percentage ? " " + options.Percent + "%" : "")}" +
                     $"{(options.Amount != BackupAmount.Everything ? (options.NewestFirst ? ", newest first" : ", oldest first") : "")})");

            // ---- Prepare destination
            string stateDir = Path.Combine(dest, StateFolderName);
            string staging = Path.Combine(stateDir, "incoming");
            BackupIndex index;
            try
            {
                Directory.CreateDirectory(dest);
                Directory.CreateDirectory(staging);
                TryHide(stateDir);
                CleanStaging(staging);
                index = BackupIndex.Open(Path.Combine(stateDir, BackupIndex.FileName));
            }
            catch (Exception ex)
            {
                log.Error("Can't prepare the backup folder.", ex);
                result.Outcome = BackupOutcome.Failed;
                result.Message = $"Can't write to the backup folder \"{dest}\": {ex.Message}";
                result.Elapsed = total.Elapsed;
                return result;
            }

            var move = options.DeleteFromPhone ? new MoveTracker() : null;
            using (index)
            {
                try
                {
                    RunCore(session, options, dest, staging, index, state, result, move, ct);
                }
                catch (OperationCanceledException)
                {
                    result.Outcome = BackupOutcome.Cancelled;
                }
                finally
                {
                    CleanStaging(staging);
                }
            }

            // ---- Move: delete from the phone what is now safely (and verifiably) on the PC.
            if (move != null)
            {
                if (result.Outcome == BackupOutcome.Completed || result.Outcome == BackupOutcome.NotEnoughSpace)
                {
                    try
                    {
                        DeleteVerified(session, move, result, state, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        result.DeleteMessage = "Stopped while removing items from the iPhone; the rest were kept on it.";
                    }
                }
                else
                {
                    result.DeleteMessage = "Nothing was deleted from the iPhone because the backup didn't finish.";
                    log.Info(result.DeleteMessage);
                }
            }

            result.Elapsed = total.Elapsed;
            state.Snapshot.Stage = BackupStage.Finished;
            if (result.Outcome == BackupOutcome.Completed)
            {
                state.Snapshot.Fraction = 1;
                state.Snapshot.ToCopy = state.Snapshot.Processed;
                state.Snapshot.BytesToCopy = state.Snapshot.BytesDone;
            }
            Report(state, force: true);
            if (move != null)
                log.Info($"Move: deleted {result.DeletedFromPhone} from the phone; kept {result.KeptIncompleteGroups} (other part of the photo not backed up), " +
                         $"{result.KeptNoVerifiedCopy} (no identical copy in the backup), {result.KeptAfterReadError} (copied after a read error), " +
                         $"{result.DeleteRefused} refused by the phone.");
            log.Info($"Backup finished: {result.Outcome}. Read {result.Found} items, copied {result.Copied} ({Naming.FormatBytes(result.BytesCopied)}), " +
                     $"already backed up {result.AlreadyBackedUp}, failed {result.Failed}, took {result.Elapsed}." +
                     (result.Selection != null ? " Covered " + result.Selection.TakenItems + " items, " +
                      SelectionSummary.Range(result.Selection.TakenFrom, result.Selection.TakenTo) + "." : ""));
            return result;
        }

        private enum StopReason { None, TargetReached, DriveFull }

        /// <summary>A file waiting to be handled, in backup order.</summary>
        private sealed class Pending
        {
            public DeviceFile File;
            public bool LooksNew; // not in the index (cheap guess, used for estimates only)
        }

        private void RunCore(IDeviceSession session, BackupOptions options, string dest, string staging, BackupIndex index,
                             RunState state, BackupResult result, MoveTracker move, CancellationToken ct)
        {
            bool newestFirst = options.Amount != BackupAmount.Everything && options.NewestFirst;
            int percent = Math.Max(1, Math.Min(100, options.Percent));
            var freeSpace = options.FreeSpaceProvider ?? DefaultFreeSpace;

            long? freeAtStart = freeSpace(dest);
            result.BytesFree = freeAtStart;
            if (options.Amount == BackupAmount.AsMuchAsFits && !freeAtStart.HasValue)
            {
                result.Outcome = BackupOutcome.Failed;
                result.Message = "Couldn't find out how much free space the backup drive has, so \"as much as fits\" can't be used here. " +
                                 "Choose a percentage instead.";
                log.Warn(result.Message);
                return;
            }
            long budget = freeAtStart.HasValue ? Math.Max(0, freeAtStart.Value - options.SpaceReserveBytes) : long.MaxValue;
            if (freeAtStart.HasValue) log.Info($"Free space: {Naming.FormatBytes(freeAtStart.Value)}; keeping {Naming.FormatBytes(options.SpaceReserveBytes)} free.");

            var summary = new SelectionSummary { Amount = options.Amount, Percent = percent, NewestFirst = newestFirst };
            result.Selection = summary;

            var queue = new Queue<Pending>();
            long readBytes = 0;          // size of matching items read so far
            long newBytesPlanned = 0;    // size of new items taken so far (counts against the free space)
            int skippedSidecars = 0;
            int consecutiveFailures = 0;
            int folders = 0;
            bool listingDone = false;
            var stop = StopReason.None;
            var folderClock = new Stopwatch();

            using (var files = session.EnumerateFiles(ct, newestFirst).GetEnumerator())
            {
                DeviceFile carry = null;
                while (true)
                {
                    ct.ThrowIfCancellationRequested();

                    // ---- 1. Read the next folder from the phone
                    if (!listingDone)
                    {
                        var batch = new List<DeviceFile>();
                        folderClock.Restart();
                        try
                        {
                            if (carry != null) { batch.Add(carry); carry = null; }
                            while (true)
                            {
                                if (!files.MoveNext()) { listingDone = true; break; }
                                var f = files.Current;
                                state.Snapshot.Scanned++;
                                if (batch.Count > 0 && !string.Equals(f.ParentPath, batch[0].ParentPath, StringComparison.OrdinalIgnoreCase))
                                {
                                    carry = f; // first file of the next folder
                                    break;
                                }
                                batch.Add(f);
                                state.Snapshot.ListingFraction = session.ListingFraction;
                                Report(state);
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            log.Error($"Reading the list of files failed after {state.Snapshot.Scanned} items.", ex);
                            result.Outcome = session.IsDisconnectError(ex) || !session.IsAlive() ? BackupOutcome.DeviceLost : BackupOutcome.Failed;
                            result.Message = "Couldn't read the list of photos from the phone: " + ex.Message;
                            return;
                        }

                        var matching = new List<DeviceFile>();
                        move?.RegisterFolder(batch);
                        foreach (var f in batch)
                        {
                            var kind = MediaKinds.Classify(f.Name);
                            if (MediaKinds.Include(options.Filter, kind)) matching.Add(f);
                            else if (kind == MediaKind.Sidecar) skippedSidecars++;
                        }
                        foreach (var f in LibrarySelector.Order(matching, newestFirst))
                        {
                            bool looksNew = !(options.OnlyNew && index.Contains(BackupIndex.KeyFor(f)));
                            queue.Enqueue(new Pending { File = f, LooksNew = looksNew });
                            if (looksNew) state.QueuedNewBytes += Math.Max(0, f.Size);
                            readBytes += Math.Max(0, f.Size);
                            summary.AddRead(f);
                        }
                        result.Found += matching.Count;
                        if (batch.Count > 0)
                        {
                            folders++;
                            log.Info($"Read folder {batch[0].ParentPath}: {batch.Count} files ({matching.Count} matching) in {folderClock.ElapsedMilliseconds:N0} ms.");
                        }
                        state.Snapshot.ListingFraction = listingDone ? 1 : session.ListingFraction;
                        state.Snapshot.ListingComplete = listingDone;
                        state.ListingDone = listingDone;
                        if (listingDone)
                        {
                            summary.ListingComplete = true;
                            log.Info($"Whole phone read: {state.Snapshot.Scanned} files in {folders} folders, {result.Found} matching " +
                                     $"({Naming.FormatBytes(readBytes)}), {skippedSidecars} edit sidecar (.AAE) files ignored.");
                            if (result.Found == 0)
                            {
                                result.Outcome = BackupOutcome.NothingFound;
                                return;
                            }
                            PlanRemaining(options, queue, index, readBytes, percent, summary.TakenBytes, budget - newBytesPlanned, state);
                        }
                    }

                    // ---- 2. Copy everything from the queue that certainly belongs to this backup
                    while (queue.Count > 0 && stop == StopReason.None)
                    {
                        ct.ThrowIfCancellationRequested();
                        var item = queue.Peek();
                        var f = item.File;
                        long size = Math.Max(0, f.Size);

                        if (options.Amount == BackupAmount.Percentage)
                        {
                            // Until the whole phone is read, X% of what has been read so far is a safe lower bound
                            // for X% of the whole library, so copying can start right away without overshooting.
                            long limit = (long)Math.Round(readBytes * (percent / 100.0));
                            bool firstItem = summary.TakenItems == 0;
                            if (summary.TakenBytes + size > limit && !(listingDone && firstItem))
                            {
                                if (listingDone) stop = StopReason.TargetReached;
                                break; // otherwise: wait until more of the phone has been read
                            }
                        }

                        bool backedUp = IsBackedUp(f, options, dest, index, out string backupPath);
                        if (backedUp && move != null)
                        {
                            // Move: an earlier copy only counts if it is byte-for-byte identical to the phone's original.
                            var check = CheckExistingCopy(session, options, f, backupPath, move, state, result, ct);
                            if (check == ExistingCopy.PhoneGone) return; // Outcome and Message are set
                            if (check == ExistingCopy.MissingOrDifferent) backedUp = false; // copy it again (checked), then it can be moved
                        }
                        if (!backedUp)
                        {
                            long? freeNow = freeSpace(dest);
                            if (newBytesPlanned + size > budget || (freeNow.HasValue && freeNow.Value < size + options.SpaceReserveBytes))
                            {
                                stop = StopReason.DriveFull;
                                summary.StoppedBecauseFull = true;
                                break;
                            }
                        }

                        queue.Dequeue();
                        if (item.LooksNew) state.QueuedNewBytes -= size;
                        summary.AddTaken(f);
                        if (backedUp)
                        {
                            result.AlreadyBackedUp++;
                            state.Snapshot.AlreadyBackedUp++;
                            Report(state);
                            continue;
                        }

                        newBytesPlanned += size;
                        if (state.Snapshot.Stage != BackupStage.Copying)
                        {
                            state.Snapshot.Stage = BackupStage.Copying;
                            state.CopyClock = Stopwatch.StartNew();
                        }
                        if (!CopyAndTrack(session, options, f, dest, staging, index, state, result, move, ref consecutiveFailures, ct))
                        {
                            return; // phone gone / drive full: Outcome and Message are set
                        }
                        Report(state);
                    }

                    if (stop != StopReason.None || listingDone) break;
                }
            }

            if (stop == StopReason.DriveFull)
            {
                long? freeNow = freeSpace(dest);
                string where = SelectionSummary.Range(summary.TakenFrom, summary.TakenTo);
                log.Warn($"Stopped: the drive is full (free {(freeNow.HasValue ? Naming.FormatBytes(freeNow.Value) : "unknown")}).");
                if (options.Amount == BackupAmount.AsMuchAsFits)
                {
                    result.Outcome = BackupOutcome.Completed;
                }
                else
                {
                    result.Outcome = BackupOutcome.NotEnoughSpace;
                    result.Message = "The backup drive is full" +
                                     (freeNow.HasValue ? " (only " + Naming.FormatBytes(freeNow.Value) + " free" : " (") +
                                     $"; Pixport always keeps {Naming.FormatBytes(options.SpaceReserveBytes)} free for Windows). " +
                                     (summary.TakenItems > 0 ? $"Everything taken {where} is backed up." : "Nothing could be copied.");
                }
                return;
            }

            result.Outcome = BackupOutcome.Completed;
        }

        /// <summary>Once the whole phone is read: works out exactly how much is left to copy (for "X of Y" and the time estimate).</summary>
        private static void PlanRemaining(BackupOptions options, Queue<Pending> queue, BackupIndex index, long readBytes, int percent,
                                          long takenBytes, long budgetLeft, RunState state)
        {
            long limit = options.Amount == BackupAmount.Percentage ? (long)Math.Round(readBytes * (percent / 100.0)) : long.MaxValue;
            long taken = takenBytes, newBytes = 0;
            int newItems = 0;
            bool first = takenBytes == 0;
            foreach (var item in queue)
            {
                long size = Math.Max(0, item.File.Size);
                if (options.Amount == BackupAmount.Percentage && taken + size > limit && !first) break;
                if (item.LooksNew)
                {
                    if (newBytes + size > budgetLeft) break;
                    newBytes += size;
                    newItems++;
                }
                taken += size;
                first = false;
            }
            state.Snapshot.ToCopy = state.Snapshot.Processed + newItems;
            state.Snapshot.BytesToCopy = state.Snapshot.BytesDone + newBytes;
            state.PlannedRemainingKnown = true;
        }

        /// <summary>Estimated overall progress: share of the phone read x share of the read part that's done.</summary>
        private static void UpdateEstimate(RunState state)
        {
            var s = state.Snapshot;
            double fraction;
            if (state.ListingDone && state.PlannedRemainingKnown)
            {
                fraction = s.BytesToCopy > 0 ? (double)s.BytesDone / s.BytesToCopy : 1;
            }
            else
            {
                double readShare = Math.Max(0.01, Math.Min(1, s.ListingFraction));
                long knownWork = s.BytesDone + Math.Max(0, state.QueuedNewBytes);
                double doneShare = knownWork > 0 ? (double)s.BytesDone / knownWork : 1;
                fraction = readShare * doneShare;
            }
            s.Fraction = Math.Max(0, Math.Min(1, fraction));
        }

        /// <summary>Already copied earlier (index), or already sitting where it would go (e.g. the index was deleted)?</summary>
        private static bool IsBackedUp(DeviceFile file, BackupOptions options, string dest, BackupIndex index, out string backupPath)
        {
            var key = BackupIndex.KeyFor(file);
            backupPath = null;
            if (options.OnlyNew && index.Contains(key))
            {
                var rel = index.PathOf(key);
                if (rel != null) backupPath = Path.Combine(dest, rel);
                return true;
            }
            var guessDir = Naming.RelativeFolder(options.Layout, Naming.Choose(null, file), file);
            var guessPath = Path.Combine(dest, guessDir, Naming.SanitizeName(file.Name));
            if (SameSizeFileExists(guessPath, file.Size))
            {
                index.Add(key, Path.Combine(guessDir, Path.GetFileName(guessPath)));
                backupPath = guessPath;
                return true;
            }
            return false;
        }

        private enum ExistingCopy { Identical, MissingOrDifferent, CouldNotCheck, PhoneGone }

        /// <summary>
        /// Move mode, for an item backed up earlier: re-read it from the phone and compare it byte-for-byte (SHA-256)
        /// with the copy in the backup folder. Only an identical copy lets the original be deleted.
        /// </summary>
        private ExistingCopy CheckExistingCopy(IDeviceSession session, BackupOptions options, DeviceFile file, string backupPath,
                                       MoveTracker move, RunState state, BackupResult result, CancellationToken ct)
        {
            if (backupPath == null || !File.Exists(backupPath))
            {
                log.Info($"{file.SourcePath}: its earlier copy is no longer in the backup folder; copying it again before moving.");
                return ExistingCopy.MissingOrDifferent;
            }
            state.Snapshot.CurrentItem = file.Name;
            state.Snapshot.CurrentItemDate = LibrarySelector.SortDate(file);
            state.Snapshot.CurrentAction = BackupAction.Checking;
            Report(state);
            try
            {
                byte[] phoneHash = null;
                Exception last = null;
                for (int attempt = 1; attempt <= Math.Max(1, options.MaxAttempts) && phoneHash == null; attempt++)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        using (var src = session.OpenRead(file))
                        using (var sha = SHA256.Create())
                        {
                            var buffer = new byte[1024 * 1024];
                            int n;
                            long received = 0;
                            while ((n = src.Read(buffer, 0, buffer.Length)) > 0) // read to the end (see Download)
                            {
                                sha.TransformBlock(buffer, 0, n, null, 0);
                                received += n;
                            }
                            sha.TransformFinalBlock(new byte[0], 0, 0);
                            if (received == 0) throw new InvalidDataException("The phone sent an empty file.");
                            if (file.Size > 0 && received != file.Size) throw new TransferMismatchException(file, received);
                            phoneHash = sha.Hash;
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (TransferMismatchException) { throw; }
                    catch (Exception ex)
                    {
                        last = ex;
                        state.HadReadError = true;
                        if (session.IsDisconnectError(ex)) throw;
                    }
                }
                if (phoneHash == null) throw last ?? new IOException("Couldn't read the file from the phone.");

                if (HashEquals(phoneHash, HashFile(backupPath)))
                {
                    move.Verified.Add(file);
                    state.Snapshot.Checked++;
                    return ExistingCopy.Identical;
                }
                log.Warn($"{file.SourcePath}: the copy at {backupPath} is not identical to the phone's original; copying it again before moving.");
                return ExistingCopy.MissingOrDifferent;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (TransferMismatchException ex)
            {
                move.NoVerifiedCopy.Add(file);
                result.Outcome = BackupOutcome.DeviceLost;
                result.Message = MismatchAdvice;
                log.Error($"Stopped: {ex.Message}");
                return ExistingCopy.PhoneGone;
            }
            catch (Exception ex)
            {
                move.NoVerifiedCopy.Add(file);
                log.Error($"Couldn't check {file.SourcePath} against its copy; keeping it on the phone.", ex);
                if (session.IsDisconnectError(ex) || !session.IsAlive())
                {
                    result.Outcome = BackupOutcome.DeviceLost;
                    result.Message = "Lost the connection to the phone.";
                    return ExistingCopy.PhoneGone;
                }
                return ExistingCopy.CouldNotCheck;
            }
            finally
            {
                state.Snapshot.CurrentAction = BackupAction.Copying;
            }
        }

        /// <summary>Copies one file with retries and records the outcome. Returns false when the whole backup must stop.</summary>
        private bool CopyAndTrack(IDeviceSession session, BackupOptions options, DeviceFile file, string dest, string staging,
                                  BackupIndex index, RunState state, BackupResult result, MoveTracker move,
                                  ref int consecutiveFailures, CancellationToken ct)
        {
            state.Snapshot.CurrentAction = BackupAction.Copying;
            state.Snapshot.CurrentItem = file.Name;
            state.Snapshot.CurrentItemDate = LibrarySelector.SortDate(file);
            Report(state);

            long bytesBefore = state.Snapshot.BytesDone;
            try
            {
                var outcome = CopyOne(session, options, file, dest, staging, index, state, move != null, ct);
                consecutiveFailures = 0;
                if (move != null)
                {
                    if (outcome.Verified && state.HadReadError)
                    {
                        move.KeptAfterReadError.Add(file);
                        log.Info($"Keeping on the phone for now: {file.SourcePath} - copied after a read error; it will be re-checked next time.");
                    }
                    else if (outcome.Verified) move.Verified.Add(file);
                    else
                    {
                        move.NoVerifiedCopy.Add(file);
                        log.Warn($"Keeping on the phone: {file.SourcePath} - its copy couldn't be verified.");
                    }
                }
                if (outcome.Copied)
                {
                    result.Copied++;
                    result.BytesCopied += outcome.Bytes;
                    state.Snapshot.Copied++;
                    state.Snapshot.BytesCopied += outcome.Bytes;
                }
                else
                {
                    result.AlreadyBackedUp++;
                    state.Snapshot.AlreadyBackedUp++;
                }
                return true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (TransferMismatchException ex)
            {
                result.Failed++;
                state.Snapshot.Failed++;
                result.FailedItems.Add(file.SourcePath + "  -  " + ex.Message);
                result.Outcome = BackupOutcome.DeviceLost;
                result.Message = MismatchAdvice;
                log.Error($"Stopped: {ex.Message}");
                return false;
            }
            catch (DiskFullException ex)
            {
                result.Outcome = BackupOutcome.NotEnoughSpace;
                result.Message = "The backup drive is full. " + ex.Message;
                result.Selection.StoppedBecauseFull = true;
                log.Error("Disk full.", ex.InnerException);
                return false;
            }
            catch (Exception ex)
            {
                result.Failed++;
                state.Snapshot.Failed++;
                result.FailedItems.Add(file.SourcePath + "  -  " + ex.Message);
                log.Error($"Failed: {file.SourcePath}", ex);
                consecutiveFailures++;

                bool gone = session.IsDisconnectError(ex) || !session.IsAlive();
                if (gone || consecutiveFailures >= options.MaxConsecutiveFailures)
                {
                    result.Outcome = BackupOutcome.DeviceLost;
                    result.Message = gone
                        ? "Lost the connection to the phone."
                        : $"{consecutiveFailures} items in a row couldn't be copied, so the backup stopped.";
                    log.Warn(result.Message);
                    return false;
                }
                return true;
            }
            finally
            {
                // Count the file's full size as "done" (copied, skipped or failed) so the bar keeps moving.
                state.Snapshot.BytesDone = bytesBefore + Math.Max(0, file.Size);
                state.Snapshot.Processed++;
            }
        }

        private struct CopyOutcome
        {
            public bool Copied;
            public long Bytes;
            /// <summary>Move mode: the file in the backup folder was read back and matches what the phone sent.</summary>
            public bool Verified;
        }

        private CopyOutcome CopyOne(IDeviceSession session, BackupOptions options, DeviceFile file, string dest, string staging,
                                    BackupIndex index, RunState state, bool verify, CancellationToken ct)
        {
            Exception last = null;
            long bytesBefore = state.Snapshot.BytesDone;
            int attempts = Math.Max(1, options.MaxAttempts);
            for (int attempt = 1; attempt <= attempts; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                string temp = Path.Combine(staging, Guid.NewGuid().ToString("N") + ".part");
                try
                {
                    long received;
                    byte[] hash;
                    try
                    {
                        received = Download(session, file, temp, bytesBefore, state, verify, out hash, ct);
                    }
                    catch (Exception ex) when (!(ex is OperationCanceledException) && !IsDiskFull(ex))
                    {
                        // A failed read can leave the phone's transfer out of step; remember it (see Move mode).
                        if (!state.HadReadError) log.Warn("Read error from the phone; items copied from now on are only moved after a later re-check.");
                        state.HadReadError = true;
                        throw;
                    }
                    Verify(file, temp, received);
                    return Place(options, file, temp, received, hash, dest, index);
                }
                catch (OperationCanceledException)
                {
                    TryDelete(temp);
                    throw;
                }
                catch (Exception ex)
                {
                    TryDelete(temp);
                    state.Snapshot.BytesDone = bytesBefore;
                    if (IsDiskFull(ex)) throw new DiskFullException(ex);
                    if (ex is TransferMismatchException) throw; // retrying would read more out-of-step data
                    last = ex;
                    if (session.IsDisconnectError(ex)) throw;
                    if (attempt < attempts)
                    {
                        log.Warn($"Attempt {attempt} of {attempts} failed for {file.SourcePath}: {ex.Message}. Retrying.");
                        if (ct.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(options.RetryDelay.TotalMilliseconds * attempt)))
                            ct.ThrowIfCancellationRequested();
                    }
                }
            }
            throw last ?? new IOException("Copy failed.");
        }

        private long Download(IDeviceSession session, DeviceFile file, string temp, long bytesBefore, RunState state,
                              bool computeHash, out byte[] hash, CancellationToken ct)
        {
            long received = 0;
            hash = null;
            using (var sha = computeHash ? SHA256.Create() : null)
            using (var src = session.OpenRead(file))
            using (var dst = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024))
            {
                var buffer = new byte[1024 * 1024];
                int n;
                // No cancellation check inside the loop on purpose: abandoning a transfer half-way can leave the rest of
                // the file in the iPhone's pipe, which it then sends as the start of the next file. Stop happens between files.
                while ((n = src.Read(buffer, 0, buffer.Length)) > 0)
                {
                    dst.Write(buffer, 0, n);
                    sha?.TransformBlock(buffer, 0, n, null, 0);
                    received += n;
                    // Don't run past the file's announced size in the progress bar.
                    state.Snapshot.BytesDone = bytesBefore + (file.Size > 0 ? Math.Min(received, file.Size) : received);
                    Report(state);
                }
                dst.Flush(true);
                if (sha != null)
                {
                    sha.TransformFinalBlock(new byte[0], 0, 0);
                    hash = sha.Hash;
                }
            }
            return received;
        }

        private void Verify(DeviceFile file, string temp, long received)
        {
            if (received == 0)
                throw new InvalidDataException("The phone sent an empty file.");
            if (file.Size > 0 && received != file.Size)
            {
                // Never accept this. It is how a transfer that is out of step shows up: after an interrupted or failed
                // read, the iPhone can send the *previous* file's data for the next request.
                throw new TransferMismatchException(file, received);
            }
        }

        /// <summary>The phone sent a different amount of data than it listed for the file: the transfer is out of step.</summary>
        private sealed class TransferMismatchException : Exception
        {
            public TransferMismatchException(DeviceFile file, long received)
                : base($"The iPhone sent {received:N0} bytes for {file.Name}, which it lists as {file.Size:N0} bytes.") { }
        }

        private const string MismatchAdvice =
            "The iPhone sent data that didn't match the file Pixport asked for, so Pixport stopped to be safe " +
            "(nothing wrong was saved, and nothing was deleted from the iPhone). Unplug the iPhone, plug it back in, " +
            "and start again: it continues where it left off.";

        private CopyOutcome Place(BackupOptions options, DeviceFile file, string temp, long received, byte[] receivedHash, string dest, BackupIndex index)
        {
            var date = Naming.Choose(MediaInspector.TryReadDateTaken(temp), file);
            string relDir = Naming.RelativeFolder(options.Layout, date, file);
            string dir = Path.Combine(dest, relDir);
            Directory.CreateDirectory(dir);

            string name = Naming.SanitizeName(file.Name);
            string target = Path.Combine(dir, name);
            int n = 2;
            while (File.Exists(target))
            {
                if (new FileInfo(target).Length == received)
                {
                    // Same name and size already there. In move mode, compare contents before trusting it;
                    // a different photo with the same name and size is kept side by side instead.
                    bool identical = receivedHash == null || HashEquals(receivedHash, HashFile(target));
                    if (identical)
                    {
                        TryDelete(temp);
                        index.Add(BackupIndex.KeyFor(file), Path.Combine(relDir, Path.GetFileName(target)));
                        return new CopyOutcome { Copied = false, Bytes = 0, Verified = receivedHash != null };
                    }
                }
                target = Path.Combine(dir, Naming.NumberedName(name, n++));
            }

            File.Move(temp, target);
            if (date.Value.HasValue && !date.MonthOnly)
            {
                TrySetTimes(target, date.Value.Value);
            }
            index.Add(BackupIndex.KeyFor(file), Path.Combine(relDir, Path.GetFileName(target)));
            // Move mode: read the saved file back from disk and compare with what the phone sent.
            bool verified = receivedHash != null && HashEquals(receivedHash, HashFile(target));
            if (receivedHash != null && !verified) log.Error($"Read-back check FAILED for {target}; the original stays on the phone.");
            return new CopyOutcome { Copied = true, Bytes = received, Verified = verified };
        }

        // ------------------------------------------------------------------ move mode

        /// <summary>What may be deleted from the phone at the end of a move.</summary>
        private sealed class MoveTracker
        {
            public readonly HashSet<DeviceFile> Verified = new HashSet<DeviceFile>();
            public readonly HashSet<DeviceFile> NoVerifiedCopy = new HashSet<DeviceFile>();
            public readonly HashSet<DeviceFile> KeptAfterReadError = new HashSet<DeviceFile>();
            public readonly List<string> GroupOrder = new List<string>();
            public readonly Dictionary<string, List<DeviceFile>> Groups = new Dictionary<string, List<DeviceFile>>(StringComparer.Ordinal);

            /// <summary>Remembers every file of a phone folder (all types, except edit sidecars) by "asset".</summary>
            public void RegisterFolder(IEnumerable<DeviceFile> files)
            {
                foreach (var f in files)
                {
                    if (MediaKinds.Classify(f.Name) == MediaKind.Sidecar) continue;
                    var key = AssetKey(f);
                    if (!Groups.TryGetValue(key, out var list))
                    {
                        Groups[key] = list = new List<DeviceFile>();
                        GroupOrder.Add(key);
                    }
                    list.Add(f);
                }
            }
        }

        private static readonly Regex TrailingNumber = new Regex(@"(\d+)$", RegexOptions.CultureInvariant);

        /// <summary>
        /// Files that belong to one photo on the iPhone share a folder and number: IMG_1234.HEIC + IMG_1234.MOV (Live Photo),
        /// IMG_E1234.HEIC (edited version). Deleting one of them may delete the whole photo, so they are handled together.
        /// </summary>
        internal static string AssetKey(DeviceFile f)
        {
            var stem = Path.GetFileNameWithoutExtension(f.Name) ?? f.Name;
            var m = TrailingNumber.Match(stem);
            return (f.ParentPath ?? string.Empty).ToUpperInvariant() + "|" + (m.Success ? m.Groups[1].Value : stem.ToUpperInvariant());
        }

        private void DeleteVerified(IDeviceSession session, MoveTracker move, BackupResult result, RunState state, CancellationToken ct)
        {
            result.KeptNoVerifiedCopy = move.NoVerifiedCopy.Count;
            result.KeptAfterReadError = move.KeptAfterReadError.Count;
            var toDelete = new List<DeviceFile>();
            foreach (var key in move.GroupOrder)
            {
                var members = move.Groups[key];
                int verified = members.Count(move.Verified.Contains);
                if (verified == 0) continue;               // not part of this backup
                if (verified < members.Count)
                {
                    // e.g. the photo of a Live Photo was copied but its video wasn't (filter, percentage, failure):
                    // deleting the photo could take the video with it, so keep both.
                    result.KeptIncompleteGroups += verified;
                    log.Info($"Keeping on the phone: {string.Join(", ", members.Select(m => m.Name))} - not every part is backed up.");
                    continue;
                }
                toDelete.AddRange(members);
            }
            if (toDelete.Count == 0) return;

            log.Info($"Deleting {toDelete.Count} verified items from the phone.");
            state.Snapshot.Stage = BackupStage.Deleting;
            state.Snapshot.CurrentAction = BackupAction.Deleting;
            state.Snapshot.ToDelete = toDelete.Count;
            Report(state, force: true);

            int refusedInARow = 0;
            foreach (var f in toDelete)
            {
                ct.ThrowIfCancellationRequested();
                state.Snapshot.CurrentItem = f.Name;
                state.Snapshot.CurrentItemDate = LibrarySelector.SortDate(f);
                if (session.TryDelete(f, out string error))
                {
                    result.DeletedFromPhone++;
                    state.Snapshot.Deleted++;
                    refusedInARow = 0;
                    log.Info("Deleted from the phone: " + f.SourcePath);
                }
                else
                {
                    result.DeleteRefused++;
                    refusedInARow++;
                    log.Warn($"The phone didn't delete {f.SourcePath}: {error}");
                    if (session.IsAlive() == false)
                    {
                        result.DeleteMessage = "Lost the connection to the iPhone while removing items; the rest were kept on it.";
                        break;
                    }
                    if (refusedInARow >= 3)
                    {
                        result.DeleteMessage = "The iPhone didn't allow deleting photos (" + error + "). " +
                                               "This usually happens when iCloud Photos is turned on. Your copies are safe; nothing else was deleted.";
                        break;
                    }
                }
                Report(state);
            }
        }

        private static byte[] HashFile(string path)
        {
            using (var sha = SHA256.Create())
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024))
            {
                return sha.ComputeHash(fs);
            }
        }

        private static bool HashEquals(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        // ------------------------------------------------------------------ helpers

        private sealed class RunState
        {
            public IProgress<BackupProgress> Progress;
            public BackupProgress Snapshot;
            public Stopwatch CopyClock;
            public bool PlannedRemainingKnown;
            public bool ListingDone;
            public bool HadReadError;       // a read from the phone failed during this run
            public long QueuedNewBytes;     // estimate: new bytes still waiting in the queue
            public long LastReportTicks = -1;
            public readonly Stopwatch Clock = Stopwatch.StartNew();
        }

        private static void Report(RunState state, bool force = false)
        {
            if (state.Progress == null) return;
            long now = state.Clock.ElapsedTicks;
            if (!force && state.LastReportTicks >= 0 &&
                now - state.LastReportTicks < ReportInterval.TotalSeconds * Stopwatch.Frequency)
            {
                return;
            }
            state.LastReportTicks = now;
            if (state.Snapshot.Stage != BackupStage.Finished && state.Snapshot.Stage != BackupStage.Deleting) UpdateEstimate(state);
            var s = state.Snapshot;
            state.Progress.Report(new BackupProgress
            {
                Stage = s.Stage,
                Scanned = s.Scanned,
                ListingComplete = s.ListingComplete,
                ListingFraction = s.ListingFraction,
                ToCopy = s.ToCopy,
                BytesToCopy = s.BytesToCopy,
                Processed = s.Processed,
                Copied = s.Copied,
                Failed = s.Failed,
                AlreadyBackedUp = s.AlreadyBackedUp,
                BytesDone = s.BytesDone,
                BytesCopied = s.BytesCopied,
                CurrentItem = s.CurrentItem,
                CurrentItemDate = s.CurrentItemDate,
                CurrentAction = s.CurrentAction,
                CopyElapsed = state.CopyClock?.Elapsed ?? TimeSpan.Zero,
                Fraction = s.Fraction,
                Checked = s.Checked,
                ToDelete = s.ToDelete,
                Deleted = s.Deleted,
            });
        }

        private static bool SameSizeFileExists(string path, long size)
        {
            try
            {
                var fi = new FileInfo(path);
                return fi.Exists && fi.Length == size;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static long? DefaultFreeSpace(string folder)
        {
            try
            {
                var root = Path.GetPathRoot(Path.GetFullPath(folder));
                if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal)) return null;
                return new DriveInfo(root).AvailableFreeSpace;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static bool IsDiskFull(Exception ex)
        {
            const int ERROR_HANDLE_DISK_FULL = unchecked((int)0x80070027);
            const int ERROR_DISK_FULL = unchecked((int)0x80070070);
            return ex is IOException && (ex.HResult == ERROR_DISK_FULL || ex.HResult == ERROR_HANDLE_DISK_FULL);
        }

        private void CleanStaging(string staging)
        {
            try
            {
                if (!Directory.Exists(staging)) return;
                foreach (var f in Directory.GetFiles(staging, "*.part")) TryDelete(f);
            }
            catch (Exception ex)
            {
                log.Warn("Couldn't clean temporary files: " + ex.Message);
            }
        }

        private static void TryHide(string dir)
        {
            try
            {
                var di = new DirectoryInfo(dir);
                di.Attributes |= FileAttributes.Hidden;
            }
            catch (Exception)
            {
                // cosmetic only
            }
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception)
            {
                // left-over temp files are cleaned on the next run
            }
        }

        private void TrySetTimes(string path, DateTime local)
        {
            try
            {
                File.SetCreationTime(path, local);
            }
            catch (Exception) { /* not supported everywhere */ }
            try
            {
                File.SetLastWriteTime(path, local);
            }
            catch (Exception ex)
            {
                log.Warn($"Couldn't set the date on {path}: {ex.Message}");
            }
        }

        private sealed class DiskFullException : Exception
        {
            public DiskFullException(Exception inner) : base(inner.Message, inner) { }
        }
    }
}
