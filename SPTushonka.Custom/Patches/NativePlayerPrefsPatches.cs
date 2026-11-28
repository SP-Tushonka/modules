using System;
using System.Collections.Generic;
using System.IO;
using BepInEx.Logging;
using HarmonyLib;
using Il2CppInterop.Common;
using PlayerPrefs = UnityEngine.PlayerPrefs;

namespace SPTushonka.Custom.Patches;

internal sealed class NativePlayerPrefsPatches
{
    private const string HarmonyId = "com.sptushonka.custom.playerprefs";
    private static readonly object EnableLock = new();
    private static readonly ManualLogSource Log = Logger.CreateLogSource("SPTushonka Registry");
    private static LocalPlayerPrefsStore _store;

    // The 48982 outer methods use managed strings. Their injected counterparts
    // use ManagedSpanWrapper and are not valid targets for these prefixes.
    private static readonly (string Name, Type[] Parameters, string Prefix)[] Targets =
    [
        (nameof(PlayerPrefs.SetInt), [typeof(string), typeof(int)], nameof(SetInt)),
        (nameof(PlayerPrefs.SetFloat), [typeof(string), typeof(float)], nameof(SetFloat)),
        (nameof(PlayerPrefs.SetString), [typeof(string), typeof(string)], nameof(SetString)),
        (nameof(PlayerPrefs.TrySetInt), [typeof(string), typeof(int)], nameof(TrySetInt)),
        (nameof(PlayerPrefs.TrySetFloat), [typeof(string), typeof(float)], nameof(TrySetFloat)),
        (nameof(PlayerPrefs.TrySetSetString), [typeof(string), typeof(string)], nameof(TrySetString)),
        (nameof(PlayerPrefs.GetInt), [typeof(string), typeof(int)], nameof(GetInt)),
        (nameof(PlayerPrefs.GetFloat), [typeof(string), typeof(float)], nameof(GetFloat)),
        (nameof(PlayerPrefs.GetString), [typeof(string), typeof(string)], nameof(GetString)),
        (nameof(PlayerPrefs.GetString), [typeof(string)], nameof(GetStringDefault)),
        (nameof(PlayerPrefs.HasKey), [typeof(string)], nameof(HasKey)),
        (nameof(PlayerPrefs.DeleteKey), [typeof(string)], nameof(DeleteKey)),
        (nameof(PlayerPrefs.DeleteAll), [], nameof(DeleteAll)),
        (nameof(PlayerPrefs.Save), [], nameof(Save)),
    ];

    public static void Enable()
    {
        lock (EnableLock)
        {
            if (_store != null)
            {
                return;
            }

            var patches = new List<(System.Reflection.MethodInfo Original, HarmonyMethod Prefix)>();
            foreach (var entry in Targets)
            {
                var original = AccessTools.DeclaredMethod(typeof(PlayerPrefs), entry.Name, entry.Parameters)
                    ?? throw new MissingMethodException(typeof(PlayerPrefs).FullName, entry.Name);
                var prefix = AccessTools.DeclaredMethod(typeof(NativePlayerPrefsPatches), entry.Prefix)
                    ?? throw new MissingMethodException(typeof(NativePlayerPrefsPatches).FullName, entry.Prefix);
                // Unstripped managed wrappers have no native MethodInfo to detour.
                // GetFloat is one such wrapper on 48982, but is retained on other builds.
                var nativeInfo = Il2CppInteropUtils.GetIl2CppMethodInfoPointerFieldForGeneratedMethod(original);
                if (nativeInfo == null || (IntPtr)nativeInfo.GetValue(null) == IntPtr.Zero)
                {
                    Log.LogWarning($"registry: {original} has no native body on this build; not detoured");
                    continue;
                }
                patches.Add((original, new HarmonyMethod(prefix)));
            }
            if (patches.Count == 0) throw new InvalidOperationException("No native PlayerPrefs methods found");

            string path = Path.Combine(Environment.CurrentDirectory, "SPT_Runtime", "user", "sptRegistry", "registry.json");
            var store = new LocalPlayerPrefsStore(path, message => Log.LogWarning(message));
            var harmony = new Harmony(HarmonyId);
            _store = store;
            try
            {
                foreach (var patch in patches)
                {
                    harmony.Patch(patch.Original, prefix: patch.Prefix);
                }
            }
            catch
            {
                harmony.UnpatchSelf();
                _store = null;
                throw;
            }

            AppDomain.CurrentDomain.ProcessExit += (_, _) => store.Save();
            Log.LogInfo($"registry: {patches.Count} PlayerPrefs methods redirected to {path}");
        }
    }

    private static bool SetInt(string __0, int __1) => Set(__0, __1);
    private static bool SetFloat(string __0, float __1) => Set(__0, __1);
    private static bool SetString(string __0, string __1) => Set(__0, __1 ?? string.Empty);
    private static bool TrySetInt(string __0, int __1, ref bool __result) => TrySet(__0, __1, ref __result);
    private static bool TrySetFloat(string __0, float __1, ref bool __result) => TrySet(__0, __1, ref __result);
    private static bool TrySetString(string __0, string __1, ref bool __result) => TrySet(__0, __1 ?? string.Empty, ref __result);

    private static bool Set(string key, object value)
    {
        _store.Set(key, value);
        return false;
    }

    private static bool TrySet(string key, object value, ref bool result)
    {
        _store.Set(key, value);
        result = true;
        return false;
    }

    private static bool GetInt(string __0, int __1, ref int __result)
    {
        __result = _store.GetInt(__0, __1);
        return false;
    }

    private static bool GetString(string __0, string __1, ref string __result)
    {
        __result = _store.GetString(__0, __1);
        return false;
    }

    private static bool GetFloat(string __0, float __1, ref float __result)
    {
        __result = _store.GetFloat(__0, __1);
        return false;
    }

    private static bool GetStringDefault(string __0, ref string __result) =>
        GetString(__0, string.Empty, ref __result);

    private static bool HasKey(string __0, ref bool __result)
    {
        __result = _store.HasKey(__0);
        return false;
    }

    private static bool DeleteKey(string __0)
    {
        _store.DeleteKey(__0);
        return false;
    }

    private static bool DeleteAll()
    {
        _store.DeleteAll();
        return false;
    }

    private static bool Save()
    {
        _store.Save();
        return false;
    }
}
