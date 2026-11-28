using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace SPTushonka.Custom.Patches;

internal sealed class LocalPlayerPrefsStore
{
    private readonly object _gate = new();
    private readonly string _path;
    private readonly Action<string> _warn;
    private readonly Dictionary<string, object> _values = [];

    internal LocalPlayerPrefsStore(string path, Action<string> warn)
    {
        _path = path;
        _warn = warn;
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        if (!File.Exists(path))
        {
            return;
        }

        try
        {
            foreach (var entry in JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(path)) ?? [])
            {
                _values[entry.Key] = entry.Value.ValueKind switch
                {
                    JsonValueKind.String => entry.Value.GetString(),
                    JsonValueKind.Number => entry.Value.TryGetInt32(out var number) ? (object)number : entry.Value.GetSingle(),
                    _ => entry.Value.ToString(),
                };
            }
        }
        catch (JsonException exception)
        {
            string backup = _path + ".invalid-" + Guid.NewGuid().ToString("N");
            File.Move(_path, backup);
            _warn($"registry: invalid JSON was preserved at {backup}: {exception.Message}");
            _values.Clear();
            Save();
        }
    }

    internal void Set(string key, object value)
    {
        lock (_gate)
        {
            _values[key] = value;
        }
    }

    internal int GetInt(string key, int fallback)
    {
        lock (_gate)
        {
            return _values.GetValueOrDefault(key) is int value ? value : fallback;
        }
    }

    internal string GetString(string key, string fallback)
    {
        lock (_gate)
        {
            return _values.GetValueOrDefault(key) is string value ? value : fallback;
        }
    }

    internal float GetFloat(string key, float fallback)
    {
        lock (_gate)
        {
            // JSON reloads whole floating-point values as integers.
            return _values.GetValueOrDefault(key) switch
            {
                float value => value,
                int value => value,
                _ => fallback,
            };
        }
    }

    internal bool HasKey(string key)
    {
        lock (_gate)
        {
            return _values.ContainsKey(key);
        }
    }

    internal void DeleteKey(string key)
    {
        lock (_gate)
        {
            _values.Remove(key);
        }
    }

    internal void DeleteAll()
    {
        lock (_gate)
        {
            _values.Clear();
        }
    }

    internal void Save()
    {
        lock (_gate)
        {
            string tempPath = Path.Combine(Path.GetDirectoryName(_path), Path.GetRandomFileName());
            try
            {
                File.WriteAllText(tempPath, JsonSerializer.Serialize(_values));
                File.Move(tempPath, _path, overwrite: true);
            }
            catch (Exception exception)
            {
                _warn($"registry: could not write registry.json: {exception.Message}");
                try
                {
                    File.Delete(tempPath);
                }
                catch (Exception cleanupException) when (cleanupException is IOException or UnauthorizedAccessException)
                {
                    _warn($"registry: could not remove temporary file: {cleanupException.Message}");
                }
            }
        }
    }
}
