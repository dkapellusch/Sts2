using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;
using MegaCrit.Sts2.Core.Saves;

namespace STS2Mobile.Tests;

// In-memory ISaveStore for tests. Tracks read/write counts so tests can assert
// which operations the sync logic performed.
public class FakeLocalStore : ISaveStore
{
    public readonly ConcurrentDictionary<string, string> Files = new();
    public readonly ConcurrentDictionary<string, DateTimeOffset> Timestamps = new();
    public int Reads;
    public int Writes;

    public string ReadFile(string path)
    {
        Reads++;
        return Files[path];
    }

    public Task<string> ReadFileAsync(string path) => Task.FromResult(ReadFile(path));

    public void WriteFile(string path, string content)
    {
        Writes++;
        Files[path] = content;
    }

    public void WriteFile(string path, byte[] content) => throw new NotImplementedException();

    public Task WriteFileAsync(string path, string content)
    {
        WriteFile(path, content);
        return Task.CompletedTask;
    }

    public Task WriteFileAsync(string path, byte[] content) => throw new NotImplementedException();

    public bool FileExists(string path) => Files.ContainsKey(path);

    public bool DirectoryExists(string path) => true;

    public void DeleteFile(string path) => Files.TryRemove(path, out _);

    public void RenameFile(string s, string d) => throw new NotImplementedException();

    public string[] GetFilesInDirectory(string d) =>
        Files
            .Keys.Where(p => p.StartsWith(d + "/") && !p[(d.Length + 1)..].Contains('/'))
            .Select(p => p[(d.Length + 1)..])
            .ToArray();

    public string[] GetDirectoriesInDirectory(string d) => Array.Empty<string>();

    public void CreateDirectory(string d) { }

    public void DeleteDirectory(string d) { }

    public void DeleteTemporaryFiles(string d) { }

    public DateTimeOffset GetLastModifiedTime(string path) =>
        Timestamps.TryGetValue(path, out var t) ? t : DateTimeOffset.MinValue;

    public int GetFileSize(string path) => Files.TryGetValue(path, out var c) ? c.Length : 0;

    public void SetLastModifiedTime(string path, DateTimeOffset time) => Timestamps[path] = time;

    public string GetFullPath(string filename) => "/fake/" + filename;
}

// In-memory ICloudSaveStore. Downloads (ReadFile/ReadFileAsync) are counted so
// tests can prove the fingerprint skip avoids them; metadata queries are free,
// mirroring the real store where they come from the in-memory enumeration.
public class FakeCloudStore : FakeLocalStore, ICloudSaveStore
{
    public int Downloads;

    public new string ReadFile(string path)
    {
        Downloads++;
        return base.ReadFile(path);
    }

    public new Task<string> ReadFileAsync(string path) => Task.FromResult(ReadFile(path));

    public bool HasCloudFiles() => Files.Count > 0;

    public void ForgetFile(string path) { }

    public bool IsFilePersisted(string path) => true;

    public void BeginSaveBatch() { }

    public void EndSaveBatch() { }

    public bool HasUserEnabledCloudSync() => true;
}
