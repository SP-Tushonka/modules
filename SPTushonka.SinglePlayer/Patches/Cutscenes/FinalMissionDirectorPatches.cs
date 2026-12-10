using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Logging;
using CommonAssets.Scripts.Cutscenes;
using Diz.LanguageExtensions;
using EFT;
using EFT.Interactive;
using EFT.InventoryLogic;
using EFT.Quests;
using HarmonyLib;
using JsonType;
using SPTushonka.Reflection.Patching;
using UnityEngine;

namespace SPTushonka.SinglePlayer.Patches.Cutscenes;

/// <summary>
///     Run the Terminal final mission steps the dedicated server owns: take the gear away, start the intro, arm the exit
///     zone when the pier gate opens and evacuate when its clock runs out. The scene wires every other step.
/// </summary>
/// <remarks>
///     Both cutscene controllers initialise themselves from their constructors. A second Init would subscribe every
///     handler twice. Fika disables <see cref="StartPatch"/> and <see cref="TickPatch"/> by name and runs its own director.
/// </remarks>
public static class FinalMissionDirectorPatches
{
    /// <summary>
    ///     Frames to wait before the intro. Solo there is no waiting room to hold the player in
    /// </summary>
    private const int IntroDelayFrames = 120;

    /// <summary>
    ///     Frames to wait for a cabinet before the intro starts without the gear stowed
    /// </summary>
    private const int CabinetTimeoutFrames = 1200;

    /// <summary>
    ///     Seconds the server adds to a fixed-time cutscene before ending it. The offline controller has it at zero
    /// </summary>
    private const float LagCompensation = 2f;

    /// <summary>
    ///     Key to the pier gate, the last door before the boat
    /// </summary>
    private const string PierDoorKey = "6866adbe09b973bf45094339";

    /// <summary>
    ///     Slots kept on the player. The scene lists the same ones, but it is not loaded when the profile is stripped
    /// </summary>
    private static readonly string[] KeptSlots =
    [
        "Dogtag",
        "SecuredContainer",
        "FaceCover",
        "Eyewear",
        "TacticalVest",
        "ArmBand",
        "ArmorVest",
    ];

    private static readonly ManualLogSource Log = BepInEx.Logging.Logger.CreateLogSource("SPTushonka");

    /// <summary>
    ///     Gear taken off the profile before the player spawned, waiting for a cabinet
    /// </summary>
    private static readonly List<Item> _taken = [];

    private static GameWorld _world;
    private static MapTimelinesBank _bank;
    private static FinallExitZone _zone;
    private static string _timerCutsceneId;
    private static List<WorldInteractiveObject> _gates;
    private static int _frames;
    private static bool _gearPlaced;
    private static bool _introStarted;
    private static bool _timerCutsceneSeen;
    private static bool _zoneInitialised;
    private static bool _stateSent;
    private static bool _evacuated;

    /// <summary>
    ///     Takes the gear off the profile before the player is created, as the server does when a player connects.
    ///     Stripping a spawned player has to fight the weapon in their hands and moves through their inventory controller
    /// </summary>
    public class StripPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod()
        {
            return AccessTools.Method(typeof(LocalGame), nameof(LocalGame.Create));
        }

