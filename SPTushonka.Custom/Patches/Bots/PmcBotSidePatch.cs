using System.Reflection;
using EFT;
using HarmonyLib;
using SPTushonka.Reflection.Patching;

namespace SPTushonka.Custom.Patches.Bots;

/// <summary>
///     Gives PMC bots their Bear or Usec side once their profile is chosen. The server sends them as Savage, so
///     without it their scabbard knives can be looted and every side check treats them as scavs
/// </summary>
public class PmcBotSidePatch : ModulePatch
{
    protected override MethodBase GetTargetMethod()
    {
        return AccessTools.Method(typeof(BotCreationData), nameof(BotCreationData.ChooseProfile));
    }

    [PatchPostfix]
    public static void PatchPostfix(Profile __result)
    {
        if (__result == null)
        {
            return;
        }

        var role = __result.Info.Settings.Role;
        if (role == WildSpawnType.pmcBEAR)
        {
            __result.Info.Side = EPlayerSide.Bear;
        }
        else if (role == WildSpawnType.pmcUSEC)
        {
            __result.Info.Side = EPlayerSide.Usec;
        }
    }
}
