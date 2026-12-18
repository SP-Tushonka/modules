using System.Reflection;
using HarmonyLib;
using SPT.Reflection.Patching;

namespace SPT.SinglePlayer.Patches.RaidFix;

public class DebugBotDataFileCheckPatch : ModulePatch
{
    protected override MethodBase GetTargetMethod()
    {
        return AccessTools.Method(typeof(DebugBotData), nameof(DebugBotData.Load));
    }

    [PatchPrefix]
    public static bool PatchPrefix()
    {
        return false;
    }
}
