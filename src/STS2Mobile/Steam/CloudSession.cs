using System;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Saves;

namespace STS2Mobile.Steam;

// Owns the one cloud store of this process. The launcher starts it as soon as
// the player is logged in, so by the time they press PLAY the saves are usually
// already here. Call from the main thread.
public static class CloudSession
{
    // A list older than this is fetched again before the game starts: another
    // device may have saved while the launcher was open.
    private const int MaxListAgeMs = 10_000;

    // Give up when nothing has arrived for this long. Longer than one connection
    // attempt, so a slow connection still gets a second one.
    private const int StallMs = 25_000;

    private static SteamKit2CloudSaveStore _store;
    private static (string account, string token) _login;
    private static Task _fetching = Task.CompletedTask;

    // The store the game may use: set once the cloud's file list is known.
    public static SteamKit2CloudSaveStore Ready { get; private set; }

    // Starts downloading in the background. Cheap to call again.
    public static void Start(string account, string token)
    {
        if (account == null || token == null)
            return;
        var store = Open(account, token);
        if (_fetching.IsCompleted && (!store.IsLoaded || store.ListAge > MaxListAgeMs))
            _fetching = Task.Run(() => FetchAsync(store, attempts: 3, null));
    }

    // Overwrites the cloud with this device's saves, or the other way round.
    // Return true if every file made it.
    public static Task<bool> PushAsync(string account, string token) =>
        Transfer(account, token, CloudSyncCoordinator.ManualPushAllAsync);

    public static Task<bool> PullAsync(string account, string token) =>
        Transfer(account, token, CloudSyncCoordinator.ManualPullAllAsync);

    private static Task<bool> Transfer(
        string account,
        string token,
        Func<ISaveStore, SteamKit2CloudSaveStore, Task<bool>> transfer
    )
    {
        if (account == null || token == null)
            throw new InvalidOperationException("Not logged in");
        CloudSyncCoordinator.CheckBackupPermission();
        var store = Open(account, token);
        var local = OpenLocal();
        return Task.Run(() => transfer(local, store));
    }

    private static ISaveStore OpenLocal() =>
        new GodotFileIo(UserDataPathProvider.GetAccountScopedBasePath(null));

    private static SteamKit2CloudSaveStore Open(string account, string token)
    {
        if (_store != null && _login == (account, token))
            return _store;

        Close();
        _login = (account, token);
        _store = new SteamKit2CloudSaveStore(
            new SteamCloudApi(account, token),
            OpenLocal(),
            OS.GetDataDir(),
            account,
            CloudSyncCoordinator.DefaultFingerprints
        );
        return _store;
    }

    // The task ends when a running upload is finished and Steam has hung up.
    public static Task Close()
    {
        var store = _store;
        _store = null;
        Ready = null;
        return store == null ? Task.CompletedTask : Task.Run(store.Dispose);
    }

    // Finishes what Start began and makes the store available to the game.
    // Returns false, leaving the session on local saves only, if Steam can't be
    // reached: without the file list every cloud save would look missing and
    // could be overwritten unseen.
    public static async Task<bool> PrepareAsync(
        string account,
        string token,
        Action<int, int> progress
    )
    {
        CloudSyncCoordinator.CheckBackupPermission();
        var store = Open(account, token);
        var fetching = PrepareStoreAsync(store, _fetching, progress);
        var start = System.Environment.TickCount64;

        var stall = new StallTimer();

        while (!fetching.IsCompleted)
        {
            await Task.WhenAny(fetching, Task.Delay(200));
            if (!fetching.IsCompleted && stall.QuietMs(store.LastActivity) > StallMs)
            {
                PatchHelper.Log("[Cloud] Steam is not responding");
                break;
            }
        }

        var waited = System.Environment.TickCount64 - start;
        if (!store.IsLoaded || store.ListAge > waited + MaxListAgeMs)
        {
            PatchHelper.Log("[Cloud] Starting without cloud saves");
            Close();
            return false;
        }
        store.EnterGame();
        Ready = store;
        return true;
    }

    private static async Task PrepareStoreAsync(
        SteamKit2CloudSaveStore store,
        Task running,
        Action<int, int> progress
    )
    {
        await running.ConfigureAwait(false);
        // Twice, because an attempt that spans a trip to another app times out.
        await Task.Run(() => FetchAsync(store, attempts: 2, progress)).ConfigureAwait(false);
    }

    // Never throws; the caller looks at the store to see how far it got.
    private static async Task FetchAsync(
        SteamKit2CloudSaveStore store,
        int attempts,
        Action<int, int> progress
    )
    {
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            try
            {
                if (!store.IsLoaded || store.ListAge > MaxListAgeMs)
                    await store.RefreshAsync().ConfigureAwait(false);
                await store.PrefetchAsync(progress).ConfigureAwait(false);
                return;
            }
            catch (Exception ex)
            {
                PatchHelper.Log($"[Cloud] Could not reach the cloud: {ex.Message}");
                if (ex is SteamUnavailableException { LoginRejected: true })
                    return;
            }
        }
    }
}
