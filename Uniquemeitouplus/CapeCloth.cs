using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Meitou.Data.Characters;
using Meitou.Modding;

namespace UniqueMeitouPLUS;

/// <summary>
/// The carriers' cape as cloth of this mod's own: firm where it sits on the shoulders, loose toward the hem.
/// LEAF makes the cape's bones (the grid LEAF_cloth_cape_r&lt;row&gt;_c&lt;col&gt; of the cape's rig mesh) and skins the cape to them; this only
/// moves those bones, so without LEAF nothing here runs and the cape stays the still mesh. It is display only and runs while a wearer is
/// posed (drawn), once per drawn frame: cloth cannot be stepped every few minutes.
/// </summary>
sealed class CapeCloth : IPoseModifier
{
    // ---- feel (model units: 10 = 1 m; seconds). Row t runs 0 at the pinned shoulder row to 1 at the hem.
    const float Gravity = 98f;            // 9.8 m/s^2
    const float Drag = 1.5f;              // per second, against still air: what makes the cape trail behind a runner
    const float HoldTop = 0.45f;          // pull to the modelled shape per step at the top ...
    const float HoldEnd = 0.30f;          // ... down to HoldHem below this row share
    const float HoldHem = 0.012f;         // while the wearer stands: the cape settles into its modelled bell and train (else it collapses onto the floor)
    const float HoldStill = 25f;          // wearer speed (units/s) at which that hold is gone: moving, the lower cape is free
    const float BendTop = 0.55f;          // resistance to folding at the top ...
    const float BendHem = 0.06f;          // ... and at the hem
    const float Shear = 0.25f;
    const float MaxSpeed = 140f;          // wearer speed the cloth feels at most (fast game speeds, teleports): the rest is carried along
    const float StepSeconds = 1f / 120f;
    const int MaxSteps = 8, Iterations = 4;
    const float GroundClear = 0.12f, GroundGrip = 0.5f;

    /// <summary>
    /// The body's shapes the cape stays outside of: from bone, to bone, radius.
    /// </summary>
    static readonly (string A, string B, float R)[] Body =
    [
        ("Bip01 Pelvis", "Bip01 Spine2", 1.65f), ("Bip01 Spine2", "Bip01 Neck", 1.75f),
        ("Bip01 L Thigh", "Bip01 L Calf", 1.05f), ("Bip01 R Thigh", "Bip01 R Calf", 1.05f),
        ("Bip01 L Calf", "Bip01 L Foot", 0.8f), ("Bip01 R Calf", "Bip01 R Foot", 0.8f),
        ("Bip01 L UpperArm", "Bip01 L Forearm", 0.9f), ("Bip01 R UpperArm", "Bip01 R Forearm", 0.9f),
        ("Bip01 L Forearm", "Bip01 L Hand", 0.75f), ("Bip01 R Forearm", "Bip01 R Hand", 0.75f),
    ];

    /// <summary>
    /// A rig's cape: the cells' bones, where they sit in the binding pose, and the body bones used.
    /// </summary>
    sealed class Grid
    {
        public int Rows, Cols, Anchor;
        public int[] Bone = [];                  // row * Cols + col
        public Vector3[] Bind = [];              // model space
        public Matrix4x4[] BindFrameInverse = [];
        public (int A, int B, float R)[] Caps = [];
    }

    /// <summary>
    /// One wearer's cloth.
    /// </summary>
    sealed class State
    {
        public Vector3[] P = [], Old = [], Target = [], LastTarget = [];
        public Matrix4x4[] Out = [];
        public double Time;
        public float Speed;
        public long Seen;
        public bool Awake, Started;
        public readonly object Gate = new();
    }

    static readonly ConditionalWeakTable<SkeletonRig, Grid> s_grids = new();
    static readonly Grid s_none = new();
    static readonly ConcurrentDictionary<long, State> s_states = new();
    static AccessTools.FieldRef<object, Matrix4x4[]>? s_bones;
    static ModContext? s_context;
    static int s_logged, s_calls;

