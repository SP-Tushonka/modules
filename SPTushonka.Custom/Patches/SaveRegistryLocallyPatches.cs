using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using BepInEx.Logging;
using Il2CppInterop.Runtime;

namespace SPTushonka.Custom.Patches;

public sealed class SaveRegistryLocallyPatches
{
    private const string UnsetKey = "SPTushonka.Registry.Unset";
    private static readonly string _sptRegistryPath = Path.Combine(Environment.CurrentDirectory, "SPT_Runtime", "user", "sptRegistry");
    private static readonly string _registryFilePath = Path.Combine(_sptRegistryPath, "registry.json");
    private static readonly ManualLogSource _log = Logger.CreateLogSource("SPTushonka Registry");
    private static readonly ManagedSpan _unsetKey = new(Marshal.StringToHGlobalUni(UnsetKey), UnsetKey.Length);
    private static Dictionary<string, object> _sptRegistry = [];
    private static readonly List<Delegate> _hooks = [];
    private static GetStringDelegate _engineGetString;
    private static int _redirected;

    // Unity passes strings to icalls as a UTF-16 pointer and a length. An empty string points at
    // address 1 and a null one at nothing.
    [StructLayout(LayoutKind.Sequential)]
    private readonly struct ManagedSpan(IntPtr begin, int length)
    {
        public readonly IntPtr Begin = begin;
        public readonly int Length = length;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private delegate bool SetIntDelegate(ref ManagedSpan key, int value);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private delegate bool SetFloatDelegate(ref ManagedSpan key, float value);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private delegate bool SetStringDelegate(ref ManagedSpan key, ref ManagedSpan value);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int GetIntDelegate(ref ManagedSpan key, int fallback);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate float GetFloatDelegate(ref ManagedSpan key, float fallback);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void GetStringDelegate(ref ManagedSpan key, ref ManagedSpan fallback, out ManagedSpan result);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private delegate bool HasKeyDelegate(ref ManagedSpan key);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void KeyDelegate(ref ManagedSpan key);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void VoidDelegate();

    public static void Enable()
    {
        if (AppContext.TryGetSwitch("SPTushonka.Experimental.Eft48982", out bool experimental) && experimental)
        {
            NativePlayerPrefsPatches.Enable();
            return;
        }

        var engineGetString = IL2CPP.il2cpp_resolve_icall("UnityEngine.PlayerPrefs::GetString_Injected");
        if (engineGetString == IntPtr.Zero)
        {
            _log.LogWarning("registry: PlayerPrefs icalls cannot be found by name on this build, left to the engine");
            return;
        }

        _engineGetString = Marshal.GetDelegateForFunctionPointer<GetStringDelegate>(engineGetString);
        Init();

        Hook<SetIntDelegate>("UnityEngine.PlayerPrefs::TrySetInt_Injected", TrySetInt);
        Hook<SetFloatDelegate>("UnityEngine.PlayerPrefs::TrySetFloat_Injected", TrySetFloat);
        Hook<SetStringDelegate>("UnityEngine.PlayerPrefs::TrySetSetString_Injected", TrySetString);
        Hook<GetIntDelegate>("UnityEngine.PlayerPrefs::GetInt_Injected", GetInt);
        Hook<GetFloatDelegate>("UnityEngine.PlayerPrefs::GetFloat_Injected", GetFloat);
        Hook<GetStringDelegate>("UnityEngine.PlayerPrefs::GetString_Injected", GetString);
        Hook<HasKeyDelegate>("UnityEngine.PlayerPrefs::HasKey_Injected", HasKey);
        Hook<KeyDelegate>("UnityEngine.PlayerPrefs::DeleteKey_Injected", DeleteKey);
        Hook<VoidDelegate>("UnityEngine.PlayerPrefs::DeleteAll", () => _sptRegistry.Clear());
        Hook<VoidDelegate>("UnityEngine.PlayerPrefs::Save", Write);

        _log.LogInfo($"registry: {_redirected} PlayerPrefs icalls redirected to {_registryFilePath}");
    }

    private static void Hook<T>(string icall, T replacement)
        where T : Delegate
    {
        // The delegate is rooted before the call and never released, because il2cpp keeps the pointer
        _hooks.Add(replacement);
        var handler = Marshal.GetFunctionPointerForDelegate(replacement);
        IL2CPP.il2cpp_add_internal_call(Marshal.StringToHGlobalAnsi(icall), handler);

        // il2cpp_resolve_icall reads back the table il2cpp_add_internal_call writes to, so any other
        // address means the name never entered it
        if (IL2CPP.il2cpp_resolve_icall(icall) == handler)
        {
            _redirected++;
            return;
        }

        _log.LogWarning($"registry: {icall} did not enter the internal call table, left to the engine");
    }

    // The engine has no null string, so null and empty both read as empty
    private static string Text(in ManagedSpan span)
    {
        return span.Length == 0 ? "" : Marshal.PtrToStringUni(span.Begin, span.Length);
    }

    private static bool TrySetInt(ref ManagedSpan key, int value)
    {
        _sptRegistry[Text(key)] = value;
        return true;
    }

    private static bool TrySetFloat(ref ManagedSpan key, float value)
    {
        _sptRegistry[Text(key)] = value;
        return true;
    }

    private static bool TrySetString(ref ManagedSpan key, ref ManagedSpan value)
    {
        _sptRegistry[Text(key)] = Text(value);
        return true;
    }

    private static int GetInt(ref ManagedSpan key, int fallback)
    {
        return _sptRegistry.GetValueOrDefault(Text(key)) is int value ? value : fallback;
    }

    // registry.json writes a whole float without a fraction, so it can load back as an int
    private static float GetFloat(ref ManagedSpan key, float fallback)
    {
        return _sptRegistry.GetValueOrDefault(Text(key)) switch
        {
            float value => value,
            int value => value,
            _ => fallback,
        };
    }

    // The caller frees the result with Unity's allocator, so the engine has to make the copy. Asking it
    // for a key it never holds returns the default, and every write lands here instead of in the engine.
    private static void GetString(ref ManagedSpan key, ref ManagedSpan fallback, out ManagedSpan result)
    {
        var missing = _unsetKey;
        if (_sptRegistry.GetValueOrDefault(Text(key)) is not string stored)
        {
            _engineGetString(ref missing, ref fallback, out result);
            return;
        }

        var pin = GCHandle.Alloc(stored, GCHandleType.Pinned);
        try
        {
            var value = new ManagedSpan(pin.AddrOfPinnedObject(), stored.Length);
            _engineGetString(ref missing, ref value, out result);
        }
        finally
        {
            pin.Free();
        }
    }

    private static bool HasKey(ref ManagedSpan key)
    {
        return _sptRegistry.ContainsKey(Text(key));
    }

    private static void DeleteKey(ref ManagedSpan key)
    {
        _sptRegistry.Remove(Text(key));
    }

    private static void Init()
    {
        Directory.CreateDirectory(_sptRegistryPath);
        if (File.Exists(_registryFilePath))
        {
            try
            {
                _sptRegistry = Read(File.ReadAllText(_registryFilePath));
            }
            catch (Exception e)
            {
                _log.LogWarning($"registry: registry.json was unreadable and is reset: {e.Message}");
                File.WriteAllText(_registryFilePath, "{}");
            }
        }

        // The engine flushes its own store on quit natively, so the file is written here as well.
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Write();
    }

    private static Dictionary<string, object> Read(string json)
    {
        var loaded = new Dictionary<string, object>();
        foreach (var entry in JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json))
        {
            loaded[entry.Key] = entry.Value.ValueKind switch
            {
                JsonValueKind.String => entry.Value.GetString(),
                JsonValueKind.Number => entry.Value.TryGetInt32(out var number) ? number : entry.Value.GetSingle(),
                _ => entry.Value.ToString(),
            };
        }

        return loaded;
    }

    private static void Write()
    {
        try
        {
            File.WriteAllText(_registryFilePath, JsonSerializer.Serialize(_sptRegistry));
        }
        catch (Exception e)
        {
            _log.LogWarning($"registry: could not write registry.json: {e.Message}");
        }
    }
}
