using HarmonyLib;

namespace STS2Mobile.Patches;

// Sideloads mods from an external Android directory so users can add mods to
// /storage/emulated/0/StS2Launcher/Mods/ without root.
//
// DISABLED: the game's ModManager pipeline was refactored and the previous
// implementation no longer applies. Specifically:
//   - ModManager.Initialize now takes (IModManagerFileIo, ModSettings)
//   - ModManager._loadedMods and Mod.wasLoaded were removed (mods now carry a
//     ModLoadState; loaded mods come from ModManager.GetLoadedMods())
//   - LoadModsInDirRecursive(DirAccess, ModSource) was replaced by
//     ReadModsInDirRecursive(string, ModSource, List<Mod>) + TryLoadMod(Mod)
// Re-port the sideload flow against the new API (read manifests, dependency-sort,
// then load) before re-enabling. The rest of the launcher is unaffected.
public static class ModLoaderPatches
{
    public static void Apply(Harmony harmony)
    {
        PatchHelper.Log(
            "[Mods] External mod sideloading disabled (pending update for current game modding API)"
        );
    }
}