    [ThreadStatic] static State? t_pending;
    [ThreadStatic] static Grid? t_pendingGrid;

    /// <summary>
    /// After LEAF's own cape and cloth (which run in a patch behind the hook, hence <see cref="Wrote"/>).
    /// </summary>
    public int Priority => 1000;

    /// <summary>
    /// Registers the cloth and the write behind LEAF's.
    /// </summary>
    public static void Start(ModContext context)
    {
        s_context = context;
        context.AddPoseModifier(new CapeCloth());
        var renderer = AccessTools.TypeByName("Meitou.Game.Rendering.Characters.CharacterRenderer");
        var repose = renderer is null ? null : AccessTools.GetDeclaredMethods(renderer).FirstOrDefault(m => m.Name == "Repose" && m.GetParameters().Length == 2);
        var bones = repose is null ? null : AccessTools.Field(repose.GetParameters()[1].ParameterType, "Bones");
        if (repose is null || bones is null || bones.FieldType != typeof(Matrix4x4[]))
        {
            context.LogError("CharacterRenderer.Repose not as expected: the cape is left to LEAF.");
            return;
        }
        s_bones = AccessTools.FieldRefAccess<object, Matrix4x4[]>(bones);
        context.Harmony.Patch(repose, postfix: new HarmonyMethod(typeof(CapeCloth), nameof(Wrote)) { priority = HarmonyLib.Priority.Last });
    }

    /// <summary>
    /// Keeps a wearer posing while his cape still moves (asked on the host thread, per character picked).
    /// </summary>
    public bool NeedsRepose(long characterKey)
    {
        if ((++s_calls & 0x3FFF) == 0) Forget();
        return s_states.TryGetValue(characterKey, out var s) && s.Awake && Environment.TickCount64 - s.Seen < 400;
    }

    /// <summary>
    /// Drops the cloth of wearers not drawn for a while.
    /// </summary>
    static void Forget()
    {
        long now = Environment.TickCount64;
        foreach (var kv in s_states)
            if (now - kv.Value.Seen > 20000) s_states.TryRemove(kv.Key, out _);
    }

    /// <summary>
    /// After the skinning: steps the wearer's cape and writes its bones.
    /// </summary>
    public void ModifyPalette(in PoseModifierContext context, Span<Matrix4x4> palette)
    {
        t_pending = null;
        var rig = context.Rig;
        if (rig is null || rig.BoneCount <= 31) return;
        var grid = s_grids.GetValue(rig, Find);
        if (grid.Rows == 0 || palette.Length < rig.BoneCount) return;

        var state = s_states.GetOrAdd(context.CharacterKey, _ => new State());
        lock (state.Gate)
        {
            Step(grid, state, in context, palette);
            for (int i = 0; i < grid.Bone.Length; i++) palette[grid.Bone[i]] = state.Out[i];
        }
        t_pending = state;
        t_pendingGrid = grid;
    }

    /// <summary>
    /// Behind the pose (and LEAF's write of its cape bones, same thread): the cape's bones once more.
    /// </summary>
    static void Wrote(object __1)
    {
        var state = t_pending;
        var grid = t_pendingGrid;
        t_pending = null;
        if (state is null || grid is null || s_bones is null) return;
        var bones = s_bones(__1);
        if (bones is null) return;
        lock (state.Gate)
        {
            for (int i = 0; i < grid.Bone.Length; i++)
                if (grid.Bone[i] < bones.Length) bones[grid.Bone[i]] = state.Out[i];
        }
    }

