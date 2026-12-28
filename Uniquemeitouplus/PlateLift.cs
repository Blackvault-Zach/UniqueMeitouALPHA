using System.Numerics;
using Meitou.Data.Characters;

namespace UniqueMeitouPLUS;

/// <summary>
/// The carriers' plates that plain skinning puts in the way of a limb, moved through the chest mesh's offset slot (<see cref="SkirtCloth"/>): the
/// shoulder plates turn with the shoulder in one piece, whichever way the arm goes, so the arm comes out under them and not through them; the thigh plates slide together
/// toward the knee as the thigh comes up, so they stay under the belt and the skirt; the hip plates hang on
/// the skirt and lie on it however it moves. Which vertices: <c>&lt;mesh&gt;.plates</c> beside the mesh
///. Without it, or without the slot, the plates ride their bones as skinned.
/// </summary>
static class PlateLift
{
    const float Idle = 10f, Follow = 0.85f, FollowTo = 90f, FollowHigh = 0.85f;      // the shoulder plates turn with the arm by this share, from here (degrees of swing) by the lower one
    const float CloseFrom = 70f, CloseTo = 115f, CloseTop = -0.9f, CloseLow = 0.5f, CloseTight = 0.8f, CloseRest = 0.4f;      // an arm going up: the shell's lower part draws in around it, from this swing to this, between these places along the arm, down to this radius (what stands out further keeps this share)
    const float FlexFrom = 12f, FlexTo = 70f;                // degrees the thigh comes up: from here, to here the thigh plates slide together
    const float SlideMost = 0.42f, TuckTop = 0.24f, TuckLow = 0.1f, TuckFrom = 2f, TuckTo = 16f;          // by this share of their length, and this much nearer to the leg

    const float BeltRow = 9.75f;                             // the hip plates whose middle is above this (standing) are the belt's own row

    /// <summary>
    /// The plates' vertices: which plate group (0, 1 shoulder left, right; 2, 3 thigh left, right; 10 and on a hip plate each), place and normal in that group's space, share.
    /// </summary>
    internal static IReadOnlyList<int> Vertices => s_vertex;
    static int[] s_vertex = [], s_group = [];
    static Vector3[] s_at = [], s_normal = [];
    static float[] s_share = [];
    static bool[] s_atBelt = [];                             // its top row, held by the belt: it tips only a little
    static (int Panel, int Point)[] s_fasten = [];             // plates 10 and on: hanging on the skirt, where
    static readonly Vector3[] s_rest = new Vector3[4];       // the limb's direction as he stands: arms in the collarbone's bind space, thighs in the pelvis's

    /// <summary>
    /// Reads the plates (missing: nothing moves). <paramref name="binds"/>: the mesh's vertices as the client has them.
    /// </summary>
    internal static void Load(string path, Vector3[] binds, IReadOnlyList<(Vector3[] Sheet, int Cols)> sheets)
    {
        if (!File.Exists(path)) { VertexCloth.Log("plates: no file, they ride their bones."); return; }
        using var file = new BinaryReader(File.OpenRead(path));
        Vector3 Vec() => new(file.ReadSingle(), file.ReadSingle(), file.ReadSingle());
        if (file.ReadInt32() != 2) throw new InvalidDataException("plates file not as expected");
        for (int k = 0; k < 4; k++) s_rest[k] = Vec();
        s_fasten = new (int, int)[file.ReadInt32()];
        s_atBelt = new bool[s_fasten.Length];
        for (int k = 0; k < s_fasten.Length; k++)
        {
            var middle = Vec();
            s_fasten[k] = SkirtCloth.Fasten(middle, sheets);
            s_atBelt[k] = middle.Y > BeltRow;
        }
        int count = file.ReadInt32();
        var where = new Dictionary<(int, int, int), (int Group, float Share, Vector3 At, Vector3 Normal)>(count);
        for (int i = 0; i < count; i++)
        {
            var bind = Vec();
            where[SkirtCloth.Key(bind)] = (file.ReadInt32(), file.ReadSingle(), Vec(), Vec());
        }
        var vertex = new List<int>(); var group = new List<int>(); var share = new List<float>(); var at = new List<Vector3>(); var normal = new List<Vector3>();
        for (int v = 0; v < binds.Length; v++)
            if (where.TryGetValue(SkirtCloth.Key(binds[v]), out var p)) { vertex.Add(v); group.Add(p.Group); share.Add(p.Share); at.Add(p.At); normal.Add(p.Normal); }
        s_group = [.. group]; s_share = [.. share]; s_at = [.. at]; s_normal = [.. normal]; s_vertex = [.. vertex];
        VertexCloth.Log($"plates: {vertex.Count} vertices of {count} listed.");
    }

