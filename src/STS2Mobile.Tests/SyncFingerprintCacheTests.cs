using System;
using System.IO;
using STS2Mobile.Steam;
using Xunit;

namespace STS2Mobile.Tests;

public class SyncFingerprintCacheTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sts2tests-" + Guid.NewGuid());

    private string CachePath => Path.Combine(_dir, "fingerprints.json");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch { }
    }

    private static readonly DateTimeOffset T1 = DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000);
    private static readonly DateTimeOffset T2 = DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_999_000);

    [Fact]
    public void CanSkip_returns_false_when_path_unknown()
    {
        var cache = SyncFingerprintCache.Load(CachePath);
        Assert.False(cache.CanSkip("a/b.save", 100, T1, "content"));
    }

    [Fact]
    public void CanSkip_returns_true_after_record_with_matching_state()
    {
        var cache = SyncFingerprintCache.Load(CachePath);
        cache.Record("a/b.save", 100, T1, "content");
        Assert.True(cache.CanSkip("a/b.save", 100, T1, "content"));
    }

    [Fact]
    public void CanSkip_returns_false_when_cloud_size_changed()
    {
        var cache = SyncFingerprintCache.Load(CachePath);
        cache.Record("a/b.save", 100, T1, "content");
        Assert.False(cache.CanSkip("a/b.save", 101, T1, "content"));
    }

    [Fact]
    public void CanSkip_returns_false_when_cloud_timestamp_changed()
    {
        var cache = SyncFingerprintCache.Load(CachePath);
        cache.Record("a/b.save", 100, T1, "content");
        Assert.False(cache.CanSkip("a/b.save", 100, T2, "content"));
    }

    [Fact]
    public void CanSkip_returns_false_when_local_content_changed()
    {
        var cache = SyncFingerprintCache.Load(CachePath);
        cache.Record("a/b.save", 100, T1, "content");
        Assert.False(cache.CanSkip("a/b.save", 100, T1, "content-modified"));
    }

    [Fact]
    public void Entries_survive_save_and_reload()
    {
        var cache = SyncFingerprintCache.Load(CachePath);
        cache.Record("a/b.save", 100, T1, "content");

        var reloaded = SyncFingerprintCache.Load(CachePath);
        Assert.True(reloaded.CanSkip("a/b.save", 100, T1, "content"));
        Assert.False(reloaded.CanSkip("a/b.save", 100, T2, "content"));
    }

    [Fact]
    public void Forget_removes_entry_and_persists()
    {
        var cache = SyncFingerprintCache.Load(CachePath);
        cache.Record("a/b.save", 100, T1, "content");
        cache.Forget("a/b.save");

        Assert.False(cache.CanSkip("a/b.save", 100, T1, "content"));
        var reloaded = SyncFingerprintCache.Load(CachePath);
        Assert.False(reloaded.CanSkip("a/b.save", 100, T1, "content"));
    }

    [Fact]
    public void Corrupt_cache_file_yields_empty_cache_without_throwing()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(CachePath, "{not json!!");
        var cache = SyncFingerprintCache.Load(CachePath);
        Assert.False(cache.CanSkip("a/b.save", 100, T1, "content"));
        // and it can still record over the corrupt file
        cache.Record("a/b.save", 100, T1, "content");
        Assert.True(SyncFingerprintCache.Load(CachePath).CanSkip("a/b.save", 100, T1, "content"));
    }

    [Fact]
    public void Record_with_null_content_does_not_throw()
    {
        var cache = SyncFingerprintCache.Load(CachePath);
        cache.Record("a/b.save", 0, T1, null);
        Assert.True(cache.CanSkip("a/b.save", 0, T1, null));
        // null and empty hash identically by design (both mean "no content")
        Assert.True(cache.CanSkip("a/b.save", 0, T1, ""));
    }
}
