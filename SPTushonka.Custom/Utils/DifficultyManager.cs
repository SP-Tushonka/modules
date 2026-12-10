using System.Collections.Generic;
using System.Text.Json;
using EFT;
using SPTushonka.Common.Http;

namespace SPTushonka.Custom.Utils;

public static class DifficultyManager
{
    private static Dictionary<string, Dictionary<string, JsonElement>> _difficulties = [];

    /// <summary>
    ///     Fetch every role's difficulty settings from the server
    /// </summary>
    public static void Update()
    {
        var json = RequestHandler.GetJson("/singleplayer/settings/bot/difficulties");
        _difficulties = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, JsonElement>>>(json) ?? [];
    }

    /// <summary>
    ///     Get the server's settings for a role at a difficulty
    /// </summary>
    /// <param name="botDifficulty">Difficulty to get settings for</param>
    /// <param name="role">Role to get settings for</param>
    /// <returns>Settings JSON, or null when the server has none for the role</returns>
    public static string Get(BotDifficulty botDifficulty, WildSpawnType role)
    {
        // The interop enum has no names for values added at runtime, so the name comes from the game
        var roleName = EnumHelper<WildSpawnType>.GetName(role).ToLowerInvariant();
        if (!_difficulties.TryGetValue(roleName, out var difficulties)
            || !difficulties.TryGetValue(botDifficulty.ToString(), out var settings))
        {
            return null;
        }

        return settings.GetRawText();
    }
}