    /// <summary>
    /// A rig's cape grid, read once per rig from its bone names; none: an empty grid.
    /// </summary>
    static Grid Find(SkeletonRig rig)
    {
        var cells = new Dictionary<(int R, int C), int>();
        for (int h = 0; h < rig.BoneCount; h++)
        {
            string? name = rig.ByHandle[h]?.Name;
            if (name is null) continue;
            int at = name.IndexOf("cloth_cape_r", StringComparison.Ordinal);
            if (at < 0) continue;
            string[] parts = name[(at + 12)..].Split("_c");
            if (parts.Length == 2 && int.TryParse(parts[0], out int r) && int.TryParse(parts[1], out int c)) cells[(r, c)] = h;
        }
        if (cells.Count == 0) return s_none;
        int rows = cells.Keys.Max(k => k.R) + 1, cols = cells.Keys.Max(k => k.C) + 1;
        if (rows < 3 || cols < 2 || cells.Count != rows * cols || rig.Handle("Bip01 Spine2") is not int anchor)
        {
            Log($"cape grid not usable ({cells.Count} cells, {rows} x {cols}): left to LEAF.");
            return s_none;
        }

        var g = new Grid { Rows = rows, Cols = cols, Anchor = anchor, Bone = new int[rows * cols], Bind = new Vector3[rows * cols], BindFrameInverse = new Matrix4x4[rows * cols] };
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
            {
                g.Bone[r * cols + c] = cells[(r, c)];
                g.Bind[r * cols + c] = rig.BindPosition[cells[(r, c)]];
            }
        for (int i = 0; i < g.Bind.Length; i++)
            g.BindFrameInverse[i] = Matrix4x4.Invert(Frame(g.Bind, rows, cols, i), out var inverse) ? inverse : Matrix4x4.Identity;
        g.Caps = [.. Body.Select(b => (A: rig.Handle(b.A) ?? -1, B: rig.Handle(b.B) ?? -1, b.R)).Where(b => b.A >= 0 && b.B >= 0)];
        Log($"cape cloth on a rig of {rig.BoneCount} bones: {rows} x {cols} cells, {g.Caps.Length} body shapes.");
        return g;
    }

    /// <summary>
    /// The sheet's frame at a cell (rows: across, down, out), from its neighbours.
    /// </summary>
    static Matrix4x4 Frame(Vector3[] p, int rows, int cols, int i)
    {
        int r = i / cols, c = i % cols;
        var down = p[Math.Min(r + 1, rows - 1) * cols + c] - p[Math.Max(r - 1, 0) * cols + c];
        var across = p[r * cols + Math.Min(c + 1, cols - 1)] - p[r * cols + Math.Max(c - 1, 0)];
        var n = Vector3.Cross(across, down);
        if (n.LengthSquared() < 1e-10f || down.LengthSquared() < 1e-10f) return Matrix4x4.Identity;
        n = Vector3.Normalize(n);
        down = Vector3.Normalize(down);
        across = Vector3.Cross(down, n);
        return new Matrix4x4(across.X, across.Y, across.Z, 0, down.X, down.Y, down.Z, 0, n.X, n.Y, n.Z, 0, 0, 0, 0, 1);
    }

    /// <summary>
    /// Where a bone is now, in model space.
    /// </summary>
    static Vector3 BoneAt(SkeletonRig rig, ReadOnlySpan<Matrix4x4> palette, int h) => Vector3.Transform(rig.BindPosition[h], palette[h]);

