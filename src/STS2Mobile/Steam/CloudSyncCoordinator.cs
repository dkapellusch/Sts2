using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Managers;

namespace STS2Mobile.Steam;

// Stateless cloud sync coordinator: auto sync, manual push/pull, and save backups.
public static class CloudSyncCoordinator
{
    private const int MaxBackups = 50;
    private const int HistoryFileLimit = 100;
    private const int ParallelFiles = 6;
    private const int ManualPushTimeoutMs = 120_000;

    internal static bool LocalBackupEnabled;

    // Backups are written from background threads, but the permission can only
    // be asked for on the main thread.
    private static volatile bool _canWriteBackups;

    public static void CheckBackupPermission() =>
        _canWriteBackups = LocalBackupEnabled && AppPaths.HasStoragePermission();

    public static async Task PushFileAsync(ISaveStore local, ICloudSaveStore cloud, string path)
    {
        if (!local.FileExists(path))
            return;

        string content = local.ReadFile(path);

        if (cloud.FileExists(path))
        {
            string cloudContent = await cloud.ReadFileAsync(path);
            if (content == cloudContent)
            {
                PatchHelper.Log($"[Cloud] Push: skipping {path} (identical)");
                return;
            }
            BackupProgressContent(path, cloudContent, "cloud");
        }

        cloud.WriteFile(path, content);
        PatchHelper.Log($"[Cloud] Push: uploaded {path}");
    }

    public static async Task PullFileAsync(ISaveStore local, ICloudSaveStore cloud, string path)
    {
        if (!cloud.FileExists(path))
            return;

        string cloudContent = await cloud.ReadFileAsync(path);
        if (!IsUsableContent(cloudContent))
        {
            PatchHelper.Log($"[Cloud] Pull: cloud {path} is empty or corrupt, keeping local");
            return;
        }

        if (local.FileExists(path))
        {
            string localContent = local.ReadFile(path);
            if (localContent == cloudContent)
            {
                PatchHelper.Log($"[Cloud] Pull: skipping {path} (identical)");
                return;
            }
            BackupProgressFile(local, path);
        }

        if (await WriteLocalAsync(local, cloud, path, cloudContent))
            PatchHelper.Log($"[Cloud] Pull: downloaded {path}");
    }

    // Replaces a local save with the cloud's, unless the game has given up on
    // the sync and may already be using the local one.
    private static async Task<bool> WriteLocalAsync(
        ISaveStore local,
        ICloudSaveStore cloud,
        string path,
        string content
    )
    {
        if (cloud is SteamKit2CloudSaveStore { IsSyncAbandoned: true })
        {
            PatchHelper.Log($"[Cloud] {path} arrived too late, keeping local for this session");
            return false;
        }
        var time = cloud.GetLastModifiedTime(path);
        await local.WriteFileAsync(path, content);
        local.SetLastModifiedTime(path, time);
        return true;
    }

    // Default fingerprint cache, created lazily under the app's private files
    // dir (a filename the push/pull save enumeration never matches, so it is
    // never itself synced to the cloud). Tests inject their own instance.
    private static readonly Lazy<SyncFingerprintCache> _defaultFingerprints = new(() =>
    {
        var baseDir = Environment.GetEnvironmentVariable("HOME");
        if (string.IsNullOrEmpty(baseDir))
            baseDir = Path.GetTempPath();
        return SyncFingerprintCache.Load(Path.Combine(baseDir, "cloud_sync_fingerprints.json"));
    });

    internal static SyncFingerprintCache DefaultFingerprints => _defaultFingerprints.Value;

    // The game calls this on its main thread; reading, hashing and writing the
    // files happens on the thread pool instead.
    public static Task AutoSyncFileAsync(ISaveStore local, ICloudSaveStore cloud, string path) =>
        Task.Run(async () =>
        {
            // The game went ahead without the sync, but its loop is still running.
            if (cloud is SteamKit2CloudSaveStore { IsSyncAbandoned: true })
                return;
            await AutoSyncFileAsync(local, cloud, path, DefaultFingerprints);
            if (path.EndsWith("/progress.save"))
                await PushLocalOnlyHistoryAsync(local, cloud, path);
        });

