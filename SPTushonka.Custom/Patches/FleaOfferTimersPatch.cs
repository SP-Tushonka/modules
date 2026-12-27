using System.Reflection;
using EFT;
using EFT.UI.Ragfair;
using HarmonyLib;
using Il2CppSystem.Collections.Generic;
using SPTushonka.Reflection.Patching;

namespace SPTushonka.Custom.Patches;

/// <summary>
///     Keeps the timers of a player's other flea offers running after they list a new one. The original only starts the
///     timer of the new offer, so removed and expired offers keep using a slot
/// </summary>
// Recheck on the next client build (5.1). If a removed offer frees its slot after listing another one within a minute without this patch, remove it
public class FleaOfferTimersPatch : ModulePatch
{
    protected override MethodBase GetTargetMethod()
    {
        // RagFair.UpdateMyOffers is inlined into this method, so patching it has no effect
        return AccessTools.Method(typeof(ProfileUpdatesHandler), "EFT.IProfileUpdatesHandler.UpdateProfile");
    }

    [PatchPostfix]
    public static void PatchPostfix(ProfileUpdatesHandler __instance, ProfileChanges changes)
    {
        var ragFair = __instance._ragFair;
        if (ragFair == null || changes.RagFairOffers == null || changes.RagFairOffers.Length == 0)
        {
            return;
        }

        // Offers that already expired leave MyOffers during this call, so it needs its own copy to loop over
        ragFair.SetTimersForMyOffers(new List<Offer>(ragFair.MyOffers));
    }
}
