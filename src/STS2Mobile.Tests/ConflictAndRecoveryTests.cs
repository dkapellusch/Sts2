using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using STS2Mobile.Steam;
using Xunit;

namespace STS2Mobile.Tests;

// Other devices saving in between, half-finished uploads, sessions without a
// connection: the cases where a background upload could do damage.
public partial class BackgroundSyncTests
{
    private const string Prefs = "profile1/saves/prefs.save";
    private static readonly Func<string, Task> Online = _ => Task.CompletedTask;

    private static string RunSave(int start, int floors) =>
        $"{{\"start_time\":{start},\"map_point_history\":[[{string.Join(",", Enumerable.Repeat("{}", floors))}]]}}";

    private Task Sync(SteamKit2CloudSaveStore store, string path) =>
        CloudSyncCoordinator.AutoSyncFileAsync(_local, store, path, null);

    [Fact]
    public async Task A_delayed_upload_does_not_replace_a_newer_save_of_another_device()
    {
        _steam.Put(Run, "{\"floor\":5}");
        using var store = await LoadedStore();
        store.EnterGame();
        _steam.Before = _ => Offline();
        Save(store, Run, "{\"floor\":6}");
        store.OnBackground();
        await Task.Delay(100);

        _steam.Put(Run, "{\"floor\":30}"); // hours later, on the PC
        _steam.Before = Online;
        store.OnForeground();
        await Until(() => !store.HasUploads, "queue settled");
        Save(store, Run, "{\"floor\":7}"); // the game plays on with its own copy
        await store.DrainAsync(1000);
        Assert.Equal("{\"floor\":30}", _steam.Text(Run));
    }

    [Fact]
    public async Task The_sync_sees_a_newer_save_of_another_device_despite_a_waiting_change()
    {
        _steam.Put(Progress, "{\"floors_climbed\":5}");
        using var store = await LoadedStore();
        _steam.Before = what => what.StartsWith("up") ? Offline() : Task.CompletedTask;
        Save(store, Progress, "{\"floors_climbed\":6}");
        await store.DrainAsync(100);
        _steam.Put(Progress, "{\"floors_climbed\":30}");

        await store.RefreshAsync();
        await Sync(store, Progress);
        _steam.Before = Online;
        await store.DrainAsync(1000);
        Assert.Equal("{\"floors_climbed\":30}", _local.Files[Progress]);
        Assert.Equal("{\"floors_climbed\":30}", _steam.Text(Progress));
    }

    [Fact]
    public async Task A_save_Steam_kept_refusing_is_sent_next_time()
    {
        _steam.Put(Prefs, "{\"a\":1}");
        _local.Files[Prefs] = "{\"a\":1}";
        using (var store = await LoadedStore())
        {
            _steam.Before = what =>
                what.StartsWith("up")
                    ? throw new SteamRequestException("Commit", SteamKit2.EResult.Fail)
                    : Task.CompletedTask;
            Save(store, Prefs, "{\"a\":2}");
            Assert.False(await store.DrainAsync(5000));
            Assert.False(store.HasUploads);
        }
        _steam.Before = Online;
        using var next = await LoadedStore();
        await Sync(next, Prefs);
        Assert.True(await next.DrainAsync(5000));
        Assert.Equal("{\"a\":2}", _local.Files[Prefs]);
        Assert.Equal("{\"a\":2}", _steam.Text(Prefs));
    }

    [Fact]
    public async Task Server_errors_are_retried_until_they_pass()
    {
        using var store = await LoadedStore();
        var errors = 0;
        _steam.Before = what =>
            what.StartsWith("up") && errors++ < 8
                ? throw new HttpRequestException("busy", null, HttpStatusCode.ServiceUnavailable)
                : Task.CompletedTask;
        Save(store, Prefs, "{\"a\":2}");
        await Until(() => _steam.Text(Prefs) != null, "sent after eight errors");
    }

