using System;
using System.Collections.Generic;
using System.Reflection;
using EFT;
using EFT.Quests;
using HarmonyLib;
using SPTushonka.Reflection.Patching;
using QuestStatusList = Il2CppSystem.Collections.Generic.List<EFT.Quests.QuestStatusData>;

namespace SPTushonka.SinglePlayer.Patches.Progression;

// Fence's repeatables belong to the PMC profile, but can be absent from the PMC raid's quest book.
public class PmcOfflineQuestStatusPatch : ModulePatch
{
    protected override MethodBase GetTargetMethod()
    {
        return AccessTools.Method(
            typeof(QuestControllerClientLocalGame),
            nameof(QuestControllerClientLocalGame.ManageQuestStatusesForPveOfflineGameEnd)
        );
    }

    private sealed class DeferredQuests(QuestStatusList quests)
    {
        public readonly QuestStatusList Quests = quests;
        public readonly List<(int Index, QuestStatusData Status)> Removed = [];
    }

    [PatchPrefix]
    private static void Prefix(QuestControllerClientLocalGame __instance, out DeferredQuests __state)
    {
        __state = null;
        var profile = __instance.Profile;
        if (profile?.Side is not (EPlayerSide.Usec or EPlayerSide.Bear))
        {
            return;
        }

        var statuses = profile.QuestsData;
        var book = __instance.Quests;
        if (statuses == null || book == null)
        {
            return;
        }

        for (var i = statuses.Count - 1; i >= 0; i--)
        {
            var status = statuses[i];
            var template = status?.Template;
            if (template?.PlayerGroup != EPlayerGroup.Scav ||
                template.TryCast<RepeatableQuestTemplate>() == null || book.GetConditional(template.Id) != null)
            {
                continue;
            }

            __state ??= new DeferredQuests(statuses);
            __state.Removed.Add((i, status));
            statuses.RemoveAt(i);
        }
    }

    [PatchFinalizer]
    private static void Finalizer(DeferredQuests __state)
    {
        if (__state == null)
        {
            return;
        }

        // Reinsert in original order while retaining the game's edits to the other status objects and the list.
        for (var i = __state.Removed.Count - 1; i >= 0; i--)
        {
            var (index, status) = __state.Removed[i];
            __state.Quests.Insert(Math.Min(index, __state.Quests.Count), status);
        }
    }
}
