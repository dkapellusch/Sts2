using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;

namespace STS2Mobile.Steam;

// What the cloud holds, in memory. Two views are kept: the files as the game
// should see them (its own writes count at once), and the version Steam is known
// to have, which only moves when a transfer has finished.
public class CloudFileCache
{
    private sealed record Entry(CloudFile File, bool Persisted);

    private sealed class Content
    {
        public readonly ConcurrentDictionary<string, Entry> Files = new();
        public readonly ConcurrentDictionary<string, string> OnServer = new();
    }

    // Replaced as a whole by Load, so no reader ever sees a half-filled list.
    private volatile Content _content = new();
    private readonly object _writeLock = new();

    // Counts finished transfers, to tell which ones a list can't know about.
    private long _revision;
    private readonly Dictionary<string, long> _changedAt = new();

    // Take this before requesting a list from Steam.
    public long Revision
    {
        get
        {
            lock (_writeLock)
                return _revision;
        }
    }

    // False until a full file list has arrived; until then nothing here means
    // anything, because every cloud file looks missing.
    public bool IsLoaded { get; private set; }

    public static string CanonicalizePath(string path) =>
        path.Replace("user://", "").Replace("\\", "/");

    public static string ShaOf(byte[] content) => Convert.ToHexString(SHA1.HashData(content));

    // Replaces everything by a list requested at the given revision. Files whose
    // transfer finished later keep their known version.
    public void Load(IEnumerable<CloudFile> list, long revision)
    {
        lock (_writeLock)
        {
            var old = _content;
            var content = new Content();
            foreach (var file in list)
            {
                var path = CanonicalizePath(file.Path);
                content.Files[path] = new Entry(file with { Path = path }, Persisted: true);
                content.OnServer[path] = file.Version;
            }
            foreach (var path in ChangedSince(revision))
            {
                Copy(old.Files, content.Files, path);
                Copy(old.OnServer, content.OnServer, path);
            }
            _content = content;
            IsLoaded = true;
        }
    }

    // Updates only what Steam is known to have, not what the game sees.
    public void LoadServerVersions(List<CloudFile> list, long revision)
    {
        lock (_writeLock)
        {
            var known = _content.OnServer;
            var listed = new Dictionary<string, string>();
            foreach (var file in list)
                listed[CanonicalizePath(file.Path)] = file.Version;
            foreach (var path in ChangedSince(revision))
                Copy(known, listed, path);
            foreach (var path in known.Keys.Where(p => !listed.ContainsKey(p)))
                known.TryRemove(path, out _);
            foreach (var (path, version) in listed)
                known[path] = version;
        }
    }

    // Makes the game see another device's version instead of ours.
    public void ShowServerFile(string path, List<CloudFile> list)
    {
        var file = list.Find(f => CanonicalizePath(f.Path) == path);
        if (file == null)
            Remove(path);
        else
            Set(file with { Path = path });
    }

    private List<string> ChangedSince(long revision) =>
        _changedAt.Where(c => c.Value > revision).Select(c => c.Key).ToList();

    private static void Copy<T>(IDictionary<string, T> from, IDictionary<string, T> to, string path)
    {
        if (from.TryGetValue(path, out var value))
            to[path] = value;
        else
            to.Remove(path);
    }

    public CloudFile Get(string path) =>
        _content.Files.TryGetValue(CanonicalizePath(path), out var entry) ? entry.File : null;

    public List<CloudFile> All() => _content.Files.Values.Select(e => e.File).ToList();

    public void Set(CloudFile file)
    {
        lock (_writeLock)
            _content.Files[file.Path] = new Entry(file, Persisted: true);
    }

    public void Remove(string path)
    {
        lock (_writeLock)
            _content.Files.TryRemove(CanonicalizePath(path), out _);
    }

    // Null when Steam does not have the file, "" when we can't tell which
    // version it has.
    public string ServerVersion(string path) => _content.OnServer.GetValueOrDefault(path);

    public void SetServerVersion(string path, string version)
    {
        lock (_writeLock)
        {
            _changedAt[path] = ++_revision;
            if (version == null)
                _content.OnServer.TryRemove(path, out _);
            else
                _content.OnServer[path] = version;
        }
    }

    public void ForgetFile(string path)
    {
        path = CanonicalizePath(path);
        lock (_writeLock)
            if (_content.Files.TryGetValue(path, out var entry))
                _content.Files[path] = entry with { Persisted = false };
    }

    public bool IsFilePersisted(string path) =>
        _content.Files.TryGetValue(CanonicalizePath(path), out var entry) && entry.Persisted;

    public string[] GetFilesInDirectory(string directoryPath) =>
        Below(directoryPath).Where(rest => !rest.Contains('/')).ToArray();

    public string[] GetDirectoriesInDirectory(string directoryPath) =>
        Below(directoryPath)
            .Where(rest => rest.Contains('/'))
            .Select(rest => rest[..rest.IndexOf('/')])
            .Distinct()
            .ToArray();

    private IEnumerable<string> Below(string directoryPath)
    {
        var dir = CanonicalizePath(directoryPath);
        var prefix = dir.Length > 0 ? dir + "/" : "";
        return _content
            .Files.Keys.Where(key => key.StartsWith(prefix) && key.Length > prefix.Length)
            .Select(key => key[prefix.Length..]);
    }
}
