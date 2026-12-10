using System.Reflection;
using EFT;
using HarmonyLib;
using SPTushonka.Custom.Utils;
using SPTushonka.Reflection.Patching;

namespace SPTushonka.Custom.Patches.Bots;

/// <summary>
///     Serves bot difficulty settings from the server instead of the files the game ships. Without it server
///     and mod difficulty changes never reach bots, and roles added by mods have no settings at all
/// </summary>
public class BotDifficultyPatch : ModulePatch
{
    protected override MethodBase GetTargetMethod()
    {
        return AccessTools.Method(typeof(BotInternalSettingsController), nameof(BotInternalSettingsController.LoadDifficultyStringInternal));
    }

    [PatchPrefix]
    public static bool PatchPrefix(ref string __result, BotDifficulty botDifficulty, WildSpawnType role, bool isPve)
    {
        // The server settings are the ones bots should use. Giving no PvE text skips the game's string merge of the two
        if (isPve)
        {
            __result = null;
            return false;
        }

        __result = DifficultyManager.Get(botDifficulty, role);
        if (string.IsNullOrWhiteSpace(__result))
        {
            Logger.LogError($"Unable to get difficulty settings for {role} {botDifficulty}");
            return true;
        }

        return false;
    }
}