    [Fact]
    public async Task A_run_continued_without_connection_is_sent_afterwards()
    {
        _steam.Put(Run, RunSave(100, 30));
        _local.Files[Run] = RunSave(100, 30);
        await KilledWithUnsent((Run, RunSave(200, 1)));
        _local.Files[Run] = RunSave(200, 5); // a session on local saves only

        using var store = await LoadedStore();
        await Sync(store, Run);
        Assert.True(await store.DrainAsync(5000));
        Assert.Equal(RunSave(200, 5), _local.Files[Run]);
        Assert.Equal(RunSave(200, 5), _steam.Text(Run));
    }

    [Fact]
    public async Task A_run_finished_offline_does_not_replace_the_next_one()
    {
        _steam.Put(Run, RunSave(100, 30));
        _local.Files[Run] = RunSave(200, 5);
        _local.Files["profile1/saves/history/100.run"] = "{\"h\":1}";
        using var store = await LoadedStore();
        await Sync(store, Run);
        Assert.True(await store.DrainAsync(5000));
        Assert.Equal(RunSave(200, 5), _local.Files[Run]);
        Assert.Equal(RunSave(200, 5), _steam.Text(Run));
    }

    [Fact]
    public async Task Pull_waits_for_an_upload_that_is_already_running()
    {
        _steam.Put(Progress, "{\"a\":1}");
        using var store = await LoadedStore();
        var gate = new TaskCompletionSource();
        var uploading = new TaskCompletionSource();
        _steam.Before = what =>
        {
            if (!what.StartsWith("up"))
                return Task.CompletedTask;
            uploading.TrySetResult();
            return gate.Task;
        };
        Save(store, Progress, "{\"a\":2}");
        await uploading.Task;
        var pull = CloudSyncCoordinator.ManualPullAllAsync(_local, store);
        await Task.Delay(50);
        Assert.False(pull.IsCompleted);
        gate.SetResult();
        Assert.True(await pull);
        Assert.Equal(_steam.Text(Progress), _local.Files[Progress]);
    }

    [Fact]
    public async Task Closing_the_batch_counts_as_work_and_is_retried()
    {
        using var store = await LoadedStore();
        var failed = 0;
        _steam.Before = async what =>
        {
            if (what != "end" || failed++ > 0)
                return;
            await Task.Delay(100);
            Assert.True(File.Exists(Marker));
            Assert.DoesNotContain("disconnect", _steam.Log);
            await Offline();
        };
        Save(store, Progress, "{\"a\":1}");
        Save(store, History, "{\"h\":1}");
        await Until(() => _steam.Uploads(History) == 1, "files sent");
        store.OnBackground();
        await Until(() => _steam.Log.Contains("disconnect"), "hung up at the end");
        Assert.Equal(0ul, _steam.OpenBatch);
        Assert.Contains("end ok", _steam.Log);
        await Until(() => !File.Exists(Marker), "marker removed");
    }

    [Fact]
    public async Task A_batch_that_cannot_be_closed_at_startup_is_closed_later()
    {
        await KilledWithUnsent((Progress, "{\"a\":2}"), (History, "{\"h\":1}"));
        var failed = 0;
        _steam.Before = what => what == "end" && failed++ < 3 ? Offline() : Task.CompletedTask;
        using var store = await LoadedStore();
        Assert.True(await store.DrainAsync(5000));
        Assert.Equal(0ul, _steam.OpenBatch);
        Assert.Equal("{\"a\":2}", _steam.Text(Progress));
    }

    [Fact]
    public async Task Closing_the_store_keeps_unsent_saves_but_not_the_marker()
    {
        var store = await LoadedStore();
        _steam.Before = _ => Offline();
        Save(store, Progress, "{\"a\":1}");
        await Until(() => File.Exists(Marker), "marker written");
        store.Dispose();
        await Task.Delay(50);
        Assert.False(File.Exists(Marker));
        Assert.Contains("progress.save", File.ReadAllText(Path.Combine(_dir, "cloud_unsent.json")));
    }

