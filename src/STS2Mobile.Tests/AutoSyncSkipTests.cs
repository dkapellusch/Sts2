using System;
using System.IO;
using System.Threading.Tasks;
using STS2Mobile.Steam;
using Xunit;

namespace STS2Mobile.Tests;

// Verifies AutoSyncFileAsync's fingerprint fast path: unchanged files are
// skipped with ZERO cloud downloads, and any change on either side falls back
// to the original download-and-compare behavior.
public class AutoSyncSkipTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sts2tests-" + Guid.NewGuid());
    private readonly SyncFingerprintCache _fingerprints;
    private readonly FakeLocalStore _local = new();
    private readonly FakeCloudStore _cloud = new();

    private static readonly DateTimeOffset T1 = DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000);
    private static readonly DateTimeOffset T2 = DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_999_000);

    private const string P = "profile1/saves/history/123.run";

    public AutoSyncSkipTests()
    {
        _fingerprints = SyncFingerprintCache.Load(Path.Combine(_dir, "fp.json"));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch { }
    }

    private Task Sync() => CloudSyncCoordinator.AutoSyncFileAsync(_local, _cloud, P, _fingerprints);

    [Fact]
    public async Task First_sync_downloads_then_second_sync_skips_without_download()
    {
        _local.Files[P] = "{\"data\":1}";
        _cloud.Files[P] = "{\"data\":1}";
        _cloud.Timestamps[P] = T1;

        await Sync();
        Assert.Equal(1, _cloud.Downloads);

        await Sync();
        Assert.Equal(1, _cloud.Downloads); // no second download
    }

    [Fact]
    public async Task Cloud_timestamp_change_forces_redownload()
    {
        _local.Files[P] = "{\"data\":1}";
        _cloud.Files[P] = "{\"data\":1}";
        _cloud.Timestamps[P] = T1;
        await Sync();
        Assert.Equal(1, _cloud.Downloads);

        _cloud.Timestamps[P] = T2; // server-side update happened
        await Sync();
        Assert.Equal(2, _cloud.Downloads);
    }

    [Fact]
    public async Task Local_content_change_forces_recompare()
    {
        _local.Files[P] = "{\"data\":1}";
        _cloud.Files[P] = "{\"data\":1}";
        _cloud.Timestamps[P] = T1;
        await Sync();
        Assert.Equal(1, _cloud.Downloads);

        _local.Files[P] = "{\"data\":2}"; // played offline, local changed
        await Sync();
        Assert.Equal(2, _cloud.Downloads);
    }

    [Fact]
    public async Task Skip_state_survives_cache_reload()
    {
        _local.Files[P] = "{\"data\":1}";
        _cloud.Files[P] = "{\"data\":1}";
        _cloud.Timestamps[P] = T1;
        await Sync();
        Assert.Equal(1, _cloud.Downloads);

        // fresh cache instance, as on next app launch
        var reloaded = SyncFingerprintCache.Load(Path.Combine(_dir, "fp.json"));
        await CloudSyncCoordinator.AutoSyncFileAsync(_local, _cloud, P, reloaded);
        Assert.Equal(1, _cloud.Downloads);
    }

    [Fact]
    public async Task Null_fingerprint_cache_preserves_original_behavior()
    {
        _local.Files[P] = "{\"data\":1}";
        _cloud.Files[P] = "{\"data\":1}";
        _cloud.Timestamps[P] = T1;

        await CloudSyncCoordinator.AutoSyncFileAsync(_local, _cloud, P, null);
        await CloudSyncCoordinator.AutoSyncFileAsync(_local, _cloud, P, null);
        Assert.Equal(2, _cloud.Downloads); // downloads every time, as before
    }

    [Fact]
    public async Task Cloud_only_file_is_pulled_and_not_affected_by_fingerprints()
    {
        _cloud.Files[P] = "{\"data\":9}";
        _cloud.Timestamps[P] = T1;

        await Sync();
        Assert.True(_local.FileExists(P));
        Assert.Equal("{\"data\":9}", _local.Files[P]);
    }

    [Fact]
    public async Task Corrupt_local_file_is_not_skipped_even_with_matching_fingerprint()
    {
        _local.Files[P] = "{\"data\":1}";
        _cloud.Files[P] = "{\"data\":1}";
        _cloud.Timestamps[P] = T1;
        await Sync();

        // Even if a (hypothetically stale) fingerprint matches the corrupt
        // content exactly, the IsCorrupt guard runs before the skip check, so
        // the file must still be repaired from the cloud. Corrupt = non-JSON
        // opener, matching CloudSyncCoordinator.IsCorrupt.
        _local.Files[P] = "\0\0garbage-not-json";
        _fingerprints.Record(P, _cloud.Files[P].Length, T1, "\0\0garbage-not-json");

        await Sync();
        Assert.Equal("{\"data\":1}", _local.Files[P]); // restored from cloud
    }
}
