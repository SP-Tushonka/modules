using System.Reflection;
using EFT.Hideout;
using HarmonyLib;
using SPTushonka.Reflection.Patching;

namespace SPTushonka.Custom.Patches;

/// <summary>
///     Stops a destroyed hideout bonus panel from breaking the next menu load. A panel closed while it is still loading
///     stays subscribed to bonus changes
/// </summary>
// Recheck on the next client build (5.1). If the menu still loads after closing a loading hideout area window without this patch, remove it
public class DestroyedBonusesPanelPatch : ModulePatch
{
    protected override MethodBase GetTargetMethod()
    {
        return AccessTools.Method(typeof(BonusesPanel), nameof(BonusesPanel.OnBonusChanged));
    }

    [PatchPrefix]
    public static bool PatchPrefix(BonusesPanel __instance)
    {
        return __instance != null;
    }
}
