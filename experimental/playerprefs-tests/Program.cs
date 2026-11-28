using System.Text.Json;
using SPTushonka.Custom.Patches;

var directory = Directory.CreateTempSubdirectory("spt-playerprefs-tests-");
var path = Path.Combine(directory.FullName, "registry.json");
var warnings = new List<string>();
void Check(bool result, string message)
{
    if (!result) throw new InvalidOperationException(message);
    Console.WriteLine("PASS " + message);
}
try
{
    var store = new LocalPlayerPrefsStore(path, warnings.Add);
    Check(store.GetInt("missing", 17) == 17 && store.GetFloat("missing", .5f) == .5f
        && store.GetString("missing", "fallback") == "fallback", "missing keys preserve caller defaults");
    store.Set("integer", 12);
    store.Set("fraction", 1.25f);
    store.Set("wholeFloat", 2f);
    store.Set("unicode", "설정 α");
    store.Set("empty", "");
    store.Save();
    store = new LocalPlayerPrefsStore(path, warnings.Add);
    Check(store.GetInt("integer", -1) == 12 && store.GetFloat("fraction", -1) == 1.25f
        && store.GetFloat("wholeFloat", -1) == 2, "integer and floating preferences survive reload");
    Check(store.GetString("unicode", "") == "설정 α" && store.GetString("empty", "missing") == "",
        "Unicode and empty strings survive reload");
    Check(store.GetInt("unicode", 91) == 91 && store.GetString("integer", "fallback") == "fallback"
        && store.GetFloat("unicode", 3) == 3 && store.GetInt("fraction", 4) == 4,
        "wrong-type lookups return defaults without conversion or exceptions");
    store.DeleteKey("integer");
    store.Save();
    Check(!new LocalPlayerPrefsStore(path, warnings.Add).HasKey("integer"), "DeleteKey survives reload");
    Parallel.For(0, 40, index => { store.Set("parallel" + index, index); store.Save(); });
    var reloaded = new LocalPlayerPrefsStore(path, warnings.Add);
    Check(Enumerable.Range(0, 40).All(i => reloaded.GetInt("parallel" + i, -1) == i),
        "concurrent updates and saves retain every committed key");
    store.DeleteAll();
    store.Save();
    Check(JsonDocument.Parse(File.ReadAllText(path)).RootElement.EnumerateObject().Count() == 0,
        "DeleteAll persists an empty object");
    File.WriteAllText(path, "{broken user file");
    var recovered = new LocalPlayerPrefsStore(path, warnings.Add);
    var backup = Directory.GetFiles(directory.FullName, "registry.json.invalid-*").Single();
    Check(File.ReadAllText(backup) == "{broken user file" && !recovered.HasKey("integer")
        && warnings.Count == 1, "invalid JSON is preserved before starting an empty store");
    Console.WriteLine("PASS 8 PlayerPrefs regression checks");
}
finally
{
    // Delete only files created in this uniquely owned temporary directory.
    var expected = Path.GetFullPath(directory.FullName);
    foreach (var file in Directory.GetFiles(expected))
    {
        if (Path.GetDirectoryName(Path.GetFullPath(file)) != expected) throw new InvalidOperationException("Unexpected test cleanup path");
        File.Delete(file);
    }
    Directory.Delete(expected);
}
