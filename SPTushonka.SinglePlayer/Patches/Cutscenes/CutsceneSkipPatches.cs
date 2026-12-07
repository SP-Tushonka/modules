using System.Reflection;
using Comfort.Common;
using CommonAssets.Scripts.Cutscenes;
using EFT;
using HarmonyLib;
using SPTushonka.Reflection.Patching;

namespace SPTushonka.SinglePlayer.Patches.Cutscenes;

// The client marks itself offline when the game is a LocalGame, which every solo raid is. Offline it never shows the
// skip prompt and drops the skip request, because the vote it would send has no server to count it.
public static class CutsceneSkipPatches
{
    public class CanShowPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod()
        {
            return AccessTools.Method(typeof(CutscenesClientController), nameof(CutscenesClientController.CanShowCutsceneSkipUI));
        }

        [PatchPrefix]
        public static void Prefix(CutscenesClientController __instance, out bool __state)
        {
            __state = __instance._offlineMode;
            __instance._offlineMode = false;
        }

        [PatchPostfix]
        public static void Postfix(CutscenesClientController __instance, bool __state)
        {
            __instance._offlineMode = __state;
        }
    }

    public class SendIntentionPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod()
        {
            return AccessTools.Method(typeof(CutscenesClientController), nameof(CutscenesClientController.SendSkipIntention));
        }

        [PatchPrefix]
        public static void Prefix(CutscenesClientController __instance, out bool __state)
        {
            __state = __instance._offlineMode;
            __instance._offlineMode = false;
        }

        // A solo player is the whole vote, so a sent intention skips straight away
        [PatchPostfix]
        public static void Postfix(CutscenesClientController __instance, bool wantsToSkip, bool __state)
        {
            __instance._offlineMode = __state;
            if (!__state || !wantsToSkip || !__instance._skipIntentionSent)
            {
                return;
            }

            var world = Singleton<GameWorld>.Instance;
            var server = world == null ? null : world.CutscenesServerController;
            if (server == null || world.MainPlayer == null)
            {
                return;
            }

            server.SkipCutscene(world.MainPlayer.PlayerId);
            Logger.LogInfo($"cutscene skip: process {__instance._cutsceneProcessId} skipped");
        }
    }
}
