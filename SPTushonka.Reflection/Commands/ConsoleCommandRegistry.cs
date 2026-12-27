using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using EFT.Console.Core;
using EFT.UI;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using SPTushonka.Reflection.Il2Cpp;
using SPTushonka.Reflection.Patching;

namespace SPTushonka.Reflection.Commands;

/// <summary>
///     Register methods tagged with <see cref="ConsoleCommandAttribute"/> with the game console. The game's
///     RegisterCommandGroup scans with il2cpp reflection, which never sees managed methods.
/// </summary>
public static class ConsoleCommandRegistry
{
    /// <summary>
    ///     Command groups waiting for the console
    /// </summary>
    private static readonly List<Type> _pending = [];

    /// <summary>
    ///     Command groups already registered, so a group added twice registers once
    /// </summary>
    private static readonly HashSet<Type> _registered = [];

    private static readonly Dictionary<Type, Func<bool>> _conditions = [];

    private static ConsoleInitPatch _patch;

    /// <summary>
    ///     Set once the game has created its console. ConsoleScreen's static constructor assigns Processor, so a
    ///     non-null Processor cannot show this.
    /// </summary>
    private static bool _consoleReady;

    /// <summary>
    ///     Hook console creation. SPTushonka.Core calls this at load, before any command group can miss it
    /// </summary>
    public static void Initialise()
    {
        if (_patch != null)
        {
            return;
        }

        _patch = new ConsoleInitPatch();
        _patch.Enable();
    }

    /// <summary>
    ///     Register every tagged public static method of <typeparamref name="T"/>, now or once the console exists
    /// </summary>
    /// <typeparam name="T">Class holding the commands</typeparam>
    public static void RegisterCommandGroup<T>()
    {
        RegisterCommandGroup(typeof(T));
    }

    /// <summary>
    ///     Register every tagged public static method of <paramref name="type"/>, now or once the console exists
    /// </summary>
    /// <param name="type">Class holding the commands</param>
    public static void RegisterCommandGroup(Type type)
    {
        _pending.Add(type);
        if (_consoleReady)
        {
            Flush();
        }
    }

    /// <summary>
    ///     Register every tagged public static method of <paramref name="type"/> and refuse to run them while
    ///     <paramref name="isEnabled"/> returns false
    /// </summary>
    /// <param name="type">Class holding the commands</param>
    /// <param name="isEnabled">Check made each time one of the commands is used</param>
    public static void RegisterCommandGroup(Type type, Func<bool> isEnabled)
    {
        _conditions[type] = isEnabled;
        RegisterCommandGroup(type);
    }

