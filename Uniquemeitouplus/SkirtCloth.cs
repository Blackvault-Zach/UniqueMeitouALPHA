using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using Meitou.Data.Characters;
using Meitou.Data.Ogre;
using Meitou.Game.Rendering.Frame;
using Meitou.Game.Rendering.Gpu;
using Meitou.Modding;

namespace UniqueMeitouPLUS;

/// <summary>
/// The carriers' tabard-skirt as heavy cloth: each panel hangs from the belt, straight down however the hips lean, and only a leg in the way moves
/// it - the leg pushes it out, the part below hangs on from there, and it comes back slowly when the leg has gone. No swing, no flutter, no wind.
/// Same offset slot as the cape (<see cref="VertexCloth"/>, whose hooks call in here), on the chest's mesh; the panels come from
/// <c>&lt;mesh&gt;.sheets</c> beside it. Without this the panels ride the thighs as plain skinned cloth.
/// </summary>
sealed class SkirtCloth : IPoseModifier
{
    const string ChestFile = "phoenix_chest.mesh";

    // ---- feel (model units: 10 = 1 m; seconds)
    const float Skin = 0.12f;             // kept clear of the leg
    const float PushSpeed = 150f;         // the fastest a leg pushes a panel out (units a second): eased, yet a running knee does not come through
    const float ReturnSpeed = 1.5f, ReturnRate = 1.2f;    // back when the leg has gone: at least this fast, and this share of the way a second. Slow: running, a panel keeps the shape the strides give it and does not pump with each one
    const float RearCalf = 0.5f, RearPush = 45f;          // at his back the lower leg is this much thinner to the cloth and pushes this slowly: a heel kicking up does not throw the panels out
    const float Spread = 0.55f;            // a push carries over to the points beside it by this much: the panel stays a sheet
    const float Wider = 1.35f;             // and it does not stretch sideways beyond this: an edge a leg throws out takes the rest of the panel along
    const float Farthest = 7f, Floor = 0.12f;
    const float KneeWing = 1.35f;
    const float FrontPush = 320f;         // the same at his front, where the knee plates come up
    const float BeltTilt = 0.6f, Seat = 0.09f, BeltSeat = 0.2f;         // radians a plate of the belt's own row may tip off the hips
    const float KneeR = 1.62f;            // the knee plate, round the knee joint
    const float BiasGone = 25f;           // degrees of leg swing after which the modelled nearness to the leg no longer counts

    sealed class Panel
    {
        public VertexCloth.Cloth C = new();
        public int Pin;
        public Vector3[] Out = [];            // per point: the way out from the body (standing, level)
        public float[] Push = [];             // per point: how far it is pushed out beyond the point above it
        public Vector3[] P = [], U = [], N = [];
        public int[] Vertex = [];             // the mesh's vertex per placed vertex
        public float[] Want = [];
        public float[] Lift = [], Eased = [];      // per point: how far it is raised off the panel beside it
        public float[] Bias = [];             // per point: the push it would get standing
        public Vector3[] Shown = [];          // the panel as drawn: a little smoother down each line than it hangs
    }

    static string? s_path;
    static object? s_gpuMesh, s_part;
    static int s_loading;
    static volatile Panel[]? s_panels;
    static Matrix4x4 s_fromStanding;      // standing shape -> the pelvis's own space
    static float s_thigh, s_calf;
    static int s_pelvis;
    static int[] s_legs = [];             // thigh, calf, foot: left, right
    static uint[] s_bones = [];
    static Vector4[] s_weights = [];
    static Vector3[] s_bind = [];
    static (DeviceBuffer, uint) s_sent;
    static (int First, int Count)[] s_ranges = [];              // the stretches of the mesh with vertices that move
    static int[] s_skin = [];                                   // per vertex that is moved: which of the bone mixes below carries it (-1: not moved)
    static (uint Bones, Vector4 Weights)[] s_mixes = [];
    static Matrix4x4[] s_unskin = [];                           // per bone mix: model space back to the bind pose, this frame
    static uint[] s_build = [], s_ready = [];
    static readonly object s_gate = new();
    static bool s_dirty, s_started, s_awake;
    static double s_time;
    static readonly Vector3[] s_standLeg = new Vector3[2];      // the thighs' directions as he stands
    static readonly float[] s_level = new float[2];             // how level each thigh lies now: 0 upright, 1 level (sitting, crouching)
    static float s_near = 1;               // how much of the modelled nearness counts now
    static long s_ticks, s_runs, s_seen;
    static float s_upright = 1, s_cx, s_cz;
    const float UprightRate = 1.2f, LyingSag = 0.9f;      // a second from lying to standing behaviour; how much a lying panel sags

    /// <summary>
    /// How far out the skirt reaches now, for the cape to stay outside it: as he stands (ToStanding takes model space there, so it holds lying too), by the way round its middle
    /// (<see cref="WallRound"/> steps) and height (cells of <see cref="WallCell"/> from the floor). Null before the first frame.
    /// </summary>
    internal sealed class SkirtWall { public float[] Reach = new float[WallRound * WallHigh]; public float[] X = new float[WallHigh], Z = new float[WallHigh]; public Matrix4x4 ToStanding, FromStanding; }
    internal static volatile SkirtWall? Wall;
    internal static volatile (Vector3 A, Vector3 B)[] Hems = [];      // each panel's lower edge as drawn, corner to corner (model space): the drawn cape stays behind them
    internal const int WallRound = 40, WallHigh = 26;
    internal const float WallCell = 0.5f, NoWall = -1e9f;

