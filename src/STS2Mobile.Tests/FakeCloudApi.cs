using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using STS2Mobile.Steam;

namespace STS2Mobile.Tests;

// Steam Cloud in memory, with its rules: one open batch blocks a second one, and
// a file that was begun must be committed or given up.
public class FakeCloudApi : ICloudApi
{
    public readonly ConcurrentDictionary<string, CloudFile> Files = new();
    private readonly ConcurrentDictionary<string, byte[]> _content = new();

    // What happened, in order: "begin", "up <path>", "del <path>", "end ok"...
    public readonly ConcurrentQueue<string> Log = new();
    public int Downloads;
    public int Lists;
    public int MostAtOnce;
    public ulong OpenBatch;
    public bool SendSha = true;
    public volatile Func<string, Task> Before = _ => Task.CompletedTask;
    public volatile Func<string, Task> After = _ => Task.CompletedTask;

    private int _active;
    private ulong _nextBatch = 100;

    public void Put(string path, string text, long time = 1_700_000_000)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        _content[path] = bytes;
        Files[path] = new CloudFile(
            path,
            bytes.Length,
            DateTimeOffset.FromUnixTimeSeconds(time),
            SendSha ? CloudFileCache.ShaOf(bytes) : null
        );
    }

    public string Text(string path) =>
        _content.TryGetValue(path, out var bytes) ? Encoding.UTF8.GetString(bytes) : null;

    public int Uploads(string path) => Log.Count(l => l == $"up {path}");

    private async Task<T> Run<T>(string what, Func<T> action)
    {
        var active = Interlocked.Increment(ref _active);
        lock (Log)
            MostAtOnce = Math.Max(MostAtOnce, active);
        try
        {
            await Before(what).ConfigureAwait(false);
            var result = action();
            await After(what).ConfigureAwait(false);
            return result;
        }
        finally
        {
            Interlocked.Decrement(ref _active);
        }
    }

    public Task<List<CloudFile>> ListAsync() =>
        Run(
            "list",
            () =>
            {
                Interlocked.Increment(ref Lists);
                return Files.Values.ToList();
            }
        );

    public Task<byte[]> DownloadAsync(string path) =>
        Run(
            $"down {path}",
            () =>
            {
                Interlocked.Increment(ref Downloads);
                return _content[path];
            }
        );

    public Task UploadAsync(string path, byte[] content, DateTimeOffset timestamp, ulong batchId) =>
        Run(
            $"up {path}",
            () =>
            {
                if (batchId != OpenBatch)
                    throw new InvalidOperationException("upload outside the open batch");
                Put(path, Encoding.UTF8.GetString(content), timestamp.ToUnixTimeSeconds());
                Log.Enqueue($"up {path}");
                return 0;
            }
        );

    public Task DeleteAsync(string path, ulong batchId) =>
        Run(
            $"del {path}",
            () =>
            {
                Files.TryRemove(path, out _);
                _content.TryRemove(path, out _);
                Log.Enqueue($"del {path}");
                return 0;
            }
        );

    public Task GiveUpUploadAsync(string path, string sha) =>
        Run(
            $"giveup {path}",
            () =>
            {
                Log.Enqueue($"giveup {path}");
                return 0;
            }
        );

    public Task<ulong> BeginBatchAsync(
        IReadOnlyCollection<string> uploads,
        IReadOnlyCollection<string> deletes
    ) =>
        Run(
            "begin",
            () =>
            {
                if (OpenBatch != 0)
                    throw new InvalidOperationException("a batch is already open");
                Log.Enqueue("begin");
                return OpenBatch = _nextBatch++;
            }
        );

    public Task CompleteBatchAsync(ulong batchId, bool succeeded) =>
        Run(
            "end",
            () =>
            {
                if (batchId == OpenBatch)
                    OpenBatch = 0;
                Log.Enqueue(succeeded ? "end ok" : "end fail");
                return 0;
            }
        );

    public void Disconnect() => Log.Enqueue("disconnect");

    public void Dispose() { }
}

// One process's connection to the shared fake Steam, which can be cut.
public class CutConnection(FakeCloudApi steam) : ICloudApi
{
    public volatile Func<string, bool> Cut = _ => false;

    private FakeCloudApi For(string what) =>
        Cut(what) ? throw new SteamUnavailableException("connection cut") : steam;

    public Task<List<CloudFile>> ListAsync() => For("list").ListAsync();

    public Task<byte[]> DownloadAsync(string path) => For($"down {path}").DownloadAsync(path);

    public Task UploadAsync(string path, byte[] content, DateTimeOffset time, ulong batchId) =>
        For($"up {path}").UploadAsync(path, content, time, batchId);

    public Task DeleteAsync(string path, ulong batchId) =>
        For($"del {path}").DeleteAsync(path, batchId);

    public Task GiveUpUploadAsync(string path, string sha) =>
        For("giveup").GiveUpUploadAsync(path, sha);

    public Task<ulong> BeginBatchAsync(
        IReadOnlyCollection<string> uploads,
        IReadOnlyCollection<string> deletes
    ) => For("begin").BeginBatchAsync(uploads, deletes);

    public Task CompleteBatchAsync(ulong batchId, bool succeeded) =>
        For("end").CompleteBatchAsync(batchId, succeeded);

    public void Disconnect() { }

    public void Dispose() { }
}