        [PatchPrefix]
        public static void Prefix(Profile profile, LocationSettings.Location location)
        {
            _taken.Clear();
            if (profile == null || location == null || !string.Equals(location.Id, "Terminal", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            try
            {
                StripProfile(profile);
            }
            catch (Exception ex)
            {
                Log.LogError($"final mission: stripping the profile failed: {ex}");
            }
        }
    }

    public class StartPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod()
        {
            return AccessTools.Method(typeof(GameWorld), nameof(GameWorld.OnGameStarted));
        }

        [PatchPostfix]
        public static void Postfix(GameWorld __instance)
        {
            Reset();
            if (!string.Equals(__instance.LocationId, "Terminal", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            try
            {
                Begin(__instance);
            }
            catch (Exception ex)
            {
                Log.LogError($"final mission: start failed: {ex}");
                Reset();
            }
        }
    }

    public class TickPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod()
        {
            return AccessTools.Method(typeof(TarkovApplication), "Update");
        }

        [PatchPostfix]
        public static void Postfix()
        {
            if (_world == null)
            {
                return;
            }

            try
            {
                Tick();
            }
            catch (Exception ex)
            {
                Log.LogError($"final mission: tick failed: {ex}");
            }
        }
    }

    private static void Reset()
    {
        _world = null;
        _bank = null;
        _zone = null;
        _timerCutsceneId = null;
        _gates = null;
        _frames = 0;
        _gearPlaced = false;
        _introStarted = false;
        _timerCutsceneSeen = false;
        _zoneInitialised = false;
        _stateSent = false;
        _evacuated = false;
    }

    private static void Begin(GameWorld world)
    {
        var bank = UnityEngine.Object.FindObjectOfType<MapTimelinesBank>();
        if (bank == null || world.CutscenesServerController == null || world.CutscenesClientController == null)
        {
            return;
        }

        _world = world;
        _bank = bank;
        _zone = UnityEngine.Object.FindObjectOfType<FinallExitZone>();
        var timer = UnityEngine.Object.FindObjectOfType<StartCutsceneByTimer>();
        _timerCutsceneId = timer == null ? null : timer.cutsceneId;
        Log.LogInfo($"final mission: {bank.timelines.Count} timelines, exit zone {(_zone == null ? "missing" : "found")}");
        CheckKeptSlots();
    }

    private static void Tick()
    {
        var server = _world.CutscenesServerController;
        var client = _world.CutscenesClientController;
        if (server == null || client == null || _world.MainPlayer == null)
        {
            Reset();
            return;
        }

        _frames++;
        if (!_introStarted)
        {
            TryStartIntro(server, client);
            return;
        }

        if (_zoneInitialised)
        {
            Evacuation();
            return;
        }

        if (_zone == null)
        {
            return;
        }

        // The exit only matters once the attack cutscene has run
        var inCutscene = server.CheckPlayerInCutscene(_world.MainPlayer, out var current);
        if (!_timerCutsceneSeen)
        {
            _timerCutsceneSeen = inCutscene && current != null && current.currentCutsceneId == _timerCutsceneId;
            return;
        }

        if (!inCutscene)
        {
            ArmWhenGateOpens();
        }
    }

    /// <summary>
    ///     Stow the gear taken before the spawn, then start the intro
    /// </summary>
    /// <param name="server">Server cutscene controller</param>
    /// <param name="client">Client cutscene controller</param>
    private static void TryStartIntro(CutscenesServerController server, CutscenesClientController client)
    {
        // The controllers' own Init runs async after the game starts. Both must have found the bank first.
        if (_frames < IntroDelayFrames || server._timelinesMapBank == null || client._timelinesMapBank == null)
        {
            return;
        }

        if (!_gearPlaced)
        {
            _gearPlaced = PlaceGear(_world.MainPlayer);
            if (!_gearPlaced && _frames < CabinetTimeoutFrames)
            {
                return;
            }

            if (!_gearPlaced)
            {
                _gearPlaced = true;
                Log.LogError($"final mission: no cabinet became free, {_taken.Count} item(s) of the player's gear are lost for this raid");
                _taken.Clear();
            }
        }

        _introStarted = true;
        server._lagTimeCompensation = LagCompensation;
        if (UnityEngine.Object.FindObjectOfType<StartCutsceneByStartRaid>() == null)
        {
            Log.LogInfo("final mission: no start-raid marker, intro skipped");
            return;
        }

        var intro = _bank.timelines[0].cutsceneId;
        var ids = new Il2CppSystem.Collections.Generic.List<int>();
        ids.Add(_world.MainPlayer.PlayerId);
        var process = server.StartCutscene(intro, ids, false, false, 0f);
        Log.LogInfo($"final mission: intro '{intro}' {(process == null ? "refused" : "started")}");
    }

    /// <summary>
    ///     Take the gear off a profile. The client's TryTakeAwayInventory is a stub, so its steps run here
    /// </summary>
    /// <param name="profile">Profile the local player is about to be created from</param>
    private static void StripProfile(Profile profile)
    {
        var candidates = new List<Item>();
        var equipment = profile.Inventory.Equipment;
        foreach (var name in InventoryEquipment.AllSlotNames)
        {
            var slot = equipment.GetSlot(name);
            var item = slot == null ? null : slot.ContainedItem;
            if (item == null)
            {
                continue;
            }

            // A kept rig or secure container stays on the player but is emptied. Plates and inserts sit in its slots and stay
            if (KeptSlots.Contains(name.ToString(), StringComparer.OrdinalIgnoreCase))
            {
                candidates.AddRange(GridContents(item));
            }
            // The game reads the special slots off the pockets item every frame, so pockets are emptied instead
            else if (name == EquipmentSlot.Pockets)
            {
                candidates.AddRange(Contents(item));
            }
            else
            {
                candidates.Add(item);
            }
        }

        foreach (var item in candidates)
        {
            var address = item.CurrentAddress;
            if (address == null || address.RemoveWithoutRestrictions(item).Failed)
            {
                Log.LogWarning($"final mission: could not take '{item.TemplateId}' off the profile");
                continue;
            }

            _taken.Add(item);
        }

        Log.LogInfo($"final mission: took {_taken.Count} item(s) off the profile before spawn, kept {string.Join(", ", KeptSlots)}");
    }

    /// <summary>
    ///     Put the taken gear into a free private container stamped with the player's id. The player's search
    ///     controller never saw the gear arrive, so they have to search the cabinet to find it
    /// </summary>
    /// <param name="player">Player the gear belongs to</param>
    /// <returns>True once the gear is stowed, false while no cabinet has an item owner yet</returns>
    private static bool PlaceGear(Player player)
    {
        var taker = UnityEngine.Object.FindObjectOfType<TakeInventoryFromConnectedPlayer>();
        var container = taker == null ? null : FreeContainer(taker);
        var root = container == null ? null : container.ItemOwner.RootItem.TryCast<CompoundItem>();
        if (root == null || root.Grids == null)
        {
            return false;
        }

        container.Init(player.PlayerId);
        var placed = 0;
        foreach (var item in _taken)
        {
            if (root.Grids.Any(grid => !grid.AddAnywhere(item, EErrorHandlingType.Ignore).Failed))
            {
                placed++;
                continue;
            }

            Log.LogError($"final mission: no room for '{item.TemplateId}' in {container.Id}");
        }

        Log.LogInfo($"final mission: stowed {placed} of {_taken.Count} item(s) in {container.Id}");
        _taken.Clear();
        return true;
    }

    /// <summary>
    ///     Pick a free private container. The game's own pick can return one whose item owner is not loaded yet
    /// </summary>
    /// <param name="taker">Scene's take away component</param>
    /// <returns>Free container with an item owner, or null when there is none</returns>
    private static PrivateLootableContainer FreeContainer(TakeInventoryFromConnectedPlayer taker)
    {
        var chosen = taker.GetRandomFreeContainer();
        if (chosen != null && chosen.ItemOwner != null)
        {
            return chosen;
        }

        foreach (var container in taker.containers)
        {
            if (container != null && container.playerId == 0 && container.ItemOwner != null)
            {
                return container;
            }
        }

        return null;
    }

    private static List<Item> GridContents(Item container)
    {
        var contents = new List<Item>();
        var compound = container.TryCast<CompoundItem>();
        if (compound == null || compound.Grids == null)
        {
            return contents;
        }

        foreach (var grid in compound.Grids)
        {
            foreach (var item in grid.Items)
            {
                contents.Add(item);
            }
        }

        return contents;
    }

    private static List<Item> Contents(Item container)
    {
        var contents = GridContents(container);
        var compound = container.TryCast<CompoundItem>();
        if (compound == null)
        {
            return contents;
        }

        if (compound.Slots != null)
        {
            foreach (var slot in compound.Slots)
            {
                if (slot.ContainedItem != null)
                {
                    contents.Add(slot.ContainedItem);
                }
            }
        }

        return contents;
    }

    // The profile is stripped before the scene loads, so a client update that changes the scene's list would go unnoticed
    private static void CheckKeptSlots()
    {
        var taker = UnityEngine.Object.FindObjectOfType<TakeInventoryFromConnectedPlayer>();
        if (taker == null || taker._slotsToIgnoreFirstPart == null)
        {
            return;
        }

        var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var slot in taker._slotsToIgnoreFirstPart)
        {
            listed.Add(slot);
        }

        if (!listed.SetEquals(KeptSlots))
        {
            Log.LogError($"final mission: the scene keeps {string.Join(", ", listed)} but the profile was stripped keeping {string.Join(", ", KeptSlots)}");
        }
    }

