using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;

namespace STS2Mobile.Patches;

// BaseLib (a separate assembly shipped with the game) uses a static-constructor
// hook in AsyncMethodCall.Create that emits IL incompatible with our mobile
// runtime. We can't patch it at startup because BaseLib loads on demand later,
// so we hook AssemblyLoad and apply the patch the moment it appears.
public static class BaseLibCompatPatches
{
    private static Harmony _harmony;
    private static bool _patched;

    public static void Apply(Harmony harmony)
    {
        _harmony = harmony;
        AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoad;
        PatchHelper.Log("BaseLibCompatPatches: registered AssemblyLoad listener for BaseLib");
    }

    private static void OnAssemblyLoad(object sender, AssemblyLoadEventArgs args)
    {
        if (_patched || args.LoadedAssembly.GetName().Name != "BaseLib")
            return;

        try
        {
            var type = args.LoadedAssembly.GetType("BaseLib.Utils.Patching.AsyncMethodCall");
            if (type == null)
            {
                PatchHelper.Log("BaseLibCompat: AsyncMethodCall type not found in BaseLib assembly");
                return;
            }

            var target = AccessTools.Method(type, "Create");
            if (target == null)
            {
                PatchHelper.Log("BaseLibCompat: AsyncMethodCall.Create method not found");
                return;
            }

            var prefix = AccessTools.Method(
                typeof(BaseLibCompatPatches),
                nameof(AsyncMethodCallCreatePrefix)
            );
            _harmony.Patch(target, new HarmonyMethod(prefix));
            _patched = true;
            PatchHelper.Log(
                "Patched BaseLib.Utils.Patching.AsyncMethodCall.Create (state-machine hooks disabled for mobile compat)"
            );
        }
        catch (Exception ex)
        {
            PatchHelper.Log("BaseLibCompat: failed to patch on load: " + ex.Message);
        }
    }

    // Returning the input unchanged means BaseLib's async-hook IL never runs;
    // game code that relies on it gets a no-op rather than the broken hook.
    public static bool AsyncMethodCallCreatePrefix(
        IEnumerable<CodeInstruction> code,
        ref List<CodeInstruction> __result
    )
    {
        Console.WriteLine(
            "[BaseLibCompat] Skipping AsyncMethodCall.Create (mobile workaround) — async hook will not fire"
        );
        __result = code.ToList();
        return false;
    }
}