    /// <summary>
    /// How far out from its middle the skirt reaches toward a place (model space), or <see cref="NoWall"/>.
    /// </summary>
    internal static float WallAt(SkirtWall wall, float x, float y, float z, out float cx, out float cz)
    {
        float fy = y / WallCell;
        int iy = (int)MathF.Floor(fy), near = Math.Clamp((int)MathF.Round(fy), 0, WallHigh - 1);
        cx = wall.X[near]; cz = wall.Z[near];      // the skirt's own middle at that height: leaning hips do not move it off the cloth
        if (iy < 0 || iy >= WallHigh - 1) return NoWall;
        float fa = (MathF.Atan2(x - cx, z - cz) / MathF.Tau + 0.5f) * WallRound;
        int ia = (int)MathF.Floor(fa);
        float sa = fa - ia, sy = fy - iy, sum = 0, weight = 0;
        for (int k = 0; k < 4; k++)
        {
            float v = wall.Reach[(iy + (k >> 1)) * WallRound + ((ia + (k & 1)) % WallRound + WallRound) % WallRound];
            if (v <= NoWall * 0.5f) continue;
            float w = ((k & 1) == 1 ? sa : 1 - sa) * ((k >> 1) == 1 ? sy : 1 - sy);
            sum += v * w; weight += w;
        }
        return weight > 0.05f ? sum / weight : NoWall;
    }

    // ---------------------------------------------------------------- called by VertexCloth's hooks

