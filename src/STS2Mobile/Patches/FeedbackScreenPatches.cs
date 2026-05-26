using System;
using System.Linq;
using System.Reflection;
using Godot;
using HarmonyLib;

namespace STS2Mobile.Patches;

// Suppresses the in-game Early Access feedback screen, which (as of game build
// 0.105.1) renders as a fullscreen modal on top of the main menu — covering it
// and leaving the user staring at the feedback form over a black backdrop.
//
// There's no single stable type name to hook, so we discover every screen-like
// node under the FeedbackScreen namespace and skip its _Ready (returning false
// from the prefix), then hide and disable the node so nothing draws or ticks.
public static class FeedbackScreenPatches
{
    private const string TargetNamespace = "MegaCrit.Sts2.Core.Nodes.Screens.FeedbackScreen";

    public static void Apply(Harmony harmony)
    {
        var sts2Asm = typeof(MegaCrit.Sts2.Core.Nodes.NGame).Assembly;

        Type[] allTypes;
        try
        {
            allTypes = sts2Asm.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            allTypes = ex.Types.Where(t => t != null).ToArray();
        }

        var targets = allTypes
            .Where(t =>
                t != null
                && t.Namespace == TargetNamespace
                && typeof(Node).IsAssignableFrom(t)
                && (t.Name.Contains("Screen") || t.Name.Contains("Popup"))
                && !t.Name.Contains("Dropdown")
                && !t.Name.Contains("Category")
                && !t.Name.Contains("Emoji")
            )
            .ToArray();

        if (targets.Length == 0)
        {
            PatchHelper.Log(
                $"[FeedbackScreen] No screen-like types found in {TargetNamespace}; skipping suppression."
            );
            return;
        }

        foreach (var targetType in targets)
        {
            PatchHelper.Patch(
                harmony,
                targetType,
                "_Ready",
                prefix: PatchHelper.Method(typeof(FeedbackScreenPatches), nameof(ReadyPrefix))
            );
        }
    }

    // Returning false skips the original _Ready so the feedback screen never
    // initializes; we also hide it and disable processing as a belt-and-braces
    // measure in case it was already added to the tree.
    public static bool ReadyPrefix(object __instance)
    {
        try
        {
            if (__instance is CanvasItem canvasItem)
                canvasItem.Visible = false;

            if (__instance is Node node)
            {
                node.ProcessMode = Node.ProcessModeEnum.Disabled;
                PatchHelper.Log($"[FeedbackScreen] Hid {node.GetType().FullName} and skipped _Ready");
            }
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[FeedbackScreen] ReadyPrefix failed: {ex.Message}");
        }

        return false;
    }
}
