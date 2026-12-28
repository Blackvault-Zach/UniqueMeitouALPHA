using System.Collections;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Meitou.Data.Characters;
using Meitou.Modding;

namespace UniqueMeitouPLUS;

/// <summary>
/// The Paladin's Cross at the carrier's left hip. His leg item is the scabbard with its two straps, skinned to the pelvis, so it stays on when he
/// draws; the sheathed sword, which the game hangs at the back, is moved into it here (one change per look built). While he stands idle with the
/// sword sheathed his left hand rests on the grip and his right arm hangs at his side. Display only.
/// </summary>
sealed class HipMount : IPoseModifier
{
    const string ScabbardFile = "phoenix_legs.mesh", Sword = "Paladin's Cross", Pelvis = "Bip01 Pelvis";

    /// <summary>
    /// The sword in the pelvis' frame (its own scale of 1.05 included), and the scabbard's middle line in the bind pose.
    /// </summary>
    static readonly Matrix4x4 Place = new(
        -0.33234f, -0.85023f, 0.51881f, 0,
        -0.55219f, 0.61246f, 0.64999f, 0,
        -0.82894f, -0.06711f, -0.64098f, 0,
        0.89081f, 1.43117f, -2.01122f, 1);
    internal static readonly Vector3 BarA = new(2.988f, 9.570f, 0.231f), BarB = new(8.827f, 4.556f, -5.967f), BarWide = new(-0.0627f, -0.7519f, 0.6106f);
    internal const float HalfWide = 0.66f, HalfThick = 0.23f;      // measured on the scabbard


    /// <summary>
    /// His arms with the hand on the grip: model-space rotations.
    /// </summary>
    static readonly (string Bone, Quaternion Turn)[] Arms =
    [
        ("Bip01 L UpperArm", new Quaternion(0.30233f, -0.24936f, -0.42219f, 0.81742f)),
        ("Bip01 L Forearm", new Quaternion(0.09164f, 0.66497f, 0.58752f, -0.45192f)),
        ("Bip01 L Hand", new Quaternion(0.45924f, -0.13722f, 0.73129f, -0.48527f)),
        ("Bip01 R UpperArm", new Quaternion(0.00557f, -0.15574f, 0.80575f, -0.57138f)),
        ("Bip01 R Forearm", new Quaternion(0.25885f, 0.07086f, 0.75458f, -0.59882f)),
        ("Bip01 R Hand", new Quaternion(0.36983f, -0.49841f, -0.54899f, 0.55984f)),
    ];

    /// <summary>
    /// The left wrist on the grip in the pelvis' bind space, and the arm there: shoulder to elbow, elbow to wrist.
    /// </summary>
    static readonly Vector3 Wrist = new(1.8989f, 11.7521f, 1.4955f), UpperWay = new(1.5532f, -2.5161f, 0.4559f), LowerWay = new(-1.9576f, -1.3936f, 2.4139f);
    const int Off = 0, Moving = 1, Idle = 2;

    /// <summary>
    /// How long the arms take to the grip and off it (seconds).
    /// </summary>
    internal static bool HandOnHilt = true;      // the idle with the hand on the grip: optional

    /// <summary>
    /// Walking and running keep their own arm swing, whole: the left arm is only turned out sideways about the shoulder (degrees),
    /// so the hand passes beside the hilt.
    /// </summary>
    const float ArmOut = 16f;
    const float ToGrip = 0.45f, OffGrip = 0.18f;

    sealed class Stance { public volatile int Mode; public int Shown; public bool Known; public Matrix4x4 Hips; public Vector3 Shoulder; public float Weight; public double Time = -1; }

    static ModContext? s_context;
    static object? s_mesh;
    static bool s_off;
    static int s_frame;
    static readonly ConditionalWeakTable<object, object> s_looks = [];
    static volatile Dictionary<long, Stance> s_stances = [];
    static FieldInfo? s_asset, s_key, s_poses, s_drawn, s_ranged, s_hidden;

    public static void Start(ModContext context)
    {
        s_context = context;
        context.AddPoseModifier(new HipMount());
        var tuck = AccessTools.TypeByName("Meitou.Game.Rendering.Characters.ArmourClipFix");
        var fit = tuck is null ? null : AccessTools.Method(tuck, "ForPart");
        if (fit is null || !fit.GetParameters().Any(p => p.Name == "part" && p.ParameterType == typeof(CharacterPart)))
            context.LogError("ArmourClipFix.ForPart not as expected: the scabbard may be drawn in under the armour.");
        else context.Harmony.Patch(fit, prefix: new HarmonyMethod(typeof(HipMount), nameof(NotTucked)));
    }

