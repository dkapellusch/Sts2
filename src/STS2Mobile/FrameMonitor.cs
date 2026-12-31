using System;
using System.Diagnostics;
using System.Runtime;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;

namespace STS2Mobile;

// Writes slow frames to the session log, with how much of each went into
// compiling code, plus one summary line per room.
public static class FrameMonitor
{
    private static readonly FrameStats Stats = new();
    private static long _lastFrame;
    private static TimeSpan _lastCompileTime;
    private static int _lastCollections;
    private static string _room = "Menu";
    private static bool _started;

    public static void Apply(Harmony harmony) =>
        PatchHelper.Patch(
            harmony,
            typeof(NGame).Assembly.GetType("MegaCrit.Sts2.Core.Nodes.Screens.MainMenu.NMainMenu"),
            "_Ready",
            postfix: PatchHelper.Method(typeof(FrameMonitor), nameof(MainMenuReadyPostfix))
        );

    public static void MainMenuReadyPostfix()
    {
        if (_started || Engine.GetMainLoop() is not SceneTree tree)
            return;
        _started = true;
        tree.ProcessFrame += () => OnFrame(tree);
    }

    private static void OnFrame(SceneTree tree)
    {
        var now = Stopwatch.GetTimestamp();
        // Mono only counts for the whole process. Without the warm-up's share this
        // is what the game had to wait for.
        var compileTime = JitInfo.GetCompilationTime() - Patches.CodeWarmup.CompileTime;
        var collections = GC.CollectionCount(0);
        // The gap while the app was in the background is not a slow frame.
        if (_lastFrame != 0 && !tree.Paused)
        {
            var frameMs = Stopwatch.GetElapsedTime(_lastFrame, now).TotalMilliseconds;
            var compileMs = Math.Max(0, (compileTime - _lastCompileTime).TotalMilliseconds);
            Stats.Add(frameMs, compileMs);
            if (frameMs >= FrameStats.SlowMs)
                PatchHelper.Log(
                    $"[Perf] {frameMs:F0} ms frame in {_room}: compiling {compileMs:F0} ms, collections {collections - _lastCollections}"
                );
        }
        _lastFrame = tree.Paused ? 0 : now;
        _lastCompileTime = compileTime;
        _lastCollections = collections;

        var room = RunManager.Instance?.DebugOnlyGetState()?.CurrentRoom?.RoomType.ToString() ?? "Menu";
        if (room == _room)
            return;
        PatchHelper.Log($"[Perf] {_room}: {Stats}");
        Stats.Reset();
        _room = room;
    }
}
