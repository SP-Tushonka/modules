using System.Reflection;
using EFT.Settings.Graphics;
using HarmonyLib;
using SPTushonka.Reflection.Patching;
using UnityEngine;

namespace SPTushonka.Custom.Patches;

/// <summary>
///     Keeps the game window from being sized or saved at 1x1. BSG's display helper throws for a maximized window and
///     falls back to the window's current size, which reads as 1x1 while the window is still being set up.
/// </summary>
public static class MinimumDisplayResolutionPatches
{
    // BSG's own resolution list drops anything smaller in landscape
    private const int MinimumWidth = 800;
    private const int MinimumHeight = 600;

    private static bool TooSmall(int width, int height)
    {
        return width < MinimumWidth || height < MinimumHeight;
    }

    // The display also reports a tiny size in batch mode, and the size is then left as it was
    private static bool TryDisplaySize(out int width, out int height)
    {
        var display = EFTDisplayHelper.GetDisplay();
        width = display.systemWidth;
        height = display.systemHeight;
        return !TooSmall(width, height);
    }

    public class SuitableResolutionPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod()
        {
            return AccessTools.Method(typeof(EFTDisplayHelper), nameof(EFTDisplayHelper.SuitableResolution));
        }

        [PatchPostfix]
        public static void PatchPostfix(ref EftResolution __result)
        {
            if (TooSmall(__result.Width, __result.Height) && TryDisplaySize(out var width, out var height))
            {
                __result.Width = width;
                __result.Height = height;
            }
        }
    }

    public class SetResolutionPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod()
        {
            return AccessTools.Method(typeof(EFTDisplayHelper), nameof(EFTDisplayHelper.SetResolution),
                [typeof(int), typeof(int), typeof(FullScreenMode)]);
        }

        [PatchPrefix]
        public static void PatchPrefix(ref int width, ref int height)
        {
            if (TooSmall(width, height) && TryDisplaySize(out var displayWidth, out var displayHeight))
            {
                width = displayWidth;
                height = displayHeight;
            }
        }
    }
}
