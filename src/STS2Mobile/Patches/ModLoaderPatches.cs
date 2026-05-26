using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;
using MegaCrit.Sts2.Core.Modding;

namespace STS2Mobile.Patches;

// Redirects the game's mod directory from the per-platform default (next to the
// exe, inaccessible on Android) to /storage/emulated/0/StS2LauncherMM/Mods so
// users can sideload mods without root. Also disables ReadSteamMods since the
// mobile launcher isn't running under the Steam client.
public static class ModLoaderPatches
{
    private static readonly string ExternalModDir = AppPaths.ExternalModsDir;

    public static void Apply(Harmony harmony)
    {
        PatchHelper.Patch(
            harmony,
            typeof(ModManager),
            "Initialize",
            transpiler: PatchHelper.Method(typeof(ModLoaderPatches), nameof(InitializeTranspiler))
        );
        PatchHelper.Patch(
            harmony,
            typeof(ModManager),
            "ReadSteamMods",
            prefix: PatchHelper.Method(typeof(ModLoaderPatches), nameof(ReadSteamModsPrefix))
        );
    }

    // ModManager.Initialize builds its mod path via Path.Combine(prefix, "mods").
    // Find the first `ldstr "mods"` in the IL, walk back one instruction to the
    // prefix load, and collapse the three-instruction sequence
    //     ldstr <prefix>; ldstr "mods"; call Path.Combine
    // into a single ldstr pointing at our external dir.
    public static IEnumerable<CodeInstruction> InitializeTranspiler(
        IEnumerable<CodeInstruction> instructions
    )
    {
        var matcher = new CodeMatcher(instructions).MatchStartForward(
            new CodeMatch(OpCodes.Ldstr, "mods")
        );

        if (matcher.IsValid)
        {
            matcher.Advance(-1);
            matcher.RemoveInstructions(3);
            matcher.InsertAndAdvance(new CodeInstruction(OpCodes.Ldstr, ExternalModDir));
            PatchHelper.Log($"[Mods] Redirected ModManager.Initialize to {ExternalModDir}");
        }
        else
        {
            PatchHelper.Log(
                "[Mods] Warning: could not locate \"mods\" ldstr in ModManager.Initialize; external mods will be ignored."
            );
        }

        return matcher.InstructionEnumeration();
    }

    // Suppress Steam workshop mod discovery — we're not running under the Steam client.
    public static bool ReadSteamModsPrefix() => false;
}