    [Fact]
    public async Task Closing_the_store_before_it_was_loaded_keeps_unsent_saves()
    {
        await KilledWithUnsent((Progress, "{\"a\":2}"));
        NewStore().Dispose();
        Assert.Contains("progress.save", File.ReadAllText(Path.Combine(_dir, "cloud_unsent.json")));
    }

    [Fact]
    public async Task A_cut_off_cloud_file_does_not_replace_a_good_one()
    {
        _local.Files[Progress] = "{\"floors_climbed\":5}";
        _steam.Put(Progress, "{\"floors_climbed\":50,\"x\":[1,2");
        using var store = await LoadedStore();
        await Sync(store, Progress);
        Assert.Equal("{\"floors_climbed\":5}", _local.Files[Progress]);
    }

    [Fact]
    public async Task Reading_on_the_main_thread_never_uses_the_network()
    {
        _steam.Put(Progress, "{\"a\":1}");
        using var store = await LoadedStore();
        Assert.Throws<IOException>(() => store.ReadFile(Progress));
        Assert.Equal(0, _steam.Downloads);
        await store.PrefetchAsync();
        Assert.Equal("{\"a\":1}", store.ReadFile(Progress));
    }

    [Fact]
    public async Task A_list_requested_before_an_upload_finished_does_not_undo_it()
    {
        _steam.Put(Progress, "{\"a\":1}");
        using var store = await LoadedStore();
        var gate = new TaskCompletionSource();
        var old = _steam.Files.Values.ToList();
        _steam.Before = what => what == "list" ? gate.Task : Task.CompletedTask;
        var refresh = store.RefreshAsync();
        Save(store, Progress, "{\"a\":2}");
        Assert.True(await store.DrainAsync(5000));
        var current = _steam.Files[Progress];
        _steam.Files[Progress] = old[0]; // what Steam answered back then
        gate.SetResult();
        await refresh;
        _steam.Files[Progress] = current;
        Assert.Equal(CloudFileCache.ShaOf("{\"a\":2}"u8.ToArray()), store.GetSha(Progress));
    }

    [Fact]
    public async Task The_list_does_not_change_under_the_running_game()
    {
        _steam.Put(Progress, "{\"a\":1}");
        using var store = await LoadedStore();
        store.EnterGame();
        _steam.Files.Clear();
        await store.RefreshAsync();
        Assert.True(store.FileExists(Progress));
    }

    [Fact]
    public async Task An_older_interrupted_version_is_given_up_before_the_newer_is_sent()
    {
        using var store = await LoadedStore();
        var fail = true;
        _steam.Before = what => what.StartsWith("up") && fail ? Offline() : Task.CompletedTask;
        Save(store, Progress, "{\"a\":1}");
        await store.DrainAsync(100);
        Save(store, Progress, "{\"a\":2}");
        fail = false;
        Assert.True(await store.DrainAsync(5000));
        var log = _steam.Log.ToList();
        Assert.InRange(log.IndexOf($"giveup {Progress}"), 0, log.IndexOf($"up {Progress}"));
        Assert.Equal("{\"a\":2}", _steam.Text(Progress));
    }

    [Fact]
    public async Task Pull_stops_at_the_first_sign_of_being_offline()
    {
        for (var i = 0; i < 60; i++)
            _steam.Put($"profile1/saves/history/{i}.run", $"{{\"i\":{i}}}");
        var tries = 0;
        _steam.Before = async what =>
        {
            if (!what.StartsWith("down"))
                return;
            Interlocked.Increment(ref tries);
            await Task.Delay(20);
            await Offline();
        };
        using var store = NewStore();
        Assert.False(await CloudSyncCoordinator.ManualPullAllAsync(_local, store));
        Assert.InRange(tries, 1, 6);
    }

