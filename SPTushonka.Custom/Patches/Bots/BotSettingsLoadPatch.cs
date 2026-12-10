using System.Reflection;
using HarmonyLib;
using SPTushonka.Common.Http;
using SPTushonka.Custom.Utils;
using SPTushonka.Reflection.Patching;

namespace SPTushonka.Custom.Patches.Bots;

/// <summary>
///     Fetches the server's difficulty settings before the game loads them, then swaps in the server's core
///     settings. The game inlines LoadCoreByString into this method, so a patch on it never runs
/// </summary>
public class BotSettingsLoadPatch : ModulePatch
{
    protected override MethodBase GetTargetMethod()
    {
        return AccessTools.Method(typeof(BotInternalSettingsController), nameof(BotInternalSettingsController.LoadInternal));
    }

    [PatchPrefix]
    public static void PatchPrefix()
    {
        DifficultyManager.Update();
    }

    [PatchPostfix]
    public static void PatchPostfix()
    {
        var json = RequestHandler.GetJson("/singleplayer/settings/bot/difficulty/core/core");
        if (!string.IsNullOrWhiteSpace(json))
        {
            BotInternalSettingsController.Core = BotGlobalsCoreSettings.Create(json);
        }
    }
}
