using System.Reflection;
using EFT;
using HarmonyLib;
using SPTushonka.Reflection.Patching;
using SPTushonka.Reflection.Utils;

namespace SPTushonka.SinglePlayer.Patches.Progression;

/// <summary>
///     Keeps the profile's skill manager working after the hideout. The hideout player shares it with the next raid
///     player, and terminating it when the hideout closes detaches every skill, so nothing gains progress in raid
/// </summary>
// Recheck on the next client build (5.1). If skills still gain progress in raid after a hideout visit without this patch, remove it
public class ProfileSkillsTerminatePatch : ModulePatch
{
    protected override MethodBase GetTargetMethod()
    {
        return AccessTools.Method(typeof(SkillManager), nameof(SkillManager.Terminate));
    }

    [PatchPrefix]
    public static bool PatchPrefix(SkillManager __instance)
    {
        var skills = PatchConstants.BackEndSession?.Profile?.Skills;
        return skills == null || skills.Pointer != __instance.Pointer;
    }
}
