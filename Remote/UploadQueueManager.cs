using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;

namespace ExifBatchEditor.Remote;

public enum UploadQueueState { Idle, Running, Paused }

// What to do about a file whose name already exists in the destination directory - asked
// via UploadQueueManager.ConflictPrompt the first time a genuinely new (never-before-
// attempted) item turns out to collide with something already on the server. The "All"
// variants apply for the rest of the current batch (reset whenever a fresh batch starts -
// see UploadQueueManager.Enqueue), not permanently across unrelated future uploads.
public enum UploadConflictChoice { Overwrite, Skip, OverwriteAll, SkipAll }

// Persistent, append-able upload queue - replaces the old one-shot "upload this batch and
// block until done" design, which was the root cause of two real bugs: dragging in more
// files while an upload was already running started a SECOND overlapping worker pool that
// also tried to reuse the app's single primary connection, and the periodic remote-listing
// refresh used that same primary connection while a worker still had it mid-transfer - both
// are two commands racing on one FTP control connection, which a server answers with
// "500 Unknown command" since it can only ever be mid-reply to one command at a time.
// Fixed structurally here: the primary connection is NEVER used for transfer work at all -
// every worker clones its own dedicated connection (see Configure), and the primary stays
// reserved for browsing/listing only. Safe to call Enqueue at any time, including while
// workers are already running.
//
// Threading model: every method here (including the worker loop between awaits) only ever
// runs as a continuation on the UI thread's SynchronizationContext - the same convention
// already used throughout this app's async code. That means picking the next pending item
// and removing it from the list happens as one atomic synchronous step relative to every
// OTHER worker's loop (nothing else can run on this thread until the next await), so a
// plain List<UploadItem> is safe here with no locks needed - unlike Mark1Ftp's C++
// TransferManager, which uses real OS threads and genuinely needs a mutex for the
// equivalent queue.
public class UploadQueueManager
{
    public ObservableCollection<UploadItem> Items { get; } = new();

    // Fires once the queue genuinely has nothing left to do (no pending items, zero active
    // workers) as a result of items actually finishing - not when Pause merely halts things
    // with work still outstanding. Callers use this to show a "transfer complete" summary.
    // Carries this batch's own tallies directly (rather than letting the caller scan
    // Items) since a successfully-Done item is removed from Items the instant it finishes
    // (see WorkerLoopAsync) - by the time this fires, Items may no longer contain any
    // Done rows to count at all.
    public event Action<int, int, int, int>? Settled; // (done, errored, canceled, skipped)

    // Fires after each item lands (Done, Error, or Canceled - not Paused, which isn't
    // actually finished) so the UI can refresh the remote listing as results come in,
    // rather than only once at the very end of the whole queue.
    public event Action? ItemFinished;

    public UploadQueueState State { get; private set; } = UploadQueueState.Idle;

    public bool HasOutstandingWork => _pending.Count > 0 || _activeWorkers > 0;
    public bool HasFailedItems => Items.Any(i => i.State == UploadItemState.Error);

    // Cumulative across every batch since the last ResetSessionTally() call (see
    // FtpConnect_Click), NOT reset by Enqueue's own Items.Clear() below - this is what
    // lets the session tally shown at the bottom of the FTP panel keep counting across
    // multiple upload batches even though the per-file list itself only ever shows the
    // most recent one.
    public int SessionUploadedCount { get; private set; }
    public int SessionFailedCount { get; private set; }

    public void ResetSessionTally()
    {
        SessionUploadedCount = 0;
        SessionFailedCount = 0;
    }

    // Supplies the Overwrite/Skip/Overwrite All/Skip All prompt (see UploadConflictChoice)
    // - wired once by the UI (InitUploadQueue), shown the first time a genuinely new item
    // collides with an existing same-named remote file. Left null-safe (defaults to
    // Overwrite, the old pre-conflict-check behavior) so this class has no hard WPF
    // dependency of its own.
    public Func<string, Task<UploadConflictChoice>>? ConflictPrompt { get; set; }

    private readonly List<UploadItem> _pending = new();
    private int _activeWorkers;
    private CancellationTokenSource _pauseCts = new();
    private CancellationTokenSource _stopCts = new();

    private Func<Task<IRemoteFileClient>>? _cloneClient;
    private Func<int>? _getMaxWorkers;

    // Per-BATCH state (reset together whenever a fresh batch starts - see Enqueue):
    // _batchOverwriteAll remembers an "All" choice for the rest of this batch only, never
    // persisting into an unrelated later batch; _existingNamesByDir caches one directory
    // listing per remote folder actually touched this batch rather than re-listing per
    // file; the four counters back the Settled event's tallies, since a Done item is
    // removed from Items the moment it finishes and so can no longer be counted there.
    private bool? _batchOverwriteAll;
    private readonly Dictionary<string, HashSet<string>> _existingNamesByDir = new();
    private int _batchDone, _batchErrored, _batchCanceled, _batchSkipped;