    // Uses content comparison only — timestamps are unreliable on mobile (game init
    // rewrites files, OS touches metadata). Progress/run files use SaveProgressComparer;
    // non-progress files default to cloud wins; history files sync bidirectionally.
    //
    // Files whose checksum matches the one in Steam's file list are identical and
    // never downloaded. The fingerprint cache does the same job for files Steam
    // listed without a checksum: if the cloud's size and timestamp and the local
    // content are those of the last successful comparison, nothing is downloaded.
    public static async Task AutoSyncFileAsync(
        ISaveStore local,
        ICloudSaveStore cloud,
        string path,
        SyncFingerprintCache fingerprints
    )
    {
        try
        {
            if (cloud is SteamKit2CloudSaveStore { IsLoaded: false })
            {
                PatchHelper.Log($"[Cloud] Sync: cloud list unavailable, leaving {path} alone");
                return;
            }

            bool cloudExists = cloud.FileExists(path);
            bool localExists = local.FileExists(path);

            if (cloudExists && localExists)
            {
                string localContent = local.ReadFile(path);
                int cloudSize = cloud.GetFileSize(path);
                var cloudTime = cloud.GetLastModifiedTime(path);

                var cloudSha = (cloud as SteamKit2CloudSaveStore)?.GetSha(path);
                if (cloudSha != null)
                {
                    fingerprints = null;
                    if (
                        !IsCorrupt(localContent)
                        && cloudSha == CloudFileCache.ShaOf(Encoding.UTF8.GetBytes(localContent))
                    )
                        return;
                }

                if (
                    !IsCorrupt(localContent)
                    && fingerprints != null
                    && fingerprints.CanSkip(path, cloudSize, cloudTime, localContent)
                )
                {
                    PatchHelper.Log($"[Cloud] Sync: {path} unchanged since last sync, skipping (no download)");
                    return;
                }

                string cloudContent = await cloud.ReadFileAsync(path);

                if (!IsUsableContent(cloudContent))
                {
                    PatchHelper.Log($"[Cloud] Sync: cloud {path} is empty or corrupt, keeping local");
                    return;
                }

                if (IsCorrupt(localContent))
                {
                    PatchHelper.Log($"[Cloud] Sync: local {path} is corrupt, pulling from cloud");
                    BackupProgressFile(local, path);
                    if (!await WriteLocalAsync(local, cloud, path, cloudContent))
                        return;
                    fingerprints?.Record(path, cloudSize, cloudTime, cloudContent);
                    return;
                }

                if (localContent == cloudContent)
                {
                    PatchHelper.Log($"[Cloud] Sync: {path} identical, skipping");
                    fingerprints?.Record(path, cloudSize, cloudTime, localContent);
                    return;
                }

                var result = IsFinishedRun(local, path, cloudContent)
                    ? CompareResult.LocalWins
                    : SaveProgressComparer.Compare(path, localContent, cloudContent);

                if (result == CompareResult.CloudWins)
                {
                    PatchHelper.Log($"[Cloud] Sync: cloud wins for {path}");
                    BackupProgressFile(local, path);
                    if (!await WriteLocalAsync(local, cloud, path, cloudContent))
                        return;
                    fingerprints?.Record(path, cloudSize, cloudTime, cloudContent);
                }
                else if (result == CompareResult.LocalWins)
                {
                    PatchHelper.Log($"[Cloud] Sync: local wins for {path}, uploading");
                    BackupProgressContent(path, cloudContent, "cloud");
                    cloud.WriteFile(path, localContent);
                    // The upload changes the cloud's size/timestamp server-side;
                    // we don't know the new values, so re-verify next sync.
                    fingerprints?.Forget(path);
                }
                else
                {
                    // Cloud wins on equal progress or non-progress files to preserve PC as primary.
                    PatchHelper.Log($"[Cloud] Sync: contents differ for {path}, cloud wins");
                    BackupProgressFile(local, path);
                    if (!await WriteLocalAsync(local, cloud, path, cloudContent))
                        return;
                    fingerprints?.Record(path, cloudSize, cloudTime, cloudContent);
                }
            }
            else if (cloudExists)
            {
                await PullFileAsync(local, cloud, path);
            }
            else if (localExists)
            {
                await PushFileAsync(local, cloud, path);
            }

        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[Cloud] Sync failed for {path}: {ex.Message}");
            // We never saw the cloud copy, so don't let this session replace it.
            // The next successful sync compares the two and keeps the further one.
            (cloud as SteamKit2CloudSaveStore)?.BlockUploads(path);
        }
    }