    /// <summary>
    /// The plates' offsets for this pose, into the buffer being built.
    /// </summary>
    internal static void Shape(SkeletonRig rig, Matrix4x4[] palette, uint[] words, int[] skins, Matrix4x4[] unskin, Vector3[] binds, Matrix4x4 hips)
    {
        if (s_vertex.Length == 0) return;
        var frame = new Matrix4x4[4];
        var joint = new Vector3[4];
        var axis = new Vector3[4];
        var angle = new float[4];
        var length = new float[4];
        var close = new float[2];
        var turned = new Quaternion[2, 3];      // the shoulder plates' turn: dome, first and second lame
        for (int k = 0; k < 4; k++)
        {
            string side = (k & 1) == 0 ? "L" : "R";
            string parent = k < 2 ? $"Bip01 {side} Clavicle" : "Bip01 Pelvis", limb = k < 2 ? "UpperArm" : "Thigh", end = k < 2 ? "Forearm" : "Calf";
            if (rig.Handle(parent) is not int hp || rig.Handle($"Bip01 {side} {limb}") is not int hl || rig.Handle($"Bip01 {side} {end}") is not int he
                || !Matrix4x4.Invert(palette[hp], out var toParent)) return;
            var way = Vector3.TransformNormal(VertexCloth.BoneAt(rig, palette, he) - VertexCloth.BoneAt(rig, palette, hl), toParent);
            if (!(way.LengthSquared() > 1e-8f)) return;
            way = Vector3.Normalize(way);
            angle[k] = MathF.Acos(Math.Clamp(Vector3.Dot(way, s_rest[k]), -1, 1)) * 180f / MathF.PI;
            if (k < 2)
            {
                frame[k] = palette[hp];
                joint[k] = Vector3.Transform(VertexCloth.BoneAt(rig, palette, hl), toParent);
                var cross = Vector3.Cross(s_rest[k], way);
                axis[k] = cross.LengthSquared() > 1e-8f ? Vector3.Normalize(cross) : Vector3.UnitZ;
                float a = MathF.Max(0, angle[k] - Idle), lift = MathF.Min(a, FollowTo) * Follow + MathF.Max(0, a - FollowTo) * FollowHigh;
                close[k] = Ease((angle[k] - CloseFrom) / (CloseTo - CloseFrom));
                lift = float.Lerp(lift, angle[k] / 1.1f, close[k]);      // and lies along it
                for (int part = 0; part < 3; part++) turned[k, part] = Turn(s_rest[k], way, axis[k], angle[k], lift * (1 + 0.05f * part));
            }
            else
            {
                frame[k] = palette[hl];
                joint[k] = rig.BindPosition[hl];
                var along = rig.BindPosition[he] - joint[k];
                length[k] = along.Length();
                axis[k] = along / length[k];
            }
        }
        var hung = new Matrix4x4[s_fasten.Length];
        for (int k = 0; k < hung.Length; k++) hung[k] = SkirtCloth.Carried(s_fasten[k].Panel, s_fasten[k].Point, s_atBelt[k], hips);
        if (VertexCloth.s_scabbard) OnScabbard(hung, hips);
        Parallel.For(0, 8, part =>
        {
            int from = (int)((long)s_vertex.Length * part / 8), to = (int)((long)s_vertex.Length * (part + 1) / 8);
            for (int j = from; j < to; j++)
            {
                int v = s_vertex[j], k = s_group[j];
                Vector3 at = s_at[j], normal = s_normal[j];
                if (k >= 10) { }      // hangs on the cloth: moved with it below
                else if (k < 2)
                {
                    var turn = turned[k, s_share[j] < 1.02f ? 0 : s_share[j] < 1.07f ? 1 : 2];
                    var from1 = at - joint[k];
                    if (close[k] > 0)
                    {
                        // the normal goes with the shape: two directions along the surface, drawn in as well
                        var u = Vector3.Normalize(Vector3.Cross(normal, MathF.Abs(normal.X) < 0.7f ? Vector3.UnitX : Vector3.UnitY)) * 0.01f;
                        var w1 = Vector3.Cross(normal, u);
                        var here = DrawIn(from1, s_rest[k], close[k]);
                        var bent = Vector3.Cross(DrawIn(from1 + u, s_rest[k], close[k]) - here, DrawIn(from1 + w1, s_rest[k], close[k]) - here);
                        if (bent.LengthSquared() > 1e-14f) normal = Vector3.Normalize(bent);
                        from1 = here;
                    }
                    at = joint[k] + Vector3.Transform(from1, turn);
                    normal = Vector3.Transform(normal, turn);
                }
                else
                {
                    float up = Ease((angle[k] - FlexFrom) / (FlexTo - FlexFrom));
                    float tuck = Ease((angle[k] - TuckFrom) / (TuckTo - TuckFrom));
                    if (tuck <= 0) { words[v * 4] = words[v * 4 + 1] = words[v * 4 + 2] = 0; words[v * 4 + 3] = 0x80008000u; continue; }
                    float t = Vector3.Dot(at - joint[k], axis[k]);
                    var out1 = at - joint[k] - axis[k] * t;
                    float low = length[k] * 0.9f;
                    t = low - (low - t) * (1 - SlideMost * up);
                    at = joint[k] + axis[k] * t + out1 * (1 - tuck * float.Lerp(TuckLow, TuckTop, Math.Clamp((low - t) / (length[k] * 0.4f), 0, 1)));
                }
                ref readonly var back = ref unskin[skins[v]];
                ref readonly var own = ref k >= 10 ? ref hung[k - 10] : ref frame[k];
                var delta = Vector3.Transform(Vector3.Transform(at, own), back) - binds[v];
                normal = Vector3.TransformNormal(Vector3.TransformNormal(normal, own), back);
                words[v * 4] = BitConverter.SingleToUInt32Bits(delta.X);
                words[v * 4 + 1] = BitConverter.SingleToUInt32Bits(delta.Y);
                words[v * 4 + 2] = BitConverter.SingleToUInt32Bits(delta.Z);
                words[v * 4 + 3] = VertexCloth.Oct(normal);
            }
        });
    }