    /// <summary>
    /// The client tucks leg items in under a coat; the scabbard hangs outside of it.
    /// </summary>
    static bool NotTucked(CharacterPart part) => !part.Mesh.EndsWith(ScabbardFile, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// After a character mesh is looked up: remembers the scabbard's.
    /// </summary>
    public static void Loaded(string path, object found)
    {
        if (path.EndsWith(ScabbardFile, StringComparison.OrdinalIgnoreCase)) s_mesh = AccessTools.Property(found.GetType(), "Gpu")?.GetValue(found);
    }

    /// <summary>
    /// After a look is built: with the scabbard on, its sheathed Cross goes into it. True when this look has the scabbard.
    /// </summary>
    public static bool Built(object asset, IList parts)
    {
        if (s_off || s_mesh is null) return false;
        try
        {
            object? sword = null;
            bool worn = false;
            foreach (var part in parts)
            {
                if (part is null) continue;
                var type = part.GetType();
                if (ReferenceEquals(AccessTools.Field(type, "Mesh")?.GetValue(part), s_mesh)) worn = true;
                else if (AccessTools.Field(type, "Label")?.GetValue(part) is string label && label.StartsWith("Weapon", StringComparison.Ordinal)
                    && label.Contains(Sword, StringComparison.Ordinal) && AccessTools.Field(type, "InHands")?.GetValue(part) is false
                    && AccessTools.Field(type, "AttachIndex")?.GetValue(part) is >= 0) sword = part;
            }
            if (!worn) return false;
            if (sword is null) return true;
            if (AccessTools.Field(asset.GetType(), "Rig")?.GetValue(asset) is not SkeletonRig rig || rig.Handle(Pelvis) is not int pelvis) return true;
            var t = sword.GetType();
            AccessTools.Field(t, "Bone")!.SetValue(sword, pelvis);
            AccessTools.Field(t, "Offset")!.SetValue(sword, Place);
            AccessTools.Field(t, "SwayGroup")!.SetValue(sword, -1);      // held by the scabbard: it does not swing on its own
            s_looks.AddOrUpdate(asset, asset);
            return true;
        }
        catch (Exception e) { Fail("sword", e); return false; }
    }

    /// <summary>
    /// Every few frames (render thread): which wearers stand idle with the sword in the scabbard.
    /// </summary>
    public static void Frame(Array live, int count)
    {
        if (s_off || s_frame++ % 4 != 0) return;
        try
        {
            Dictionary<long, Stance>? next = null;
            for (int i = 0; i < count; i++)
            {
                var l = live.GetValue(i)!;
                var type = l.GetType();
                s_asset ??= AccessTools.Field(type, "Asset");
                if (s_asset?.GetValue(l) is not { } asset || !s_looks.TryGetValue(asset, out _)) continue;
                s_key ??= AccessTools.Field(type, "Key"); s_poses ??= AccessTools.Field(type, "Poses"); s_drawn ??= AccessTools.Field(type, "WeaponDrawn");
                s_ranged ??= AccessTools.Field(type, "RangedDrawn"); s_hidden ??= AccessTools.Field(type, "WeaponsHidden");
                if (s_key?.GetValue(l) is not long key) continue;
                if (!s_stances.TryGetValue(key, out var stance)) stance = new Stance();
                int mode = Off;
                bool rest = s_drawn?.GetValue(l) is false && s_ranged?.GetValue(l) is false && s_hidden?.GetValue(l) is false;
                if (rest && s_poses?.GetValue(l) is IEnumerable poses)
                {
                    float idle = 0, move = 0, other = 0;
                    foreach (var pose in poses)
                    {
                        if (Clip(pose) is not { } clip) continue;
                        if (clip.Name.StartsWith("idle_stand", StringComparison.OrdinalIgnoreCase)) idle += clip.Weight;
                        else if (IsGait(clip.Name)) move += clip.Weight;
                        else if (!clip.Name.StartsWith("breathing", StringComparison.OrdinalIgnoreCase)) other += clip.Weight;
                    }
                    if (other < 0.35f) mode = move > 0.3f ? Moving : idle > 0.5f && HandOnHilt ? Idle : Off;
                }
                stance.Mode = mode;
                (next ??= [])[key] = stance;
            }
            s_stances = next ?? [];
        }
        catch (Exception e) { Fail("stance", e); }
    }

    static PropertyInfo? s_name, s_weight;
    static (string Name, float Weight)? Clip(object? pose)
    {
        if (pose is null) return null;
        s_name ??= pose.GetType().GetProperty("Animation");
        s_weight ??= pose.GetType().GetProperty("Weight");
        return s_name?.GetValue(pose) is string n && s_weight?.GetValue(pose) is float w ? (n, w) : null;
    }

    /// <summary>
    /// Plain walking and running, upright and with free hands.
    /// </summary>
    static bool IsGait(string clip) => (clip.Contains("walk", StringComparison.OrdinalIgnoreCase) || clip.Contains("run", StringComparison.OrdinalIgnoreCase)
        || clip.Contains("jog", StringComparison.OrdinalIgnoreCase) || clip.Contains("sprint", StringComparison.OrdinalIgnoreCase))
        && !clip.Contains("crouch", StringComparison.OrdinalIgnoreCase) && !clip.Contains("carry", StringComparison.OrdinalIgnoreCase)
        && !clip.Contains("combat", StringComparison.OrdinalIgnoreCase) && !clip.Contains("crawl", StringComparison.OrdinalIgnoreCase);

    public int Priority => 50;

    public bool NeedsRepose(long characterKey) =>
        s_stances.TryGetValue(characterKey, out var s) && (s.Weight is > 0 and < 1 || s.Mode != s.Shown);

    public BonePose? ResolveBonePose(in PoseModifierContext context, BonePose? current)
    {
        if (s_off || current is not null || !s_stances.TryGetValue(context.CharacterKey, out var s)) return current;
        float weight;
        lock (s)
        {
            float dt = s.Time < 0 || context.Snap ? 10 : (float)Math.Clamp(context.MotionSeconds - s.Time, 0, 1);
            s.Time = context.MotionSeconds;
            int mode = s.Known ? s.Mode : Off;
            // from standing to walking the right arm is let go first
            if (s.Shown != mode && s.Weight <= 0) s.Shown = mode;
            s.Weight = Math.Clamp(s.Weight + (s.Shown == mode && mode != Off ? dt / ToGrip : -dt / OffGrip), 0, 1);
            weight = s.Weight;
        }
        if (weight <= 0 || s.Shown == Moving) return current;      // walking and running keep their own arms (ModifyPalette)
        var pose = new BonePose(context.Rig.BoneCount) { Weight = weight * weight * (3 - 2 * weight) };
        Matrix4x4.Decompose(s.Hips, out _, out var hips, out _);
        // the hips and the shoulder as last posed: the hand stays on the grip however the chest turns
        var way = Vector3.Transform(Wrist, s.Hips) - s.Shoulder;
        float upper = UpperWay.Length(), lower = LowerWay.Length(), far = Math.Clamp(way.Length(), MathF.Abs(upper - lower) + 0.05f, (upper + lower) * 0.995f);
        way = Vector3.Normalize(way);
        var pole = Vector3.Transform(UpperWay, hips);
        pole = Vector3.Normalize(pole - way * Vector3.Dot(pole, way));
        float along = (upper * upper - lower * lower + far * far) / (2 * far);
        var elbow = way * along + pole * MathF.Sqrt(MathF.Max(upper * upper - along * along, 0));
        for (int k = 0; k < Arms.Length; k++)
        {
            if (context.Rig.Handle(Arms[k].Bone) is not int h) continue;
            var turn = hips * Arms[k].Turn;
            if (k == 0) turn = FromTo(Vector3.Transform(UpperWay, hips), elbow) * turn;
            if (k == 1) turn = FromTo(Vector3.Transform(LowerWay, hips), way * far - elbow) * turn;
            pose.Set[h] = true;
            pose.Rotation[h] = Quaternion.Normalize(turn);
        }
        return pose;
    }

    /// <summary>
    /// Remembers where the hips and the left shoulder are, for the next pose.
    /// </summary>
    public void ModifyPalette(in PoseModifierContext context, Span<Matrix4x4> palette)
    {
        if (s_off || !s_stances.TryGetValue(context.CharacterKey, out var s) || context.Rig.Handle(Pelvis) is not int p || context.Rig.Handle("Bip01 L UpperArm") is not int u) return;
        float out1;
        Vector3 shoulder = Vector3.Transform(context.Rig.BindPosition[u], palette[u]);
        lock (s) { s.Hips = palette[p]; s.Shoulder = shoulder; s.Known = true; out1 = s.Shown == Moving ? s.Weight * s.Weight * (3 - 2 * s.Weight) : 0; }
        if (out1 <= 0) return;
        if (!Matrix4x4.Decompose(palette[p], out _, out var hips, out _)) return;
        var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, ArmOut * out1 * MathF.PI / 180f);
        var move = Matrix4x4.CreateTranslation(-shoulder) * Matrix4x4.CreateFromQuaternion(hips * turn * Quaternion.Inverse(hips)) * Matrix4x4.CreateTranslation(shoulder);
        var parent = context.Rig.Parent;
        for (int b = 0; b < parent.Length && b < palette.Length; b++)
            for (int up = b, deep = 0; up >= 0 && deep < 24; up = parent[up], deep++)
                if (up == u) { palette[b] *= move; break; }
    }

    /// <summary>
    /// The shortest turn from one direction to another.
    /// </summary>
    static Quaternion FromTo(Vector3 a, Vector3 b)
    {
        a = Vector3.Normalize(a); b = Vector3.Normalize(b);
        var axis = Vector3.Cross(a, b);
        return Quaternion.Normalize(new Quaternion(axis, 1 + Vector3.Dot(a, b)));
    }

    static void Fail(string what, Exception e)
    {
        s_off = true;
        s_context?.LogError($"hip mount ({what}): {e.GetType().Name}: {e.Message}. The sword stays at the back.");
    }
}