    /// <summary>
    ///     Register the pending command groups
    /// </summary>
    private static void Flush()
    {
        foreach (var type in _pending)
        {
            if (!_registered.Add(type))
            {
                continue;
            }

            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Static))
            {
                var command = method.GetCustomAttribute<ConsoleCommandAttribute>();
                if (command == null)
                {
                    continue;
                }

                Register(command.Name, command.Description, command.Aliases, method);
            }
        }

        _pending.Clear();
    }

    /// <summary>
    ///     Registers a method as a console command. The method's parameters determine the command's argument parser
    /// </summary>
    /// <param name="name">Name typed in the console</param>
    /// <param name="description">Text shown in the console's help</param>
    /// <param name="aliases">Extra names the command answers to</param>
    /// <param name="method">Command method</param>
    private static void Register(string name, string description, string[] aliases, MethodInfo method)
    {
        var parameters = method.GetParameters();
        if (parameters.Length == 0)
        {
            RegisterCommand(name, parameters, (_) => Invoke(name, method, []), description, aliases);
            return;
        }

        var call = new Action<Il2CppReferenceArray<Il2CppSystem.Object>>(args => Invoke(name, method, Convert(parameters, args)));
        RegisterCommand(name, parameters, call, description, aliases);
    }

    /// <summary>
    ///     Run a command and report its exception in the console
    /// </summary>
    /// <param name="name">Name typed in the console</param>
    /// <param name="method">Command method</param>
    /// <param name="args">Arguments for the method</param>
    private static void Invoke(string name, MethodInfo method, object[] args)
    {
        if (_conditions.TryGetValue(method.DeclaringType, out var isEnabled) && !isEnabled())
        {
            ConsoleScreen.LogError($"{name} is disabled");
            return;
        }

        try
        {
            method.Invoke(null, args);
        }
        catch (TargetInvocationException ex)
        {
            ConsoleScreen.LogError($"{method.Name}: {ex.InnerException?.Message}");
        }
    }

    /// <summary>
    ///     Convert the console's boxed il2cpp arguments to the method's parameter types
    /// </summary>
    /// <param name="parameters">Method parameters</param>
    /// <param name="args">Arguments the console parsed</param>
    /// <returns>Managed arguments, with defaults for any left out</returns>
    private static object[] Convert(ParameterInfo[] parameters, Il2CppReferenceArray<Il2CppSystem.Object> args)
    {
        var values = new object[parameters.Length];
        for (var i = 0; i < parameters.Length; i++)
        {
            var arg = args != null && i < args.Length ? args[i] : null;
            values[i] = arg == null ? DefaultFor(parameters[i]) : Unbox(arg, parameters[i].ParameterType);
        }

        return values;
    }

    /// <summary>
    ///     Get the value for an argument left out
    /// </summary>
    /// <param name="parameter">Parameter left out</param>
    /// <returns>Default from <see cref="ConsoleArgumentAttribute"/>, the C# default value or the type's default</returns>
    private static object DefaultFor(ParameterInfo parameter)
    {
        var argument = parameter.GetCustomAttribute<ConsoleArgumentAttribute>();
        if (argument != null)
        {
            return argument.DefaultValue;
        }

        if (parameter.HasDefaultValue)
        {
            return parameter.DefaultValue;
        }

        return parameter.ParameterType.IsValueType ? Activator.CreateInstance(parameter.ParameterType) : null;
    }

    /// <summary>
    ///     Read a string, bool, enum or other value type out of an il2cpp object
    /// </summary>
    /// <param name="arg">Boxed il2cpp argument</param>
    /// <param name="type">Parameter type to read it as</param>
    /// <returns>Managed value</returns>
    private static object Unbox(Il2CppSystem.Object arg, Type type)
    {
        if (type == typeof(string))
        {
            return IL2CPP.Il2CppStringToManaged(arg.Pointer);
        }

        var data = IL2CPP.il2cpp_object_unbox(arg.Pointer);
        if (type == typeof(bool))
        {
            return Marshal.ReadByte(data) != 0;
        }

        if (type.IsEnum)
        {
            return Enum.ToObject(type, Marshal.PtrToStructure(data, Enum.GetUnderlyingType(type)));
        }

        return Marshal.PtrToStructure(data, type);
    }

    /// <summary>
    ///     Adds a command to the console command processor
    /// </summary>
    /// <param name="fullName">Name typed in the console, including any group hierarchy</param>
    /// <param name="parameters">Parameters that determine the command's arguments</param>
    /// <param name="call">Invoked when the command is executed</param>
    /// <param name="description">Text shown in the console's help</param>
    /// <param name="aliases">Extra names the command answers to</param>
    private static void RegisterCommand(
        string fullName,
        ParameterInfo[] parameters,
        Action<Il2CppReferenceArray<Il2CppSystem.Object>> call,
        string description,
        string[] aliases
    )
    {
        var commandGroup = ConsoleScreen.Processor.FindCommandGroup(fullName);
        var group = commandGroup.Item1;
        var name = commandGroup.Item2;
        var names = new List<string> { name };
        if (aliases != null)
        {
            names.AddRange(aliases);
        }

        var command = new CommandItemInfo(
            group,
            new Il2CppStringArray([.. names]),
            description,
            string.Empty,
            null,
            new CommandFactory[1]
            {
                new(
                    ParseMethodArguments(parameters),
                    new Func<Il2CppReferenceArray<Il2CppSystem.Object>, IConsoleCommand>(args => new ReflectionMethodCommand(
                        new Func<string>(() =>
                            ConsoleScreen.Processor.GenerateOriginalInput(fullName, new List<Il2CppSystem.Object>(args).ToIl2CppList())
                        ),
                        call,
                        args
                    ))
                ),
            }
        );
        ConsoleScreen.Processor.AddCommand(group, command);
    }

    /// <summary>
    ///     Creates command arguments from the parameters
    /// </summary>
    /// <param name="parameters">Method parameters to create console arguments for</param>
    /// <returns>Command arguments</returns>
    private static CommandArgument[] ParseMethodArguments(ParameterInfo[] parameters)
    {
        return
        [
            .. parameters.Select(
                (parameterInfo) =>
                {
                    var argument = parameterInfo.GetCustomAttribute<ConsoleArgumentAttribute>();
                    return new CommandArgument(
                        parameterInfo.Name,
                        argument?.Description ?? string.Empty,
                        System.Convert.ToString(DefaultFor(parameterInfo), CultureInfo.InvariantCulture),
                        parameterInfo.ParameterType.ToIl2Cpp()
                    );
                }
            ),
        ];
    }

    /// <summary>
    ///     Register the pending command groups once the game creates its console
    /// </summary>
    private sealed class ConsoleInitPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod()
        {
            return AccessTools.Method(typeof(ConsoleScreen), nameof(ConsoleScreen.InitConsole));
        }

        [PatchPostfix]
        public static void Postfix()
        {
            _consoleReady = true;
            Flush();
        }
    }
}