    const float StrapLong = 1.6f;      // the strap goes on above the scabbard's mouth by this much

    /// <summary>
    /// A hip plate that swings out into the scabbard rests on its inner face: moved by just as much as it would be inside or past it.
    /// </summary>
    static void OnScabbard(Matrix4x4[] hung, Matrix4x4 hips)
    {
        if (!Matrix4x4.Invert(hips, out var toHips)) return;
        var axis = HipMount.BarB - HipMount.BarA;
        float length = axis.Length();
        axis /= length;
        var wide = Vector3.Normalize(HipMount.BarWide - axis * Vector3.Dot(HipMount.BarWide, axis));
        var thin = Vector3.Cross(axis, wide);
        Span<float> need = stackalloc float[hung.Length];
        for (int j = 0; j < s_vertex.Length; j += 7)
        {
            int k = s_group[j] - 10;
            if (k < 0) continue;
            var d = Vector3.Transform(Vector3.Transform(s_at[j], hung[k]), toHips) - HipMount.BarA;
            float along = Vector3.Dot(d, axis), v = Vector3.Dot(d, thin);
            if (along < -StrapLong || along > length || MathF.Abs(Vector3.Dot(d, wide)) > HipMount.HalfWide || v < -3 || v > HipMount.HalfThick) continue;
            need[k] = MathF.Max(need[k], HipMount.HalfThick + 0.02f - v);
        }
        for (int k = 0; k < hung.Length; k++)
            if (need[k] > 0) hung[k].Translation += Vector3.TransformNormal(thin * need[k], hips);
    }

    /// <summary>
    /// The shoulder plate's turn (collarbone space). Low and forward or back it is the arm's own swing. An arm going up in front takes the plate over
    /// backwards about the shoulder's side-to-side axis, its outer face staying outside: by the shortest way it tipped over inwards and stood open.
    /// </summary>
    static Quaternion Turn(Vector3 rest, Vector3 way, Vector3 axis, float angle, float lift)
    {
        if (angle < 1e-3f || lift <= 0) return Quaternion.Identity;
        float part = lift / angle, side = MathF.Sign(rest.X);
        var shortest = Quaternion.CreateFromAxisAngle(axis, lift * MathF.PI / 180f);
        var (f0, o0) = Split(rest, side);
        var (f1, o1) = Split(way, side);
        var steady = Quaternion.Normalize(Frame(f0 + (f1 - f0) * part, o0 + (o1 - o0) * part, side) * Quaternion.Inverse(Frame(f0, o0, side)));
        // straight out to the side "forward" means nothing: there the shortest way
        float flat = MathF.Sqrt(way.Y * way.Y + way.Z * way.Z);
        return Quaternion.Slerp(shortest, steady, Ease((flat - 0.3f) / 0.4f));
    }

    /// <summary>A place on the shoulder's shell (from the joint) drawn in to the arm: the dome's top stays, the rim and the lames close around the sleeve.</summary>
    static Vector3 DrawIn(Vector3 at, Vector3 arm, float close)
    {
        float t = Vector3.Dot(at, arm);
        var away = at - arm * t;
        float r = away.Length();
        if (r <= CloseTight) return at;
        float share = close * Ease((t - CloseTop) / (CloseLow - CloseTop));
        return arm * t + away * (float.Lerp(r, CloseTight + (r - CloseTight) * CloseRest, share) / r);
    }

    /// <summary>How far an arm is swung forward and up from hanging, and how far out to its side (radians).</summary>
    static (float Forward, float Out) Split(Vector3 way, float side)
    {
        float forward = MathF.Atan2(way.Z, -way.Y);
        if (forward < -1.9f) forward += MathF.Tau;      // up and a little behind the head came from the front
        return (forward, MathF.Asin(Math.Clamp(way.X * side, -1, 1)));
    }

    static Quaternion Frame(float forward, float outward, float side) =>
        Quaternion.CreateFromAxisAngle(Vector3.UnitX, -forward) * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, side * outward);

    static float Ease(float t) { t = Math.Clamp(t, 0, 1); return t * t * (3 - 2 * t); }
}
