using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using SteamKit2;

namespace STS2Mobile.Steam;

// Sends saves to Steam in the background. Holds at most one change per file, the
// newest, so a slow connection never works through outdated versions. A change
// stays queued, in memory and in UnsentSaves, until Steam has confirmed it.
public class CloudUploadQueue : IDisposable
{
    private sealed class Change
    {
        public string Path;
        public byte[] Content; // null: delete
        public string Sha;
        public DateTimeOffset Timestamp;
        public DateTime Added;
        public long Order;
        public List<string> Replaces;
        public string Begun;
        public bool StartedOver;
        public int Rejections;
        public bool GivenUp;
    }

    // After this many refusals of one file by Steam, stop letting it hold up
    // the others. It stays recorded as unsent and is tried again next time.
    private const int MaxRejections = 5;

    // Shorter than the time UploadJobService keeps the app running.
    private const int MaxRetryMs = 30_000;

    // A change that has waited longer than this may meet a cloud that another
    // device has written to in the meantime.
    private static readonly TimeSpan ListExpiry = TimeSpan.FromSeconds(30);

    // Steam's own client sends this many at once within a batch.
    private const int ParallelUploads = 3;

    private readonly ICloudApi _api;
    private readonly CloudFileCache _files;
    private readonly UnsentSaves _unsent;
    private readonly int _gatherMs;
    private readonly int _retryMs;

    private readonly object _lock = new();
    private readonly Dictionary<string, Change> _changes = new();
    private long _nextOrder;
    private ulong _openBatch;
    private bool _batchSucceeded;

    // False until this queue has taken over what the last session left unsent.
    private volatile bool _ownsRecord;
    private volatile bool _checkCloudFirst;

    // Files that must not be changed in the cloud for the rest of the session.
    private readonly HashSet<string> _blocked = new();
    private bool _inGame;

    // Held while a round of transfers is running.
    private readonly SemaphoreSlim _round = new(1, 1);

    private readonly object _recordLock = new();
    private readonly SemaphoreSlim _added = new(0, 1);
    private readonly SemaphoreSlim _hurry = new(0, 1);
    private readonly CancellationTokenSource _stop = new();
    private volatile bool _disconnectWhenDone;
    private volatile bool _loginRejected;

    // gatherMs: how long to collect changes before sending, so one save of the
    // game (progress, run, history) goes out together and rapid rewrites of a
    // file are sent once.
    public CloudUploadQueue(
        ICloudApi api,
        CloudFileCache files,
        UnsentSaves unsent,
        int gatherMs = 1500,
        int retryMs = 3000
    )
    {
        _api = api;
        _files = files;
        _unsent = unsent;
        _gatherMs = gatherMs;
        _retryMs = retryMs;
        Stopped = Task.Run(RunAsync);
    }

    // Completes once nothing is sent any more.
    public Task Stopped { get; }

    // Changes Steam does not have, including those it keeps refusing.
    public int Count
    {
        get
        {
            lock (_lock)
                return _changes.Count;
        }
    }

    // Whether there is anything left to do: files to send or a batch to close.
    public bool HasWork
    {
        get
        {
            lock (_lock)
                return _openBatch != 0 || _changes.Values.Any(c => !c.GivenUp);
        }
    }

    public void Write(string path, byte[] content, DateTimeOffset timestamp) =>
        Add(path, content, timestamp, null);

    public void Delete(string path) => Add(path, null, default, null);

    // Queues a change left over from an earlier session.
    public void Resume(
        string path,
        byte[] content,
        DateTimeOffset timestamp,
        UnsentSaves.Entry entry
    ) => Add(path, content, timestamp, entry);

    public void Block(string path)
    {
        lock (_lock)
            _blocked.Add(path);
    }

    // From now on no sync follows that would compare two versions. So the list
    // stays as it is, and a file that another device changes is left alone.
    public void EnterGame()
    {
        lock (_lock)
            _inGame = true;
    }

    private void Add(
        string path,
        byte[] content,
        DateTimeOffset timestamp,
        UnsentSaves.Entry earlier
    )
    {
        var change = new Change
        {
            Path = path,
            Content = content,
            Sha = content == null ? null : CloudFileCache.ShaOf(content),
            Timestamp = timestamp,
            Added = DateTime.UtcNow,
        };
        lock (_lock)
        {
            if (_blocked.Contains(path))
            {
                PatchHelper.Log($"[Cloud] Leaving cloud {path} alone for this session");
                return;
            }
            _changes.TryGetValue(path, out var older);
            if (older != null && earlier != null)
                return; // this session's change is the newer one
            change.Order = _nextOrder++;
            change.Replaces = older?.Replaces ?? earlier?.Replaces ?? KnownVersion(path);
            change.Begun = older?.Begun ?? earlier?.Begun;
            change.StartedOver =
                content != null
                && (
                    older is { Content: null } or { StartedOver: true }
                    || earlier is { Delete: true } or { StartedOver: true }
                );
            _changes[path] = change;
            Show(change);
        }
        RecordInBackground();
        Signal(_added);
    }