    /// <summary>
    /// One drawn frame of a wearer's cape: the time since the last one in steps, then the cells' bone matrices.
    /// </summary>
    static void Step(Grid g, State s, in PoseModifierContext context, ReadOnlySpan<Matrix4x4> palette)
    {
        var rig = context.Rig;
        int n = g.Bone.Length, rows = g.Rows, cols = g.Cols;
        if (s.P.Length != n)
        {
            s.P = new Vector3[n]; s.Old = new Vector3[n]; s.Target = new Vector3[n]; s.LastTarget = new Vector3[n]; s.Out = new Matrix4x4[n];
            s.Started = false;
        }

        // the modelled cape riding the chest rigidly (no body-shape scale: the links keep their lengths), in world space
        var world = context.World;
        var m = palette[g.Anchor];
        var rx = Vector3.Normalize(new Vector3(m.M11, m.M12, m.M13));
        var ry = Vector3.Normalize(new Vector3(m.M21, m.M22, m.M23));
        var rz = Vector3.Normalize(new Vector3(m.M31, m.M32, m.M33));
        var at = BoneAt(rig, palette, g.Anchor);
        var anchorBind = rig.BindPosition[g.Anchor];
        float scale = new Vector3(world.M11, world.M12, world.M13).Length();
        if (!(scale > 1e-4f) || !Matrix4x4.Invert(world, out var toModel)) return;
        for (int i = 0; i < n; i++)
        {
            var o = g.Bind[i] - anchorBind;
            s.Target[i] = Vector3.Transform(at + rx * o.X + ry * o.Y + rz * o.Z, world);
        }

        double now = context.MotionSeconds;
        float dt = (float)(now - s.Time);
        s.Time = now;
        s.Seen = Environment.TickCount64;
        bool restart = !s.Started || context.Snap || context.IsPortrait || !(dt > 0) || dt > 0.3f;
        if (!restart)
        {   // a wearer faster than the cloth may feel (fast game speeds, a teleport): the excess is carried along
            var moved = s.Target[0] - s.LastTarget[0];
            s.Speed += (moved.Length() / (scale * dt) - s.Speed) * MathF.Min(1, dt * 4);
            float limit = MaxSpeed * scale * dt, length = moved.Length();
            if (length > limit * 6) restart = true;
            else if (length > limit)
            {
                var carry = moved * ((length - limit) / length);
                for (int i = 0; i < n; i++) { s.P[i] += carry; s.Old[i] += carry; s.LastTarget[i] += carry; }
            }
        }
        if (restart)
        {
            s.Target.CopyTo(s.P, 0); s.Target.CopyTo(s.Old, 0); s.Target.CopyTo(s.LastTarget, 0);
            s.Started = true; s.Awake = true; s.Speed = 0;
        }
        else
        {
            Span<Vector3> capA = stackalloc Vector3[g.Caps.Length], capB = stackalloc Vector3[g.Caps.Length];
            for (int k = 0; k < g.Caps.Length; k++)
            {
                capA[k] = Vector3.Transform(BoneAt(rig, palette, g.Caps[k].A), world);
                capB[k] = Vector3.Transform(BoneAt(rig, palette, g.Caps[k].B), world);
            }
            float ground = world.Translation.Y + GroundClear * scale;
            int steps = Math.Clamp((int)MathF.Ceiling(dt / StepSeconds), 1, MaxSteps);
            float h = dt / steps, keep = MathF.Exp(-Drag * h), fastest = 0;
            float holdHem = HoldHem * h * 120f * (1 - Smooth(s.Speed / HoldStill));
            for (int step = 1; step <= steps; step++)
            {
                float share = (float)step / steps;
                for (int i = cols; i < n; i++)
                {
                    var p = s.P[i];
                    var v = (p - s.Old[i]) * keep;
                    s.Old[i] = p;
                    p += v;
                    p.Y -= Gravity * scale * h * h;
                    s.P[i] = p;
                }
                for (int c = 0; c < cols; c++) s.P[c] = s.Old[c] = Vector3.Lerp(s.LastTarget[c], s.Target[c], share);

                for (int it = 0; it < Iterations; it++)
                {
                    for (int r = 1; r < rows; r++)
                    {
                        float t = (float)r / (rows - 1);
                        float hold = holdHem + (HoldTop - holdHem) * (1 - Smooth(t / HoldEnd)), bend = BendTop + (BendHem - BendTop) * Smooth(t / 0.8f);
                        for (int c = 0; c < cols; c++)
                        {
                            int i = r * cols + c;
                            Link(g, s, i, i - cols, 1f, scale, r - 1 == 0);
                            if (c > 0) Link(g, s, i, i - 1, 1f, scale, false);
                            if (c > 0) Link(g, s, i, i - cols - 1, Shear, scale, r - 1 == 0);
                            if (c + 1 < cols) Link(g, s, i, i - cols + 1, Shear, scale, r - 1 == 0);
                            if (r > 1) Link(g, s, i, i - 2 * cols, bend, scale, r - 2 == 0);
                            if (c > 1) Link(g, s, i, i - 2, bend, scale, false);
                            if (hold > 0)
                            {
                                var want = Vector3.Lerp(s.LastTarget[i], s.Target[i], share);
                                s.P[i] += (want - s.P[i]) * (hold / Iterations);
                            }
                        }
                    }
                    for (int i = cols; i < n; i++)
                    {
                        var p = s.P[i];
                        for (int k = 0; k < g.Caps.Length; k++) p = Outside(p, capA[k], capB[k], g.Caps[k].R * scale);
                        if (p.Y < ground)
                        {   // on the floor: it drags
                            p.Y = ground;
                            p.X += (s.Old[i].X - p.X) * GroundGrip;
                            p.Z += (s.Old[i].Z - p.Z) * GroundGrip;
                        }
                        s.P[i] = p;
                    }
                }
                // no column longer than it is (a cell never further from the one above than 1.1 links)
                for (int r = 1; r < rows; r++)
                    for (int c = 0; c < cols; c++)
                    {
                        int i = r * cols + c;
                        var d = s.P[i] - s.P[i - cols];
                        float most = (g.Bind[i] - g.Bind[i - cols]).Length() * scale * 1.1f, len = d.Length();
                        if (len > most) s.P[i] = s.P[i - cols] + d * (most / len);
                    }
                if (step == steps)
                    for (int i = cols; i < n; i++) fastest = MathF.Max(fastest, (s.P[i] - s.Old[i]).LengthSquared());
            }
            s.Awake = fastest > 0.02f * 0.02f * scale * scale;
            for (int i = 0; i < n; i++)
                if (!float.IsFinite(s.P[i].X + s.P[i].Y + s.P[i].Z)) { s.Started = false; break; }
            s.Target.CopyTo(s.LastTarget, 0);
            if (!s.Started) { s.Target.CopyTo(s.P, 0); s.Target.CopyTo(s.Old, 0); s.Started = true; }
        }

        // the cells' bones: each turned as the sheet lies there, placed on its cell (model space)
        Span<Vector3> model = stackalloc Vector3[n];
        for (int i = 0; i < n; i++) model[i] = Vector3.Transform(s.P[i], toModel);
        var cells = model.ToArray();
        for (int i = 0; i < n; i++)
        {
            var turn = g.BindFrameInverse[i] * Frame(cells, rows, cols, i);
            turn.Translation = cells[i] - Vector3.TransformNormal(g.Bind[i], turn);
            s.Out[i] = turn;
        }
    }

