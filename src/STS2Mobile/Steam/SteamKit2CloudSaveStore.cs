using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MegaCrit.Sts2.Core.Saves;

namespace STS2Mobile.Steam;

// The game's cloud store, backed by Steam Cloud. The game calls it on its main
// thread, so writes and deletes only queue work, and reads are answered from
// what is already on the device whenever the cloud has the same version.
public class SteamKit2CloudSaveStore : ICloudSaveStore, ISaveStore, IDisposable
{
    private const int ParallelDownloads = 6;

    private readonly ICloudApi _api;
    private readonly ISaveStore _local;
    private readonly CloudFileCache _files = new();
    private readonly CloudBlobCache _downloads;
    private readonly CloudUploadQueue _uploads;
    private readonly UnsentSaves _unsent;
    private readonly SyncFingerprintCache _fingerprints;
    private readonly ConcurrentDictionary<string, Lazy<Task<byte[]>>> _running = new();

    private volatile bool _syncAbandoned;
    private bool _resumed;
    private readonly SemaphoreSlim _refreshing = new(1, 1);
    private long _lastActivity = System.Environment.TickCount64;
    private long _loadedAt;

    // local: the device's copy of the same files. stateDir: private app storage.
    public SteamKit2CloudSaveStore(
        ICloudApi api,
        ISaveStore local,
        string stateDir,
        string account,
        SyncFingerprintCache fingerprints = null,
        int gatherMs = 1500,
        int retryMs = 3000
    )
    {
        _api = api;
        _local = local;
        _fingerprints = fingerprints;
        _downloads = new CloudBlobCache(Path.Combine(stateDir, "cloud_downloads"));
        _unsent = new UnsentSaves(stateDir, account);
        _uploads = new CloudUploadQueue(api, _files, _unsent, gatherMs, retryMs);
    }

    public bool IsLoaded => _files.IsLoaded;

    // Milliseconds since the file list was fetched.
    public long ListAge => System.Environment.TickCount64 - Interlocked.Read(ref _loadedAt);

    // Environment.TickCount64 of the last completed download or listing.
    public long LastActivity => Interlocked.Read(ref _lastActivity);

    public Task Stopped => _uploads.Stopped;

    public bool HasUploads => _uploads.HasWork;

    // Changes that Steam does not have yet.
    public int WaitingUploads => _uploads.Count;

    // Lets a running upload finish properly first, so may take a few seconds.
    public void Dispose()
    {
        _uploads.Dispose();
        _uploads.Stopped.Wait(10_000);
        _api.Dispose();
    }

    // Fetches the list of cloud files. Must succeed once before the game uses
    // this store. Throws when Steam can't be reached. discardWaiting forgets
    // changes that were not sent yet, for when the cloud's version is wanted.
    public async Task RefreshAsync(bool discardWaiting = false)
    {
        await _refreshing.WaitAsync().ConfigureAwait(false);
        try
        {
            var (list, revision) = await ListAsync().ConfigureAwait(false);

            UnsentSaves.Document unsent = null;
            if (!_resumed)
            {
                unsent = _unsent.Load();
                var openBatch = await CloseInterruptedAsync(unsent, list).ConfigureAwait(false);
                _resumed = true;
                if (discardWaiting)
                    unsent = null;
                if (unsent == null)
                    _uploads.TakeOver(openBatch);
                else
                    unsent.OpenBatch = openBatch;
            }
            else if (discardWaiting)
            {
                // What is being sent right now still arrives, so list again.
                var cleared = await _uploads.ClearAsync().ConfigureAwait(false);
                (list, revision) = await ListAsync().ConfigureAwait(false);
                await CloseInterruptedAsync(new() { Files = cleared }, list).ConfigureAwait(false);
            }

            _uploads.Reload(list, revision);
            Interlocked.Exchange(ref _loadedAt, System.Environment.TickCount64);
            PatchHelper.Log(
                $"[Cloud] {list.Count} files in the cloud ({list.Count(f => f.Sha != null)} with checksum)"
            );
            if (unsent != null)
                Resume(unsent);
        }
        finally
        {
            _refreshing.Release();
        }
    }