    /// <summary>
    ///     Arm the exit zone once the pier gate is open, which starts the evacuation clock. The gate is found by the key
    ///     it takes. Without one the zone arms on entry instead
    /// </summary>
    private static void ArmWhenGateOpens()
    {
        if (_frames % 60 != 0)
        {
            return;
        }

        _gates ??= FindGates();
        var open = _gates.Any(gate => gate.DoorState == EDoorState.Open);
        if (!open && !(_gates.Count == 0 && InZone(_world.MainPlayer.Position)))
        {
            return;
        }

        _zoneInitialised = true;
        _zone.InitZoneServer();
        var requirements = _zone.questItemsRequirements;
        for (var i = 0; requirements != null && i < requirements.Count; i++)
        {
            Log.LogInfo(
                $"final mission: quest '{requirements[i].questId}' needs '{requirements[i].itemId}', on it {OnQuest(_world.MainPlayer, requirements[i].questId)}"
            );
        }

        Log.LogInfo($"final mission: exit zone armed, seats={_zone._playersToEvacuate} timer={_zone.evacuateTimer}");
    }

    private static List<WorldInteractiveObject> FindGates()
    {
        var gates = new List<WorldInteractiveObject>();
        foreach (var door in UnityEngine.Object.FindObjectsOfType<WorldInteractiveObject>(true))
        {
            if (door.KeyId == PierDoorKey)
            {
                gates.Add(door);
                Log.LogInfo($"final mission: pier gate '{door.Id}' object '{door.name}' state={door.DoorState}");
            }
        }

        if (gates.Count == 0)
        {
            Log.LogError("final mission: no door takes the pier key, arming on zone entry instead");
        }

        return gates;
    }

