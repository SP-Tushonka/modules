using System.Reflection;
using EFT;
using EFT.SynchronizableObjects;
using HarmonyLib;
using SPTushonka.Reflection.Patching;

namespace SPTushonka.SinglePlayer.Patches.Location;

/// <summary>
///     Creates the tripwire manager for a local raid. On live the raid's server creates it and the client never does,
///     so a local raid had none and no tripwire could be planted properly or set off
/// </summary>
/// <remarks>
///     <see cref="GameWorld" /> plants, trips and disarms a tripwire through the <see cref="TripwireManager" /> of its
///     <see cref="SynchronizableObjectLogicProcessor" />. Neither world factory in the client creates one. Without it
///     planting throws after the wire is set up, so the wire stands there unregistered, and walking into it throws a
///     NullReferenceException instead of setting the grenade off.
///     <br />
///     This is world code and not map data, so it applies on every map. It broke Wedge's gas grenade traps on
///     Icebreaker and the dark Lab, Partisan's mines on Customs, Woods, Shoreline and Lighthouse, the Tagilla of the
///     Labyrinth and every tripwire a player plants.
///     <br />
///     Fika's host and client worlds override the factory and create their own manager. Their overrides never call the
///     method patched here, so this does nothing in a Fika raid.
/// </remarks>
// Recheck on the next client build (5.1). If tripwire mines and Wedge's traps work in local raids without this patch, remove it
public class TripwireManagerPatch : ModulePatch
{
    protected override MethodBase GetTargetMethod()
    {
        return AccessTools.Method(typeof(ClientGameWorld), nameof(ClientGameWorld.SyncObjectProcessorFactory));
    }

    [PatchPostfix]
    public static void Postfix(ClientGameWorld __instance, SynchronizableObjectLogicProcessor __result)
    {
        // A world that already brought its own manager keeps it
        if (__result != null && __result.TripwireManager == null)
        {
            __result.TripwireManager = new TripwireManager(__instance);
        }
    }
}