    private async Task<(List<CloudFile>, long)> ListAsync()
    {
        var revision = _files.Revision;
        var list = await _api.ListAsync().ConfigureAwait(false);
        MarkActivity();
        return (list, revision);
    }

    // From now on the game uses this store, so its view of the cloud must only
    // change through the game's own writes.
    public void EnterGame() => _uploads.EnterGame();

    // Android may have killed the app during an upload. Steam refuses uploads
    // from every device until what was begun then is closed. Returns the batch
    // that could not be closed yet, or 0.
    private async Task<ulong> CloseInterruptedAsync(
        UnsentSaves.Document unsent,
        List<CloudFile> list
    )
    {
        async Task<bool> Close(string what, Func<Task> close)
        {
            try
            {
                PatchHelper.Log($"[Cloud] Closing the interrupted upload of {what}");
                await close().ConfigureAwait(false);
                return true;
            }
            catch (Exception ex)
            {
                PatchHelper.Log($"[Cloud] Could not close it: {ex.Message}");
                return ex is SteamRequestException; // Steam no longer knows it
            }
        }

        foreach (var (path, entry) in unsent.Files)
        {
            if (entry.Begun == null)
                continue;
            if (
                list.Any(f => f.Path == path && f.Version == entry.Begun)
                || await Close(path, () => _api.GiveUpUploadAsync(path, entry.Begun))
                    .ConfigureAwait(false)
            )
                entry.Begun = null;
        }
        if (
            unsent.OpenBatch != 0
            && await Close(
                    "the last session",
                    () => _api.CompleteBatchAsync(unsent.OpenBatch, succeeded: false)
                )
                .ConfigureAwait(false)
        )
            return 0;
        return unsent.OpenBatch;
    }

    // Queues what an earlier session could not send, unless another device has
    // changed the file since; the normal sync then decides which copy to keep.
    private void Resume(UnsentSaves.Document unsent)
    {
        foreach (var (path, entry) in unsent.Files)
        {
            var cloud = _files.Get(path);
            if (!entry.Replaces.Contains(cloud?.Version ?? UnsentSaves.NotInCloud))
            {
                PatchHelper.Log($"[Cloud] {path} changed in the cloud, not resuming its upload");
                continue;
            }

            // The file may have changed since in a session without a connection.
            var content = ReadLocal(path);
            if (content == null)
            {
                if (!entry.Delete || cloud == null)
                    continue;
                _uploads.Resume(path, null, default, entry);
            }
            else
            {
                var bytes = Encoding.UTF8.GetBytes(content);
                var isSame = CloudFileCache.ShaOf(bytes) == entry.Sha;
                // The game also starts progress afresh when the old file was
                // unreadable. Then the sync compares it with the cloud's.
                var isDoubtful =
                    path.EndsWith("progress.save")
                    && !isSame
                    && !entry.Delete
                    && !entry.StartedOver;
                if (isDoubtful || !CloudSyncCoordinator.IsUsableContent(content))
                    continue;
                _uploads.Resume(path, bytes, Now(), entry);
            }
            PatchHelper.Log($"[Cloud] Resuming unsent change to {path}");
        }
        _uploads.TakeOver(unsent.OpenBatch);
    }

