using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using STS2Mobile.Steam;
using Xunit;

namespace STS2Mobile.Tests;

// The cloud store against an in-memory Steam: what gets transferred, when, and
// what survives failures and the app being killed.
public partial class BackgroundSyncTests : IDisposable
{
    private const string Progress = "profile1/saves/progress.save";
    private const string Run = "profile1/saves/current_run.save";
    private const string History = "profile1/saves/history/100.run";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sts2tests-" + Guid.NewGuid());
    private readonly FakeCloudApi _steam = new();
    private readonly FakeLocalStore _local = new();

    public BackgroundSyncTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Marker => Path.Combine(_dir, UnsentSaves.MarkerName);

    private SteamKit2CloudSaveStore NewStore(string account = "me", int gatherMs = 30) =>
        new(_steam, _local, _dir, account, null, gatherMs, retryMs: 20);

    private async Task<SteamKit2CloudSaveStore> LoadedStore()
    {
        var store = NewStore();
        await store.RefreshAsync();
        return store;
    }

    // Like the game's own CloudSaveStore: every save goes to both sides.
    private void Save(SteamKit2CloudSaveStore store, string path, string text)
    {
        _local.WriteFile(path, text);
        store.WriteFile(path, text);
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        for (var i = 0; i < 500 && !condition(); i++)
            await Task.Delay(10);
        Assert.True(condition(), what);
    }

    private static Task Offline() => throw new SteamUnavailableException("offline");

    [Fact]
    public async Task Saving_does_not_wait_for_the_network()
    {
        using var store = await LoadedStore();
        var gate = new TaskCompletionSource();
        _steam.Before = _ => gate.Task;

        var time = Stopwatch.StartNew();
        for (var i = 0; i < 50; i++)
            Save(store, Run, $"{{\"n\":{i}}}");
        store.OnBackground();
        Assert.True(time.ElapsedMilliseconds < 500, $"took {time.ElapsedMilliseconds} ms");

        gate.SetResult();
        Assert.True(await store.DrainAsync(5000));
        Assert.Equal("{\"n\":49}", _steam.Text(Run));
    }

    [Fact]
    public async Task Rapid_saves_of_one_file_are_sent_once()
    {
        using var store = await LoadedStore();
        for (var i = 0; i < 20; i++)
            Save(store, Run, $"{{\"n\":{i}}}");
        Assert.True(await store.DrainAsync(5000));
        Assert.Equal(1, _steam.Uploads(Run));
    }

    [Fact]
    public async Task Unchanged_content_is_not_sent_again()
    {
        _steam.Put(Progress, "{\"a\":1}");
        using var store = await LoadedStore();
        Save(store, Progress, "{\"a\":1}");
        Assert.True(await store.DrainAsync(5000));
        Assert.Empty(_steam.Log);
    }

    [Fact]
    public async Task A_finished_run_is_removed_only_after_its_history_arrived()
    {
        _steam.Put(Run, "{}");
        using var store = await LoadedStore();
        var failures = 0;
        _steam.Before = what =>
            what == $"up {History}" && failures++ < 2
                ? throw new HttpRequestException("bad network")
                : Task.CompletedTask;

        store.DeleteFile(Run);
        Save(store, Progress, "{\"a\":2}");
        Save(store, History, "{\"h\":1}");
        Assert.True(await store.DrainAsync(5000));
        await Until(() => _steam.OpenBatch == 0, "batch closed");

        var log = _steam.Log.ToList();
        Assert.True(log.IndexOf($"up {History}") < log.IndexOf($"del {Run}"));
        Assert.Equal(1, log.Count(l => l == $"del {Run}"));
        Assert.Contains("end fail", log);
        Assert.Equal("end ok", log.Last(l => l.StartsWith("end")));
    }

    [Fact]
    public async Task Marker_exists_exactly_while_uploads_are_pending()
    {
        using var store = await LoadedStore();
        var gate = new TaskCompletionSource();
        _steam.Before = _ => gate.Task;
        Save(store, Progress, "{\"a\":1}");
        await Until(() => File.Exists(Marker), "marker written");
        store.OnBackground();
        await Task.Delay(100);
        Assert.True(File.Exists(Marker));

        gate.SetResult();
        await Until(() => !File.Exists(Marker), "marker removed");
        await Until(() => _steam.Log.Contains("disconnect"), "hung up when done");
        Assert.Equal("{\"a\":1}", _steam.Text(Progress));
    }

    [Fact]
    public async Task Uploads_survive_an_offline_period()
    {
        using var store = await LoadedStore();
        var offline = true;
        _steam.Before = _ => offline ? Offline() : Task.CompletedTask;
        Save(store, Progress, "{\"a\":1}");
        Assert.False(await store.DrainAsync(200));
        offline = false;
        Assert.True(await store.DrainAsync(5000));
        Assert.Equal("{\"a\":1}", _steam.Text(Progress));
    }