    // Takes over what the last session left behind. openBatch: a batch that
    // could not be closed yet, or 0.
    public void TakeOver(ulong openBatch)
    {
        lock (_lock)
            if (_openBatch == 0)
                _openBatch = openBatch;
        _ownsRecord = true;
        Record();
        Signal(_added);
    }

    // The content waiting to be sent for a path; null if there is none.
    public byte[] GetWaiting(string path)
    {
        lock (_lock)
            return _changes.TryGetValue(path, out var change) ? change.Content : null;
    }

    // Forgets all waiting changes and waits for the transfers already running.
    // Returns the uploads that may still be open, by path.
    public async Task<Dictionary<string, UnsentSaves.Entry>> ClearAsync()
    {
        List<Change> cleared;
        lock (_lock)
        {
            cleared = _changes.Values.ToList();
            _changes.Clear();
        }
        await _round.WaitAsync().ConfigureAwait(false);
        _round.Release();
        Record();
        return cleared.ToDictionary(c => c.Path, c => new UnsentSaves.Entry { Begun = c.Begun });
    }

    // Loads a list requested at the given revision. Waiting changes stay visible
    // on top of it, except where another device has changed the file since: the
    // sync has to see and compare that version.
    public void Reload(List<CloudFile> list, long revision)
    {
        lock (_lock)
        {
            if (_inGame)
                return;
            _files.Load(list, revision);
            DropConflicts();
            foreach (var change in _changes.Values)
                Show(change);
        }
    }

    // Caller holds _lock. Returns the files where another device was faster.
    private List<string> DropConflicts()
    {
        var conflicts = new List<string>();
        foreach (var change in _changes.Values.ToList())
        {
            var inCloud = _files.ServerVersion(change.Path) ?? UnsentSaves.NotInCloud;
            if (inCloud == change.Begun)
                change.Begun = null; // it did arrive
            var wanted = change.Sha ?? UnsentSaves.NotInCloud;
            if (inCloud == "" || inCloud == wanted || change.Replaces.Contains(inCloud))
                continue;
            PatchHelper.Log($"[Cloud] {change.Path} was changed by another device, not sending");
            _changes.Remove(change.Path);
            conflicts.Add(change.Path);
        }
        return conflicts;
    }

    // Caller holds _lock. Lets the game see a change before Steam has it.
    private void Show(Change change)
    {
        if (change.Content == null)
            _files.Remove(change.Path);
        else
            _files.Set(
                new CloudFile(change.Path, change.Content.Length, change.Timestamp, change.Sha)
            );
    }

    // The app was away, possibly for hours.
    public void OnReturn()
    {
        _checkCloudFirst = true;
        SendNow();
    }

    // Sends without the usual gathering or retry delay. With disconnect, also
    // closes the connection afterwards, for when the app is leaving the screen.
    public void SendNow(bool disconnect = false)
    {
        _disconnectWhenDone = disconnect;
        Signal(_hurry);
        if (disconnect && !HasWork)
            Task.Run(DisconnectIfDone);
    }

    // Waits until everything is sent. Returns false if something could not be.
    public async Task<bool> DrainAsync(int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        SendNow();
        while (HasWork)
        {
            if (_loginRejected || Environment.TickCount64 >= deadline)
                return false;
            await Task.Delay(50);
        }
        return Count == 0;
    }

    public void Dispose()
    {
        _stop.Cancel();
    }