    [Fact]
    public async Task A_delete_whose_answer_got_lost_is_not_another_devices_change()
    {
        _steam.Put(Run, RunSave(100, 30));
        using var store = await LoadedStore();
        store.EnterGame();
        var lost = 0;
        _steam.After = what =>
            what.StartsWith("del") && lost++ == 0 ? Offline() : Task.CompletedTask;
        store.DeleteFile(Run);
        Assert.True(await store.DrainAsync(5000));
        Assert.Equal(1, lost);
        Save(store, Run, RunSave(200, 1));
        Assert.True(await store.DrainAsync(5000));
        Assert.Equal(RunSave(200, 1), _steam.Text(Run));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_interrupted_upload_is_closed_also_when_the_change_is_gone(bool pull)
    {
        using var store = await LoadedStore();
        _steam.Before = what => what.StartsWith("up") ? Offline() : Task.CompletedTask;
        Save(store, Run, RunSave(100, 30));
        await store.DrainAsync(100);
        if (pull)
            await CloudSyncCoordinator.ManualPullAllAsync(_local, store);
        else
            store.DeleteFile(Run);
        _steam.Before = Online;
        Assert.True(await store.DrainAsync(5000));
        Assert.Contains($"giveup {Run}", _steam.Log);
    }

    [Fact]
    public async Task A_refused_file_leaves_no_marker_and_no_delay_for_the_next_save()
    {
        using var store = new SteamKit2CloudSaveStore(_steam, _local, _dir, "me", null, 30, 100);
        await store.RefreshAsync();
        _steam.Before = what =>
            what == $"up {Prefs}"
                ? throw new SteamRequestException("Commit", SteamKit2.EResult.Fail)
                : Task.CompletedTask;
        Save(store, Prefs, "{\"a\":1}");
        await Until(() => !store.HasUploads && !File.Exists(Marker), "marker removed");
        var time = Stopwatch.StartNew();
        Save(store, Progress, "{\"a\":1}");
        await Until(() => _steam.Text(Progress) != null, "sent");
        Assert.True(time.ElapsedMilliseconds < 1000, $"took {time.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task A_profile_deleted_offline_stays_deleted()
    {
        _steam.Put(Progress, "{\"floors_climbed\":500}");
        _local.Files[Progress] = "{\"floors_climbed\":500}";
        using (var store = await LoadedStore())
        {
            _steam.Before = _ => Offline();
            _local.DeleteFile(Progress);
            store.DeleteFile(Progress);
            Save(store, Progress, "{\"floors_climbed\":0}");
            await store.DrainAsync(100);
        }
        _local.Files[Progress] = "{\"floors_climbed\":12}"; // played on without a connection
        _steam.Before = Online;
        using var next = await LoadedStore();
        await Sync(next, Progress);
        Assert.True(await next.DrainAsync(5000));
        Assert.Equal("{\"floors_climbed\":12}", _local.Files[Progress]);
        Assert.Equal("{\"floors_climbed\":12}", _steam.Text(Progress));
    }

    [Fact]
    public async Task Two_spellings_of_one_path_do_not_stop_uploads()
    {
        _steam.Put(Prefs, "{\"a\":1}");
        _steam.Put("user://" + Prefs, "{\"a\":1}");
        using var store = await LoadedStore();
        var failed = 0;
        _steam.Before = what =>
            what.StartsWith("up") && failed++ == 0 ? Offline() : Task.CompletedTask;
        Save(store, Progress, "{\"a\":1}");
        Assert.True(await store.DrainAsync(5000));
    }

    [Fact]
    public void Time_in_the_background_is_not_a_stall()
    {
        var timer = new StallTimer();
        timer.QuietMs(1);
        Thread.Sleep(1500);
        Assert.InRange(timer.QuietMs(1), 900, 1000);
        Assert.Equal(0, timer.QuietMs(2));
    }
}
