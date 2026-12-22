using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;

namespace UniqueMeitou;

/// <summary>
/// The Moon Cleaver's ring: it swivels about the line of the pommel's hole (LEAF's own hinge, from leaf.json), and the knot with its cloth slides
/// round the ring to its lowest point, which looks like the ring turning through the hole like a wheel. LEAF hinges a link only about an axis
/// fixed to the weapon, so the slide's axis (the ring's own face, which turns with the swivel) is given to LEAF here after each of its steps.
/// Gravity's pull on the ring and on the knot is also scaled by the slope it really has there: LEAF pulls at full strength even along a ring that
/// lies flat, which sent the knot racing round it. Flat = no pull, and the damping (friction) holds it.
/// LEAF moves a link's joint a whole frame ahead of its end, so a link shorter than a frame's run (the ring) was thrown forward and stood up when
/// the character ran: the chain is stepped here in the weapon's own moving frame instead.
/// LEAF also hangs its links by the modelled lengths, so on a scaled weapon (this one is drawn at 1.2) or a tall character the knot fell short of
/// the ring and the loop sat inside it: the lengths are scaled here. And LEAF keeps the ring level with the world however the weapon turns; here
/// the ring and the knot are carried along by the weapon (friction in the hole) and gravity moves them only once they are well off.
/// Only a sash whose second link has "max_twist" 123 in leaf.json is touched. Without this the ring and knot swivel together as one piece.
/// </summary>
static class LeafRing
{
    /// <summary>
    /// The "max_twist" (degrees) that marks the sliding link in leaf.json; the value itself does nothing on that link.
    /// </summary>
    const float Mark = 123f;

    /// <summary>
    /// The least slant (sine) kept between the slide's axis and the link's modelled line; LEAF needs more than 0.01.
    /// </summary>
    const float Dead = 0.013f;

    /// <summary>
    /// How much of the weapon's own turning the ring and the knot take along (friction), 0..1.
    /// </summary>
    const float Grip = 0.7f;

    /// <summary>
    /// How much of a jolt the ring and the knot feel, 0..1 (the cloth feels all of it).
    /// </summary>
    const float Give = 0.8f;

    /// <summary>
    /// Degrees off their lowest point where gravity starts to move the ring and the knot, and where it pulls in full.
    /// </summary>
    const float Hold = 5f, Free = 30f;

    /// <summary>
    /// The most of a change of speed the cloth feels, units per second squared (gravity is about 98), and a move in one frame that is a jump.
    /// </summary>
    const float MostPull = 100f, Jump = 25f;

    /// <summary>
    /// Writes a LEAF chain's second link: its hinge axis (weapon frame), its cap round the hanging direction, open all the way; and the spring
    /// strengths of the first two links.
    /// </summary>
    delegate void SetSlide(object driver, Vector3 axis, float ringPull, float knotPull);

    /// <summary>
    /// Reads the spring strengths of a chain's first two links, and the seconds left of its easing in.
    /// </summary>
    delegate void GetPull(object driver, out float ringPull, out float knotPull, out float settling);

    /// <summary>
    /// One marked chain: the skeleton handles of its weapon-fixed bone and ring bone, its two spring strengths as leaf.json set them, and as last
    /// written here (LEAF writes its own back when the weapon moves between back and hands); its links as modelled, the size they are scaled to now,
    /// LEAF's tips, speeds and goals, each link's modelled joint and length, the slide's axis and the weapon's last place, time and speed.
    /// </summary>
    sealed class Chain(int knot, int ring, Array links, object[] modelled, Vector3[] tip, Vector3[] vel, Vector3[] goal, Vector3[] heads, float[] lengths)
    {
        public readonly Array Links = links;
        public readonly object[] Modelled = modelled;
        public readonly Vector3[] Tip = tip;
        public readonly Vector3 Hole = heads[0];
        public readonly Vector3[] Vel = vel, Goal = goal, Heads = heads;
        public readonly float[] Lengths = lengths;
        public Vector3 Axis = Vector3.UnitZ, Speed;
        public double Time;
        public Matrix4x4 Last;
        public bool Placed;
        public float Size = 1f;
        public readonly int Knot = knot, Ring = ring;
        public float RingBase, KnotBase, RingSet = float.NaN, KnotSet = float.NaN;
    }

    static readonly ConditionalWeakTable<object, object> s_chains = new();
    static readonly object s_other = new();
    static SetSlide? s_set;
    static GetPull? s_get;
    static FieldInfo? s_links, s_config, s_tip, s_vel, s_goal, s_bind, s_length;
    static PropertyInfo? s_bone, s_anchor, s_maxTwist, s_hasHinge;

