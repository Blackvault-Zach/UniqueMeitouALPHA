using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;

namespace UniqueMeitou;

/// <summary>
/// The Fragment Axe's ring of fingers. The ring swings on the pommel's eye and runs through it like a wheel; four fingers sit wedged on it and go
/// where it goes; the middle one swings front to back on the ring's wire and slides along it by the little room its neighbours leave. No finger bends.
/// LEAF finds, draws and gates the rig; its own springs know only limits fixed to the weapon, so the pose is worked out here after each of its steps
/// as plain pendulums: gravity, the weapon's turns and jolts, friction, and the angles at which the model really touches itself.
/// Only a chain whose second link has "max_twist" 124 in leaf.json is touched. Without this LEAF swings the same bones by itself.
/// </summary>
static class FingerRing
{
    /// <summary>
    /// The "max_twist" (degrees) that marks the chain in leaf.json.
    /// </summary>
    const float Mark = 124f;

    /// <summary>
    /// Kenshi's gravity, the most of a jolt that is felt (units per second squared), and a move in one frame that is a jump.
    /// </summary>
    const float Gravity = 98f, MostJolt = 70f, Jump = 25f;

    const float Deg = MathF.PI / 180f, Substep = 1f / 240f;

    /// <summary>
    /// Limits, in degrees: the ring's swing and its roll through the eye; the finger's swing, its slide (more once it has swung clear of its
    /// neighbours), and its swing added to the ring's.
    /// </summary>
    const float MaxSwing = 140f, MaxRoll = 72f, MaxFinger = 40f, MaxSlide = 2.4f, MaxBoth = 142f;

    /// <summary>
    /// One joint: its angle to its parent, its own turning speed in the world, its pendulum length, drag (1/s) and dry friction (rad/s²).
    /// </summary>
    struct Joint(float length, float drag, float grip)
    {
        public float Angle, Speed;
        public readonly float Length = length;

        /// <summary>
        /// Moves the joint by one substep; <paramref name="carrier"/> is how fast its parent turns about the same axis.
        /// </summary>
        public void Move(float push, float carrier, float low, float high, float h)
        {
            Speed += push * h;
            float slip = Speed - carrier;
            slip *= MathF.Exp(-drag * h);
            slip -= Math.Clamp(slip, -grip * h, grip * h);
            Angle += slip * h;
            if (Angle < low) { Angle = low; if (slip < 0f) slip *= -0.15f; }
            else if (Angle > high) { Angle = high; if (slip > 0f) slip *= -0.15f; }
            Speed = carrier + slip;
        }
    }

    /// <summary>
    /// One axe's ring: palette handles of the fixed bone, the ring's two bones, the finger and its end; the modelled joints; the motion.
    /// </summary>
    sealed class Ring(int root, int[] bones, int end, Vector3 eye, Vector3 centre, Vector3 pin)
    {
        public readonly int Root = root, End = end;
        public readonly int[] Bones = bones;
        public readonly Vector3 Eye = eye, Centre = centre, Pin = pin;
        public Joint Swing = new(0.95f, 1.8f, 5f), Roll = new(0.75f, 2.5f, 14f), Finger = new(0.47f, 1.4f, 7f), Slide = new(0.6f, 5f, 12f);
        public Matrix4x4 Last;
        public Vector3 Speed, Felt;
        public double Time = double.NaN;
        public bool Placed;
    }

    static readonly ConditionalWeakTable<object, object> s_rings = new();
    static readonly object s_other = new();
    static FieldInfo? s_links, s_config, s_bind;
    static PropertyInfo? s_bone, s_child, s_anchor, s_maxTwist;

    /// <summary>
    /// Patches LEAF's chain step; returns what is missing, or null when it is on.
    /// </summary>
    public static string? Patch(Harmony harmony, Assembly leaf)
    {
        const BindingFlags f = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        const string ns = "PZA.LEAF.Meitou.Cloth.";
        Type? driver = leaf.GetType(ns + "BodyChainDriver"), link = leaf.GetType(ns + "ChainLink"), config = leaf.GetType(ns + "ChainLinkConfig");
        if (driver is null || link is null || config is null) return "the chain types";
        s_links = driver.GetField("_links", f); s_config = driver.GetField("_cfg", f); s_bind = driver.GetField("_bind", f);
        s_bone = link.GetProperty("Bone"); s_child = link.GetProperty("Child"); s_anchor = link.GetProperty("Anchor"); s_maxTwist = config.GetProperty("MaxTwistRad");
        var step = driver.GetMethods(f).FirstOrDefault(m => m.Name == "Step" && m.GetParameters().Length == 5);
        if (s_links is null || s_config is null || s_bind?.FieldType != typeof(Vector3[]) || s_bone is null || s_child is null || s_anchor is null || s_maxTwist is null || step is null)
            return "the chain members";
        harmony.Patch(step, postfix: new HarmonyMethod(typeof(FingerRing), nameof(AfterStep)));
        return null;
    }