    /// <summary>
    /// Brings two cells toward their modelled distance by <paramref name="strength"/>; a pinned cell does not move.
    /// </summary>
    static void Link(Grid g, State s, int i, int j, float strength, float scale, bool pinned)
    {
        var d = s.P[i] - s.P[j];
        float len = d.Length();
        if (len < 1e-6f) return;
        float rest = (g.Bind[i] - g.Bind[j]).Length() * scale;
        var move = d * ((len - rest) / len * strength);
        if (pinned) s.P[i] -= move;
        else { s.P[i] -= move * 0.5f; s.P[j] += move * 0.5f; }
    }

    /// <summary>
    /// A point pushed out of a rounded bar.
    /// </summary>
    static Vector3 Outside(Vector3 p, Vector3 a, Vector3 b, float radius)
    {
        var ab = b - a;
        float along = Math.Clamp(Vector3.Dot(p - a, ab) / MathF.Max(ab.LengthSquared(), 1e-8f), 0, 1);
        var from = p - (a + ab * along);
        float d2 = from.LengthSquared();
        if (d2 >= radius * radius || d2 < 1e-10f) return p;
        return p + from * (radius / MathF.Sqrt(d2) - 1);
    }

    /// <summary>
    /// 0 to 1, eased.
    /// </summary>
    static float Smooth(float x)
    {
        x = Math.Clamp(x, 0, 1);
        return x * x * (3 - 2 * x);
    }

    /// <summary>
    /// A line in the log, the first few only.
    /// </summary>
    static void Log(string text)
    {
        if (Interlocked.Increment(ref s_logged) <= 8) s_context?.Log(text);
    }
}