    // Leaves everything behind the way a process killed during its uploads does.
    private async Task KilledWithUnsent(params (string path, string text)[] saves)
    {
        var connection = new CutConnection(_steam);
        var store = new SteamKit2CloudSaveStore(connection, _local, _dir, "me", null, 30, 20);
        await store.RefreshAsync();
        connection.Cut = what => what.StartsWith("up ") || what == "end";
        foreach (var (path, text) in saves)
            Save(store, path, text);

        var file = Path.Combine(_dir, "cloud_unsent.json");
        var atKill = "";
        await Until(
            () =>
            {
                atKill = File.Exists(file) ? File.ReadAllText(file) : "";
                return atKill.Contains("\"Begun\":\"")
                    && atKill.Contains("\"OpenBatch\":0") == (saves.Length == 1);
            },
            "an upload was begun"
        );
        connection.Cut = _ => true;
        store.Dispose();
        await store.Stopped;
        File.WriteAllText(file, atKill);
    }

    [Fact]
    public async Task A_killed_app_sends_the_rest_next_time_and_closes_its_batch()
    {
        _steam.Put(Progress, "{\"a\":1}");
        _local.Files[Progress] = "{\"a\":1}";
        await KilledWithUnsent((Progress, "{\"a\":2}"), (History, "{\"h\":1}"));
        Assert.NotEqual(0ul, _steam.OpenBatch);

        using var store = await LoadedStore();
        Assert.Equal(0ul, _steam.OpenBatch);
        Assert.Contains($"giveup {Progress}", _steam.Log);
        Assert.True(await store.DrainAsync(5000));
        Assert.Equal("{\"a\":2}", _steam.Text(Progress));
        Assert.Equal("{\"h\":1}", _steam.Text(History));
    }

    [Fact]
    public async Task Unsent_saves_do_not_replace_what_another_device_saved_since()
    {
        _steam.Put(Progress, "{\"a\":1}");
        await KilledWithUnsent((Progress, "{\"a\":2}"));
        _steam.Put(Progress, "{\"pc\":9}");

        using var store = await LoadedStore();
        await store.DrainAsync(300);
        Assert.Equal("{\"pc\":9}", _steam.Text(Progress));
        Assert.Equal("{\"pc\":9}", await store.ReadFileAsync(Progress));
    }

    [Fact]
    public async Task Unsent_saves_of_one_account_are_not_sent_to_another()
    {
        await KilledWithUnsent((Progress, "{\"a\":2}"));
        using var store = NewStore("someone else");
        await store.RefreshAsync();
        await store.DrainAsync(300);
        Assert.Null(_steam.Text(Progress));
    }

    [Fact]
    public async Task Startup_downloads_only_what_differs_and_in_parallel()
    {
        for (var i = 0; i < 40; i++)
        {
            var path = $"profile1/saves/history/{i}.run";
            _steam.Put(path, $"{{\"i\":{i}}}");
            if (i < 20)
                _local.Files[path] = $"{{\"i\":{i}}}";
        }
        _steam.Before = what => what.StartsWith("down") ? Task.Delay(20) : Task.CompletedTask;

        using var store = await LoadedStore();
        await store.PrefetchAsync();
        Assert.Equal(20, _steam.Downloads);
        Assert.InRange(_steam.MostAtOnce, 4, 6);
        Assert.Equal(0, _local.Writes); // local saves untouched until the sync

        foreach (var path in _steam.Files.Keys)
            await CloudSyncCoordinator.AutoSyncFileAsync(_local, store, path, null);
        Assert.Equal(20, _steam.Downloads); // all from the prefetch
        Assert.Equal(20, _local.Writes);
        Assert.Equal("{\"i\":39}", _local.Files["profile1/saves/history/39.run"]);
    }

    [Fact]
    public async Task An_interrupted_first_download_continues_where_it_stopped()
    {
        for (var i = 0; i < 20; i++)
            _steam.Put($"profile1/saves/history/{i}.run", $"{{\"i\":{i}}}");
        var started = 0;
        _steam.Before = what =>
            what.StartsWith("down") && System.Threading.Interlocked.Increment(ref started) > 8
                ? Offline()
                : Task.CompletedTask;
        using (var first = await LoadedStore())
            await first.PrefetchAsync();
        Assert.Equal(8, _steam.Downloads);

        _steam.Before = _ => Task.CompletedTask;
        using var second = await LoadedStore();
        await second.PrefetchAsync();
        Assert.Equal(20, _steam.Downloads);
    }

    [Fact]
    public async Task A_failed_download_keeps_both_copies()
    {
        _local.Files[Progress] = "{\"floors_climbed\":1}";
        _steam.Put(Progress, "{\"floors_climbed\":50}");
        using var store = await LoadedStore();
        _steam.Before = what =>
            what.StartsWith("down")
                ? throw new InvalidDataException("checksum")
                : Task.CompletedTask;

        await CloudSyncCoordinator.AutoSyncFileAsync(_local, store, Progress, null);
        Save(store, Progress, "{\"floors_climbed\":2}"); // the game saves at startup
        await store.DrainAsync(300);
        Assert.Equal("{\"floors_climbed\":50}", _steam.Text(Progress));
        Assert.Equal("{\"floors_climbed\":2}", _local.Files[Progress]);
    }