    /// <summary>
    /// After a chain's step: a marked chain's bones get the ring's and the finger's own pose. Every other chain is one table look-up.
    /// </summary>
    static void AfterStep(object __instance, Matrix4x4[] __0, ref Matrix4x4 __1, double __2)
    {
        if (!s_rings.TryGetValue(__instance, out var known)) s_rings.AddOrUpdate(__instance, known = Read(__instance));
        if (known is not Ring r || r.End >= __0.Length || r.Root >= __0.Length) return;
        var root = __0[r.Root];
        var place = root * __1;
        if (!float.IsFinite(place.M11 + place.M22 + place.M33 + place.M41 + place.M42 + place.M43)) return;
        Follow(r, place, __2);
        Matrix4x4 ring = Turn(Vector3.UnitX, r.Roll.Angle, r.Centre) * Turn(Vector3.UnitZ, r.Swing.Angle, r.Eye) * root;
        Matrix4x4 finger = Turn(Vector3.UnitZ, r.Finger.Angle, r.Pin) * Turn(Vector3.UnitX, r.Slide.Angle, r.Centre) * ring;
        __0[r.Bones[0]] = ring; __0[r.Bones[1]] = ring; __0[r.Bones[2]] = finger; __0[r.End] = finger;
    }

    static Matrix4x4 Turn(Vector3 axis, float angle, Vector3 about) =>
        Matrix4x4.CreateTranslation(-about) * Matrix4x4.CreateFromAxisAngle(axis, angle) * Matrix4x4.CreateTranslation(about);

    /// <summary>
    /// Moves the ring and the finger on to game time <paramref name="time"/> with the weapon at <paramref name="place"/>. A pause holds them.
    /// </summary>
    static void Follow(Ring r, in Matrix4x4 place, double time)
    {
        float size = Vector3.TransformNormal(Vector3.UnitY, place).Length();
        if (!(size > 1e-3f)) return;
        double gap = time - r.Time;
        var eye = Vector3.Transform(r.Eye, place);
        var moved = eye - Vector3.Transform(r.Eye, r.Last);
        if (!r.Placed || !(gap >= 0 && gap <= 0.5) || moved.LengthSquared() > Jump * Jump)
        {   // first seen, or put somewhere else: hang at rest
            r.Swing.Angle = r.Roll.Angle = r.Finger.Angle = r.Slide.Angle = 0f;
            r.Swing.Speed = r.Roll.Speed = r.Finger.Speed = r.Slide.Speed = 0f;
            r.Speed = r.Felt = Vector3.Zero;
            for (int i = 0; i < 480; i++) Substeps(r, place, Vector3.Zero, new Vector3(0f, -Gravity, 0f), size, Substep);
            r.Last = place; r.Time = time; r.Placed = true;
            return;
        }
        if (gap <= 0) return;
        float dt = (float)Math.Min(gap, 0.1);
        var speed = moved / (float)gap;
        var jolt = (speed - r.Speed) / dt;
        r.Speed = speed;
        if (jolt.LengthSquared() > MostJolt * MostJolt) jolt = Vector3.Normalize(jolt) * MostJolt;
        r.Felt = Vector3.Lerp(jolt, r.Felt, MathF.Exp(-dt / 0.025f));

        // How the weapon turned since the last frame, in its own axes.
        var turned = Vector3.Zero;
        if (Matrix4x4.Invert(r.Last, out var back))
        {
            var q = Quaternion.CreateFromRotationMatrix(Straight(place * back));
            if (q.W < 0f) q = -q;
            float s = new Vector3(q.X, q.Y, q.Z).Length();
            if (s > 1e-7f) turned = new Vector3(q.X, q.Y, q.Z) / s * (2f * MathF.Atan2(s, q.W)) / dt;
        }
        r.Last = place; r.Time = time;
        int steps = Math.Max(1, (int)MathF.Ceiling(dt / Substep));
        for (int i = 0; i < steps; i++) Substeps(r, place, turned, new Vector3(0f, -Gravity, 0f) - r.Felt, size, dt / steps);
    }

    /// <summary>
    /// The matrix without its size and place.
    /// </summary>
    static Matrix4x4 Straight(Matrix4x4 m)
    {
        var x = Vector3.Normalize(new Vector3(m.M11, m.M12, m.M13));
        var y = new Vector3(m.M21, m.M22, m.M23);
        y = Vector3.Normalize(y - x * Vector3.Dot(x, y));
        var z = Vector3.Cross(x, y);
        return new Matrix4x4(x.X, x.Y, x.Z, 0f, y.X, y.Y, y.Z, 0f, z.X, z.Y, z.Z, 0f, 0f, 0f, 0f, 1f);
    }

