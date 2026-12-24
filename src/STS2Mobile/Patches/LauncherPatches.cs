using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Saves;
using STS2Mobile.Launcher;
using STS2Mobile.Steam;

namespace STS2Mobile.Patches;

// Core patches for the mobile launcher flow. Intercepts GameStartupWrapper to show
// the Steam login UI before the game starts, injects cloud save support via SteamKit2,
// and delegates sync logic to CloudSyncCoordinator.
public static class LauncherPatches
{
    internal static bool CloudSyncEnabled = true;
    internal static string SavedAccountName;
    internal static string SavedRefreshToken;

    // True once GameStartupWrapper is hooked, i.e. the in-game launcher will appear.
    internal static bool StartupHooked { get; private set; }

    // Set when SyncCloudToLocal could not be hooked. The game's own sync must
    // never run against our cloud store, so the session stays local-only.
    private static bool _forceLocalSaves;

    public static void Apply(Harmony harmony)
    {
        PatchHelper.PatchCritical(
            harmony,
            typeof(NGame),
            "GameStartupWrapper",
            prefix: PatchHelper.Method(typeof(LauncherPatches), nameof(GameStartupWrapperPrefix))
        );
        StartupHooked = true;

        PatchHelper.Patch(
            harmony,
            typeof(SaveManager),
            "ConstructDefault",
            prefix: PatchHelper.Method(typeof(LauncherPatches), nameof(ConstructDefaultPrefix))
        );

        try
        {
            PatchHelper.PatchCritical(
                harmony,
                typeof(CloudSaveStore),
                "SyncCloudToLocal",
                prefix: PatchHelper.Method(typeof(LauncherPatches), nameof(SyncCloudToLocalPrefix))
            );
        }
        catch (Exception ex)
        {
            _forceLocalSaves = true;
            PatchHelper.Log($"[Cloud] Sync hook failed, using local saves only: {ex}");
        }

        PatchCloudWait(harmony);
    }

    // GameStartup waits for the cloud download only while Steam is initialized,
    // which it never is on Android. Without the wait a fresh install creates a
    // blank profile before the real one arrives, then uploads the blank one.
    private static void PatchCloudWait(Harmony harmony)
    {
        try
        {
            var body = typeof(NGame)
                .GetMethod("GameStartup", BindingFlags.NonPublic | BindingFlags.Instance)
                ?.GetCustomAttribute<AsyncStateMachineAttribute>()
                ?.StateMachineType.GetMethod(
                    "MoveNext",
                    BindingFlags.NonPublic | BindingFlags.Instance
                );
            if (body == null)
                throw new MissingMethodException("NGame.GameStartup state machine not found");
            harmony.Patch(
                body,
                transpiler: new HarmonyMethod(
                    PatchHelper.Method(typeof(LauncherPatches), nameof(CloudWaitTranspiler))
                )
            );
        }
        catch (Exception ex)
        {
            _forceLocalSaves = true;
            PatchHelper.Log($"[Cloud] Could not make startup wait, using local saves only: {ex}");
        }
    }

    private const long CloudStallMs = 60_000;
    private static long _cloudWaitStart;

    // Called once per frame during the wait. Gives up when downloads stall, so a
    // dropped connection can't hold startup on a black screen. The session then
    // leaves the cloud untouched; the next sync compares the two sides.
    public static bool KeepWaitingForCloud()
    {
        var store = SteamKit2CloudSaveStore.Instance;
        if (store == null)
            return true;
        var now = System.Environment.TickCount64;
        if (_cloudWaitStart == 0)
            _cloudWaitStart = now;
        if (now - Math.Max(_cloudWaitStart, store.LastDownload) < CloudStallMs)
            return true;
        PatchHelper.Log("[Cloud] Downloads stalled, starting without cloud sync");
        store.BlockAllUploads();
        return false;
    }

    public static IEnumerable<CodeInstruction> CloudWaitTranspiler(
        IEnumerable<CodeInstruction> instructions
    )
    {
        int sites = 0;
        foreach (var instruction in instructions)
        {
            if (
                instruction.operand is MethodInfo method
                && method.Name == "get_Initialized"
                && method.DeclaringType?.Name == "SteamInitializer"
            )
            {
                instruction.operand = PatchHelper.Method(
                    typeof(LauncherPatches),
                    nameof(KeepWaitingForCloud)
                );
                sites++;
            }
            yield return instruction;
        }
        if (sites == 0)
            _forceLocalSaves = true;
        PatchHelper.Log($"[Cloud] GameStartup waits for cloud saves (sites={sites})");
    }

    public static bool GameStartupWrapperPrefix(object __instance, ref Task __result)
    {
        __result = RunLauncherThenGame(__instance);
        return false;
    }

