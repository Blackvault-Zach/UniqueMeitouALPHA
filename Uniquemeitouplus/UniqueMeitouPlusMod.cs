using System.Numerics;
using HarmonyLib;
using Meitou.Data;
using Meitou.Data.Characters;
using Meitou.Data.Ogre;
using Meitou.Modding;

namespace UniqueMeitouPLUS;

/// <summary>
/// The mod's entry, named by "entry" in meitou.json. The data (UniqueMeitouPLUS.mod) gives a carrier his own armour, hair, beard, head record and
/// body file. The code does what records cannot: the game keeps a body file's head only when the race lists it, so the carrier's head is kept
/// here; his body and sculpted head are one mesh drawn in place of the race's; and his meshes keep their detail up close.
/// </summary>
public sealed class UniqueMeitouPlusMod : IMod
{
    /// <summary>
    /// The mod's manifest id.
    /// </summary>
    public const string Id = "uniquemeitouplus";

    /// <summary>
    /// A carrier's own look: the HEAD record his body file names, and the body mesh and textures drawn with it.
    /// </summary>
    sealed record Carrier(string Mesh, string Texture, string Normal, string PartMap);

    /// <summary>
    /// The carriers by their HEAD record.
    /// </summary>
    static readonly Dictionary<string, Carrier> Carriers = new()
    {
        ["30-UniqueMeitouPLUS.mod"] = new(                                                    // Holy Lord Phoenix
            @".\mods\UniqueMeitouPLUS\phoenix_body.mesh", @".\mods\UniqueMeitouPLUS\phoenix_body_d.dds", @".\mods\UniqueMeitouPLUS\phoenix_body_n.dds",
            @".\mods\UniqueMeitouPLUS\phoenix_body_p.png"),
    };

    /// <summary>
    /// The start of the file name of every mesh that keeps its detail.
    /// </summary>
    const string Detailed = "phoenix_";

    /// <summary>
    /// The nearest a reduced level of those may start, in units (10 = 1 m).
    /// </summary>
    const float KeptTo = 400f;

    /// <summary>
    /// Patches the head choice and the generated levels, and registers the bodies.
    /// </summary>
    public void Initialize(ModContext context)
    {
        var headOf = AccessTools.Method(typeof(CharacterAppearance), "HeadOf");
        if (headOf is null || headOf.ReturnType != typeof(GameRecord) || !headOf.GetParameters().Any(p => p.Name == "body" && p.ParameterType == typeof(AppearanceFile))
            || !headOf.GetParameters().Any(p => p.Name == "db" && p.ParameterType == typeof(GameDatabase)))
            context.LogError("CharacterAppearance.HeadOf not as expected: the carriers keep the race's head.");
        else
            context.Harmony.Patch(headOf, postfix: new HarmonyMethod(typeof(UniqueMeitouPlusMod), nameof(KeepHead)));

        context.AddLookExtras(Body);

        var content = AccessTools.TypeByName("Meitou.Game.Rendering.Characters.CharacterContent");
        var levels = content is null ? null : AccessTools.Method(content, "GeneratedLevels");
        if (levels is null || levels.ReturnType != typeof(List<MeshLodLevel>) || !levels.GetParameters().Any(p => p.Name == "path"))
            context.LogError("CharacterContent.GeneratedLevels not as expected: the carriers' meshes lose detail.");
        else
            context.Harmony.Patch(levels, postfix: new HarmonyMethod(typeof(UniqueMeitouPlusMod), nameof(KeepDetail)));
        HipMount.Start(context);
        CapeCloth.Start(context);
        VertexCloth.Start(context);
        context.Log("UniqueMeitou PLUS loaded.");
    }

    /// <summary>
    /// After a look's head is chosen (once per look built): a body file that names a carrier's head keeps it, though the race does not list it.
    /// </summary>
    static void KeepHead(GameDatabase db, AppearanceFile? body, ref GameRecord? __result)
    {
        if (body?.HeadId is { } id && Carriers.ContainsKey(id) && db.Find(id) is { } head) __result = head;
    }

    /// <summary>
    /// Asked once per look built: a carrier's head brings his body mesh and textures; the skin mask stays the race's (same layout). The part map is
    /// the race's with the arms and the hands as parts of their own, which his mail and his plate hide ("hide parts"): no skin through the armour.
    /// </summary>
    static LookExtras? Body(LookExtrasContext context)
    {
        if (context.Female || context.Head is null || !Carriers.TryGetValue(context.Head.StringId, out var carrier)) return null;
        var extras = new LookExtras
        {
            Body = new LookBody(carrier.Mesh)
            {
                Texture = carrier.Texture,
                Normal = carrier.Normal,
                Mask = NonEmpty(context.Race.GetPath("body mask male")),
                PartMap = carrier.PartMap,
            },
        };
        // A bulge too weak to see gives the cape a vertex offset slot (VertexCloth). The property is newer than the package the mod is built on.
        typeof(LookExtras).GetProperty("Bulges")?.SetValue(extras, new[] { VertexCloth.SlotBulge });
        return extras;
    }

    /// <summary>
    /// A path, or null when empty.
    /// </summary>
    static string? NonEmpty(string path) => path.Length > 0 ? path : null;

    /// <summary>
    /// After a mesh's reduced levels are made (once per mesh loaded): a carrier's start no nearer than <see cref="KeptTo"/>.
    /// </summary>
    static void KeepDetail(string path, List<MeshLodLevel> __result)
    {
        if (!Path.GetFileName(path).StartsWith(Detailed, StringComparison.OrdinalIgnoreCase)) return;
        for (int i = 1; i < __result.Count; i++)
            __result[i] = __result[i] with { Distance = MathF.Max(__result[i].Distance, KeptTo + i) };
    }
}