    // Uploads runs finished without a connection. From v0.115 on, the game's own
    // sync no longer asks about history files that exist only on this device.
    public static async Task PushLocalOnlyHistoryAsync(
        ISaveStore local,
        ICloudSaveStore cloud,
        string progressPath
    )
    {
        if (cloud is SteamKit2CloudSaveStore { IsLoaded: false })
            return;
        try
        {
            var paths = new List<string>();
            AddHistoryFiles(
                paths,
                local.GetFilesInDirectory,
                local.DirectoryExists,
                progressPath.Replace("/progress.save", "/history")
            );
            foreach (var path in paths.Where(p => !cloud.FileExists(p)))
                await PushFileAsync(local, cloud, path);
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[Cloud] Could not upload offline runs: {ex.Message}");
        }
    }

    // Overwrites the cloud with the local saves. Returns true once Steam has
    // everything; unchanged files are not sent.
    public static async Task<bool> ManualPushAllAsync(
        ISaveStore local,
        SteamKit2CloudSaveStore cloud
    )
    {
        await cloud.RefreshAsync();
        var paths = GetSaveFilePaths(local).Where(local.FileExists).ToList();

        int queued = 0;
        int failed = 0;
        var offline = false;
        await ForEachAsync(
            paths,
            async path =>
            {
                if (Volatile.Read(ref offline))
                {
                    Interlocked.Increment(ref failed);
                    return;
                }
                try
                {
                    var content = local.ReadFile(path);
                    if (!IsUsableContent(content))
                    {
                        PatchHelper.Log($"[Cloud] Push: local {path} is empty or corrupt, skipping");
                        return;
                    }
                    if (cloud.GetSha(path) == CloudFileCache.ShaOf(Encoding.UTF8.GetBytes(content)))
                        return;

                    if (LocalBackupEnabled && IsImportantSave(path) && cloud.FileExists(path))
                        await BackupCloudAsync(cloud, path);

                    cloud.WriteFile(path, content);
                    Interlocked.Increment(ref queued);
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref failed);
                    if (ex is SteamUnavailableException)
                        Volatile.Write(ref offline, true);
                    PatchHelper.Log($"[Cloud] Push: failed for {path}: {ex.Message}");
                }
            }
        );