    private static bool InZone(Vector3 position)
    {
        foreach (var collider in _zone.GetComponentsInChildren<Collider>(true))
        {
            if (collider.bounds.Contains(position))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     Check the player carries the items their ending needs. Each requirement belongs to one ending's finisher task,
    ///     and only the task the player is on asks for its item
    /// </summary>
    /// <param name="player">Player to check</param>
    /// <returns>True when every required item is carried</returns>
    private static bool HasRequiredItems(Player player)
    {
        var requirements = _zone.questItemsRequirements;
        for (var i = 0; requirements != null && i < requirements.Count; i++)
        {
            if (OnQuest(player, requirements[i].questId) && !HasItem(player, requirements[i].itemId))
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasItem(Player player, string templateId)
    {
        var items = player.Profile.Inventory.GetAllItemByTemplate(templateId);
        return items != null && items.Any();
    }

    private static bool OnQuest(Player player, string questId)
    {
        foreach (var quest in player.Profile.QuestsData)
        {
            if (quest.Id == questId)
            {
                return quest.Status == EQuestStatus.Started || quest.Status == EQuestStatus.AvailableForFinish;
            }
        }

        return false;
    }

    /// <summary>
    ///     Act on the zone's clock. When it runs out the server starts the ending cutscene for a player in the zone and
    ///     ends the raid for everyone else. The cutscene's own exit action ends the watching player's raid, so the
    ///     server's finaliser, which stops the raid twenty seconds in, is not used
    /// </summary>
    private static void Evacuation()
    {
        if (_frames % 60 != 0)
        {
            return;
        }

        var player = _world.MainPlayer;
        var inZone = InZone(player.Position);
        var hasItems = HasRequiredItems(player);

        // The zone's enter and exit callbacks are server only. The exit timer panel stays up until it gets notInZone
        if (inZone != _stateSent)
        {
            _stateSent = inZone;
            var status = !inZone ? EFinalExitStatus.notInZone : hasItems ? EFinalExitStatus.available : EFinalExitStatus.noItem;
            new ChangeFinalExitStateEvent { playerId = player.PlayerId, exitStatus = status }.Invoke();
        }

        if (_evacuated || !_zone._evacuateInitialized)
        {
            return;
        }

        _evacuated = true;
        if (!inZone || !hasItems)
        {
            Log.LogInfo($"final mission: {(inZone ? "no quest item" : "player outside the zone")}, bad end");
            _zone.ImmediateBadEndForPlayer(player);
            return;
        }

        // No ending task in progress means no ending cutscene, and an empty one would leave the player standing in the raid
        var cutscene = _zone.GetVariantCutsceneId(player);
        if (string.IsNullOrEmpty(cutscene))
        {
            Log.LogInfo("final mission: the player is on no ending task, bad end");
            _zone.ImmediateBadEndForPlayer(player);
            return;
        }

        Log.LogInfo($"final mission: evacuating with '{cutscene}'");
        // The escape counts once the ending starts, so nothing during the boat scene may kill the player
        player.ActiveHealthController?.SetDamageCoeff(0f);
        _zone.ActivateCutsceneForPlayer(player, cutscene);
    }
}
