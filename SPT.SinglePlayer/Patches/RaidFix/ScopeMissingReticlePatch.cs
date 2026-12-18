using System.Reflection;
using EFT.CameraControl;
using HarmonyLib;
using SPT.Reflection.Patching;

namespace SPT.SinglePlayer.Patches.RaidFix;

public class ScopeMissingReticlePatch : ModulePatch
{
    protected override MethodBase GetTargetMethod()
    {
        return AccessTools.Method(typeof(OpticRetrice), nameof(OpticRetrice.UpdateTransform));
    }

    [PatchPrefix]
    public static bool PatchPrefix(OpticSight opticSight)
    {
        return opticSight != null && opticSight.ScopeData != null && opticSight.ScopeData.Reticle != null;
    }
}