    // Downloads every cloud file the device does not have yet, without touching
    // the local saves. Files that fail are left for the sync to report.
    public async Task PrefetchAsync(Action<int, int> progress = null)
    {
        var hasModded = _local.DirectoryExists("modded");
        var candidates = _files
            .All()
            .Where(f => IsSave(f.Path) && (hasModded || !f.Path.StartsWith("modded/")))
            .ToList();
        var missing = candidates.Where(f => f.Size > 0 && !IsOnDevice(f)).ToList();
        _downloads.Prune(missing);

        // Progress and the current run first; history is the bulk of the files.
        var queue = new ConcurrentQueue<CloudFile>(
            missing.OrderBy(f => f.Path.Contains("/history/")).ThenBy(f => f.Path)
        );
        var done = 0;
        if (missing.Count > 0)
            PatchHelper.Log(
                $"[Cloud] Fetching {missing.Count} of {candidates.Count} saves in the background"
            );

        async Task Work()
        {
            while (queue.TryDequeue(out var file))
            {
                try
                {
                    await DownloadAsync(file).ConfigureAwait(false);
                }
                catch (SteamUnavailableException ex)
                {
                    PatchHelper.Log($"[Cloud] Fetching stopped: {ex.Message}");
                    queue.Clear();
                }
                catch (Exception ex)
                {
                    PatchHelper.Log($"[Cloud] Could not fetch {file.Path}: {ex.Message}");
                }
                progress?.Invoke(Interlocked.Increment(ref done), missing.Count);
            }
        }
        await Task.WhenAll(Enumerable.Range(0, ParallelDownloads).Select(_ => Task.Run(Work)))
            .ConfigureAwait(false);
    }

    private static bool IsSave(string path) =>
        path.Contains("profile") && !path.EndsWith(".backup") && !path.EndsWith(".pre-repair");

    // True only when the local copy is known to be the same: by Steam's checksum
    // or, if Steam sent none, because an earlier sync compared the two.
    private bool IsOnDevice(CloudFile file)
    {
        try
        {
            var content = ReadLocal(file.Path);
            if (content == null)
                return false;
            return file.Sha != null
                ? CloudFileCache.ShaOf(Encoding.UTF8.GetBytes(content)) == file.Sha
                : _fingerprints?.CanSkip(file.Path, file.Size, file.Timestamp, content) == true;
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[Cloud] Could not read local {file.Path}: {ex.Message}");
            return false;
        }
    }

    private string ReadLocal(string path) =>
        _local.FileExists(path) ? _local.ReadFile(path) : null;

    // Steam's checksum for a file (upper-case hex SHA-1), if it sent one.
    public string GetSha(string path) => _files.Get(path)?.Sha;

    // For a file whose cloud copy could not be read, so nothing replaces it unseen.
    public void BlockUploads(string path) =>
        _uploads.Block(CloudFileCache.CanonicalizePath(path));

    // The game has started without waiting for the sync. From now on neither the
    // cloud nor the local saves may be changed by it.
    public void AbandonSync() => _syncAbandoned = true;

    public bool IsSyncAbandoned => _syncAbandoned;

    // The app is leaving the screen: send what is waiting, then hang up.
    public void OnBackground() => _uploads.SendNow(disconnect: true);

    public void OnForeground() => _uploads.OnReturn();

    public Task<bool> DrainAsync(int timeoutMs) => _uploads.DrainAsync(timeoutMs);

    // The game calls this on its main thread, only to compare profile IDs, and
    // copes with a failure. So it never waits for the network.
    public string ReadFile(string path) =>
        ReadFromDevice(path, out var file)
        ?? throw new IOException($"Cloud file {file.Path} has not been downloaded yet");

    public async Task<string> ReadFileAsync(string path) =>
        ReadFromDevice(path, out var file)
        ?? Encoding.UTF8.GetString(await DownloadAsync(file).ConfigureAwait(false));

    // Null if the cloud's version of the file is not on the device.
    private string ReadFromDevice(string path, out CloudFile file)
    {
        path = CloudFileCache.CanonicalizePath(path);
        file = _files.Get(path);

        var content = _uploads.GetWaiting(path);
        if (content == null)
        {
            if (file == null)
                throw new FileNotFoundException($"Cloud file not found: {path}");
            if (file.Size == 0)
                return string.Empty;
            if (IsOnDevice(file))
                return ReadLocal(path);
            content = _downloads.Get(file);
        }
        return content == null ? null : Encoding.UTF8.GetString(content);
    }

