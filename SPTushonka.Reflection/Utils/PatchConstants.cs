using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Comfort.Common;
using EFT;
using FilesChecker;

namespace SPTushonka.Reflection.Utils;

public static class PatchConstants
{
    public static BindingFlags PrivateFlags { get; } = BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;
    public static BindingFlags PublicFlags { get; } = BindingFlags.Public | BindingFlags.Instance;
    public static BindingFlags PublicDeclaredFlags { get; } = BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    public static Type[] EftTypes => field ??= typeof(AbstractGame).Assembly.GetTypes();
    public static Type[] FilesCheckerTypes => field ??= typeof(ICheckResult).Assembly.GetTypes();
    public static Type LocalGameType => field ??= EftTypes.SingleCustom(x => x.Name == "LocalGame");
    public static Type ExfilPointManagerType => field ??= EftTypes.SingleCustom(x => HasMethod(x, "InitAllExfiltrationPoints"));
    public static Type SessionInterfaceType => field ??= FindInterface(nameof(IEftSession.GetPhpSessionId));
    public static Type BackendSessionInterfaceType => field ??= FindInterface("ChangeProfileStatus");
    public static Type BackendProfileInterfaceType => field ??= FindInterface("get_Profile", 2);

    private static IEftSession _backEndSession;
    public static IEftSession BackEndSession
    {
        get
        {
            if (_backEndSession == null)
            {
                _backEndSession = Singleton<ClientApplication<IEftSession>>.Instance.GetClientBackEndSession();
            }

            return _backEndSession;
        }
    }

    private static bool HasMethod(Type type, string methodName)
    {
        return type.GetMethods().Any(x => x.Name == methodName);
    }

    private static Type FindInterface(string methodName, int? methodCount = null)
    {
        return EftTypes.SingleCustom(x =>
            x.IsInterface && HasMethod(x, methodName) && (methodCount == null || x.GetMethods().Length == methodCount)
        );
    }

    /// <summary>
    /// A custom LINQ .Single() implementation with improved logging for easier patch debugging
    /// </summary>
    /// <returns>A single member of the input sequence that matches the given search pattern</returns>
    /// <exception cref="ArgumentNullException"></exception>
    /// <exception cref="InvalidOperationException"></exception>
    public static T SingleCustom<T>(this IEnumerable<T> types, Func<T, bool> predicate)
        where T : MemberInfo
    {
        if (types == null)
        {
            throw new ArgumentNullException(nameof(types));
        }

        if (predicate == null)
        {
            throw new ArgumentNullException(nameof(predicate));
        }

        var matchingTypes = types.Where(predicate).ToArray();

        if (matchingTypes.Length > 1)
        {
            throw new InvalidOperationException(
                $"More than one member matches the specified search pattern: {string.Join(", ", matchingTypes.Select(t => t.Name))}"
            );
        }

        if (matchingTypes.Length == 0)
        {
            throw new InvalidOperationException("No members match the specified search pattern");
        }

        return matchingTypes[0];
    }
}
