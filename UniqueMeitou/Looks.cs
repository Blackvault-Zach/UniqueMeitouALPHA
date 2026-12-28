using System.Numerics;
using System.Reflection;
using HarmonyLib;
using Meitou.Data.Characters;
using Meitou.Data.Ogre;
using Meitou.Modding;

namespace UniqueMeitou;

/// <summary>
/// Two looks the game gets wrong on these weapons. The Moon Cleaver's ring hangs with its cloth (a worn part, so matte): it is drawn as polished
/// metal like the pommel it hangs from. The Falling Sun's handle was reduced to a sixth of its triangles at every distance (the game's generated
/// levels weigh the shape, and the handle's wrap is fine relief): its reduced levels start far away.
/// </summary>
static class Looks
{
    /// <summary>
    /// The material records of the Moon Cleaver's cloth and the Fragment Axe's ring. Their textures' alpha says where the metal is: the rings only.
    /// </summary>
    static readonly string[] RingMaterials = ["21-UniqueMeitou.mod", "26-UniqueMeitou.mod"];

    /// <summary>
    /// The meshes that keep their detail.
    /// </summary>
    static readonly string[] Detailed = ["falling_sun_um.mesh", "fragment_axe_um.mesh", "paladins_cross_um.mesh"];

    /// <summary>
    /// The nearest a reduced level of those may start, in units (10 = 1 m).
    /// </summary>
    const float KeptTo = 400f;

    static FieldInfo? s_metal, s_sheen;

    /// <summary>
    /// Patches the character content's item material and generated levels.
    /// </summary>
    public static void Patch(ModContext context)
    {
        var content = AccessTools.TypeByName("Meitou.Game.Rendering.Characters.CharacterContent");
        var material = content is null ? null : AccessTools.Method(content, "ItemMaterial");
        s_metal = material is null ? null : AccessTools.Field(material.ReturnType, "ArmourMetal");
        s_sheen = material is null ? null : AccessTools.Field(material.ReturnType, "Sheen");
        if (material is null || s_metal?.FieldType != typeof(bool) || s_sheen?.FieldType != typeof(Vector4) || !material.GetParameters().Any(p => p.Name == "part"))
            context.LogError("CharacterContent.ItemMaterial not as expected: the rings stay matte.");
        else
            context.Harmony.Patch(material, postfix: new HarmonyMethod(typeof(Looks), nameof(PolishRing)));

        var levels = content is null ? null : AccessTools.Method(content, "GeneratedLevels");
        if (levels is null || levels.ReturnType != typeof(List<MeshLodLevel>) || !levels.GetParameters().Any(p => p.Name == "path"))
            context.LogError("CharacterContent.GeneratedLevels not as expected: the Falling Sun's handle loses detail.");
        else
            context.Harmony.Patch(levels, postfix: new HarmonyMethod(typeof(Looks), nameof(KeepDetail)));
    }

    /// <summary>
    /// After an item's material is made (once per part of a character's look): the Moon Cleaver's cloth takes metal where its texture's alpha has it.
    /// </summary>
    static void PolishRing(CharacterPart part, object __result)
    {
        if (part.Material?.StringId is not { } id || !RingMaterials.Contains(id)) return;
        var sheen = (Vector4)s_sheen!.GetValue(__result)!;
        sheen.W = 1f;
        s_sheen.SetValue(__result, sheen);
        s_metal!.SetValue(__result, true);
    }

    /// <summary>
    /// After a mesh's reduced levels are made (once per mesh loaded): those of <see cref="Detailed"/> start no nearer than <see cref="KeptTo"/>.
    /// </summary>
    static void KeepDetail(string path, List<MeshLodLevel> __result)
    {
        if (!Detailed.Any(m => path.EndsWith(m, StringComparison.OrdinalIgnoreCase))) return;
        for (int i = 1; i < __result.Count; i++)
            __result[i] = __result[i] with { Distance = MathF.Max(__result[i].Distance, KeptTo + i) };
    }
}
