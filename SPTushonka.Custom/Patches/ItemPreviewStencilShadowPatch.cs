using System.Reflection;
using EFT.UI.WeaponModding;
using HarmonyLib;
using SPTushonka.Reflection.Patching;
using UnityEngine;
using UnityEngine.Rendering;

namespace SPTushonka.Custom.Patches;

/// <summary>
///     Gives the item preview camera an empty stencil shadow texture. The TarCoin's shader scales the preview's light by
///     this texture, so the unset one in the menu and the main camera's indoor mask in raid both draw the coin white
/// </summary>
// Recheck on the next client build (5.1). If the TarCoin inspect preview is fully gold in the menu and in raid without this patch, remove it
// See https://github.com/SP-Tushonka/server-csharp/issues/174 for how it's not supposed to look
public class ItemPreviewStencilShadowPatch : ModulePatch
{
    private static Texture2D _noShadow;
    private static CommandBuffer _bindNoShadow;

    protected override MethodBase GetTargetMethod()
    {
        return AccessTools.Method(typeof(WeaponPreview), nameof(WeaponPreview.SetupItemPreview));
    }

    [PatchPostfix]
    public static void PatchPostfix(WeaponPreview __instance)
    {
        var camera = __instance.WeaponPreviewCamera;
        if (camera == null)
        {
            return;
        }

        if (_noShadow == null)
        {
            _noShadow = new Texture2D(1, 1, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
            _noShadow.SetPixel(0, 0, new Color(0f, 0f, 0f, 0f));
            _noShadow.Apply();
            _bindNoShadow = new CommandBuffer();
            _bindNoShadow.SetGlobalTexture("_StencilShadow", new RenderTargetIdentifier(_noShadow));
        }

        // Removing first keeps a single copy on a preview that is set up again
        camera.RemoveCommandBuffer(CameraEvent.BeforeGBuffer, _bindNoShadow);
        camera.AddCommandBuffer(CameraEvent.BeforeGBuffer, _bindNoShadow);
    }
}
