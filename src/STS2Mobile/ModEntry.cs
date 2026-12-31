using System;
using System.Runtime.InteropServices;
using Godot;
using Godot.Bridge;
using Godot.NativeInterop;
using HarmonyLib;
using STS2Mobile.Launcher;
using STS2Mobile.Patches;

namespace STS2Mobile;

// Entry point for the mobile patcher. Bootstraps GodotSharp, applies all Harmony
// patches, and falls back to standalone launcher mode if game files aren't present.
public static class ModEntry
{
    private static Harmony _harmony;
    private static bool _applied = false;

    // Bootstraps GodotSharp by setting up DLL import resolver, native interop,
    // and managed callbacks. Called from gd_mono.cpp before Apply().
    [UnmanagedCallersOnly]
    public static int InitializeGodotSharp(
        IntPtr godotDllHandle,
        IntPtr outManagedCallbacks,
        IntPtr unmanagedCallbacks,
        int unmanagedCallbacksSize
    )
    {
        try
        {
            DllImportResolver dllImportResolver = new GodotDllImportResolver(
                godotDllHandle
            ).OnResolveDllImport;
            var coreApiAssembly = typeof(GodotObject).Assembly;
            NativeLibrary.SetDllImportResolver(coreApiAssembly, dllImportResolver);

            NativeFuncs.Initialize(unmanagedCallbacks, unmanagedCallbacksSize);
            ManagedCallbacks.Create(outManagedCallbacks);

            Console.Error.WriteLine("[STS2Mobile] GodotSharp bootstrapped successfully");
            return 1;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"[STS2Mobile] GodotSharp bootstrap failed: {e}");
            return 0;
        }
    }

    [UnmanagedCallersOnly]
    public static void Apply()
    {
        if (_applied)
            return;
        _applied = true;

        PatchHelper.Log("Initializing STS2Mobile...");

        _harmony = new Harmony("com.sts2mobile");

        // Each group is isolated so one failure can't take the launcher down with it.
        // Keep the lambdas: before the first download sts2.dll is missing, and naming a
        // patch class with game-typed fields (ModelDbInitPatch) directly in this method
        // aborts the process before any try/catch here can run.
        ApplyGroup("BaseLibCompatPatches", () => BaseLibCompatPatches.Apply(_harmony));
        ApplyGroup("DeferredModPatchQueue", () => DeferredModPatchQueue.Apply(_harmony));
        ApplyGroup("ModelDbInitPatch", () => ModelDbInitPatch.Apply(_harmony));
        ApplyGroup("PlatformPatches", () => PlatformPatches.Apply(_harmony));
        ApplyGroup("SettingsPatches", () => SettingsPatches.Apply(_harmony));
        ApplyGroup("FontSubstitutionPatches", () => FontSubstitutionPatches.Apply(_harmony));
        ApplyGroup("UiScalePatches", () => UiScalePatches.Apply(_harmony));
        ApplyGroup("MobileLayoutPatches", () => MobileLayoutPatches.Apply(_harmony));
        ApplyGroup("EventLayoutPatches", () => EventLayoutPatches.Apply(_harmony));
        ApplyGroup("MerchantLayoutPatches", () => MerchantLayoutPatches.Apply(_harmony));
        ApplyGroup("AppLifecyclePatches", () => AppLifecyclePatches.Apply(_harmony));
        ApplyGroup("TouchInputPatches", () => TouchInputPatches.Apply(_harmony));
        ApplyGroup("CardRewardPatches", () => CardRewardPatches.Apply(_harmony));
        ApplyGroup("EarlyAccessDisclaimerPatches", () => EarlyAccessDisclaimerPatches.Apply(_harmony));
        ApplyGroup("FeedbackScreenPatches", () => FeedbackScreenPatches.Apply(_harmony));
        ApplyGroup("CombatBackgroundPatches", () => CombatBackgroundPatches.Apply(_harmony));
        ApplyGroup("LanMultiplayerPatcher", () => LanMultiplayerPatcher.Apply(_harmony));
        ApplyGroup("ModLoaderPatches", () => ModLoaderPatches.Apply(_harmony));
        ApplyGroup("LauncherPatches", () => LauncherPatches.Apply(_harmony));
        ApplyGroup("SaveDiagnosticPatches", () => SaveDiagnosticPatches.Apply(_harmony));
        ApplyGroup("FrameMonitor", () => FrameMonitor.Apply(_harmony));
        ApplyGroup("CodeWarmup", () => CodeWarmup.Apply(_harmony));

        // sts2.dll missing, or the startup hook failed: the game can't show our launcher.
        if (!LauncherHooked())
        {
            ScheduleStandaloneLauncher();
            return;
        }

        PatchHelper.Log("All game patches applied.");
        Callable.From(ShowLauncherIfNoGamePck).CallDeferred();
    }

    private static void ApplyGroup(string name, Action apply)
    {
        try
        {
            apply();
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"Patch group {name} failed: {ex}");
        }
    }

    // Separate method so a missing sts2.dll surfaces as a catchable exception.
    private static bool LauncherHooked()
    {
        try
        {
            return LauncherPatches.StartupHooked;
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"Launcher hook unavailable: {ex.Message}");
            return false;
        }
    }

    // An interrupted first download can leave sts2.dll without the pck. Patches
    // then apply, but the bootstrap pack is running and NGame never starts, so
    // nothing would ever show the launcher. Mirrors GodotApp.getCommandLine().
    private static void ShowLauncherIfNoGamePck()
    {
        var pck = System.IO.Path.Combine(OS.GetDataDir(), "game", "SlayTheSpire2.pck");
        if (!System.IO.File.Exists(pck))
            CreateStandaloneLauncher();
    }

    private static void ScheduleStandaloneLauncher()
    {
        PatchHelper.Log("Scheduling standalone launcher...");
        Callable.From(CreateStandaloneLauncher).CallDeferred();
    }

    private static void CreateStandaloneLauncher()
    {
        if (Engine.GetMainLoop() is not SceneTree tree)
        {
            Callable.From(CreateStandaloneLauncher).CallDeferred();
            return;
        }

        var launcher = new LauncherUI();
        tree.Root.AddChild(launcher);
        launcher.Initialize();
        PatchHelper.Log("Standalone launcher displayed");
    }
}
