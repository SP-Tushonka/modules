using System;
using HarmonyLib;

namespace SPTushonka.Reflection.Patching;

[AttributeUsage(AttributeTargets.Method)]
public class PatchPrefixAttribute : Attribute;

[AttributeUsage(AttributeTargets.Method)]
public class PatchPostfixAttribute : Attribute;

[AttributeUsage(AttributeTargets.Method)]
public class PatchFinalizerAttribute : Attribute;

[AttributeUsage(AttributeTargets.Method)]
public class PatchReverseAttribute(HarmonyReversePatchType type = HarmonyReversePatchType.Original) : Attribute
{
    public HarmonyReversePatchType ReversePatchType { get; } = type;
}

/// <summary>
///     If added to a patch, it will not be used during auto patching
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public class IgnoreAutoPatchAttribute : Attribute;

/// <summary>
///     If added to a patch, it will only be enabled during debug builds
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public class DebugPatchAttribute : Attribute;