    private async Task RunAsync()
    {
        var failures = 0;
        try
        {
            while (!_loginRejected)
            {
                if (!HasWork)
                {
                    failures = 0;
                    Record();
                    DisconnectIfDone();
                    await _added.WaitAsync(_stop.Token).ConfigureAwait(false);
                    continue;
                }

                var delay =
                    failures == 0 ? _gatherMs : Math.Min(_retryMs << Math.Min(failures - 1, 5), MaxRetryMs);
                await _hurry.WaitAsync(delay, _stop.Token).ConfigureAwait(false);
                await _round.WaitAsync(_stop.Token).ConfigureAwait(false);
                try
                {
                    failures = await SendAllAsync().ConfigureAwait(false) ? 0 : failures + 1;
                }
                finally
                {
                    _round.Release();
                }
                // The cloud may have moved on, or have more than we know.
                _checkCloudFirst |= failures > 0;
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex)
        {
            PatchHelper.Log($"[Cloud] Uploads stopped: {ex}");
        }
        Record();
    }

    private void DisconnectIfDone()
    {
        if (!_disconnectWhenDone || HasWork)
            return;
        _disconnectWhenDone = false;
        _api.Disconnect();
    }

    // Returns false if something is left to retry.
    private async Task<bool> SendAllAsync()
    {
        List<Change> uploads;
        List<Change> deletes;
        try
        {
            await CheckCloudAsync().ConfigureAwait(false);
            lock (_lock)
            {
                var changes = _changes.Values.Where(c => !c.GivenUp).OrderBy(c => c.Order).ToList();
                uploads = changes.Where(c => c.Content != null).ToList();
                deletes = changes.Where(c => c.Content == null).ToList();
            }
            await BeginBatchAsync(
                    uploads.Where(c => !IsOnServer(c)).Select(c => c.Path).ToList(),
                    deletes.Where(IsKnownToServer).Select(c => c.Path).ToList()
                )
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[Cloud] Could not begin uploading: {ex.Message}");
            NoteFailure(ex);
            return false;
        }

        // Deletes last, and only if everything else arrived: a finished run must
        // not vanish from the cloud before its history entry is there.
        var ok = await SendAllAsync(uploads).ConfigureAwait(false);
        if (ok)
            ok = await SendAllAsync(deletes).ConfigureAwait(false);

        lock (_lock)
            _batchSucceeded = ok;
        await CompleteBatchAsync().ConfigureAwait(false);
        return ok && _openBatch == 0;
    }

    // Changes normally leave within seconds. After a failure, or when the app was
    // frozen in between, make sure no other device has saved since.
    private async Task CheckCloudAsync()
    {
        lock (_lock)
        {
            var waiting = _changes.Values.Where(c => !c.GivenUp).ToList();
            if (waiting.Count == 0)
                return;
            if (!_checkCloudFirst && waiting.All(c => DateTime.UtcNow - c.Added < ListExpiry))
                return;
        }

        var revision = _files.Revision;
        var list = await _api.ListAsync().ConfigureAwait(false);
        _checkCloudFirst = false;
        lock (_lock)
        {
            _files.LoadServerVersions(list, revision);
            foreach (var path in DropConflicts())
            {
                _files.ShowServerFile(path, list);
                if (_inGame)
                    _blocked.Add(path);
            }
        }
    }

    private async Task<bool> SendAllAsync(List<Change> changes)
    {
        var waiting = new ConcurrentQueue<Change>(changes);
        var ok = true;

        async Task Work()
        {
            while (!_stop.IsCancellationRequested && waiting.TryDequeue(out var change))
            {
                if (!IsCurrent(change))
                    continue; // a newer version is queued
                try
                {
                    await SendAsync(change, _openBatch).ConfigureAwait(false);
                    Finish(change);
                }
                catch (Exception ex)
                {
                    ok = false;
                    PatchHelper.Log($"[Cloud] {change.Path} not sent yet: {ex.Message}");
                    if (NoteFailure(ex))
                        waiting.Clear();
                    else if (!IsTemporary(ex) && ++change.Rejections >= MaxRejections)
                    {
                        PatchHelper.Log($"[Cloud] Giving up on {change.Path} for this session");
                        lock (_lock)
                            change.GivenUp = true;
                    }
                }
            }
        }

        // Without a batch there is only one change.
        var workers = _openBatch == 0 ? 1 : ParallelUploads;
        await Task.WhenAll(Enumerable.Range(0, workers).Select(_ => Work())).ConfigureAwait(false);
        return ok && !_stop.IsCancellationRequested;
    }

    private async Task BeginBatchAsync(List<string> uploads, List<string> deletes)
    {
        // Left open by an earlier failure to complete it.
        if (_openBatch != 0)
            await CompleteBatchAsync().ConfigureAwait(false);
        if (_openBatch != 0)
            throw new SteamUnavailableException("the previous batch is still open");
        if (uploads.Count + deletes.Count < 2)
            return;
        var batch = await _api.BeginBatchAsync(uploads, deletes).ConfigureAwait(false);
        lock (_lock)
        {
            _openBatch = batch;
            _batchSucceeded = false;
        }
        // On disk before anything else, so the next start can close it.
        Record();
    }

    private async Task CompleteBatchAsync()
    {
        if (_openBatch == 0)
            return;
        try
        {
            await _api.CompleteBatchAsync(_openBatch, _batchSucceeded).ConfigureAwait(false);
        }
        catch (SteamRequestException ex) when (!IsTemporary(ex))
        {
            // Steam no longer knows it.
            PatchHelper.Log($"[Cloud] Closing the upload batch: {ex.Message}");
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[Cloud] Closing the upload batch failed: {ex.Message}");
            NoteFailure(ex);
            return; // still open, so the next round tries again
        }
        lock (_lock)
            _openBatch = 0;
        Record();
    }

    private async Task SendAsync(Change change, ulong batch)
    {
        // An older version that was cut off makes Steam refuse later ones.
        if (change.Begun != null && change.Begun != change.Sha)
        {
            try
            {
                await _api.GiveUpUploadAsync(change.Path, change.Begun).ConfigureAwait(false);
            }
            catch (SteamRequestException ex)
            {
                PatchHelper.Log($"[Cloud] {change.Path}: {ex.Message}");
            }
            lock (_lock)
                change.Begun = null;
        }

        if (change.Content == null)
        {
            if (!IsKnownToServer(change))
                return;
            // If the answer gets lost, a missing file is our own doing.
            lock (_lock)
                if (!change.Replaces.Contains(UnsentSaves.NotInCloud))
                    change.Replaces.Add(UnsentSaves.NotInCloud);
            Record();
            await _api.DeleteAsync(change.Path, batch).ConfigureAwait(false);
            _files.SetServerVersion(change.Path, null);
            PatchHelper.Log($"[Cloud] Deleted {change.Path}");
            return;
        }

        if (IsOnServer(change))
        {
            PatchHelper.Log($"[Cloud] {change.Path} unchanged, not uploading");
            return;
        }

        // From here until Steam confirms, the cloud has either version.
        var version = change.Sha;
        lock (_lock)
        {
            if (!change.Replaces.Contains(version))
                change.Replaces.Add(version);
            change.Begun = version;
            if (_changes.TryGetValue(change.Path, out var latest))
                latest.Begun = version; // a newer save may have been queued by now
        }
        Record();
        _files.SetServerVersion(change.Path, "");

        await _api.UploadAsync(change.Path, change.Content, change.Timestamp, batch)
            .ConfigureAwait(false);
        _files.SetServerVersion(change.Path, version);
    }

    private void Finish(Change change)
    {
        lock (_lock)
        {
            if (_changes.TryGetValue(change.Path, out var latest) && latest == change)
                _changes.Remove(change.Path);
            else if (latest != null)
            {
                latest.Replaces = KnownVersion(change.Path);
                latest.Begun = null;
            }
        }
        Record();
    }

    private bool IsCurrent(Change change)
    {
        lock (_lock)
            return _changes.TryGetValue(change.Path, out var latest) && latest == change;
    }

    private bool IsOnServer(Change change) =>
        _files.ServerVersion(change.Path) == change.Sha;

    private bool IsKnownToServer(Change change) => _files.ServerVersion(change.Path) != null;

    private List<string> KnownVersion(string path)
    {
        var version = _files.ServerVersion(path);
        return version == "" ? new() : new() { version ?? UnsentSaves.NotInCloud };
    }

    // Returns true if there is no point in trying the other files now.
    private bool NoteFailure(Exception ex)
    {
        if (ex is SteamUnavailableException { LoginRejected: true })
        {
            _loginRejected = true;
            PatchHelper.Log("[Cloud] Steam rejected the saved login; saves stay on this device");
        }
        return ex
            is SteamUnavailableException
                or OperationCanceledException
                or IOException
                or HttpRequestException { StatusCode: null };
    }

    private static bool IsTemporary(Exception ex) =>
        ex
            is HttpRequestException
            {
                StatusCode: >= HttpStatusCode.InternalServerError
                    or HttpStatusCode.RequestTimeout
                    or HttpStatusCode.TooManyRequests
            }
                or SteamRequestException
            {
                Result: EResult.TooManyPending
                    or EResult.Busy
                    or EResult.Timeout
                    or EResult.ServiceUnavailable
                    or EResult.RateLimitExceeded
            };

    // Writes the list of unsent changes without making the game's thread wait.
    private void RecordInBackground() => Task.Run(Record);

    private void Record()
    {
        lock (_recordLock)
        {
            var uploading = HasWork && !_loginRejected && !_stop.IsCancellationRequested;
            _unsent.Mark(uploading);
            if (!_ownsRecord)
                return;

            Dictionary<string, UnsentSaves.Entry> entries;
            ulong openBatch;
            lock (_lock)
            {
                openBatch = _openBatch;
                entries = _changes.Values.ToDictionary(
                    c => c.Path,
                    c => new UnsentSaves.Entry
                    {
                        Delete = c.Content == null,
                        Sha = c.Sha,
                        Begun = c.Begun,
                        StartedOver = c.StartedOver,
                        Replaces = new(c.Replaces),
                    }
                );
            }
            _unsent.Save(entries, openBatch);
        }
    }

    private static void Signal(SemaphoreSlim semaphore)
    {
        try
        {
            semaphore.Release();
        }
        catch (SemaphoreFullException) { }
    }
}
