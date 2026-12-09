using System.Reflection;
using Comfort.Common;
using EFT;
using EFT.Hideout.ShootingRange;
using HarmonyLib;
using SPT.Reflection.Patching;
using UnityEngine;

namespace SPT.Custom.Patches;

/// <summary>
///     Keeps the shooting range rail target sounds out of the audio culler. After a trip out of the hideout and back, the
///     culler would replay their squeak whenever the range turns it off
/// </summary>
public class FixShootingRangeLoopRestartPatch : ModulePatch
{
    protected override MethodBase GetTargetMethod()
    {
        return AccessTools.Method(typeof(AudioSourceCulling), nameof(AudioSourceCulling.Register));
    }

    [PatchPrefix]
    public static bool PatchPrefix(AudioSource audioSource)
    {
        if (Singleton<GameWorld>.Instance is not HideoutGameWorld || audioSource == null)
        {
            return true;
        }

        return audioSource.GetComponentInParent<RailTarget>() == null;
    }
}
