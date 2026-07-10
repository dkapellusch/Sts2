using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Models;

namespace STS2Mobile.Patches;

// TEMPORARY diagnostics for the scrambled-card-art investigation: logs, once per
// card, the portrait path the game computes plus the pool it resolved to, so a
// device logcat shows exactly where the id->pool->sprite chain goes wrong.
public static class ArtDiagnosticPatches
{
    private static readonly HashSet<string> _logged = new();

    public static void Apply(Harmony harmony)
    {
        try
        {
            var portraitPathGetter = typeof(CardModel)
                .GetProperty("PortraitPath", BindingFlags.Public | BindingFlags.Instance)
                ?.GetGetMethod(true);
            var postfix = typeof(ArtDiagnosticPatches).GetMethod(
                nameof(PortraitPathPostfix),
                BindingFlags.Public | BindingFlags.Static
            );
            if (portraitPathGetter == null || postfix == null)
            {
                PatchHelper.Log("[ArtDiag] CardModel.PortraitPath getter not found; diagnostics disabled.");
                return;
            }
            harmony.Patch(portraitPathGetter, postfix: new HarmonyMethod(postfix));
            PatchHelper.Log("[ArtDiag] Logging CardModel.PortraitPath resolutions.");

            var atlasManagerType = typeof(CardModel).Assembly.GetType("MegaCrit.Sts2.Core.Assets.AtlasManager");
            var getSprite = atlasManagerType?.GetMethod("GetSprite", BindingFlags.Public | BindingFlags.Static);
            var spritePostfix = typeof(ArtDiagnosticPatches).GetMethod(nameof(GetSpritePostfix), BindingFlags.Public | BindingFlags.Static);
            if (getSprite != null && spritePostfix != null)
            {
                harmony.Patch(getSprite, postfix: new HarmonyMethod(spritePostfix));
                PatchHelper.Log("[ArtDiag] Logging AtlasManager.GetSprite regions and dumping card_atlas pages.");
            }
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[ArtDiag] Failed to install: {ex.Message}");
        }
    }

    // Copies a res:// file byte-for-byte as the running game reads it (through
    // Godot's PackedData/FileAccess layer) out to adb-accessible storage.
    private static void DumpRawResource(string resPath, string outName)
    {
        try
        {
            using var fa = Godot.FileAccess.Open(resPath, Godot.FileAccess.ModeFlags.Read);
            if (fa == null)
            {
                PatchHelper.Log($"[ArtDiag] raw dump: cannot open {resPath}");
                return;
            }
            var bytes = fa.GetBuffer((long)fa.GetLength());
            var outDir = "/storage/emulated/0/Android/data/com.game.sts2launcher/files/artdiag";
            System.IO.Directory.CreateDirectory(outDir);
            var dest = System.IO.Path.Combine(outDir, outName);
            System.IO.File.WriteAllBytes(dest, bytes);
            PatchHelper.Log($"[ArtDiag] raw dump: {resPath} ({bytes.Length} bytes) -> {dest}");
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[ArtDiag] raw dump failed for {resPath}: {ex.Message}");
        }
    }

    private static readonly HashSet<string> _dumpedAtlases = new();
    private static readonly HashSet<string> _loggedSprites = new();

    // Logs the region AtlasManager resolved for a sprite and dumps the full page
    // texture as the DEVICE sees it (post format-fallback) to shared storage.
    public static void GetSpritePostfix(string atlasName, string spriteName, Godot.AtlasTexture __result)
    {
        try
        {
            if (atlasName != "card_atlas" || __result == null)
                return;

            lock (_loggedSprites)
            {
                if (_loggedSprites.Count == 0)
                {
                    // First sprite resolution: engine is fully up, safe to touch
                    // Godot file APIs. Capture the raw bytes the game reads.
                    DumpRawResource("res://images/atlases/card_atlas.tpsheet", "card_atlas.tpsheet");
                    DumpRawResource("res://.godot/imported/card_atlas_1.png-bb33bddb901036c1b98672ff24807efe.bptc.ctex", "card_atlas_1.bptc.ctex");
                }
                if (!_loggedSprites.Add(atlasName + "/" + spriteName))
                    return;
            }

            var atlasTex = __result.Atlas;
            var region = __result.Region;
            PatchHelper.Log(
                $"[ArtDiag] GetSprite {atlasName}/{spriteName} region=({region.Position.X},{region.Position.Y},{region.Size.X},{region.Size.Y}) page={(atlasTex?.ResourcePath ?? "<null>")} pageSize=({atlasTex?.GetWidth()},{atlasTex?.GetHeight()})"
            );

            var pagePath = atlasTex?.ResourcePath ?? "";
            lock (_dumpedAtlases)
            {
                if (string.IsNullOrEmpty(pagePath) || !_dumpedAtlases.Add(pagePath))
                    return;
            }

            var image = atlasTex.GetImage();
            if (image == null)
            {
                PatchHelper.Log($"[ArtDiag] page {pagePath}: GetImage() returned null");
                return;
            }
            if (image.IsCompressed())
                image.Decompress();
            var outDir = "/storage/emulated/0/Android/data/com.game.sts2launcher/files/artdiag";
            System.IO.Directory.CreateDirectory(outDir);
            var outPath = System.IO.Path.Combine(outDir, System.IO.Path.GetFileName(pagePath) + ".png");
            image.SavePng(outPath);
            PatchHelper.Log($"[ArtDiag] dumped page {pagePath} ({image.GetWidth()}x{image.GetHeight()}, fmt={image.GetFormat()}) -> {outPath}");
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[ArtDiag] GetSpritePostfix error: {ex.Message}");
        }
    }

    public static void PortraitPathPostfix(CardModel __instance, string __result)
    {
        try
        {
            string key = __instance.Id.ToString();
            lock (_logged)
            {
                if (!_logged.Add(key))
                    return;
            }
            string poolInfo;
            try
            {
                var pool = __instance.Pool;
                poolInfo = pool == null
                    ? "<null pool>"
                    : $"{pool.GetType().Name} title='{pool.Title}' id={pool.Id}";
            }
            catch (Exception ex)
            {
                poolInfo = $"<pool threw: {ex.GetType().Name}: {ex.Message}>";
            }
            PatchHelper.Log($"[ArtDiag] card={key} type={__instance.GetType().Name} pool=[{poolInfo}] portrait={__result}");
        }
        catch
        {
            // Diagnostics must never break the game.
        }
    }
}