    // Serializes conflict resolution so concurrent workers (Concurrent Transfers > 1)
    // never show more than one Overwrite/Skip prompt at once - without this, several
    // different files all colliding in the same batch could each pop their own modal
    // dialog simultaneously.
    private readonly SemaphoreSlim _conflictGate = new(1, 1);

    // Must be called once after connecting, before the first Enqueue - cloneClient opens a
    // NEW dedicated connection per worker (never the primary); getMaxWorkers is read fresh
    // on every worker-start decision so a live Concurrent Transfers change takes effect
    // immediately, same convention as the setting already had before this redesign.
    public void Configure(Func<Task<IRemoteFileClient>> cloneClient, Func<int> getMaxWorkers)
    {
        _cloneClient = cloneClient;
        _getMaxWorkers = getMaxWorkers;
    }

    public void Enqueue(IEnumerable<string> localPaths, string remoteDirectory)
    {
        // Starting a genuinely fresh batch (nothing left pending or running from whatever
        // came before) clears out that previous batch's rows first, so the panel doesn't
        // just keep accumulating every file ever uploaded this session - dropping more
        // files onto an ALREADY-running/paused queue instead keeps appending exactly as
        // before (HasOutstandingWork is true then), which must never be disrupted - see
        // this class's own comment on why that used to be a real bug. Everything else
        // scoped to "this batch" (the remembered Overwrite All/Skip All choice, the
        // per-directory existing-name cache, and the tallies behind Settled) resets here
        // too, for the same reason.
        if (!HasOutstandingWork)
        {
            Items.Clear();
            _batchOverwriteAll = null;
            _existingNamesByDir.Clear();
            _batchDone = _batchErrored = _batchCanceled = _batchSkipped = 0;
        }

        foreach (var path in localPaths)
        {
            var item = new UploadItem(path, remoteDirectory);
            Items.Add(item);
            _pending.Add(item);
        }
        EnsureWorkersRunning();
    }

    public void Pause()
    {
        if (State != UploadQueueState.Running) return;
        State = UploadQueueState.Paused;
        _pauseCts.Cancel();
        _pauseCts = new CancellationTokenSource();
    }

    public void Resume()
    {
        if (State != UploadQueueState.Paused) return;
        State = UploadQueueState.Idle;
        EnsureWorkersRunning();
    }

    // Cancels every in-flight transfer and discards everything still waiting - a stopped
    // item's partial remote file is left as-is (still resumable later via a fresh Enqueue
    // of the same file, same Resume-based upload path as Pause/Retry use), only the QUEUE
    // forgets about it.
    public void Stop()
    {
        _stopCts.Cancel();
        _stopCts = new CancellationTokenSource();
        foreach (var item in _pending) item.State = UploadItemState.Canceled;
        _batchCanceled += _pending.Count;
        _pending.Clear();
        State = UploadQueueState.Idle;
        // Any worker still actively uploading will reach its own CheckSettled() once it
        // unwinds, but if the queue was Paused (zero active workers, only pending items -
        // now cleared above) nothing else would ever call it, so this covers that case too.
        CheckSettled();
    }

    // Re-queues every item currently showing Error - reuses the exact same resumable
    // upload path as a fresh file, so a retry continues from wherever the failed attempt
    // actually left off rather than re-sending bytes the server already has.
    public void RetryFailed()
    {
        var failed = Items.Where(i => i.State == UploadItemState.Error).ToList();
        foreach (var item in failed)
        {
            item.State = UploadItemState.Pending;
            item.ErrorMessage = null;
            _pending.Add(item);
        }
        EnsureWorkersRunning();
    }

    private void EnsureWorkersRunning()
    {
        if (_cloneClient == null || _getMaxWorkers == null) return;
        if (State == UploadQueueState.Paused) return;
        State = UploadQueueState.Running;

        // Deliberately not "min(pending.Count, wanted)" - same reasoning as Mark1Ftp's
        // TransferManager: always try to bring the full worker count online whenever there
        // is any pending work, rather than sizing to a snapshot of the queue that's stale
        // the instant a second batch is added a moment later. A worker that starts and
        // finds nothing left (another worker got there first) just exits immediately.
        int wanted = _pending.Count > 0 ? _getMaxWorkers() : 0;
        while (_activeWorkers < wanted)
        {
            _activeWorkers++;
            _ = WorkerLoopAsync();
        }
    }

