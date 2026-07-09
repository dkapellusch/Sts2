using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.Modding;

namespace STS2Mobile.Patches;

// Redirects the game's mod directory from the per-platform default (next to the
// exe, inaccessible on Android) to /storage/emulated/0/StS2LauncherMM/Mods so
// users can sideload mods without root. Also disables ReadSteamMods since the
// mobile launcher isn't running under the Steam client.
//
// As of the mid-2026 beta, ModManager.Initialize and ReadSteamMods are async.
// Transpiling an async method's stub never sees its real body — the IL we need
// to rewrite lives in the compiler-generated state machine's MoveNext() — so
// the transpiler targets MoveNext when the method is async. Likewise, skipping
// an async Task method from a prefix must supply Task.CompletedTask as the
// result or callers await null and crash.
public static class ModLoaderPatches
{
    private static readonly string ExternalModDir = AppPaths.ExternalModsDir;

    public static void Apply(Harmony harmony)
    {
        try
        {
            var initialize = typeof(ModManager).GetMethod(
                "Initialize",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static
            );
            var initializeBody = GetAsyncBodyOrSelf(initialize);
            if (initializeBody == null)
            {
                PatchHelper.Log("FAILED ModManager.Initialize: method not found");
            }
            else
            {
                harmony.Patch(
                    initializeBody,
                    transpiler: new HarmonyMethod(
                        PatchHelper.Method(typeof(ModLoaderPatches), nameof(InitializeTranspiler))
                    )
                );
                PatchHelper.Log(
                    initializeBody == initialize
                        ? "Patched ModManager.Initialize (direct)"
                        : "Patched ModManager.Initialize (async state machine MoveNext)"
                );
            }
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"FAILED ModManager.Initialize: {ex.Message}");
        }

        try
        {
            var readSteamMods = typeof(ModManager).GetMethod(
                "ReadSteamMods",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static
            );
            if (readSteamMods == null)
            {
                PatchHelper.Log("FAILED ModManager.ReadSteamMods: method not found");
            }
            else
            {
                var prefixName = typeof(Task).IsAssignableFrom(readSteamMods.ReturnType)
                    ? nameof(ReadSteamModsAsyncPrefix)
                    : nameof(ReadSteamModsPrefix);
                harmony.Patch(
                    readSteamMods,
                    prefix: new HarmonyMethod(PatchHelper.Method(typeof(ModLoaderPatches), prefixName))
                );
                PatchHelper.Log($"Patched ModManager.ReadSteamMods ({prefixName})");
            }
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"FAILED ModManager.ReadSteamMods: {ex.Message}");
        }
    }

    // For async methods, returns the state machine's MoveNext (where the real
    // body lives); for sync methods, returns the method itself.
    private static MethodBase GetAsyncBodyOrSelf(MethodInfo method)
    {
        if (method == null)
            return null;

        var stateMachineAttr = method.GetCustomAttribute<AsyncStateMachineAttribute>();
        var moveNext = stateMachineAttr
            ?.StateMachineType
            ?.GetMethod("MoveNext", BindingFlags.NonPublic | BindingFlags.Instance);
        return moveNext ?? (MethodBase)method;
    }

    // ModManager.Initialize builds its mod path via Path.Combine(prefix, "mods").
    // Find `ldstr "mods"` followed by the Path.Combine call, and replace the call
    // with `pop; pop; ldstr <ExternalModDir>`. Replacing the call (rather than
    // removing the argument loads) keeps the rewrite valid no matter how many
    // instructions produced the first argument — in the async MoveNext body the
    // prefix is loaded via `ldarg.0; ldfld`, not a single ldloc/ldstr, so the old
    // remove-3-instructions approach would corrupt the evaluation stack.
    public static IEnumerable<CodeInstruction> InitializeTranspiler(
        IEnumerable<CodeInstruction> instructions
    )
    {
        var combineMethod = typeof(System.IO.Path).GetMethod(
            nameof(System.IO.Path.Combine),
            new[] { typeof(string), typeof(string) }
        );

        var matcher = new CodeMatcher(instructions).MatchStartForward(
            new CodeMatch(OpCodes.Ldstr, "mods"),
            new CodeMatch(instruction => instruction.Calls(combineMethod))
        );

        if (matcher.IsValid)
        {
            matcher.Advance(1); // move onto the Path.Combine call
            matcher.SetAndAdvance(OpCodes.Pop, null); // discard "mods"
            matcher.InsertAndAdvance(
                new CodeInstruction(OpCodes.Pop), // discard the prefix
                new CodeInstruction(OpCodes.Ldstr, ExternalModDir)
            );
            PatchHelper.Log($"[Mods] Redirected ModManager.Initialize to {ExternalModDir}");
        }
        else
        {
            PatchHelper.Log(
                "[Mods] Warning: could not locate Path.Combine(<prefix>, \"mods\") in ModManager.Initialize; external mods will be ignored."
            );
        }

        return matcher.InstructionEnumeration();
    }

    // Suppress Steam workshop mod discovery — we're not running under the Steam client.
    public static bool ReadSteamModsPrefix() => false;

    // Async variant: the skipped original must still produce a completed Task,
    // otherwise ModManager.Initialize awaits null and throws.
    public static bool ReadSteamModsAsyncPrefix(ref Task __result)
    {
        __result = Task.CompletedTask;
        return false;
    }
}
