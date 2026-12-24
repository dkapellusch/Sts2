using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace STS2Mobile.Steam;

// Persisted record of the last successful cloud/local comparison per save file:
// (cloud size, cloud server timestamp, SHA-256 of local content). If none of the
// three changed since the last sync, the file pair is known identical and the
// download-and-compare in AutoSyncFileAsync can be skipped entirely. Cloud size
// and timestamp come from the one-shot Steam enumeration already held in memory
// (CloudFileCache), so a skip costs zero network round-trips.
//
// Local file mtimes are deliberately NOT used — the game rewrites save files at
// init and Android touches metadata unpredictably (same reason the coordinator
// compares content, not timestamps). Local change detection is content-hash only.
public sealed class SyncFingerprintCache
{
    private sealed class Entry
    {
        public int CloudSize { get; set; }
        public long CloudTimestampMs { get; set; }
        public string LocalContentSha256 { get; set; }
    }

    private readonly Dictionary<string, Entry> _entries;
    private readonly string _filePath;
    private readonly object _lock = new();
    private readonly object _saveLock = new();
    private int _saveNeeded;

    private SyncFingerprintCache(string filePath, Dictionary<string, Entry> entries)
    {
        _filePath = filePath;
        _entries = entries;
    }

    // Loads the cache from disk; a missing, empty, or corrupt file yields an
    // empty cache (sync then behaves exactly as before this optimization).
    public static SyncFingerprintCache Load(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
            {
                var json = File.ReadAllText(filePath);
                var entries = JsonSerializer.Deserialize<Dictionary<string, Entry>>(json);
                if (entries != null)
                    return new SyncFingerprintCache(filePath, entries);
            }
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[Cloud] Fingerprint cache unreadable, starting fresh: {ex.Message}");
        }
        return new SyncFingerprintCache(filePath, new Dictionary<string, Entry>());
    }

    public bool CanSkip(string path, int cloudSize, DateTimeOffset cloudTimestamp, string localContent)
    {
        lock (_lock)
        {
            if (!_entries.TryGetValue(path, out var entry))
                return false;
            return entry.CloudSize == cloudSize
                && entry.CloudTimestampMs == cloudTimestamp.ToUnixTimeMilliseconds()
                && entry.LocalContentSha256 == HashContent(localContent);
        }
    }

    // Records that, as of this moment, the local content given here is known to
    // match the cloud file described by (cloudSize, cloudTimestamp).
    public void Record(string path, int cloudSize, DateTimeOffset cloudTimestamp, string localContent)
    {
        lock (_lock)
        {
            _entries[path] = new Entry
            {
                CloudSize = cloudSize,
                CloudTimestampMs = cloudTimestamp.ToUnixTimeMilliseconds(),
                LocalContentSha256 = HashContent(localContent),
            };
        }
        Save();
    }

    // Drops a path whose cloud state we changed (e.g. after an upload the server
    // assigns a new timestamp we don't know) so the next sync re-verifies it.
    public void Forget(string path)
    {
        bool removed;
        lock (_lock)
        {
            removed = _entries.Remove(path);
        }
        if (removed)
            Save();
    }

    // Many files are recorded at once during a sync. While one thread writes,
    // the others only leave a note, and the next writer covers them all.
    private void Save()
    {
        Interlocked.Exchange(ref _saveNeeded, 1);
        lock (_saveLock)
        {
            if (Interlocked.Exchange(ref _saveNeeded, 0) == 1)
                Write();
        }
    }

    private void Write()
    {
        try
        {
            string json;
            lock (_lock)
            {
                json = JsonSerializer.Serialize(_entries);
            }
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            var tmp = _filePath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, _filePath, overwrite: true);
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[Cloud] Fingerprint cache save failed (non-fatal): {ex.Message}");
        }
    }

    internal static string HashContent(string content)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(content ?? ""));
        return Convert.ToHexString(hash);
    }
}
