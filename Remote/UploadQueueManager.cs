using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;

namespace ExifBatchEditor.Remote;

public enum UploadQueueState { Idle, Running, Paused }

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
    public event Action? Settled;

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

    private readonly List<UploadItem> _pending = new();
    private int _activeWorkers;
    private CancellationTokenSource _pauseCts = new();
    private CancellationTokenSource _stopCts = new();

    private Func<Task<IRemoteFileClient>>? _cloneClient;
    private Func<int>? _getMaxWorkers;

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
        // this class's own comment on why that used to be a real bug.
        if (!HasOutstandingWork) Items.Clear();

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
        _pending.Clear();
        State = UploadQueueState.Idle;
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
                    ItemFinished?.Invoke();
                }
                catch (OperationCanceledException)
                {
                    if (stopToken.IsCancellationRequested)
                    {
                        item.State = UploadItemState.Canceled;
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
            Settled?.Invoke();
        }
    }

    private static long SafeFileLength(string path)
    {
        try { return new FileInfo(path).Length; }
        catch { return 1; }
    }
}
