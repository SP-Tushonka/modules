using System;
using System.Reflection;
using CommonAssets.Scripts.Cutscenes;
using CommonAssets.Scripts.Game.Terminal;
using Comfort.Common;
using EFT;
using EFT.GlobalEvents;
using HarmonyLib;
using SPTushonka.Reflection.Patching;

namespace SPTushonka.SinglePlayer.Patches.Cutscenes;

/// <summary>
///     Breaks the Terminal cabinets when the base attack cutscene ends, like the dedicated server. The client build
///     breaks them while the scene loads, before its cabinet handlers listen and before any player counts towards the
///     group size
/// </summary>
public class ElectricalCabinetSelectorPatch : ModulePatch
{
    protected override MethodBase GetTargetMethod()
    {
        return AccessTools.Method(typeof(ElectricalCabinetSelector), nameof(ElectricalCabinetSelector.Start));
    }

    // Fika's own prefix runs first and handles both its host and its clients
    [PatchPrefix]
    public static bool Prefix(ElectricalCabinetSelector __instance, bool __runOriginal)
    {
        return __runOriginal && !WaitForIntro(__instance);
    }

    /// <summary>
    ///     Set the cabinets up once the base attack cutscene ends
    /// </summary>
    /// <param name="selector">Scene's cabinet selector</param>
    /// <returns>True when the selector now waits for the cutscene</returns>
    public static bool WaitForIntro(ElectricalCabinetSelector selector)
    {
        var world = Singleton<GameWorld>.Instance;
        var events = GlobalEventsController.Instance;
        if ((world != null && world.TryCast<ClientNetworkGameWorld>() != null) || events == null)
        {
            return false;
        }

        selector._unsubscribeAction = events.SubscribeOnEvent<CutSceneEndEvent>(new Action<CutSceneEndEvent>(selector.WaitForGameStart));
        return true;
    }
}