        PatchHelper.Log(
            $"[Cloud] Push: {queued} to upload, {paths.Count - queued - failed} already up to date"
        );
        var sent = await cloud.DrainAsync(ManualPushTimeoutMs);
        PatchHelper.Log(
            sent
                ? "[Cloud] Push: Steam has everything"
                : $"[Cloud] Push: {cloud.WaitingUploads} files not sent yet, will try again"
        );
        return sent && failed == 0;
    }

    // Overwrites the local saves with the cloud's. Returns true if every cloud
    // file was read.
    public static async Task<bool> ManualPullAllAsync(
        ISaveStore local,
        SteamKit2CloudSaveStore cloud
    )
    {
        await cloud.RefreshAsync(discardWaiting: true);
        var paths = GetSaveFilePaths(cloud).Where(cloud.FileExists).ToList();

        int written = 0;
        int failed = 0;
        var offline = false;
        await ForEachAsync(
            paths,
            async path =>
            {
                if (Volatile.Read(ref offline))
                {
                    Interlocked.Increment(ref failed);
                    return;
                }
                try
                {
                    var content = await cloud.ReadFileAsync(path);
                    if (!IsUsableContent(content))
                    {
                        PatchHelper.Log(
                            $"[Cloud] Pull: cloud {path} is empty or corrupt, keeping local"
                        );
                        return;
                    }

                    if (local.FileExists(path))
                    {
                        var current = local.ReadFile(path);
                        if (current == content)
                            return;
                        BackupSaveContent(path, current, "local-pre-pull");
                    }
                    await local.WriteFileAsync(path, content);
                    local.SetLastModifiedTime(path, cloud.GetLastModifiedTime(path));
                    Interlocked.Increment(ref written);
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref failed);
                    if (ex is SteamUnavailableException)
                        Volatile.Write(ref offline, true);
                    PatchHelper.Log($"[Cloud] Pull: failed for {path}: {ex.Message}");
                }
            }
        );

        PatchHelper.Log(
            $"[Cloud] Pull: {written} updated, {paths.Count - written - failed} already up to date, {failed} failed"
        );
        return failed == 0;
    }

    private static async Task BackupCloudAsync(SteamKit2CloudSaveStore cloud, string path)
    {
        try
        {
            BackupSaveContent(path, await cloud.ReadFileAsync(path), "cloud-pre-push");
        }
        catch (InvalidDataException ex)
        {
            // Damaged in the cloud: replacing it is what the player asked for.
            PatchHelper.Log($"[Cloud] Push: no backup of the cloud copy: {ex.Message}");
        }
    }

    private static Task ForEachAsync(IEnumerable<string> paths, Func<string, Task> action) =>
        Parallel.ForEachAsync(
            paths,
            new ParallelOptions { MaxDegreeOfParallelism = ParallelFiles },
            async (path, _) => await action(path)
        );

    public static List<string> GetSaveFilePaths(ISaveStore store)
    {
        var paths = new List<string>();
        CollectProfilePaths(paths, store.GetFilesInDirectory, store.DirectoryExists);
        return paths;
    }

    public static List<string> GetSaveFilePaths(ICloudSaveStore store)
    {
        var paths = new List<string>();
        CollectProfilePaths(paths, store.GetFilesInDirectory, store.DirectoryExists);
        return paths;
    }

    // Collects save paths for both vanilla and modded profile directories.
    private static void CollectProfilePaths(
        List<string> paths,
        Func<string, string[]> getFiles,
        Func<string, bool> dirExists
    )
    {
        foreach (bool modded in new[] { false, true })
        {
            paths.Add(ProfileSaveManager.GetProfileSavePath(modded));
            for (int i = 1; i <= 3; i++)
            {
                paths.Add(ProgressSaveManager.GetProgressPathForProfile(i, modded));
                paths.Add(RunSaveManager.GetRunSavePath(i, "current_run.save", modded));
                paths.Add(RunSaveManager.GetRunSavePath(i, "current_run_mp.save", modded));
                paths.Add(PrefsSaveManager.GetPrefsPath(i, modded));
                AddHistoryFiles(
                    paths,
                    getFiles,
                    dirExists,
                    RunHistorySaveManager.GetHistoryPath(i, modded)
                );
            }
        }
    }

    private static void AddHistoryFiles(
        List<string> paths,
        Func<string, string[]> getFiles,
        Func<string, bool> dirExists,
        string historyDir
    )
    {
        if (!dirExists(historyDir))
            return;

        var runFiles = getFiles(historyDir)
            .Where(f => f.EndsWith(".run") && !f.EndsWith(".backup") && !f.EndsWith(".tmp"))
            .OrderByDescending(f => f) // Filenames are Unix timestamps — descending = newest first
            .Take(HistoryFileLimit);

        foreach (var file in runFiles)
            paths.Add($"{historyDir}/{file}");
    }

    // Save files are JSON; a non-JSON opener indicates corruption (e.g., unencrypted write).
    private static bool IsCorrupt(string content)
    {
        if (string.IsNullOrEmpty(content))
            return false;
        return content[0] != '{' && content[0] != '[';
    }

    // Every synced file is JSON, so a copy that is empty or cut off is damaged
    // and must not replace another one.
    public static bool IsUsableContent(string content)
    {
        if (string.IsNullOrWhiteSpace(content) || IsCorrupt(content))
            return false;
        try
        {
            using var _ = JsonDocument.Parse(content);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // The game calls a finished run by its start time in the history. If the
    // cloud still has such a run as the current one, the local run is newer, no
    // matter how far each of them got.
    private static bool IsFinishedRun(ISaveStore local, string path, string content)
    {
        if (!path.Contains("/current_run"))
            return false;
        using var run = JsonDocument.Parse(content);
        return run.RootElement.ValueKind == JsonValueKind.Object
            && run.RootElement.TryGetProperty("start_time", out var start)
            && local.FileExists(
                $"{path[..path.LastIndexOf('/')]}/history/{start.GetRawText().Trim('"')}.run"
            );
    }

    // History files are immutable past runs and don't need backup.
    private static bool IsImportantSave(string path)
    {
        var lower = path.Replace("user://", "").ToLowerInvariant();
        return lower.Contains("progress.save")
            || lower.Contains("current_run")
            || lower.Contains("prefs");
    }

    public static void BackupSaveContent(string path, string content, string source)
    {
        try
        {
            if (string.IsNullOrEmpty(content))
                return;

            if (!LocalBackupEnabled || !_canWriteBackups)
                return;

            var canonPath = path.Replace("user://", "").Replace("\\", "/");
            var parts = canonPath.Split('/');

            var profileDir = "default";
            for (int i = 0; i < parts.Length; i++)
            {
                if (parts[i].StartsWith("profile"))
                {
                    profileDir = parts[i];
                    break;
                }
            }

            var fileName = Path.GetFileName(canonPath);
            var backupDir = Path.Combine(AppPaths.ExternalSaveBackupsDir, profileDir);
            Directory.CreateDirectory(backupDir);

            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var backupPath = Path.Combine(backupDir, $"{fileName}.{timestamp}.{source}.bak");

            File.WriteAllText(backupPath, content);
            PatchHelper.Log($"[Cloud] Backed up {source} {path}");
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[Cloud] Backup failed for {source} {path}: {ex.Message}");
        }
    }

    public static void BackupProgressFile(ISaveStore local, string path)
    {
        var canonPath = path.Replace("user://", "").Replace("\\", "/").ToLowerInvariant();
        if (!canonPath.Contains("progress") || !canonPath.EndsWith(".save"))
            return;

        if (!local.FileExists(path))
            return;

        BackupProgressContent(path, local.ReadFile(path), "local");
    }

    public static void BackupProgressContent(string path, string content, string source)
    {
        try
        {
            var canonPath = path.Replace("user://", "").Replace("\\", "/").ToLowerInvariant();
            if (!canonPath.Contains("progress") || !canonPath.EndsWith(".save"))
                return;

            if (!LocalBackupEnabled || !_canWriteBackups)
                return;

            var parts = canonPath.Split('/');
            var profileDir = "default";
            for (int i = 0; i < parts.Length; i++)
            {
                if (parts[i].StartsWith("profile"))
                {
                    profileDir = parts[i];
                    break;
                }
            }

            var backupDir = Path.Combine(AppPaths.ExternalSaveBackupsDir, profileDir);
            Directory.CreateDirectory(backupDir);

            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var backupPath = Path.Combine(backupDir, $"progress.save.{timestamp}.{source}.bak");

            File.WriteAllText(backupPath, content);
            PatchHelper.Log($"[Cloud] Backed up {source} {path} → {backupPath}");

            var backups = Directory
                .GetFiles(backupDir, "progress.save.*.bak")
                .OrderByDescending(f => f)
                .Skip(MaxBackups)
                .ToArray();

            foreach (var old in backups)
            {
                try
                {
                    File.Delete(old);
                }
                catch { }
            }
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[Cloud] Backup failed for {source} {path}: {ex.Message}");
        }
    }
}
