using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;

namespace UniqueMeitou;

/// <summary>
/// The Staff's tied cloths in the wind. LEAF pushes a weapon's cloth with one steady wind, so long tails lean and hardly move. For a chain set
/// marked in leaf.json this makes that wind swirl: it swells, slackens, swings from side to side and lifts, and the joints pass it down the tails.
/// With no wind it does nothing, so the tails hang. Only a set whose last link has "max_twist" 0.125 is touched.
/// </summary>
static class TailWind
{
    /// <summary>
    /// The "max_twist" (degrees) that marks the chains in leaf.json; small enough to turn nothing.
    /// </summary>
    const float Mark = 0.125f;

    static readonly ConditionalWeakTable<object, object> s_marked = new();
    static readonly object s_yes = new(), s_no = new();
    static FieldInfo? s_config;
    static PropertyInfo? s_maxTwist;

    /// <summary>
    /// Patches LEAF's chain step; returns what is missing, or null when it is on.
    /// </summary>
    public static string? Patch(Harmony harmony, Assembly leaf)
    {
        const BindingFlags f = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        const string ns = "PZA.LEAF.Meitou.Cloth.";
        Type? driver = leaf.GetType(ns + "BodyChainDriver"), config = leaf.GetType(ns + "ChainLinkConfig");
        if (driver is null || config is null) return "the chain types";
        s_config = driver.GetField("_cfg", f); s_maxTwist = config.GetProperty("MaxTwistRad");
        var step = driver.GetMethods(f).FirstOrDefault(m => m.Name == "Step" && m.GetParameters() is { Length: 5 } p && p[4].ParameterType == typeof(Vector3));
        if (s_config is null || s_maxTwist is null || step is null) return "the chain members";
        harmony.Patch(step, prefix: new HarmonyMethod(typeof(TailWind), nameof(BeforeStep)));
        return null;
    }

    /// <summary>
    /// Before a chain's step: a marked set's wind swirls. No wind, or any other chain, costs a comparison or a table look-up.
    /// </summary>
    static void BeforeStep(object __instance, double __2, ref Vector3 __4)
    {
        if (__4 == Vector3.Zero) return;
        if (!s_marked.TryGetValue(__instance, out var known)) s_marked.AddOrUpdate(__instance, known = Marked(__instance) ? s_yes : s_no);
        if (known == s_yes) __4 = Swirl(__4, __2, RuntimeHelpers.GetHashCode(__instance) % 997);
    }

    /// <summary>
    /// The wind at game time <paramref name="time"/>: waves that never line up, quicker in a stronger wind. <paramref name="seed"/> keeps two staffs apart.
    /// </summary>
    internal static Vector3 Swirl(Vector3 wind, double time, int seed)
    {
        float t = (float)(time % 10000.0) + seed * 1.7f;
        float swell = 1f + 0.30f * MathF.Sin(1.9f * t) + 0.22f * MathF.Sin(5.3f * t + 1f) + 0.16f * MathF.Sin(9.1f * t + 2.3f);
        float side = 0.34f * MathF.Sin(2.7f * t + 0.6f) + 0.30f * MathF.Sin(7.3f * t);
        float lift = 0.14f + 0.20f * MathF.Sin(3.4f * t + 2f) + 0.20f * MathF.Sin(8.2f * t + 0.4f);
        float strength = wind.Length();
        var across = new Vector3(-wind.Z, 0f, wind.X);
        return wind * swell + across * side + new Vector3(0f, strength * lift, 0f);
    }

    static bool Marked(object driver) =>
        s_config!.GetValue(driver) is Array { Length: > 0 } config
        && MathF.Abs((float)s_maxTwist!.GetValue(config.GetValue(config.Length - 1)!)! * 180f / MathF.PI - Mark) < 0.01f;
}