    [Fact]
    public async Task Blank_progress_after_an_unreadable_save_stays_off_the_cloud()
    {
        _steam.Put(Progress, "{\"floors_climbed\":50}");
        using var store = await LoadedStore();
        store.RenameFile(Progress, Progress + ".corrupt");
        store.WriteFile(Progress, "{}");
        await store.DrainAsync(300);
        Assert.Equal("{\"floors_climbed\":50}", _steam.Text(Progress));
    }

    [Fact]
    public async Task Nothing_changes_once_the_game_went_on_without_the_sync()
    {
        _local.Files[Progress] = "{\"floors_climbed\":1}";
        _steam.Put(Progress, "{\"floors_climbed\":50}");
        using var store = await LoadedStore();
        var gate = new TaskCompletionSource();
        _steam.Before = _ => gate.Task;
        var sync = CloudSyncCoordinator.AutoSyncFileAsync(_local, store, Progress, null);
        store.AbandonSync();
        gate.SetResult();
        await sync;
        Save(store, Progress, "{\"floors_climbed\":2}");
        await store.DrainAsync(300);
        Assert.Equal("{\"floors_climbed\":2}", _local.Files[Progress]);
        Assert.Equal("{\"floors_climbed\":50}", _steam.Text(Progress));
    }

    [Fact]
    public async Task Offline_runs_are_uploaded()
    {
        _local.Files[History] = "{\"h\":1}";
        using var store = await LoadedStore();
        await CloudSyncCoordinator.PushLocalOnlyHistoryAsync(_local, store, Progress);
        Assert.True(await store.DrainAsync(5000));
        Assert.Equal("{\"h\":1}", _steam.Text(History));
    }

    [Fact]
    public async Task A_refused_file_does_not_hold_up_the_others()
    {
        using var store = await LoadedStore();
        _steam.Before = what =>
            what == $"up {Progress}"
                ? throw new SteamRequestException("ClientBeginFileUpload", SteamKit2.EResult.Fail)
                : Task.CompletedTask;
        Save(store, Progress, "{\"a\":1}");
        Save(store, History, "{\"h\":1}");
        Assert.False(await store.DrainAsync(5000));
        Assert.False(store.HasUploads);
        Assert.Equal(1, store.WaitingUploads); // not forgotten
        Assert.Equal("{\"h\":1}", _steam.Text(History));
        Assert.Equal(1, _steam.Uploads(History));
        await Until(() => _steam.OpenBatch == 0, "batch closed");
    }

    [Fact]
    public async Task A_rejected_login_ends_the_attempts_but_remembers_the_saves()
    {
        using var store = await LoadedStore();
        var attempts = 0;
        _steam.Before = _ =>
        {
            attempts++;
            throw new SteamUnavailableException("rejected") { LoginRejected = true };
        };
        Save(store, Progress, "{\"a\":1}");
        Assert.False(await store.DrainAsync(300));
        await Task.Delay(200);
        Assert.Equal(1, attempts);
        Assert.False(File.Exists(Marker));
        Assert.Contains("progress.save", File.ReadAllText(Path.Combine(_dir, "cloud_unsent.json")));
    }

    [Fact]
    public async Task Manual_push_sends_only_differences()
    {
        _local.Files[Progress] = "{\"a\":2}";
        _local.Files[History] = "{\"h\":1}";
        _steam.Put(Progress, "{\"a\":1}");
        _steam.Put(History, "{\"h\":1}");
        using var store = NewStore();
        Assert.True(await CloudSyncCoordinator.ManualPushAllAsync(_local, store));
        Assert.Equal("{\"a\":2}", _steam.Text(Progress));
        Assert.Equal(0, _steam.Uploads(History));
    }

    [Fact]
    public async Task Manual_pull_takes_the_cloud_version_over_unsent_changes()
    {
        _steam.Put(Progress, "{\"a\":1}");
        await KilledWithUnsent((Progress, "{\"a\":2}"));
        using var store = NewStore();
        Assert.True(await CloudSyncCoordinator.ManualPullAllAsync(_local, store));
        await store.DrainAsync(300);
        Assert.Equal("{\"a\":1}", _local.Files[Progress]);
        Assert.Equal("{\"a\":1}", _steam.Text(Progress));
    }

    [Fact]
    public async Task Manual_pull_while_offline_loses_nothing()
    {
        await KilledWithUnsent((Progress, "{\"a\":2}"));
        using var store = NewStore();
        _steam.Before = _ => Offline();
        await Assert.ThrowsAsync<SteamUnavailableException>(
            () => CloudSyncCoordinator.ManualPullAllAsync(_local, store)
        );
        _steam.Before = _ => Task.CompletedTask;
        await store.RefreshAsync();
        Assert.True(await store.DrainAsync(5000));
        Assert.Equal("{\"a\":2}", _steam.Text(Progress));
    }
}
