using System.Reflection;
using System.Text.Json;

namespace Doorstop;

internal static class CompatibilityProfile
{
    private static readonly JsonDocument Document = Load();
    public static JsonElement Root => Document.RootElement;

    private static JsonDocument Load()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("profile-48982.json")
            ?? throw new InvalidOperationException("Missing embedded compatibility profile");
        return JsonDocument.Parse(stream);
    }
}
