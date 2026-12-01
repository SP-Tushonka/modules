using System.Reflection;
using HarmonyLib;
using SPTushonka.Reflection.Patching;
using UnityEngine;

namespace SPTushonka.Custom.Patches;

/// <summary>
///     Limits the configuration manager's tooltip to the repaint event. It draws the tooltip text on every GUI event,
///     and a draw outside a repaint shows up as a second copy of the text, upside down and away from the window
/// </summary>
[IgnoreAutoPatch]
public class ConfigurationManagerTooltipPatch : ModulePatch
{
    public const string PluginGuid = "com.bepis.bepinex.configurationmanager";

    protected override MethodBase GetTargetMethod()
    {
        return AccessTools.Method(AccessTools.TypeByName("ConfigurationManager.ConfigurationManager"), "DrawTooltip");
    }

    [PatchPrefix]
    public static bool PatchPrefix()
    {
        return Event.current.type == EventType.Repaint;
    }

    [PatchPostfix]
    public static void PatchPostfix()
    {
        GUIStyle.SetMouseTooltip(string.Empty, default);
    }
}