    private async Task WorkerLoopAsync()
    {
        IRemoteFileClient? client;
        try
        {
            client = await _cloneClient!();
        }
        catch
        {
            _activeWorkers--;
            CheckSettled();
            return;
        }

        try
        {
            while (true)
            {
                if (State == UploadQueueState.Paused) break;
                if (_pending.Count == 0) break;
                var item = _pending[0];
                _pending.RemoveAt(0);

                if (!await ResolveConflictAsync(client, item))
                {
                    item.State = UploadItemState.Skipped;
                    _batchSkipped++;
                    ItemFinished?.Invoke();
                    continue;
                }

                item.State = UploadItemState.Uploading;
                item.ErrorMessage = null;

                var pauseToken = _pauseCts.Token;
                var stopToken = _stopCts.Token;
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(pauseToken, stopToken);

                var progress = new Progress<long>(bytes =>
                {
                    long size = Math.Max(1, SafeFileLength(item.LocalPath));
                    item.ProgressPercent = Math.Min(100.0, bytes * 100.0 / size);
                });

                try
                {
                    await client.UploadFileAsync(item.LocalPath, item.RemoteDirectory, item.FileName, progress, linked.Token);
                    item.ProgressPercent = 100;
                    item.State = UploadItemState.Done;
                    SessionUploadedCount++;
                    _batchDone++;
                    // Disappears from the panel the instant it succeeds - Items no longer
                    // needs to hold onto a finished row for the user to notice it
                    // completed, unlike Error/Canceled/Skipped, which stay visible since
                    // those need the user's attention (Retry Failed, reviewing what was
                    // skipped, etc.).
                    Items.Remove(item);
                    ItemFinished?.Invoke();
                }
                catch (OperationCanceledException)
                {
                    if (stopToken.IsCancellationRequested)
                    {
                        item.State = UploadItemState.Canceled;
                        _batchCanceled++;
                        ItemFinished?.Invoke();
                    }
                    else
                    {
                        // Paused mid-flight, not stopped - resumable. Goes back at the
                        // FRONT of the queue (not the end) since it's already partway
                        // uploaded, so Resume picks it up again before anything untouched.
                        item.State = UploadItemState.Paused;
                        _pending.Insert(0, item);
                    }
                }
                catch (Exception ex)
                {
                    item.State = UploadItemState.Error;
                    item.ErrorMessage = ex.Message;
                    SessionFailedCount++;
                    _batchErrored++;
                    ItemFinished?.Invoke();
                }
            }
        }
        finally
        {
            client.Dispose();
            _activeWorkers--;
            CheckSettled();
        }
    }

    private void CheckSettled()
    {
        if (_pending.Count == 0 && _activeWorkers == 0 && State != UploadQueueState.Paused)
        {
            State = UploadQueueState.Idle;
            Settled?.Invoke(_batchDone, _batchErrored, _batchCanceled, _batchSkipped);
        }
    }

    // Checked once per item, the first time it's actually dequeued for upload (see
    // UploadItem.ConflictChecked) - a file already on the server under this exact name is
    // NOT necessarily the same file as a prior paused/failed attempt of THIS item (that
    // case is handled separately, by UploadFileAsync's own resume logic, and never reaches
    // here since ConflictChecked is already true by then); it could just as easily be a
    // completely unrelated same-named file from an earlier, unrelated upload. Blindly
    // resuming onto that would silently corrupt it by appending unrelated bytes, so this
    // asks before ever touching it. Returns false if the item should be skipped instead of
    // uploaded.
    private async Task<bool> ResolveConflictAsync(IRemoteFileClient client, UploadItem item)
    {
        if (item.ConflictChecked) return true;
        item.ConflictChecked = true;

        await _conflictGate.WaitAsync();
        try
        {
            if (!_existingNamesByDir.TryGetValue(item.RemoteDirectory, out var names))
            {
                names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    foreach (var entry in await client.ListDirectoryAsync(item.RemoteDirectory))
                        if (!entry.IsDirectory) names.Add(entry.Name);
                }
                catch
                {
                    // Couldn't list the destination - fail open (proceed as if there's no
                    // conflict) rather than blocking every upload in the batch on a
                    // listing problem that may be unrelated to this specific file.
                }
                _existingNamesByDir[item.RemoteDirectory] = names;
            }

            if (!names.Contains(item.FileName)) return true;

            UploadConflictChoice choice = _batchOverwriteAll switch
            {
                true => UploadConflictChoice.Overwrite,
                false => UploadConflictChoice.Skip,
                null when ConflictPrompt != null => await ConflictPrompt(item.FileName),
                null => UploadConflictChoice.Overwrite, // no prompt wired up - old behavior
            };

            if (choice == UploadConflictChoice.OverwriteAll) _batchOverwriteAll = true;
            if (choice == UploadConflictChoice.SkipAll) _batchOverwriteAll = false;

            if (choice is UploadConflictChoice.Skip or UploadConflictChoice.SkipAll)
                return false;

            // Overwrite: delete the existing remote file first so the upload starts fresh
            // from byte 0, rather than UploadFileAsync's own resume logic treating it as a
            // continuation of what is actually an unrelated file. Best-effort - if the
            // delete itself fails, the upload still proceeds (worst case it falls back to
            // the normal resume behavior against the file that's still there).
            try
            {
                await client.DeleteAsync(CombineRemotePath(item.RemoteDirectory, item.FileName), isDirectory: false);
            }
            catch { /* best-effort, see above */ }
            names.Remove(item.FileName);
            return true;
        }
        finally
        {
            _conflictGate.Release();
        }
    }

    private static string CombineRemotePath(string directory, string name) =>
        directory.TrimEnd('/') + "/" + name;

    private static long SafeFileLength(string path)
    {
        try { return new FileInfo(path).Length; }
        catch { return 1; }
    }
}