    // Returns the file from the download cache or Steam. Concurrent callers for
    // the same version share one transfer.
    private async Task<byte[]> DownloadAsync(CloudFile file)
    {
        var key = $"{file.Path}|{file.Version}";
        var transfer = _running.GetOrAdd(
            key,
            _ => new Lazy<Task<byte[]>>(() => Task.Run(() => FetchAsync(file)))
        );
        try
        {
            return await transfer.Value.ConfigureAwait(false);
        }
        finally
        {
            _running.TryRemove(new KeyValuePair<string, Lazy<Task<byte[]>>>(key, transfer));
        }
    }

    private async Task<byte[]> FetchAsync(CloudFile file)
    {
        var cached = _downloads.Get(file);
        if (cached != null)
            return cached;
        var content = await _api.DownloadAsync(file.Path).ConfigureAwait(false);
        MarkActivity();
        _downloads.Put(file, content);
        return content;
    }

    public void WriteFile(string path, string content) =>
        WriteFile(path, Encoding.UTF8.GetBytes(content));

    public void WriteFile(string path, byte[] bytes)
    {
        path = CloudFileCache.CanonicalizePath(path);
        if (_syncAbandoned)
            return;
        _uploads.Write(path, bytes, Now());
    }

    public Task WriteFileAsync(string path, string content)
    {
        WriteFile(path, content);
        return Task.CompletedTask;
    }

    public Task WriteFileAsync(string path, byte[] bytes)
    {
        WriteFile(path, bytes);
        return Task.CompletedTask;
    }

    public void DeleteFile(string path)
    {
        path = CloudFileCache.CanonicalizePath(path);
        // The game also deletes .backup files, which are never in the cloud.
        if (_files.Get(path) == null || _syncAbandoned)
            return;
        _uploads.Delete(path);
    }

    // The game renames a save only to set it aside when it can't read it. That
    // says nothing about the cloud's copy, which another device may have written,
    // so it stays. The blank progress or prefs the game writes next must not
    // replace it either.
    public void RenameFile(string sourcePath, string destinationPath)
    {
        PatchHelper.Log($"[Cloud] {sourcePath} set aside on this device, cloud copy kept");
        if (!sourcePath.Contains("current_run"))
            BlockUploads(sourcePath);
    }

    public bool FileExists(string path) => _files.Get(path) != null;

    public bool DirectoryExists(string path) => true;

    public string[] GetFilesInDirectory(string directoryPath) =>
        _files.GetFilesInDirectory(directoryPath);

    public string[] GetDirectoriesInDirectory(string directoryPath) =>
        _files.GetDirectoriesInDirectory(directoryPath);

    public void CreateDirectory(string directoryPath) { }

    public void DeleteDirectory(string directoryPath) { }

    public void DeleteTemporaryFiles(string directoryPath) { }

    public DateTimeOffset GetLastModifiedTime(string path) =>
        _files.Get(path)?.Timestamp ?? DateTimeOffset.MinValue;

    public int GetFileSize(string path) => _files.Get(path)?.Size ?? 0;

    public void SetLastModifiedTime(string path, DateTimeOffset time) =>
        throw new NotImplementedException();

    public string GetFullPath(string filename) => throw new NotImplementedException();

    // Before the list has loaded, assume there are files so nothing overwrites them.
    public bool HasCloudFiles() => !_files.IsLoaded || _files.All().Count > 0;

    // This store only exists after a successful Steam login, so cloud sync is
    // always on. Returning false makes SaveManager.ShouldOverwriteCloudWithLocal
    // clobber cloud saves with local state.
    public bool HasUserEnabledCloudSync() => true;

    public void ForgetFile(string path) => _files.ForgetFile(path);

    public bool IsFilePersisted(string path) => _files.IsFilePersisted(path);

    // The upload queue groups writes by itself.
    public void BeginSaveBatch() { }

    public void EndSaveBatch() { }

    private void MarkActivity() =>
        Interlocked.Exchange(ref _lastActivity, System.Environment.TickCount64);

    // Steam stores whole seconds.
    private static DateTimeOffset Now() =>
        DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
}
