using BepInEx;
using BepInEx.Unity.IL2CPP;
using SPTushonka.Debugging.Commands;
using SPTushonka.Debugging.Scripts;
using SPTushonka.Reflection.Commands;
using SPTushonka.Reflection.Patching;

namespace SPTushonka.Debugging;

[BepInPlugin("com.sptushonka.debugging", "SPTushonka Debugging", PluginInfo.Version)]
public class Plugin : BasePlugin
{
    public override void Load()
    {
        ConsoleCommandRegistry.RegisterCommandGroup(typeof(GodModeCommand), () => DebugCommands.Enabled);
        ConsoleCommandRegistry.RegisterCommandGroup(typeof(NoclipCommand), () => DebugCommands.Enabled);
        ConsoleCommandRegistry.RegisterCommandGroup(typeof(BotMonitor), () => DebugCommands.Enabled);
        ConsoleCommandRegistry.RegisterCommandGroup(typeof(TeleportCommands), () => DebugCommands.Enabled);
        ConsoleCommandRegistry.RegisterCommandGroup(typeof(DebugExtractCommand), () => DebugCommands.Enabled);

        new PatchManager(this, true).EnablePatches();

        ModulePatch.Summarise("Debugging");
    }
}
