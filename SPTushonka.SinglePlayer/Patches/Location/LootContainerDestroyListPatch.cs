using System.Linq;
using System.Reflection;
using EFT;
using EFT.Interactive;
using HarmonyLib;
using SPTushonka.Reflection.Patching;

namespace SPTushonka.SinglePlayer.Patches.Location;

// A container left out of the raid's loot has its GameObjectsToDestroy hidden. A destroyed or missing
// entry in that list throws a NullReferenceException and the raid never loads, so dead entries are removed first
// Recheck on the next client build (5.1). If its missing object warning no longer shows on any map, remove it
public class LootContainerDestroyListPatch : ModulePatch
{
    protected override MethodBase GetTargetMethod()
    {
        return AccessTools
            .GetDeclaredMethods(typeof(GameWorld))
            .First(method => method.Name == nameof(GameWorld.DestroyBadLootContainers) && method.GetParameters().Length == 2);
    }

    [PatchPrefix]
    public static void Prefix()
    {
        foreach (var container in UnityEngine.Object.FindObjectsOfType<LootableContainer>(true))
        {
            var objects = container.GameObjectsToDestroy;
            if (objects == null)
            {
                continue;
            }

            for (var i = objects.Count - 1; i >= 0; i--)
            {
                if (objects[i] != null)
                {
                    continue;
                }

                Logger.LogWarning($"Loot container {container.Id} lists a missing object to hide at index {i}, removed it");
                objects.RemoveAt(i);
            }
        }
    }
}