    /// <summary>
    /// Patches LEAF's chain step; returns what is missing, or null when it is on.
    /// </summary>
    public static string? Patch(Harmony harmony, Assembly leaf)
    {
        const BindingFlags f = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        const string ns = "PZA.LEAF.Meitou.Cloth.";
        Type? driver = leaf.GetType(ns + "BodyChainDriver"), link = leaf.GetType(ns + "ChainLink"), config = leaf.GetType(ns + "ChainLinkConfig"), spring = leaf.GetType(ns + "ChainSpring");
        if (driver is null || link is null || config is null || spring is null) return "the chain types";
        s_links = driver.GetField("_links", f); s_config = driver.GetField("_cfg", f); s_tip = driver.GetField("_tip", f); s_vel = driver.GetField("_vel", f); s_goal = driver.GetField("_goal", f);
        var settle = driver.GetField("_settleLeft", f);
        s_bind = driver.GetField("_bind", f);
        s_bone = link.GetProperty("Bone"); s_anchor = link.GetProperty("Anchor");
        s_maxTwist = config.GetProperty("MaxTwistRad"); s_hasHinge = config.GetProperty("HasHinge");
        FieldInfo? Backing(Type t, string name) => t.GetField("<" + name + ">k__BackingField", f);
        s_length = Backing(link, "Length");
        FieldInfo? axis = Backing(config, "HingeLocal"), posed = Backing(config, "CapPosed"), swing = Backing(config, "Spring"), cap = Backing(spring, "MaxAngle"), pull = Backing(spring, "Stiffness");
        var step = driver.GetMethods(f).FirstOrDefault(m => m.Name == "Step" && m.GetParameters().Length == 5);
        if (s_links?.FieldType != link.MakeArrayType() || s_config?.FieldType != config.MakeArrayType() || s_tip?.FieldType != typeof(Vector3[]) || s_vel?.FieldType != typeof(Vector3[]) || s_goal?.FieldType != typeof(Vector3[]) || settle?.FieldType != typeof(float)
            || s_bind?.FieldType != typeof(Vector3[]) || s_length?.FieldType != typeof(float) || s_bone is null || s_anchor is null || s_maxTwist is null
            || s_hasHinge is null || axis is null || posed is null || swing is null || cap is null || pull is null || step is null) return "the chain members";

        var dm = new DynamicMethod("UniqueMeitou_SetSlide", null, [typeof(object), typeof(Vector3), typeof(float), typeof(float)], typeof(LeafRing).Module, true);
        var il = dm.GetILGenerator();
        var second = il.DeclareLocal(config.MakeByRefType());
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Castclass, driver); il.Emit(OpCodes.Ldfld, s_config); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Ldelema, config);
        il.Emit(OpCodes.Stloc, second);
        il.Emit(OpCodes.Ldloc, second); il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Stfld, axis);
        il.Emit(OpCodes.Ldloc, second); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stfld, posed);
        il.Emit(OpCodes.Ldloc, second); il.Emit(OpCodes.Ldflda, swing); il.Emit(OpCodes.Ldc_R4, MathF.PI); il.Emit(OpCodes.Stfld, cap);
        il.Emit(OpCodes.Ldloc, second); il.Emit(OpCodes.Ldflda, swing); il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Stfld, pull);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Castclass, driver); il.Emit(OpCodes.Ldfld, s_config); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ldelema, config);
        il.Emit(OpCodes.Ldflda, swing); il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Stfld, pull);
        il.Emit(OpCodes.Ret);
        s_set = dm.CreateDelegate<SetSlide>();

        var gm = new DynamicMethod("UniqueMeitou_GetPull", null, [typeof(object), typeof(float).MakeByRefType(), typeof(float).MakeByRefType(), typeof(float).MakeByRefType()], typeof(LeafRing).Module, true);
        il = gm.GetILGenerator();
        for (int i = 0; i < 2; i++)
        {
            il.Emit(i == 0 ? OpCodes.Ldarg_1 : OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Castclass, driver); il.Emit(OpCodes.Ldfld, s_config); il.Emit(i == 0 ? OpCodes.Ldc_I4_0 : OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ldelema, config); il.Emit(OpCodes.Ldflda, swing); il.Emit(OpCodes.Ldfld, pull); il.Emit(OpCodes.Stind_R4);
        }
        il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Castclass, driver); il.Emit(OpCodes.Ldfld, settle); il.Emit(OpCodes.Stind_R4);
        il.Emit(OpCodes.Ret);
        s_get = gm.CreateDelegate<GetPull>();
        harmony.Patch(step, prefix: new HarmonyMethod(typeof(LeafRing), nameof(BeforeStep)), postfix: new HarmonyMethod(typeof(LeafRing), nameof(AfterStep)));
        return null;
    }

    /// <summary>
    /// Before a chain's step: a marked chain's links get the size the weapon is drawn at, and its ring and knot turn along with the weapon.
    /// </summary>
    static void BeforeStep(object __instance, Matrix4x4[] __0, ref Matrix4x4 __1, double __2)
    {
        if (!s_chains.TryGetValue(__instance, out var known)) s_chains.AddOrUpdate(__instance, known = Read(__instance));
        if (known is not Chain c || c.Knot >= __0.Length) return;
        var place = __0[c.Knot] * __1;
        float size = Vector3.TransformNormal(Vector3.UnitY, place).Length();
        if (!(size > 1e-3f) || !float.IsFinite(size)) return;
        if (MathF.Abs(size - c.Size) > 1e-4f * size)
        {
            for (int i = 0; i < c.Modelled.Length; i++)
            {
                object link = RuntimeHelpers.GetObjectValue(c.Modelled[i])!;
                s_length!.SetValue(link, (float)s_length.GetValue(link)! * size);
                c.Links.SetValue(link, i);
            }
            c.Size = size;
        }
        var hole = Vector3.Transform(c.Hole, place);
        float dt = (float)Math.Clamp(__2 - c.Time, 0, 0.1);
        c.Time = __2;
        if (!c.Placed || !Matrix4x4.Invert(c.Last, out var back)) { c.Last = place; c.Placed = true; return; }
        var was = Vector3.Transform(c.Hole, c.Last);
        var moved = hole - was;
        if (moved.LengthSquared() > Jump * Jump) { c.Last = place; c.Speed = Vector3.Zero; return; }   // LEAF starts the chain again

        // The chain goes with the weapon; what it feels of that is the change of speed.
        var turn = back * place;
        Vector3 ring = c.Tip[0] - was, knot = c.Tip[1] - c.Tip[0];
        for (int i = 2; i < c.Tip.Length; i++) c.Tip[i] += moved;
        c.Tip[0] = hole + (ring = Vector3.Lerp(ring, Vector3.TransformNormal(ring, turn), Grip));
        c.Tip[1] = c.Tip[0] + Vector3.Lerp(knot, Vector3.TransformNormal(knot, turn), Grip);
        for (int i = 0; i < c.Goal.Length; i++) c.Goal[i] += Vector3.Transform(c.Heads[i], place) - Vector3.Transform(c.Heads[i], c.Last);
        if (dt > 0f)
        {
            var speed = moved / dt;
            var jolt = c.Speed - speed;
            c.Speed = speed;
            float most = MostPull * dt;
            if (jolt.LengthSquared() > most * most) jolt = Vector3.Normalize(jolt) * most;
            for (int i = 0; i < c.Vel.Length; i++) c.Vel[i] += i < 2 ? jolt * Give : jolt;
        }
        c.Last = place;

        // Where gravity's side of the ring or the knot flips over, LEAF reads the flip as speed and flings them: take the flip out.
        s_get!(__instance, out _, out _, out float settling);
        if (settling > 0f) return;
        Flip(c, 0, Vector3.TransformNormal(Vector3.UnitZ, place), size);
        Flip(c, 1, Vector3.TransformNormal(c.Axis, place), size);
    }

    /// <summary>
    /// Sets a hinged link's last goal to the one LEAF is about to use, so it sees no goal speed.
    /// </summary>
    static void Flip(Chain c, int i, Vector3 hinge, float size)
    {
        hinge = Vector3.Normalize(hinge);
        var way = -Vector3.UnitY + hinge * hinge.Y;
        if (way.LengthSquared() <= 1e-4f)
        {   // gravity runs along the hinge: LEAF's goal is then the modelled line
            way = Vector3.Normalize(Vector3.TransformNormal(c.Heads[i + 1] - c.Heads[i], c.Last));
            way -= hinge * Vector3.Dot(way, hinge);
        }
        if (way.LengthSquared() > 1e-8f) c.Goal[i] = Vector3.Transform(c.Heads[i], c.Last) + Vector3.Normalize(way) * (c.Lengths[i] * size);
    }

    /// <summary>
    /// After a chain's step: a marked chain's slide axis becomes the ring's face as it is turned now. Every other chain is one table look-up.
    /// </summary>
    static void AfterStep(object __instance, Matrix4x4[] __0, ref Matrix4x4 __1)
    {
        if (!s_chains.TryGetValue(__instance, out var known)) s_chains.AddOrUpdate(__instance, known = Read(__instance));
        if (known is not Chain c || c.Ring >= __0.Length || c.Knot >= __0.Length) return;
        if (!Matrix4x4.Invert(__0[c.Knot], out var toWeapon)) return;
        var axis = Vector3.TransformNormal(Vector3.TransformNormal(Vector3.UnitX, __0[c.Ring]), toWeapon);
        if (!(axis.LengthSquared() > 1e-8f) || !float.IsFinite(axis.X + axis.Y + axis.Z) || !Matrix4x4.Invert(__1, out var toModel)) return;
        axis = Vector3.Normalize(axis);
        // LEAF drops a hinge that lies along the link's modelled line (0,-1,0): with the ring flat on the back the knot jumped off it. Keep clear.
        if (axis.X * axis.X + axis.Z * axis.Z < Dead * Dead) axis = Vector3.Normalize(axis with { X = axis.X < 0f ? -Dead : Dead });
        var down = Vector3.TransformNormal(Vector3.TransformNormal(-Vector3.UnitY, toModel), toWeapon);
        down = down.LengthSquared() > 1e-8f ? Vector3.Normalize(down) : -Vector3.UnitY;
        s_get!(__instance, out float ring, out float knot, out _);
        if (ring != c.RingSet) c.RingBase = ring;
        if (knot != c.KnotSet) c.KnotBase = knot;
        Vector3 hole = Vector3.Transform(c.Hole, c.Last), fall = -Vector3.UnitY;
        var hinge = Vector3.TransformNormal(Vector3.UnitZ, c.Last);
        var face = Vector3.TransformNormal(axis, c.Last);
        c.RingSet = c.RingBase * Slope(down, Vector3.UnitZ, 0.1f) * Off(c.Tip[0] - hole, fall, hinge);
        c.KnotSet = c.KnotBase * Slope(down, axis, 0.3f) * Off(c.Tip[1] - c.Tip[0], fall, face);
        c.Axis = axis;
        s_set!(__instance, axis, c.RingSet, c.KnotSet);
    }

    /// <summary>
    /// How much of gravity acts across an axis, 0..1; a slope (sine) under <paramref name="stick"/> gives none: friction holds.
    /// </summary>
    static float Slope(Vector3 down, Vector3 axis, float stick)
    {
        float along = Vector3.Dot(down, axis);
        return Math.Clamp((MathF.Sqrt(MathF.Max(0f, 1f - along * along)) - stick) / (1f - stick), 0f, 1f);
    }

    /// <summary>
    /// How much of its pull a link gets for how far it is from its lowest point round an axis, 0..1 (<see cref="Hold"/>, <see cref="Free"/>).
    /// </summary>
    static float Off(Vector3 link, Vector3 fall, Vector3 axis)
    {
        axis = Vector3.Normalize(axis);
        link -= axis * Vector3.Dot(link, axis); fall -= axis * Vector3.Dot(fall, axis);
        float size = link.Length() * fall.Length();
        if (!(size > 1e-6f)) return 0f;
        float angle = MathF.Acos(Math.Clamp(Vector3.Dot(link, fall) / size, -1f, 1f)) * 180f / MathF.PI;
        return Math.Clamp((angle - Hold) / (Free - Hold), 0f, 1f);
    }

    /// <summary>
    /// A chain's handles if it is marked, else <see cref="s_other"/>. Once per chain.
    /// </summary>
    static object Read(object driver)
    {
        if (s_links!.GetValue(driver) is not Array { Length: > 1 } links || s_config!.GetValue(driver) is not Array { Length: > 1 } config) return s_other;
        object slide = config.GetValue(1)!, ring = links.GetValue(0)!;
        if (!(bool)s_hasHinge!.GetValue(slide)! || MathF.Abs((float)s_maxTwist!.GetValue(slide)! * 180f / MathF.PI - Mark) > 0.01f) return s_other;
        if (s_tip!.GetValue(driver) is not Vector3[] tip || s_vel!.GetValue(driver) is not Vector3[] vel || s_goal!.GetValue(driver) is not Vector3[] goal
            || s_bind!.GetValue(driver) is not Vector3[] bind || tip.Length != links.Length || vel.Length != links.Length || goal.Length != links.Length) return s_other;
        object[] modelled = [.. links.Cast<object>()];
        int[] bones = [.. modelled.Select(l => (int)s_bone!.GetValue(l)!)];
        if (bones.Any(b => b < 0 || b >= bind.Length)) return s_other;
        return new Chain((int)s_anchor!.GetValue(ring)!, bones[0], links, modelled, tip, vel, goal, [.. bones.Select(b => bind[b])], [.. modelled.Select(l => (float)s_length!.GetValue(l)!)]);
    }
}
