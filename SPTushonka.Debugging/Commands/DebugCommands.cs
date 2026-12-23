namespace SPTushonka.Debugging.Commands;

public static class DebugCommands
{
    /// <summary>
    ///     Whether the debugging plugin's console commands run, such as god mode, noclip and the teleports. Turning this off does not end a cheat that is already on
    /// </summary>
    public static bool Enabled { get; set; } = true;
}