    /// <summary>
    /// A character mesh was looked up: remembers the chest's.
    /// </summary>
    internal static void Loaded(string path, object result)
    {
        if (!path.EndsWith(ChestFile, StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            s_gpuMesh = HarmonyLib.AccessTools.Property(result.GetType(), "Gpu")?.GetValue(result);
            s_path = path;
        }
        catch (Exception e) { VertexCloth.Fail("skirt mesh", e); }
    }

    /// <summary>
    /// A part of a look being built: remembers the chest's.
    /// </summary>
    internal static void Built(object part, object? mesh)
    {
        if (s_gpuMesh is not null && ReferenceEquals(mesh, s_gpuMesh)) s_part = part;
    }

    /// <summary>
    /// Render thread, before the client's own offsets: the newest shape into the chest's slot.
    /// </summary>
    internal static void Upload(IGpuContext gpu, DeviceBuffer buffer)
    {
        s_placing.Wait();
        if (!s_dirty || s_part is null) return;
        if (VertexCloth.s_bases?.GetValue(s_part) is not uint[] { Length: > 0 } bases || (bases[0] & VertexCloth.SlotBit) == 0) return;
        lock (s_gate)
        {
            if (!s_dirty) return;
            s_dirty = false;
            // all of it when the slot is new, after that only the stretches of the mesh that move
            var slot = (buffer, bases[0]);
            var ranges = slot == s_sent ? s_ranges : [(0, s_ready.Length / 4)];
            s_sent = slot;
            using var batch = gpu.Uploads.Begin();
            foreach (var (first, count) in ranges)
                batch.Write(buffer, ((ulong)(bases[0] & ~VertexCloth.SlotBit) + (ulong)first) * 16, MemoryMarshal.AsBytes(s_ready.AsSpan(first * 4, count * 4)));
        }
    }

    // ---------------------------------------------------------------- loading

    /// <summary>
    /// Reads the mesh as the client does and the panels' sheets, and places every panel vertex on its sheet. Once, off the frame.
    /// </summary>
    static void Load(string path, SkeletonRig rig)
    {
        try
        {
            var watch = Stopwatch.StartNew();
            string sheetPath = Path.ChangeExtension(path, ".sheets");
            if (!File.Exists(sheetPath)) throw new FileNotFoundException("no sheets file", sheetPath);
            if (rig.Handle("Bip01 Pelvis") is not int pelvis) throw new InvalidOperationException("no pelvis");
            var legs = new List<int>();
            foreach (string side in (string[])["L", "R"])
                foreach (string bone in (string[])["Thigh", "Calf", "Foot"])
                    legs.Add(rig.Handle($"Bip01 {side} {bone}") is int h ? h : throw new InvalidOperationException("no leg bone"));
            byte[] raw = File.ReadAllBytes(sheetPath);
            int at = 0;
            int Int() { int v = BitConverter.ToInt32(raw, at); at += 4; return v; }
            float Float() { float v = BitConverter.ToSingle(raw, at); at += 4; return v; }
            Vector3 Vec() => new(Float(), Float(), Float());
            if (Int() != 2) throw new InvalidDataException("sheets file not as expected");
            int count = Int();
            var standing = new Matrix4x4(Float(), Float(), Float(), Float(), Float(), Float(), Float(), Float(), Float(), Float(), Float(), Float(), Float(), Float(), Float(), Float());
            if (!Matrix4x4.Invert(standing, out var fromStanding)) throw new InvalidDataException("pelvis matrix");
            float cx = Float(), cz = Float(), thigh = Float(), calf = Float();
            s_cx = cx; s_cz = cz;
            // the legs as he stands: what they push there is the modelled shape itself, and is taken off every push
            Span<Vector3> standA = stackalloc Vector3[4], standB = stackalloc Vector3[4];
            Span<float> standR = [thigh + Skin, calf + Skin, thigh + Skin, calf + Skin];
            for (int side = 0; side < 2; side++)
            {
                Vector3 hip = Vec(), knee = Vec(), ankle = Vec();
                s_standLeg[side] = Vector3.Normalize(knee - hip);
                standA[side * 2] = hip; standB[side * 2] = knee; standA[side * 2 + 1] = knee; standB[side * 2 + 1] = ankle;
            }
            var panels = new Panel[count];
            for (int s = 0; s < count; s++)
            {
                int rows = Int(), cols = Int(), pin = Int();
                if (rows < pin + 2 || cols < 2 || pin < 1) throw new InvalidDataException("sheet not as expected");
                var p = new Panel { Pin = pin };
                var c = p.C;
                c.Rows = rows; c.Cols = cols;
                c.Sheet = new Vector3[rows * cols];
                for (int i = 0; i < c.Sheet.Length; i++) c.Sheet[i] = Vec();
                c.SheetU = new Vector3[rows * cols];
                c.SheetN = new Vector3[rows * cols];
                VertexCloth.Frames(c.Sheet, rows, cols, c.SheetU, c.SheetN);
                p.Out = new Vector3[rows * cols];
                for (int i = 0; i < p.Out.Length; i++)
                {
                    var o = new Vector3(c.Sheet[i].X - cx, 0, c.Sheet[i].Z - cz);
                    p.Out[i] = o.LengthSquared() > 1e-8f ? Vector3.Normalize(o) : Vector3.UnitZ;
                }
                p.Push = new float[rows * cols];
                p.Bias = new float[rows * cols];
                for (int i = cols; i < p.Bias.Length; i++) p.Bias[i] = Clear(c.Sheet[i], p.Out[i], standA, standB, standR, 1 - RearCalf * Math.Clamp(-p.Out[i].Z, 0, 1));
                p.Want = new float[cols];
                p.Shown = new Vector3[rows * cols];
                p.P = new Vector3[rows * cols]; p.U = new Vector3[rows * cols]; p.N = new Vector3[rows * cols];
                panels[s] = p;
            }
            int listed = Int();
            var where = new Dictionary<(int, int, int), int>(listed);
            var standingAt = new Vector3[listed];
            var normalAt = new Vector3[listed];
            var panelOf = new int[listed];
            for (int i = 0; i < listed; i++)
            {
                var bind = Vec();
                standingAt[i] = Vec(); normalAt[i] = Vec(); panelOf[i] = Int();
                where[Key(bind)] = i;
            }

            var mesh = OgreMeshReader.ReadFile(path);
            if (MeshWeld.Enabled) OgreMeshWeld.Apply(mesh);
            var model = Model.Build(mesh, rig.BoneCount, gameBinormals: true);
            if (model.Parts.Count != 1) throw new InvalidDataException($"{model.Parts.Count} submeshes, 1 expected");
            var vertices = model.Parts[0].Vertices;
            int n = vertices.Length;
            var bones = new uint[n];
            var weights = new Vector4[n];
            var binds = new Vector3[n];
            var lists = new List<int>[count];
            var from = new List<int>[count];
            for (int s = 0; s < count; s++) { lists[s] = []; from[s] = []; }
            for (int i = 0; i < n; i++)
            {
                ref readonly var v = ref vertices[i];
                bones[i] = v.Bones; weights[i] = v.Weights; binds[i] = v.Position;
                if (!where.TryGetValue(Key(v.Position), out int listedAt)) continue;
                lists[panelOf[listedAt]].Add(i);
                from[panelOf[listedAt]].Add(listedAt);
            }
            int placed = 0;
            for (int s = 0; s < count; s++)
            {
                var p = panels[s];
                var c = p.C;
                int m = lists[s].Count;
                p.Vertex = [.. lists[s]];
                c.Position = new Vector3[m]; c.Normal = new Vector3[m]; c.Moved = new int[m];
                var share = new float[m];
                for (int j = 0; j < m; j++)
                {
                    c.Position[j] = standingAt[from[s][j]];
                    c.Normal[j] = normalAt[from[s][j]];
                    c.Moved[j] = j;
                    share[j] = 1;
                }
                c.Cell = new int[m]; c.S = new float[m]; c.T = new float[m]; c.Share = new float[m]; c.Off = new Vector3[m]; c.NormalIn = new Vector3[m];
                Parallel.For(0, m, j => VertexCloth.Place(c, j, share));
                placed += m;
            }
            if (placed < listed * 0.9f) throw new InvalidDataException($"only {placed} of {listed} panel vertices found in the mesh");
            var words = new uint[n * 4];
            var words2 = new uint[n * 4];
            for (int i = 0; i < n; i++) words[i * 4 + 3] = words2[i * 4 + 3] = 0x80008000u;      // "normal unchanged"
            s_build = words; s_ready = words2;
            s_bones = bones; s_weights = weights; s_bind = binds;
            s_fromStanding = fromStanding; s_thigh = thigh; s_calf = calf; s_pelvis = pelvis; s_legs = [.. legs];
            PlateLift.Load(Path.ChangeExtension(path, ".plates"), binds, [.. panels.Select(p => (p.C.Sheet, p.C.Cols))]);
            Mixes(n, panels);
            s_panels = panels;
            VertexCloth.Log($"skirt cloth: {Path.GetFileName(path)} {n} vertices, {placed} of {listed} on {count} panels, leg radii {thigh:0.00} {calf:0.00}, {watch.ElapsedMilliseconds} ms.");
        }
        catch (Exception e) { VertexCloth.Fail("skirt load", e); }
    }

    /// <summary>
    /// Finds the bone mixes among the vertices moved here: many share one, and what each needs is worked out once a frame.
    /// </summary>
    static void Mixes(int count, Panel[] panels)
    {
        var skin = new int[count];
        Array.Fill(skin, -1);
        var known = new Dictionary<(uint, Vector4), int>();
        var mixes = new List<(uint, Vector4)>();
        void Add(int v)
        {
            var key = (s_bones[v], s_weights[v]);
            if (!known.TryGetValue(key, out int at)) { known[key] = at = mixes.Count; mixes.Add(key); }
            skin[v] = at;
        }
        foreach (var p in panels) foreach (int v in p.Vertex) Add(v);
        foreach (int v in PlateLift.Vertices) Add(v);
        s_skin = skin; s_mixes = [.. mixes]; s_unskin = new Matrix4x4[mixes.Count];
        var ranges = new List<(int First, int Count)>();
        for (int v = 0; v < count; v++)
        {
            if (skin[v] < 0) continue;
            if (ranges.Count > 0 && v - ranges[^1].First - ranges[^1].Count < 1024) ranges[^1] = (ranges[^1].First, v - ranges[^1].First + 1);
            else ranges.Add((v, 1));
        }
        s_ranges = [.. ranges];
        VertexCloth.Log($"skirt cloth: {mixes.Count} bone mixes, {ranges.Sum(r => r.Count)} of {count} vertices sent a frame in {ranges.Count} stretches.");
    }

    /// <summary>
    /// The way back from model space for every bone mix, this frame.
    /// </summary>
    static void Unskin(Matrix4x4[] palette)
    {
        var mixes = s_mixes; var to = s_unskin;
        Parallel.For(0, 8, part =>
        {
            for (int m = (int)((long)mixes.Length * part / 8), end = (int)((long)mixes.Length * (part + 1) / 8); m < end; m++)
            {
                var (bones, w) = mixes[m];
                var skin = default(Matrix4x4);
                for (int k = 0; k < 4; k++)
                {
                    float share = w[k];
                    int bone = (int)((bones >> (8 * k)) & 255);
                    if (share > 0 && bone < palette.Length) skin += palette[bone] * share;
                }
                to[m] = Back(skin);
            }
        });
    }

    /// <summary>
    /// The inverse of a matrix without perspective.
    /// </summary>
    static Matrix4x4 Back(in Matrix4x4 m)
    {
        Vector3 a = new(m.M11, m.M12, m.M13), b = new(m.M21, m.M22, m.M23), c = new(m.M31, m.M32, m.M33), t = new(m.M41, m.M42, m.M43);
        Vector3 x = Vector3.Cross(b, c), y = Vector3.Cross(c, a), z = Vector3.Cross(a, b);
        float size = Vector3.Dot(a, x);
        if (MathF.Abs(size) < 1e-12f || m.M44 == 0) return Matrix4x4.Identity;
        x /= size; y /= size; z /= size; t /= -m.M44;
        return new Matrix4x4(x.X, y.X, z.X, 0, x.Y, y.Y, z.Y, 0, x.Z, y.Z, z.Z, 0, Vector3.Dot(t, x), Vector3.Dot(t, y), Vector3.Dot(t, z), 1);
    }

    internal static (int, int, int) Key(Vector3 p) => ((int)MathF.Round(p.X * 4000f), (int)MathF.Round(p.Y * 4000f), (int)MathF.Round(p.Z * 4000f));

    // ---------------------------------------------------------------- each drawn frame

    /// <summary>
    /// Before the cape, which stays behind the panels as they hang now.
    /// </summary>
    public int Priority => 1099;

    /// <summary>
    /// Keeps the simulated wearer posing while a panel is still on its way back (host thread).
    /// </summary>
    public bool NeedsRepose(long characterKey) => characterKey == VertexCloth.s_driver && s_awake && Environment.TickCount64 - s_seen < 400;

    /// <summary>
    /// After the skinning, for the wearer the cape is simulated on: the panels, then every panel vertex's offset.
    /// </summary>
    public void ModifyPalette(in PoseModifierContext context, Span<Matrix4x4> palette)
    {
        if (VertexCloth.s_off || context.IsPortrait || context.CharacterKey != VertexCloth.s_driver || s_part is null) return;
        var panels = s_panels;
        if (panels is null)
        {
            if (s_path is { } path && Interlocked.Exchange(ref s_loading, 1) == 0)
            {
                var rig = context.Rig;
                Task.Run(() => Load(path, rig));
            }
            return;
        }
        s_placing.Wait();
        lock (s_gate)
        {
            try
            {
                long t0 = Stopwatch.GetTimestamp();
                if (palette.Length <= s_pelvis) return;
                double now = context.MotionSeconds;
                float dt = (float)(now - s_time);
                s_time = now;
                bool restart = !s_started || context.Snap || dt < -0.05f || dt > 0.3f;
                if (!restart && !(dt > 0)) return;      // the game stands still (paused): so do the panels
                s_started = true;
                s_seen = Environment.TickCount64;

                // how the hips have moved from the standing shape; the way they face; how upright they are
                var hips = s_fromStanding * palette[s_pelvis];
                var ahead = Vector3.TransformNormal(Vector3.UnitZ, hips);
                var turn = Matrix4x4.CreateRotationY(MathF.Atan2(ahead.X, ahead.Z));
                var up = Vector3.TransformNormal(Vector3.UnitY, hips);
                float stands = up.LengthSquared() > 1e-10f ? Math.Clamp((Vector3.Normalize(up).Y - 0.3f) / 0.4f, 0, 1) : 1;
                // eased: going down or getting up, the panels pass slowly from one way of hanging to the other
                s_upright = restart ? stands : s_upright + Math.Clamp(stands - s_upright, -UprightRate * dt, UprightRate * dt);
                float upright = s_upright;

                var rig = context.Rig;
                Vector3[] capA = new Vector3[4], capB = new Vector3[4];
                var capR = new float[4];
                float swing = 0;
                Matrix4x4.Invert(hips, out var toHips);
                for (int side = 0; side < 2; side++)
                {
                    var hip = VertexCloth.BoneAt(rig, palette, s_legs[side * 3]);
                    var knee = VertexCloth.BoneAt(rig, palette, s_legs[side * 3 + 1]);
                    var ankle = VertexCloth.BoneAt(rig, palette, s_legs[side * 3 + 2]);
                    capA[side * 2] = hip; capB[side * 2] = knee; capR[side * 2] = s_thigh + Skin;
                    capA[side * 2 + 1] = knee; capB[side * 2 + 1] = ankle; capR[side * 2 + 1] = s_calf + Skin;
                    var leg = Vector3.TransformNormal(knee - hip, toHips);
                    var thighWay = knee - hip;
                    s_level[side] = thighWay.LengthSquared() > 1e-8f ? Math.Clamp((0.85f - MathF.Abs(Vector3.Normalize(thighWay).Y)) / 0.5f, 0, 1) * upright : 0;
                    if (leg.LengthSquared() > 1e-8f) swing = MathF.Max(swing, MathF.Acos(Math.Clamp(Vector3.Dot(Vector3.Normalize(leg), s_standLeg[side]), -1, 1)) * 180f / MathF.PI);
                }
                s_near = 1 - Math.Clamp((swing - 6f) / (BiasGone - 6f), 0, 1);

                float most = 0;
                var moved = new float[panels.Length];
                Parallel.For(0, panels.Length, s => moved[s] = Hang(panels[s], hips, turn, upright, capA, capB, capR, dt, restart));
                foreach (float m in moved) most = MathF.Max(most, m);
                s_awake = most > 0.01f;
                if (Matrix4x4.Invert(hips, out var toStanding))
                {
                    // measured upright in model space while he stands (the panels hang straight down there), in the hips' space while he lies
                    bool standing = upright > 0.5f;
                    var wall = new SkirtWall { ToStanding = standing ? Matrix4x4.Identity : toStanding, FromStanding = standing ? Matrix4x4.Identity : hips };
                    Array.Fill(wall.Reach, NoWall);
                    Span<int> counts = stackalloc int[WallHigh];
                    foreach (var p in panels)
                        foreach (var point in p.P)
                        {
                            var q = Vector3.Transform(point, wall.ToStanding);
                            int iy = (int)MathF.Round(q.Y / WallCell);
                            if (iy < 0 || iy >= WallHigh) continue;
                            wall.X[iy] += q.X; wall.Z[iy] += q.Z; counts[iy]++;
                        }
                    int last = -1;
                    for (int iy = WallHigh - 1; iy >= 0; iy--)
                        if (counts[iy] > 0) { wall.X[iy] /= counts[iy]; wall.Z[iy] /= counts[iy]; last = iy; }
                        else if (last >= 0) { wall.X[iy] = wall.X[last]; wall.Z[iy] = wall.Z[last]; }
                    for (int iy = 1; iy < WallHigh; iy++)
                        if (counts[iy] == 0 && iy > last && counts[iy - 1] >= 0) { wall.X[iy] = wall.X[iy - 1]; wall.Z[iy] = wall.Z[iy - 1]; }
                    foreach (var p in panels)
                        foreach (var point in p.P)
                        {
                            var q = Vector3.Transform(point, wall.ToStanding);
                            int iy = (int)MathF.Round(q.Y / WallCell);
                            if (iy < 0 || iy >= WallHigh) continue;
                            float dx = q.X - wall.X[iy], dz = q.Z - wall.Z[iy];
                            int ia = (int)MathF.Round((MathF.Atan2(dx, dz) / MathF.Tau + 0.5f) * WallRound) % WallRound;
                            wall.Reach[iy * WallRound + ia] = MathF.Max(wall.Reach[iy * WallRound + ia], MathF.Sqrt(dx * dx + dz * dz));
                        }
                    Wall = wall;
                }

                var palettes = palette.ToArray();
                Parallel.For(0, panels.Length, s => Smooth(panels[s]));
                Layer(panels);
                var hems = new List<(Vector3, Vector3)>(panels.Length * 4);
                foreach (var p in panels)
                {
                    // the lower edge through its middle, a little past the last row (the trim), and at his back the free lower part of both sides
                    int cols = p.C.Cols, end = (p.C.Rows - 1) * cols, free = Math.Max(p.Pin, p.C.Rows * 6 / 10) * cols;
                    Vector3 Low(int k) { var at = p.Shown[end + k]; var way = at - p.Shown[end + k - cols]; return way.LengthSquared() > 1e-8f ? at + Vector3.Normalize(way) * Trim : at; }
                    Vector3 left = Low(0), middle = Low(cols / 2), right = Low(cols - 1);
                    hems.Add((left, middle)); hems.Add((middle, right));
                    if (p.Out[end + cols / 2].Z > 0.3f) continue;
                    hems.Add((p.Shown[free], left)); hems.Add((p.Shown[free + cols - 1], right));
                }
                Hems = [.. hems];
                // the vertices are placed while the cape is worked out: it only needs what stands above
                s_placing = Task.Run(() => PlaceAll(panels, rig, palettes, hips));
                s_ticks += Stopwatch.GetTimestamp() - t0;
                if (++s_runs == 600) VertexCloth.Log($"skirt cloth: {s_ticks * 1000.0 / Stopwatch.Frequency / s_runs:0.00} ms a frame.");
            }
            catch (Exception e) { VertexCloth.Fail("skirt", e); }
        }
    }

    static Task s_placing = Task.CompletedTask;

    /// <summary>
    /// Every vertex of the panels and the plates, into the buffer being built.
    /// </summary>
    static void PlaceAll(Panel[] panels, SkeletonRig rig, Matrix4x4[] palettes, Matrix4x4 hips)
    {
        try
        {
            Unskin(palettes);
            Parallel.For(0, panels.Length, s => Shape(panels[s]));
            PlateLift.Shape(rig, palettes, s_build, s_skin, s_unskin, s_bind, hips);
            // the other buffer still holds the frame before: every panel vertex is rewritten each frame, the rest never changes
            (s_build, s_ready) = (s_ready, s_build);
            s_dirty = true;
        }
        catch (Exception e) { VertexCloth.Fail("skirt vertices", e); }
    }

    /// <summary>
    /// One panel, model space: its top rides the hips; each point below hangs from the one above as modelled (straight down when the hips are
    /// upright), pushed out of the legs. Returns the furthest any point is pushed.
    /// </summary>
    static float Hang(Panel p, Matrix4x4 hips, Matrix4x4 turn, float upright, ReadOnlySpan<Vector3> capA, ReadOnlySpan<Vector3> capB, ReadOnlySpan<float> capR,
        float dt, bool restart)
    {
        var c = p.C;
        int rows = c.Rows, cols = c.Cols;
        var sheet = c.Sheet;
        float most = 0;
        for (int i = 0; i < cols; i++) p.P[i] = Vector3.Transform(sheet[i], hips);
        // under the belt the cloth rides the hips too, but a thigh that comes up level lifts it: it lies over the thigh from the belt on
        for (int r = 1; r < p.Pin; r++)
            for (int k = 0; k < cols; k++)
            {
                int i = r * cols + k;
                var at = Vector3.Transform(sheet[i], hips);
                float level = Level(p.Out[i], sheet[i]);
                float want = 0;
                if (level > 0)
                {
                    var way = Over(Vector3.TransformNormal(p.Out[i], turn), level);
                    want = MathF.Max(0, Clear(at, way, capA, capB, capR, 1) - p.Bias[i] * s_near) * level;
                    at += way * MathF.Min(want, 1.2f);
                }
                p.P[i] = at;
            }
        Span<Vector3> bases = stackalloc Vector3[cols], outs = stackalloc Vector3[cols];
        for (int r = p.Pin; r < rows; r++)
        {
            for (int k = 0; k < cols; k++)
            {
                int i = r * cols + k;
                var down = sheet[i] - sheet[i - cols];
                // lying, the cloth goes with the hips but sags to the ground; it rests on the legs and the floor
                var lying = Vector3.TransformNormal(down, hips);
                float length = lying.Length();
                lying.Y -= LyingSag * length;
                if (lying.LengthSquared() > 1e-10f) lying *= length / lying.Length();
                var hang = Vector3.Lerp(lying, Vector3.TransformNormal(down, turn), upright);
                bases[k] = p.P[i - cols] + hang;
                var way = Vector3.Lerp(Vector3.TransformNormal(p.Out[i], hips), Vector3.TransformNormal(p.Out[i], turn), upright);
                outs[k] = way.LengthSquared() > 1e-10f ? Vector3.Normalize(way) : Vector3.TransformNormal(p.Out[i], turn);
                outs[k] = Over(outs[k], Level(p.Out[i], sheet[i]));
                p.Want[k] = MathF.Max(0, Clear(bases[k], outs[k], capA, capB, capR, 1 - RearCalf * Math.Clamp(-p.Out[i].Z, 0, 1)) - p.Bias[i] * s_near);
            }
            for (int k = 0; k < cols; k++)
            {
                int i = r * cols + k;
                float want = MathF.Max(p.Want[k], Spread * MathF.Max(k > 0 ? p.Want[k - 1] : 0, k + 1 < cols ? p.Want[k + 1] : 0));
                float has = p.Push[i];
                if (restart) has = want;
                else if (want > has) has = MathF.Min(want, has + float.Lerp(float.Lerp(PushSpeed, FrontPush, Math.Clamp(p.Out[i].Z, 0, 1)), RearPush, Math.Clamp(-p.Out[i].Z, 0, 1)) * dt);
                else has = MathF.Max(want, has - MathF.Max(ReturnSpeed * dt, has * (1 - MathF.Exp(-ReturnRate * dt))));
                p.Push[i] = has;
                most = MathF.Max(most, has - want);
                var at = bases[k] + outs[k] * has;
                // the cloth does not stretch: as long as modelled from the point above
                var d = at - p.P[i - cols];
                float len = d.Length(), rest = down_length(sheet, i, cols);
                if (len > 1e-6f) at = p.P[i - cols] + d * (rest / len);
                if (at.Y < Floor) at.Y = Floor;
                p.P[i] = at;
            }
            Narrow(p, r, bases, outs, capA, capB, capR);
        }
        return most;

        static float down_length(Vector3[] sheet, int i, int cols) => (sheet[i] - sheet[i - cols]).Length();
    }

    /// <summary>
    /// One row no wider than the cloth is: of two points too far apart, the one that is out less comes after the other.
    /// </summary>
    static void Narrow(Panel p, int r, Span<Vector3> bases, Span<Vector3> outs, ReadOnlySpan<Vector3> capA, ReadOnlySpan<Vector3> capB, ReadOnlySpan<float> capR)
    {
        int cols = p.C.Cols, at = r * cols;
        var sheet = p.C.Sheet;
        int moved = 0;
        for (int pass = 0; pass < 4; pass++)
        {
            bool any = false;
            for (int n = 1; n < cols; n++)
            {
                int k = (pass & 1) == 0 ? n : cols - n, i = at + k;
                var d = p.P[i] - p.P[i - 1];
                float len = d.Length(), most = (sheet[i] - sheet[i - 1]).Length() * Wider;
                if (len <= most) continue;
                any = true;
                float outA = Vector3.Dot(p.P[i - 1] - bases[k - 1], outs[k - 1]), outB = Vector3.Dot(p.P[i] - bases[k], outs[k]);
                // shared by how far out each is, so that nothing jumps when they change places
                float share = Math.Clamp(0.5f + (outB - outA) * 2, 0, 1);
                d *= (len - most) / len;
                p.P[i - 1] += d * share;
                p.P[i] -= d * (1 - share);
                moved |= 3 << (k - 1);
            }
            if (!any) break;
        }
        if (moved == 0) return;
        for (int k = 0; k < cols; k++)
        {
            if ((moved >> k & 1) == 0) continue;
            int i = at + k;
            var now = p.P[i] + outs[k] * MathF.Max(0, Clear(p.P[i], outs[k], capA, capB, capR, 1 - RearCalf * Math.Clamp(-p.Out[i].Z, 0, 1)) - p.Bias[i] * s_near);
            var d = now - p.P[i - cols];
            float len = d.Length();
            if (len > 1e-6f) now = p.P[i - cols] + d * ((sheet[i] - sheet[i - cols]).Length() / len);
            if (now.Y < Floor) now.Y = Floor;
            p.P[i] = now;
        }
    }

    /// <summary>
    /// How level the thigh is that a point of the skirt lies in front of (0: none).
    /// </summary>
    static float Level(Vector3 way, Vector3 at)
    {
        float left = Math.Clamp(0.5f + (at.X - s_cx) / 1.2f, 0, 1);
        return (s_level[0] * left + s_level[1] * (1 - left)) * Math.Clamp((way.Z + 0.35f) / 0.5f, 0, 1);
    }

    /// <summary>
    /// The way out turned upward for a level thigh: the cloth goes over it, not through its length.
    /// </summary>
    static Vector3 Over(Vector3 way, float level) => level <= 0 ? way : Vector3.Normalize(way + Vector3.UnitY * level);

    /// <summary>
    /// Where a plate fastened to the skirt at a standing place sits: the panel and the point of it that carry the plate.
    /// </summary>
    internal static (int Panel, int Point) Fasten(Vector3 at, IReadOnlyList<(Vector3[] Sheet, int Cols)> sheets)
    {
        var best = (0, 0);
        float near = float.MaxValue;
        for (int s = 0; s < sheets.Count; s++)
            for (int i = 0; i < sheets[s].Sheet.Length; i++)
            {
                float d = (sheets[s].Sheet[i] - at).LengthSquared();
                if (d < near) { near = d; best = (s, i); }
            }
        return best;
    }

    /// <summary>
    /// How the cloth has moved at a point from its standing shape: a rigid move in model space.
    /// </summary>
    internal static Matrix4x4 Carried(int panel, int point, bool atBelt, Matrix4x4 hips)
    {
        var p = s_panels![panel];
        static Matrix4x4 Frame(Vector3 u, Vector3 n, Vector3 at)
        {
            var b = Vector3.Cross(n, u);
            return new Matrix4x4(u.X, u.Y, u.Z, 0, n.X, n.Y, n.Z, 0, b.X, b.Y, b.Z, 0, at.X, at.Y, at.Z, 1);
        }
        Matrix4x4.Invert(Frame(p.C.SheetU[point], p.C.SheetN[point], p.C.Sheet[point]), out var from);
        var move = from * Frame(p.U[point], p.N[point], p.Shown[point]);
        // a little off the cloth, more the further it is from how it stands: the cloth between does not come over the plate's edge
        var outward = p.N[point] * (Vector3.Dot(p.C.SheetN[point], p.Out[point]) >= 0 ? 1 : -1);
        Matrix4x4.Invert(hips, out var toHips);
        float moved = Math.Clamp((Vector3.Transform(p.Shown[point], toHips) - p.C.Sheet[point]).Length() / 0.3f, 0, 1);
        outward *= moved * (atBelt ? BeltSeat : Seat);
        move.Translation += outward;
        if (!atBelt) return move;
        // held by the belt: turned with the hips, and from there only so far toward the cloth
        if (!Matrix4x4.Decompose(hips, out _, out var hipTurn, out _) || !Matrix4x4.Decompose(move, out _, out var turn, out _)) return move;
        float dot = MathF.Min(MathF.Abs(Quaternion.Dot(hipTurn, turn)), 1), angle = 2 * MathF.Acos(dot);
        if (angle > BeltTilt) turn = Quaternion.Slerp(hipTurn, turn, BeltTilt / angle);
        return Matrix4x4.CreateTranslation(-p.C.Sheet[point]) * Matrix4x4.CreateFromQuaternion(turn) * Matrix4x4.CreateTranslation(p.Shown[point] + outward);
    }

    /// <summary>
    /// How far a point must go along <paramref name="way"/> to be out of every leg; the lower legs <paramref name="calf"/> times as thick.
    /// </summary>
    static float Clear(Vector3 point, Vector3 way, ReadOnlySpan<Vector3> capA, ReadOnlySpan<Vector3> capB, ReadOnlySpan<float> capR, float calf)
    {
        float far = 0;
        for (int pass = 0; pass < 5; pass++)
        {
            var p = point + way * far;
            float add = 0;
            for (int k = 0; k < capA.Length; k++)
            {
                var ab = capB[k] - capA[k];
                float along = Math.Clamp(Vector3.Dot(p - capA[k], ab) / MathF.Max(ab.LengthSquared(), 1e-8f), 0, 1);
                var from = p - (capA[k] + ab * along);
                float d = from.Length();
                float radius = (k & 1) == 1 ? capR[k] * calf : capR[k];      // odd = a lower leg
                if ((k & 1) == 0) radius = float.Lerp(radius, KneeR + Skin, Math.Clamp((along - 0.7f) / 0.2f, 0, 1) * calf);      // the knee plate
                else radius = MathF.Max(radius, (KneeWing + Skin) * Math.Clamp((0.55f - along) / 0.2f, 0, 1));      // the wing at the knee's side, as wide at his back
                if (d >= radius) continue;
                float toward = d > 1e-6f ? Vector3.Dot(from / d, way) : 1;
                add = MathF.Max(add, (radius - d) / MathF.Max(toward, 0.35f));
            }
            if (add <= 0) break;
            far = MathF.Min(far + add, Farthest);
        }
        return far;
    }

    /// <summary>
    /// A panel's vertices from its sheet as it hangs, into the buffer being built: each as an offset before its own skinning.
    /// </summary>
    static void Smooth(Panel p)
    {
        var c = p.C;
        int cols = c.Cols;
        // drawn smoother than it hangs, down each line: the bend over a knee is a curve, not a corner
        var shown = p.Shown;
        p.P.AsSpan().CopyTo(shown);
        for (int pass = 0; pass < 2; pass++)
        {
            var source = pass == 0 ? p.P : p.U;      // (U is free until the frames below)
            if (pass == 1) shown.AsSpan().CopyTo(p.U);
            for (int r = p.Pin; r < c.Rows - 1; r++)
                for (int k = 0; k < cols; k++)
                {
                    int i = r * cols + k;
                    shown[i] = source[i] * 0.5f + (source[i - cols] + source[i + cols]) * 0.25f;
                }
        }
        VertexCloth.Frames(shown, c.Rows, cols, p.U, p.N);
    }

    /// <summary>
    /// Panels lie over one another at their edges: whichever is on top as he stands stays on top, by the room it has there.
    /// </summary>
    static void Layer(Panel[] panels)
    {
        if (!ReferenceEquals(s_layered, panels))
        {
            var found = new List<(int A, int I, int B, int Q, float Room)>();
            for (int a = 0; a < panels.Length; a++)
            {
                var c = panels[a].C;
                for (int i = panels[a].Pin * c.Cols; i < c.Sheet.Length; i++)
                {
                    int k = i % c.Cols;
                    if (k > 1 && k < c.Cols - 2) continue;
                    for (int b = 0; b < panels.Length; b++)
                    {
                        if (b == a) continue;
                        int q = Nearest(panels[b].C.Sheet, c.Sheet[i], out float far);
                        if (far > 0.6f) continue;
                        float room = Vector3.Dot(c.Sheet[i] - panels[b].C.Sheet[q], Outward(panels[b], q, panels[b].C.SheetN));
                        if (MathF.Abs(room) > 0.01f) found.Add((a, i, b, q, room));
                    }
                }
            }
            s_edges = [.. found];
            s_layered = panels;
            VertexCloth.Log($"skirt cloth: {found.Count} places where panels overlap.");
        }
        foreach (var p in panels)
            if (p.Lift.Length != p.Shown.Length) { p.Lift = new float[p.Shown.Length]; p.Eased = new float[p.Shown.Length]; } else Array.Clear(p.Lift);
            foreach (var (a, i, b, q0, room) in s_edges)
            {
                Panel top = panels[a], under = panels[b];
                int q = Nearest(under.Shown, top.Shown[i], out float far, q0 - 3 * under.C.Cols, q0 + 4 * under.C.Cols);
                if (far > 0.9f) continue;
                var way = Outward(under, q, under.N);
                float now = Vector3.Dot(top.Shown[i] - under.Shown[q], way), keep = Math.Clamp(MathF.Abs(room), 0.05f, 0.16f);
                if (room > 0) { if (now < keep) top.Lift[i] = MathF.Max(top.Lift[i], keep - now); }
                else if (now > -keep) under.Lift[q] = MathF.Max(under.Lift[q], keep + now);
            }
        foreach (var p in panels) Raise(p);
    }

    const float Trim = 0.15f;
    static Panel[]? s_layered;
    static (int A, int I, int B, int Q, float Room)[] s_edges = [];

    static Vector3 Outward(Panel p, int i, Vector3[] normals) => normals[i] * (Vector3.Dot(p.C.SheetN[i], p.Out[i]) >= 0 ? 1 : -1);

    /// <summary>
    /// A panel moved out where it has to be: in one even sweep down its edge, not point by point, and less from the edge inward.
    /// </summary>
    static void Raise(Panel p)
    {
        int cols = p.C.Cols, rows = p.C.Rows;
        float most = 0;
        foreach (float v in p.Lift) most = MathF.Max(most, v);
        if (most <= 0) return;
        float[] from = p.Lift, to = p.Eased;
        for (int pass = 0; pass < 5; pass++)
        {
            for (int r = 0; r < rows; r++)
                for (int k = 0; k < cols; k++)
                {
                    int i = r * cols + k;
                    float up = r > 0 ? from[i - cols] : from[i], down = r + 1 < rows ? from[i + cols] : from[i];
                    // widest first, then evened out
                    to[i] = pass < 2 ? MathF.Max(from[i], MathF.Max(MathF.Max(up, down), 0.6f * MathF.Max(k > 0 ? from[i - 1] : 0, k + 1 < cols ? from[i + 1] : 0))) : (2 * from[i] + up + down) / 4;
                }
            (from, to) = (to, from);
        }
        for (int i = p.Pin * cols; i < p.Shown.Length; i++) p.Shown[i] += Outward(p, i, p.N) * MathF.Min(from[i], 0.6f);
    }

    static int Nearest(Vector3[] points, Vector3 at, out float far, int from = 0, int to = int.MaxValue)
    {
        int best = 0;
        float near = float.MaxValue;
        to = Math.Min(to, points.Length);
        for (int i = Math.Max(from, 0); i < to; i++)
        {
            float d = (points[i] - at).LengthSquared();
            if (d < near) { near = d; best = i; }
        }
        far = MathF.Sqrt(near);
        return best;
    }

    static void Shape(Panel p)
    {
        var c = p.C;
        int cols = c.Cols;
        var shown = p.Shown;
        VertexCloth.Frames(shown, c.Rows, cols, p.U, p.N);
        var words = s_build;
        for (int j = 0; j < p.Vertex.Length; j++)
        {
            int v = p.Vertex[j];
            VertexCloth.At(shown, p.U, p.N, cols, c.Cell[j], c.S[j], c.T[j], out var at, out var fu, out var fn);
            var fb = Vector3.Cross(fn, fu);
            var o = c.Off[j];
            var nl = c.NormalIn[j];
            var position = at + fu * o.X + fn * o.Y + fb * o.Z;
            var normal = fu * nl.X + fn * nl.Y + fb * nl.Z;
            ref readonly var back = ref s_unskin[s_skin[v]];
            var delta = Vector3.Transform(position, back) - s_bind[v];
            normal = Vector3.TransformNormal(normal, back);
            words[v * 4] = BitConverter.SingleToUInt32Bits(delta.X);
            words[v * 4 + 1] = BitConverter.SingleToUInt32Bits(delta.Y);
            words[v * 4 + 2] = BitConverter.SingleToUInt32Bits(delta.Z);
            words[v * 4 + 3] = VertexCloth.Oct(normal);
        }
    }
}