    static void Substeps(Ring r, in Matrix4x4 place, Vector3 turned, Vector3 pull, float size, float h)
    {
        // The pull in the weapon's axes (they are square to each other), then in the ring's once it has swung.
        var g = new Vector3(Vector3.Dot(pull, new Vector3(place.M11, place.M12, place.M13)), Vector3.Dot(pull, new Vector3(place.M21, place.M22, place.M23)),
            Vector3.Dot(pull, new Vector3(place.M31, place.M32, place.M33))) / (size * size);
        float roll = r.Roll.Angle / Deg;
        float open = MathF.Min(MaxSwing, MaxSwing - 1.5f * (MathF.Abs(roll) - 28f)) * Deg;
        // With the pommel up nothing balances on the eye: it always falls to one side.
        if (g.Y > 0f && MathF.Abs(g.X) < 0.1f * g.Y) g.X = (r.Swing.Angle < 0f || r.Swing.Angle == 0f && g.X < 0f ? -0.1f : 0.1f) * g.Y;
        // Swing: about the weapon's Z. At angle 0 the ring hangs along -Y; the way it moves is (cos, sin).
        var (s, c) = MathF.SinCos(r.Swing.Angle);
        float before = r.Swing.Speed;
        r.Swing.Move((g.X * c + g.Y * s) / r.Swing.Length, turned.Z, -open, open, h);
        float whip = (r.Swing.Speed - before) / h;
        // Roll: about the ring's face.
        var turn = new Vector3(turned.X * c + turned.Y * s, -turned.X * s + turned.Y * c, r.Swing.Speed);
        var gr = new Vector3(g.X * c + g.Y * s, -g.X * s + g.Y * c, g.Z);
        var (rs, rc) = MathF.SinCos(r.Roll.Angle);
        float most = MathF.Min(MaxRoll, 28f + (MaxSwing - MathF.Abs(r.Swing.Angle) / Deg) / 1.5f) * Deg;
        r.Roll.Move((MathF.Min(gr.Y, 0f) * rs - gr.Z * rc) / r.Roll.Length, turn.X, -most, most, h);
        // The finger: slides with what is left of the pull along the wire, swings about the wire.
        var gf = new Vector3(gr.X, gr.Y * rc + gr.Z * rs, -gr.Y * rs + gr.Z * rc);
        float swung = r.Finger.Angle / Deg, clear = 0.1f * MathF.Max(-swung, 1.4f * (swung - 13f));
        clear = MathF.Max(clear, 0f);
        r.Slide.Move(-gf.Z / r.Slide.Length, r.Roll.Speed, -clear * Deg, (MaxSlide + clear) * Deg, h);
        var (fs, fc) = MathF.SinCos(r.Finger.Angle);
        float carrier = r.Swing.Speed * rc - (turn.Y * rs);
        float arm = (r.Eye - r.Pin).Length();
        float low = MathF.Max(-MaxFinger * Deg, -MaxBoth * Deg - r.Swing.Angle), high = MathF.Min(MaxFinger * Deg, MaxBoth * Deg - r.Swing.Angle);
        r.Finger.Move((gf.X * fc + gf.Y * fs - Math.Clamp(whip, -300f, 300f) * arm * rc * fc) / r.Finger.Length, carrier, MathF.Min(low, 0f), MathF.Max(high, 0f), h);
    }

    /// <summary>
    /// A chain's ring if it is marked, else <see cref="s_other"/>. Once per chain.
    /// </summary>
    static object Read(object driver)
    {
        if (s_links!.GetValue(driver) is not Array { Length: 3 } links || s_config!.GetValue(driver) is not Array { Length: 3 } config || s_bind!.GetValue(driver) is not Vector3[] bind) return s_other;
        if (MathF.Abs((float)s_maxTwist!.GetValue(config.GetValue(1)!)! / Deg - Mark) > 0.01f) return s_other;
        int[] bones = [.. links.Cast<object>().Select(l => (int)s_bone!.GetValue(l)!)];
        int root = (int)s_anchor!.GetValue(links.GetValue(0)!)!, end = (int)s_child!.GetValue(links.GetValue(2)!)!;
        if (bones.Append(root).Append(end).Any(b => b < 0 || b >= bind.Length)) return s_other;
        return new Ring(root, bones, end, bind[bones[0]], bind[bones[1]], bind[bones[2]]);
    }
}