    public static bool ConstructDefaultPrefix(ref SaveManager __result)
    {
        PatchHelper.Log(
            $"[Cloud] ConstructDefaultPrefix called. HasToken={SavedRefreshToken != null}, CloudSync={CloudSyncEnabled}"
        );

        if (_forceLocalSaves)
        {
            PatchHelper.Log("[Cloud] Cloud hooks unavailable — using local-only SaveManager");
            return true;
        }

        if (!CloudSyncEnabled)
        {
            PatchHelper.Log("[Cloud] Cloud sync disabled by user — using local-only SaveManager");
            return true;
        }

        if (SavedAccountName == null || SavedRefreshToken == null)
        {
            PatchHelper.Log("[Cloud] No saved credentials — using local-only SaveManager");
            return true;
        }

        try
        {
            var localStore = new GodotFileIo(UserDataPathProvider.GetAccountScopedBasePath(null));
            var cloudStore = new SteamKit2CloudSaveStore(SavedAccountName, SavedRefreshToken);
            if (!cloudStore.IsCacheLoaded)
            {
                // Every cloud file would look missing, so saves would be uploaded
                // over newer ones without comparing them.
                cloudStore.Dispose();
                PatchHelper.Log("[Cloud] Cloud file list unavailable — local-only session");
                return true;
            }
            var wrappedStore = new CloudSaveStore(localStore, cloudStore);

            __result = new SaveManager(wrappedStore);
            PatchHelper.Log("[Cloud] Created SaveManager with SteamKit2 cloud store");
            return false;
        }
        catch (Exception ex)
        {
            PatchHelper.Log(
                $"[Cloud] Cloud store injection failed, falling back to local: {ex.Message}"
            );
            return true;
        }
    }

    public static bool SyncCloudToLocalPrefix(
        CloudSaveStore __instance,
        string path,
        ref Task __result
    )
    {
        __result = CloudSyncCoordinator.AutoSyncFileAsync(
            __instance.LocalStore,
            __instance.CloudStore,
            path
        );
        return false;
    }

    private static async Task RunLauncherThenGame(object game)
    {
        var gameNode = (Node)game;

        var launcher = new LauncherUI();
        gameNode.AddChild(launcher);
        launcher.SetGameMode(true);
        launcher.Initialize();
        PatchHelper.Log("Launcher UI displayed");

        await launcher.WaitForLaunch();
        PatchHelper.Log("User launched game, proceeding to startup...");

        var instanceField = typeof(SaveManager).GetField(
            "_instance",
            BindingFlags.NonPublic | BindingFlags.Static
        );
        if (instanceField != null)
        {
            instanceField.SetValue(null, null);
            PatchHelper.Log("[Cloud] Reset SaveManager._instance for cloud store re-injection");
        }

        launcher.QueueFree();

        if (ShaderWarmupScreen.NeedsWarmup() && ShaderWarmupScreen.TryBeginAttempt())
        {
            var warmup = new ShaderWarmupScreen();
            gameNode.AddChild(warmup);
            warmup.Initialize();
            await warmup.WaitForCompletion();

            // Warmup loads game scenes before the game has set up localization.
            // Static constructors that read it (NDailyRunScreen, and through it
            // AssetSets) fail and stay failed for the life of the process, so
            // continuing here always ends in a black screen. Start clean instead.
            var app = LauncherModel.GetGodotApp();
            if (app != null)
            {
                PatchHelper.Log("[ShaderWarmup] Restarting app with a clean process");
                app.Call("restartApp");
                return;
            }
            warmup.QueueFree();
        }

        const BindingFlags instanceFlags = BindingFlags.NonPublic | BindingFlags.Instance;
        try
        {
            SaveManager.Instance.InitSettingsData();
            await (Task)typeof(NGame).GetMethod("GameStartup", instanceFlags).Invoke(game, null);
        }
        catch (Exception ex)
        {
            var root = (ex as TargetInvocationException)?.InnerException ?? ex;
            PatchHelper.Log($"Game startup failed: {root}");
            ShowStartupError(game);
            throw;
        }
        finally
        {
            // We replace GameStartupWrapper, so its completion signal is ours to send.
            (
                typeof(NGame).GetField("_gameStartupComplete", instanceFlags)?.GetValue(game)
                as TaskCompletionSource
            )?.TrySetResult();
        }
    }

    // The game's own "startup failed" dialog; without it a failure is a silent black screen.
    private static void ShowStartupError(object game)
    {
        try
        {
            var show = typeof(NGame).GetMethod(
                "GameStartupError",
                BindingFlags.NonPublic | BindingFlags.Instance
            );
            if (show?.Invoke(game, null) is Task dialog)
                _ = dialog.ContinueWith(
                    t => PatchHelper.Log($"Startup error dialog failed: {t.Exception}"),
                    TaskContinuationOptions.OnlyOnFaulted
                );
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"Could not show startup error: {ex}");
        }
    }
}
