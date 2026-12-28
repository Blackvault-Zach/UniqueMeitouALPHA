using System.Collections;
using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;
using Meitou.Data.Characters;
using Meitou.Data.Ogre;
using Meitou.Game.Rendering.Frame;
using Meitou.Game.Rendering.Gpu;
using Meitou.Modding;

namespace UniqueMeitouPLUS;

/// <summary>
/// The carriers' cape as real cloth, with no bones and no LEAF: a sheet of points is simulated (gravity, the body in the way, the floor) and
/// every vertex of the cape's mesh is moved to follow it. The client keeps a per-vertex offset (position + normal) for each character mesh a look
/// bulge touches, read by every draw pass before the skinning; the carrier's look has a bulge too weak to see so the cape gets such a slot, and
/// the slot is rewritten each drawn frame. The sheet comes from <c>&lt;mesh&gt;.sheet</c> beside the mesh. Display only;
/// runs while a wearer is posed (drawn). Everyone wearing the same cape shares one shape (the client keeps one slot per mesh and look).
/// </summary>
sealed class VertexCloth : IPoseModifier
{
    const string CapeFile = "phoenix_cape.mesh", Anchor = "Bip01 Spine2";
    internal const uint SlotBit = 0x80000000u;

    // ---- feel (model units: 10 = 1 m; seconds)
    const float Gravity = 190f, Drag = 1.6f;      // heavier than real: it falls back fast and keeps its swing
    const float Shorter = 0.9f;           // the cloth hangs this much shorter than modelled: the modelled cape stands out as a bell, hanging straight it would heap on the floor
    const float StepSeconds = 1f / 55f;
    const int MaxSteps = 5, Iterations = 6, PinRows = 3, EaseRows = 4;
    const float Shear = 0.3f, BendDown = 0.45f, BendAcross = 0.2f, Slack = 1f;
    const float MaxSpeed = 140f, GroundClear = 0.1f, GroundGrip = 0.6f, Skin = 0.12f;

    /// <summary>
    /// The body's shapes the cloth stays outside of: from bone, to bone, radius (made smaller where the modelled cape lies nearer).
    /// </summary>
    static readonly (string A, string B, float R)[] Body =
    [
        ("Bip01 Pelvis", "Bip01 Spine2", 1.7f), ("Bip01 Spine2", "Bip01 Neck", 1.9f), ("Bip01 Neck", "Bip01 Head", 1.1f),
        ("Bip01 Pelvis", "Bip01 Pelvis", 1.8f),
        ("Bip01 L Clavicle", "Bip01 L UpperArm", 1.3f), ("Bip01 R Clavicle", "Bip01 R UpperArm", 1.3f),
        ("Bip01 L UpperArm", "Bip01 L Forearm", 1.0f), ("Bip01 R UpperArm", "Bip01 R Forearm", 1.0f),
        ("Bip01 L Forearm", "Bip01 L Hand", 0.8f), ("Bip01 R Forearm", "Bip01 R Hand", 0.8f),
        ("Bip01 L Thigh", "Bip01 L Calf", 1.6f), ("Bip01 R Thigh", "Bip01 R Calf", 1.6f),      // with the skirt over them
        ("Bip01 L Calf", "Bip01 L Foot", 1.0f), ("Bip01 R Calf", "Bip01 R Foot", 1.0f),
        ("Bip01 L Foot", "Bip01 L Toe0", 0.95f), ("Bip01 R Foot", "Bip01 R Toe0", 0.95f),
    ];

    /// <summary>
    /// How thick a weapon worn on the body is to the cloth.
    /// </summary>
    const float WeaponRadius = 0.75f;

    /// <summary>
    /// The fastest the cloth itself moves (units a second): it trails and swings, it does not whip over the wearer.
    /// </summary>
    const float ClothSpeed = 60f;

    /// <summary>
    /// How fast the cloth loses its swing against the wearer (a second): it swings out, comes back and stops, without bouncing past.
    /// </summary>
    const float SwingLoss = 3.5f;

    /// <summary>
    /// The fastest the body pushes the cloth out of itself (units a second): it is eased out, not snapped out in one frame.
    /// </summary>
    const float PushSpeed = 85f;

    /// <summary>
    /// Standing still and upright, the cloth is slowly drawn back to its modelled shape: slower than this speed, after this wait, over this time.
    /// </summary>
    const float StillSpeed = 4f, StillWait = 0.4f, StillRamp = 2.5f, SettleRate = 4f, Upright = 0.96f;

    /// <summary>
    /// Legs and worn weapons push the cloth to the wearer's back, not to their nearest side, from this far in front of them: a fast leg does not end
    /// up behind the cloth.
    /// </summary>
    const float BackDepth = 2.5f, SkirtRadius = 1.7f, SkirtGap = 0.15f, PlateThick = 0.4f, PlatesFrom = 7.2f;

    /// <summary>
    /// The cape as loaded: the sheet, the mesh's vertices and where each sits on the sheet.
    /// </summary>
    internal sealed class Cloth
    {
        public int Rows, Cols, Anchor;
        public int[] Skirt = [];                             // pelvis, both knees, both ankles: the skirt hanging between the legs
        public Vector3[] Sheet = [];                         // bind space, row 0 = top
        public Vector3[] Rest = [];                          // the sheet the links measure: Sheet, shorter downwards
        public Vector3[] SheetU = [], SheetN = [];           // the sheet's frame at each point in the bind pose
        public float[] Reach = [];                           // way along the sheet from the last pinned row
        public Vector3[] Position = [], Normal = [];         // the mesh's vertices
        public int[] Moved = [];                             // vertices that follow the sheet
        public int[] Cell = [];                              // per moved vertex
        public float[] S = [], T = [], Share = [];
        public Vector3[] Off = [], NormalIn = [];
        public (int A, int B, float R, bool Back)[] Caps = [];
    }

    static ModContext? s_context;
    internal static FieldInfo? s_mesh, s_bases;
    static FieldInfo? s_parts, s_content, s_arena, s_live, s_liveCount, s_liveKey, s_liveAsset;
    static PropertyInfo? s_gpu, s_bulges, s_buffer;
    static WeakReference<object>? s_asset;
    internal static volatile bool s_scabbard;                                        // the look has the scabbard at the hip (HipMount)
    static object? s_part, s_capeMesh;
    static string? s_path;
    static volatile Cloth? s_cloth;
    static int s_loading, s_logged, s_frame;
    internal static volatile bool s_off;
    internal static volatile long[] s_wearers = [];
    static volatile (int Attach, Vector3 A, Vector3 B)[] s_weapons = [];    // weapons worn on the body: a bar each, in their mesh's frame
    static volatile Matrix4x4[] s_weaponAt = [];                            // where the client drew each last frame (model space; they sway)
    static FieldInfo? s_liveState, s_stateAttach;
    static int s_driverAt = -1;
    static volatile bool s_weaponOut;                                       // the simulated wearer has a weapon drawn (none on the body then)
    static FieldInfo? s_liveWeapon, s_liveBack;

    // the one simulated cape (see the class summary)
    static readonly object s_gate = new();
    internal static long s_driver;
    static long s_seen;
    static bool s_started, s_awake;
    static float s_still;
    static Vector3[] s_smooth = [];
    static double s_time;
    static Vector3[] s_p = [], s_old = [], s_target = [], s_lastTarget = [], s_bind = [], s_frameU = [], s_frameN = [];
    static uint[] s_build = [], s_ready = [];
    static bool s_dirty;
    static long s_ticks, s_runs;

    /// <summary>
    /// Patches the mesh loader, the look builder and the renderer's offset pass, and registers the cloth.
    /// </summary>
    public static void Start(ModContext context)
    {
        s_context = context;
        var content = AccessTools.TypeByName("Meitou.Game.Rendering.Characters.CharacterContent");
        var renderer = AccessTools.TypeByName("Meitou.Game.Rendering.Characters.CharacterRenderer");
        var build = content is null ? null : AccessTools.GetDeclaredMethods(content).FirstOrDefault(m => m.Name == "Build" && m.GetParameters().Length == 1);
        var bake = renderer is null ? null : AccessTools.Method(renderer, "BakeBulges");
        s_content = renderer is null ? null : AccessTools.Field(renderer, "_content");
        s_gpu = renderer is null ? null : AccessTools.Property(renderer, "Gpu");
        s_live = renderer is null ? null : AccessTools.Field(renderer, "_live");
        s_liveCount = renderer is null ? null : AccessTools.Field(renderer, "_liveCount");
        s_bulges = content is null ? null : AccessTools.Property(content, "Bulges");
        if (build is null || bake is null || s_content is null || s_gpu is null || s_bulges is null || s_live is null || s_liveCount is null)
        {
            context.LogError("vertex cloth: client not as expected; the cape stays still.");
            return;
        }
        int loaders = 0;
        foreach (var m in AccessTools.GetDeclaredMethods(content).Where(m => m.Name is "Mesh" or "FittedMesh" && m.GetParameters() is { Length: > 0 } ps
            && ps[0].Name == "path" && ps[0].ParameterType == typeof(string)))
        {
            context.Harmony.Patch(m, postfix: new HarmonyMethod(typeof(VertexCloth), nameof(Loaded)));
            loaders++;
        }
        if (loaders == 0) { context.LogError("vertex cloth: no mesh loader found; the cape stays still."); return; }
        context.Harmony.Patch(build, postfix: new HarmonyMethod(typeof(VertexCloth), nameof(Built)));
        // before the frame binds the buffer: the client refuses a write after
        context.Harmony.Patch(bake, prefix: new HarmonyMethod(typeof(VertexCloth), nameof(Upload)));
        context.AddPoseModifier(new VertexCloth());
        context.AddPoseModifier(new SkirtCloth());
    }

    /// <summary>
    /// The bulge that gives the cape its offset slot: at the upper back, too weak to see.
    /// </summary>
    public static LookBulge SlotBulge => new(Anchor, new Vector3(0, 0, -2.5f), 3f, 0.0005f);

    // ---------------------------------------------------------------- finding the cape and its wearers

    /// <summary>
    /// After a character mesh is looked up (per part of a look built): remembers the cape's GPU mesh and file.
    /// </summary>
    static void Loaded(string path, object? __result)
    {
        if (__result is null) return;
        HipMount.Loaded(path, __result);
        if (s_off) return;
        SkirtCloth.Loaded(path, __result);
        if (!path.EndsWith(CapeFile, StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            s_capeMesh = AccessTools.Property(__result.GetType(), "Gpu")?.GetValue(__result);
            s_path = path;
        }
        catch (Exception e) { Fail("mesh", e); }
    }

    /// <summary>
    /// After a look is built: remembers the look and its cape part.
    /// </summary>
    static void Built(object? __result)
    {
        if (__result is null) return;
        try
        {
            s_parts ??= AccessTools.Field(__result.GetType(), "Parts");
            if (s_parts?.GetValue(__result) is not IList parts) return;
            bool hip = HipMount.Built(__result, parts);
            if (s_off || s_capeMesh is null) return;
            foreach (var part in parts)
            {
                if (part is null) continue;
                s_mesh ??= AccessTools.Field(part.GetType(), "Mesh");
                SkirtCloth.Built(part, s_mesh?.GetValue(part));
                if (!ReferenceEquals(s_mesh?.GetValue(part), s_capeMesh)) continue;
                s_asset = new WeakReference<object>(__result);
                s_part = part;
                s_weapons = Weapons(parts, hip);
                s_scabbard = hip;
            }
        }
        catch (Exception e) { Fail("look", e); }
    }

    // the guard of the Paladin's Cross, in its mesh's frame: wider than the bar along the blade
    static readonly Vector3 s_guardA = new(0, 1.35f, -1.95f), s_guardB = new(0, 1.35f, 1.85f);
    static volatile bool[] s_guarded = [];

    /// <summary>
    /// The look's weapons worn on the body (not the ones in the hands), each as a bar along its mesh's longest side.
    /// </summary>
    static (int, Vector3, Vector3)[] Weapons(IList parts, bool hip)
    {
        var found = new List<(int, Vector3, Vector3)>();
        var guarded = new List<bool>();
        foreach (var part in parts)
        {
            if (part is null) continue;
            var type = part.GetType();
            if (AccessTools.Field(type, "Label")?.GetValue(part) is not string label || !label.StartsWith("Weapon", StringComparison.Ordinal)) continue;
            if (AccessTools.Field(type, "InHands")?.GetValue(part) is true || AccessTools.Field(type, "AttachIndex")?.GetValue(part) is not int attach || attach < 0) continue;
            if (hip && label.Contains("Paladin's Cross", StringComparison.Ordinal)) continue;      // in the scabbard, which is a bar of its own
            if (s_mesh?.GetValue(part) is not { } mesh) continue;
            if ((AccessTools.Property(mesh.GetType(), "Parts")?.GetValue(mesh) ?? AccessTools.Field(mesh.GetType(), "Parts")?.GetValue(mesh)) is not IList groups) continue;
            Vector3 min = new(float.MaxValue), max = new(float.MinValue);
            foreach (var g in groups)
            {
                if (g is null || AccessTools.Field(g.GetType(), "BindMin")?.GetValue(g) is not Vector3 lo || AccessTools.Field(g.GetType(), "BindMax")?.GetValue(g) is not Vector3 hi) continue;
                min = Vector3.Min(min, lo);
                max = Vector3.Max(max, hi);
            }
            if (!(max.X >= min.X)) continue;
            var size = max - min;
            var centre = (min + max) / 2;
            var axis = size.X >= size.Y && size.X >= size.Z ? Vector3.UnitX : size.Y >= size.Z ? Vector3.UnitY : Vector3.UnitZ;
            float half = MathF.Max(0, Vector3.Dot(size, axis) / 2 - WeaponRadius);
            found.Add((attach, centre - axis * half, centre + axis * half));
            guarded.Add(label.Contains("Paladin's Cross", StringComparison.Ordinal));
            Log($"vertex cloth: obstacle '{label}', {half * 2:0.0} long, bounds {min:0.0} .. {max:0.0}.");
        }
        s_guarded = [.. guarded];
        return [.. found];
    }

    /// <summary>
    /// Each frame before the client's own offsets (render thread): who wears the cape (every 6 frames), and the newest shape into its slot.
    /// </summary>
    static void Upload(object __instance)
    {
        if (s_live?.GetValue(__instance) is Array all && s_liveCount?.GetValue(__instance) is int drawn) HipMount.Frame(all, Math.Min(drawn, all.Length));
        if (s_off || s_part is null || s_asset is null || !s_asset.TryGetTarget(out var asset)) return;
        try
        {
            if (s_frame++ % 6 == 0) FindWearers(__instance, asset);
            WeaponsNow(__instance);
            s_bases ??= AccessTools.Field(s_part.GetType(), "BulgeBases");
            var content = s_content!.GetValue(__instance)!;
            var arena = s_bulges!.GetValue(content)!;
            s_arena ??= AccessTools.Field(arena.GetType(), "_arena");
            if (s_arena?.GetValue(arena) is not { } bufferArena) return;
            s_buffer ??= AccessTools.Property(bufferArena.GetType(), "Buffer");
            if (s_buffer?.GetValue(bufferArena) is not DeviceBuffer buffer || s_gpu!.GetValue(__instance) is not IGpuContext gpu) return;
            SkirtCloth.Upload(gpu, buffer);
            if (!s_dirty || s_bases?.GetValue(s_part) is not uint[] { Length: > 0 } bases || (bases[0] & SlotBit) == 0) return;
            lock (s_gate)
            {
                if (!s_dirty) return;
                s_dirty = false;
                Write(gpu, buffer, (ulong)(bases[0] & ~SlotBit) * 16, MemoryMarshal.AsBytes(s_ready.AsSpan()));
            }
        }
        catch (Exception e) { Fail("frame", e); }
    }

    /// <summary>
    /// The drawn characters whose look is the cape's.
    /// </summary>
    static void FindWearers(object renderer, object asset)
    {
        if (s_live!.GetValue(renderer) is not Array live) return;
        int count = Math.Min((int)s_liveCount!.GetValue(renderer)!, live.Length);
        List<long>? found = null;
        for (int i = 0; i < count; i++)
        {
            var l = live.GetValue(i)!;
            s_liveAsset ??= AccessTools.Field(l.GetType(), "Asset");
            s_liveKey ??= AccessTools.Field(l.GetType(), "Key");
            if (!ReferenceEquals(s_liveAsset?.GetValue(l), asset) || s_liveKey?.GetValue(l) is not long key) continue;
            (found ??= []).Add(key);
            if (key != s_driver) continue;
            s_driverAt = i;
            s_liveWeapon ??= AccessTools.Field(l.GetType(), "WeaponDrawn");
            s_liveBack ??= AccessTools.Field(l.GetType(), "BackDrawn");
            s_weaponOut = s_liveWeapon?.GetValue(l) is true;      // (BackDrawn only says which weapon that is)
        }
        s_wearers = found?.ToArray() ?? [];
    }

    /// <summary>
    /// Where the simulated wearer's worn weapons were drawn last (render thread, after the posing).
    /// </summary>
    static void WeaponsNow(object renderer)
    {
        var weapons = s_weapons;
        int at = s_driverAt;
        if (weapons.Length == 0 || at < 0 || s_live!.GetValue(renderer) is not Array live || at >= live.Length || s_liveKey is null) return;
        var l = live.GetValue(at)!;
        if (s_liveKey.GetValue(l) is not long key || key != s_driver) return;
        s_liveState ??= AccessTools.Field(l.GetType(), "State");
        if (s_liveState?.GetValue(l) is not { } state) return;
        s_stateAttach ??= AccessTools.Field(state.GetType(), "Attach");
        if (s_stateAttach?.GetValue(state) is not Matrix4x4[] attach) return;
        var now = new Matrix4x4[weapons.Length];
        for (int k = 0; k < weapons.Length; k++)
        {
            if (weapons[k].Attach >= attach.Length) return;
            now[k] = attach[weapons[k].Attach];
        }
        s_weaponAt = now;
    }

    /// <summary>
    /// The client's own upload (apart, so a changed client fails here and is caught by the caller).
    /// </summary>
    internal static void Write(IGpuContext gpu, DeviceBuffer buffer, ulong offset, ReadOnlySpan<byte> data)
    {
        using var batch = gpu.Uploads.Begin();
        batch.Write(buffer, offset, data);
    }

    // ---------------------------------------------------------------- loading

    /// <summary>
    /// Reads the mesh as the client does (same vertices in the same order) and the sheet, and places every vertex on the sheet. Once, off the
    /// frame.
    /// </summary>
    static void Load(string path, SkeletonRig rig)
    {
        try
        {
            var watch = Stopwatch.StartNew();
            if (rig.Handle(Anchor) is not int anchor) throw new InvalidOperationException("no " + Anchor);
            string sheetPath = Path.ChangeExtension(path, ".sheet");
            if (!File.Exists(sheetPath)) throw new FileNotFoundException("no sheet file", sheetPath);
            byte[] raw = File.ReadAllBytes(sheetPath);
            int rows = BitConverter.ToInt32(raw, 0), cols = BitConverter.ToInt32(raw, 4);
            if (rows < PinRows + 4 || cols < 3 || raw.Length != 8 + rows * cols * 12) throw new InvalidDataException("sheet file not as expected");
            var c = new Cloth { Rows = rows, Cols = cols, Anchor = anchor, Sheet = MemoryMarshal.Cast<byte, Vector3>(raw.AsSpan(8)).ToArray() };
            c.SheetU = new Vector3[rows * cols];
            c.SheetN = new Vector3[rows * cols];
            Frames(c.Sheet, rows, cols, c.SheetU, c.SheetN);
            c.Reach = new float[rows * cols];
            c.Rest = (Vector3[])c.Sheet.Clone();
            for (int r = PinRows; r < rows; r++)
                for (int k = 0; k < cols; k++)
                {
                    var down = (c.Sheet[r * cols + k] - c.Sheet[(r - 1) * cols + k]) * Shorter;
                    c.Rest[r * cols + k] = c.Rest[(r - 1) * cols + k] + down;
                    c.Reach[r * cols + k] = c.Reach[(r - 1) * cols + k] + down.Length();
                }

            var mesh = OgreMeshReader.ReadFile(path);
            if (MeshWeld.Enabled) OgreMeshWeld.Apply(mesh);
            var model = Model.Build(mesh, rig.BoneCount, gameBinormals: true);
            if (model.Parts.Count != 1) throw new InvalidDataException($"{model.Parts.Count} submeshes, 1 expected");
            var vertices = model.Parts[0].Vertices;
            int n = vertices.Length;
            c.Position = new Vector3[n];
            c.Normal = new Vector3[n];
            var share = new float[n];
            var moved = new List<int>();
            for (int i = 0; i < n; i++)
            {
                ref readonly var v = ref vertices[i];
                c.Position[i] = v.Position;
                c.Normal[i] = v.Normal.LengthSquared() > 1e-12f ? Vector3.Normalize(v.Normal) : Vector3.UnitY;
                float u = 0;
                for (int k = 0; k < 4; k++)
                    if (((v.Bones >> (8 * k)) & 255) == anchor) u += k switch { 0 => v.Weights.X, 1 => v.Weights.Y, 2 => v.Weights.Z, _ => v.Weights.W };
                share[i] = Math.Clamp(u, 0, 1);
                if (u > 0.001f) moved.Add(i);
            }
            c.Moved = [.. moved];
            int m = c.Moved.Length;
            c.Cell = new int[m]; c.S = new float[m]; c.T = new float[m]; c.Share = new float[m]; c.Off = new Vector3[m]; c.NormalIn = new Vector3[m];
            Parallel.For(0, m, j => Place(c, j, share));

            // the body's shapes, no nearer than the modelled cape
            var caps = new List<(int, int, float, bool)>();
            foreach (var b in Body)
            {
                if (rig.Handle(b.A) is not int ha || rig.Handle(b.B) is not int hb) continue;
                float r = b.R;
                // only where the cloth is held near its modelled shape (the top); lower down it hangs free and the body simply pushes it
                for (int i = PinRows * cols; i < Math.Min(rows, PinRows + EaseRows + 6) * cols; i++)
                    r = MathF.Min(r, Distance(c.Sheet[i], rig.BindPosition[ha], rig.BindPosition[hb]) - Skin - 0.03f);
                if (r > 0.25f) caps.Add((ha, hb, r, b.A.Contains("Thigh") || b.A.Contains("Calf") || b.A.Contains("Foot")));
            }
            c.Caps = [.. caps];
            if (rig.Handle("Bip01 Pelvis") is int hp && rig.Handle("Bip01 L Calf") is int lc && rig.Handle("Bip01 R Calf") is int rc
                && rig.Handle("Bip01 L Foot") is int lf && rig.Handle("Bip01 R Foot") is int rf) c.Skirt = [hp, lc, rc, lf, rf];
            Log("vertex cloth: body radii " + string.Join(" ", caps.Select(x => x.Item3.ToString("0.00"))));
            s_cloth = c;
            Log($"vertex cloth: {Path.GetFileName(path)} {n} vertices ({m} follow the sheet), sheet {rows} x {cols}, {c.Caps.Length} body shapes, {watch.ElapsedMilliseconds} ms.");
        }
        catch (Exception e) { Fail("load", e); }
    }

    /// <summary>
    /// A sheet's frame at each point: U along the row, N out of the sheet.
    /// </summary>
    internal static void Frames(ReadOnlySpan<Vector3> p, int rows, int cols, Span<Vector3> us, Span<Vector3> ns)
    {
        for (int r = 0; r < rows; r++)
            for (int k = 0; k < cols; k++)
            {
                var across = p[r * cols + Math.Min(k + 1, cols - 1)] - p[r * cols + Math.Max(k - 1, 0)];
                var down = p[Math.Min(r + 1, rows - 1) * cols + k] - p[Math.Max(r - 1, 0) * cols + k];
                var n = Vector3.Cross(across, down);
                float nl = n.Length();
                n = nl > 1e-9f ? n / nl : Vector3.UnitZ;
                var u = across - n * Vector3.Dot(across, n);
                float ul = u.Length();
                us[r * cols + k] = ul > 1e-9f ? u / ul : Vector3.UnitX;
                ns[r * cols + k] = n;
            }
    }

    /// <summary>
    /// Places moved vertex <paramref name="j"/> on the sheet: its cell, where in it, and its offset and normal in the sheet's frame there.
    /// </summary>
    internal static void Place(Cloth c, int j, float[] share)
    {
        int v = c.Moved[j], rows = c.Rows, cols = c.Cols;
        var p = c.Position[v];
        int best = 0;
        float bestD = float.MaxValue;
        for (int i = 0; i < c.Sheet.Length; i++)
        {
            float d = (c.Sheet[i] - p).LengthSquared();
            if (d < bestD) { bestD = d; best = i; }
        }
        int br = best / cols, bk = best % cols, cell = 0;
        float bs = 0, bt = 0, score = float.MaxValue;
        for (int r = Math.Max(br - 1, 0); r <= Math.Min(br, rows - 2); r++)
            for (int k = Math.Max(bk - 1, 0); k <= Math.Min(bk, cols - 2); k++)
            {
                var o = c.Sheet[r * cols + k];
                var e1 = c.Sheet[r * cols + k + 1] - o;
                var e2 = c.Sheet[(r + 1) * cols + k] - o;
                var d = p - o;
                float a11 = Vector3.Dot(e1, e1), a12 = Vector3.Dot(e1, e2), a22 = Vector3.Dot(e2, e2), b1 = Vector3.Dot(d, e1), b2 = Vector3.Dot(d, e2);
                float det = a11 * a22 - a12 * a12;
                if (MathF.Abs(det) < 1e-12f) continue;
                float s = (b1 * a22 - b2 * a12) / det, t = (b2 * a11 - b1 * a12) / det;
                float sc = MathF.Max(0, MathF.Max(-s, s - 1)) + MathF.Max(0, MathF.Max(-t, t - 1));
                if (sc < score) { score = sc; cell = r * cols + k; bs = s; bt = t; }
            }
        bs = Math.Clamp(bs, -1, 2);
        bt = Math.Clamp(bt, -1, 2);
        At(c.Sheet, c.SheetU, c.SheetN, cols, cell, bs, bt, out var at, out var fu, out var fn);
        var fb = Vector3.Cross(fn, fu);
        var off = p - at;
        c.Cell[j] = cell; c.S[j] = bs; c.T[j] = bt; c.Share[j] = share[v];
        c.Off[j] = new Vector3(Vector3.Dot(off, fu), Vector3.Dot(off, fn), Vector3.Dot(off, fb));
        var nv = c.Normal[v];
        c.NormalIn[j] = new Vector3(Vector3.Dot(nv, fu), Vector3.Dot(nv, fn), Vector3.Dot(nv, fb));
    }

    /// <summary>
    /// The sheet's point and frame at (<paramref name="s"/>, <paramref name="t"/>) of a cell.
    /// </summary>
    internal static void At(ReadOnlySpan<Vector3> p, ReadOnlySpan<Vector3> us, ReadOnlySpan<Vector3> ns, int cols, int cell, float s, float t,
        out Vector3 at, out Vector3 u, out Vector3 n)
    {
        int a = cell, b = cell + 1, c = cell + cols, d = cell + cols + 1;
        float w00 = (1 - s) * (1 - t), w10 = s * (1 - t), w01 = (1 - s) * t, w11 = s * t;
        at = p[a] * w00 + p[b] * w10 + p[c] * w01 + p[d] * w11;
        n = ns[a] * w00 + ns[b] * w10 + ns[c] * w01 + ns[d] * w11;
        float nl = n.Length();
        n = nl > 1e-9f ? n / nl : ns[a];
        u = us[a] * w00 + us[b] * w10 + us[c] * w01 + us[d] * w11;
        u -= n * Vector3.Dot(u, n);
        float ul = u.Length();
        u = ul > 1e-9f ? u / ul : us[a];
    }

    // ---------------------------------------------------------------- each drawn frame

    /// <summary>
    /// After LEAF and the bone cloth.
    /// </summary>
    public int Priority => 1100;

    /// <summary>
    /// Keeps the simulated wearer posing while the cape still moves (host thread, per character picked).
    /// </summary>
    public bool NeedsRepose(long characterKey) => characterKey == s_driver && s_awake && Environment.TickCount64 - s_seen < 400;

    /// <summary>
    /// After the skinning, for the cape's wearer: a step of the sheet, then every vertex's offset.
    /// </summary>
    public void ModifyPalette(in PoseModifierContext context, Span<Matrix4x4> palette)
    {
        if (s_off || context.IsPortrait || Array.IndexOf(s_wearers, context.CharacterKey) < 0) return;
        var cloth = s_cloth;
        if (cloth is null)
        {
            if (s_path is { } path && Interlocked.Exchange(ref s_loading, 1) == 0)
            {
                var rig = context.Rig;
                Task.Run(() => Load(path, rig));
            }
            return;
        }
        long now = Environment.TickCount64;
        lock (s_gate)
        {
            if (s_driver != context.CharacterKey)
            {
                if (now - s_seen < 500) return;                 // another wearer is the simulated one
                s_driver = context.CharacterKey;
                s_started = false;
            }
            s_seen = now;
            try
            {
                long t0 = Stopwatch.GetTimestamp();
                if (palette.Length <= cloth.Anchor) return;
                var toWorld = palette[cloth.Anchor] * context.World;      // bind space -> world, as the anchor bone carries it
                if (!Matrix4x4.Invert(toWorld, out var toBind)) return;
                Step(cloth, in context, palette, toWorld);
                Shape(cloth, toBind);
                (s_build, s_ready) = (s_ready, s_build);
                s_dirty = true;
                s_ticks += Stopwatch.GetTimestamp() - t0;
                if (++s_runs == 600) Log($"vertex cloth: {s_ticks * 1000.0 / Stopwatch.Frequency / s_runs:0.00} ms a frame.");
            }
            catch (Exception e) { Fail("cloth", e); }
        }
    }

    /// <summary>
    /// Where a bone is now, in model space.
    /// </summary>
    internal static Vector3 BoneAt(SkeletonRig rig, ReadOnlySpan<Matrix4x4> palette, int h) => Vector3.Transform(rig.BindPosition[h], palette[h]);

    /// <summary>
    /// The time since the last drawn frame in steps of the sheet (world space).
    /// </summary>
    static void Step(Cloth c, in PoseModifierContext context, ReadOnlySpan<Matrix4x4> palette, Matrix4x4 toWorld)
    {
        int rows = c.Rows, cols = c.Cols, n = rows * cols;
        if (s_p.Length != n)
        {
            s_p = new Vector3[n]; s_old = new Vector3[n]; s_target = new Vector3[n]; s_lastTarget = new Vector3[n];
            s_bind = new Vector3[n]; s_frameU = new Vector3[n]; s_frameN = new Vector3[n];
            s_started = false;
        }
        float scale = (new Vector3(toWorld.M11, toWorld.M12, toWorld.M13).Length() + new Vector3(toWorld.M21, toWorld.M22, toWorld.M23).Length()
            + new Vector3(toWorld.M31, toWorld.M32, toWorld.M33).Length()) / 3f;
        if (!(scale > 1e-4f)) return;
        for (int i = 0; i < n; i++) s_target[i] = Vector3.Transform(c.Sheet[i], toWorld);      // the modelled cape riding the chest

        double now = context.MotionSeconds;
        float dt = (float)(now - s_time);
        s_time = now;
        float ground = context.World.Translation.Y + GroundClear * scale;
        for (int i = 0; i < n; i++) s_target[i].Y = MathF.Max(s_target[i].Y, ground);      // the modelled train lies in the floor: on it
        // a jump in time, or the game saying he was moved (waking from a knockout does): the cloth stays as it lies and goes on from there.
        // It is laid out anew only if he really is somewhere else (below): snapped to its modelled shape on a man bent over, it stood out stiff
        bool odd = context.Snap || dt < -0.05f || dt > 0.3f;
        bool restart = !s_started;
        if (!restart && !odd && !(dt > 0)) return;      // the game stands still (paused): so does the cloth
        if (odd) dt = 1f / 60f;
        if (!restart)
        {   // a wearer faster than the cloth may feel (fast game speeds, a teleport): the excess is carried along
            var moved = s_target[0] - s_lastTarget[0];
            float limit = MaxSpeed * scale * dt, length = moved.Length();
            if (length > limit * 6) restart = true;
            else if (length > limit)
            {
                var carry = moved * ((length - limit) / length);
                for (int i = 0; i < n; i++) { s_p[i] += carry; s_old[i] += carry; s_lastTarget[i] += carry; }
            }
        }
        if (restart)
        {
            s_target.CopyTo(s_p, 0); s_target.CopyTo(s_old, 0); s_target.CopyTo(s_lastTarget, 0);
            s_started = true; s_awake = true; s_still = StillWait + StillRamp;      // it starts held in its modelled shape
            return;
        }
        // standing still and upright: the wait, then the pull back to the modelled shape
        bool still = (s_target[0] - s_lastTarget[0]).Length() < StillSpeed * scale * dt
            && Vector3.TransformNormal(Vector3.UnitY, toWorld).Y > Upright * scale;
        s_still = still ? s_still + dt : 0;
        float settle = Math.Clamp((s_still - StillWait) / StillRamp, 0, 1) * SettleRate;
        var back = Vector3.TransformNormal(-Vector3.UnitZ, context.World);
        back = back.LengthSquared() > 1e-12f ? Vector3.Normalize(back) : Vector3.Zero;

        var rig = context.Rig;
        var world = context.World;
        var chestBack = Vector3.TransformNormal(-Vector3.UnitZ, toWorld);
        chestBack = chestBack.LengthSquared() > 1e-12f ? Vector3.Normalize(chestBack) : back;
        int weaponFirst = c.Caps.Length, weaponEnd = c.Caps.Length + (s_weaponOut ? 0 : s_weapons.Length);
        var weapons = s_weaponOut ? [] : s_weapons;
        int skirtAt = c.Caps.Length + weapons.Length, hipAt = skirtAt + (c.Skirt.Length == 5 ? 2 : 0), capCount = hipAt + (s_scabbard && c.Skirt.Length == 5 ? 1 : 0);
        Vector3[] capA = new Vector3[capCount], capB = new Vector3[capCount];
        var capR = new float[capCount];
        var capBack = new bool[capCount];
        for (int k = 0; k < c.Caps.Length; k++)
        {
            capA[k] = Vector3.Transform(BoneAt(rig, palette, c.Caps[k].A), world);
            capB[k] = Vector3.Transform(BoneAt(rig, palette, c.Caps[k].B), world);
            capR[k] = (c.Caps[k].R + Skin) * scale;
            capBack[k] = c.Caps[k].Back;
        }
        // on his back the cape lies under him: everything pushes it down, never up through him
        bool faceUp = chestBack.Y < -0.45f;
        // bent far over or crawling, "behind him" is up, as his chest has it
        float over = Math.Clamp((0.8f - Vector3.TransformNormal(Vector3.UnitY, toWorld).Y / scale) / 0.4f, 0, 1);
        var off = Vector3.Lerp(back, chestBack, over);
        s_offGround = ground; s_offOver = over;
        KeepOff(c, rig, palette, world, scale, off.LengthSquared() > 1e-6f ? Vector3.Normalize(off) : back, dt);
        var weaponAt = s_weaponAt;
        for (int k = 0; k < weapons.Length; k++)
        {
            int at = c.Caps.Length + k;
            if (weaponAt.Length != weapons.Length) { capR[at] = 0; continue; }
            var carried = weaponAt[k] * world;
            capA[at] = Vector3.Transform(weapons[k].A, carried);
            capB[at] = Vector3.Transform(weapons[k].B, carried);
            capR[at] = (WeaponRadius + Skin) * scale;
            capBack[at] = false;      // off the blade on the nearer side. (Always to the side away from the chest was tried 12-26: it crumpled the cape in a run)
        }
        if (c.Skirt.Length == 5)
        {   // the skirt's back strips hang between the legs, where no leg is: hips to between the knees, on to between the ankles
            var hips = Vector3.Transform(BoneAt(rig, palette, c.Skirt[0]), world);
            var knees = Vector3.Transform((BoneAt(rig, palette, c.Skirt[1]) + BoneAt(rig, palette, c.Skirt[2])) * 0.5f, world);
            var ankles = Vector3.Transform((BoneAt(rig, palette, c.Skirt[3]) + BoneAt(rig, palette, c.Skirt[4])) * 0.5f, world);
            capA[skirtAt] = hips; capB[skirtAt] = knees; capA[skirtAt + 1] = knees; capB[skirtAt + 1] = Vector3.Lerp(knees, ankles, 0.6f);
            capR[skirtAt] = capR[skirtAt + 1] = (SkirtRadius + Skin) * scale;
            capBack[skirtAt] = capBack[skirtAt + 1] = true;
        }
        var barWide = Vector3.Zero;
        if (s_beside.Length != n || settle > 0 || capCount == hipAt)
        {
            if (s_beside.Length != n) s_beside = new Vector3[n];
            Array.Fill(s_beside, new Vector3(float.NaN));
        }
        if (capCount > hipAt)
        {
            var hang = palette[c.Skirt[0]] * world;
            capA[hipAt] = Vector3.Transform(HipMount.BarA, hang); capB[hipAt] = Vector3.Transform(HipMount.BarB, hang);
            capR[hipAt] = 0; capBack[hipAt] = false;      // its real, flat shape instead of a round one: OffScabbard
            barWide = Vector3.Normalize(Vector3.TransformNormal(HipMount.BarWide, hang));
        }
        // the skirt as it hangs now (SkirtCloth): the cape stays behind it
        var wall = SkirtCloth.Wall;
        if (wall is not null && !Matrix4x4.Invert(world, out _)) wall = null;
        Matrix4x4.Invert(world, out var fromWorld);
        s_skirt = faceUp ? null : wall;
        if (wall is not null)
        {
            s_wallTo = fromWorld * wall.ToStanding; s_wallBack = wall.FromStanding * world;
            s_wallMost = 0;
            foreach (float reach in wall.Reach) s_wallMost = MathF.Max(s_wallMost, reach);
        }
        s_bar = capCount > hipAt ? (capA[hipAt], capB[hipAt], barWide, true) : default;
        var capMid = new Vector3[capCount];
        float[] capFar = new float[capCount], capNear = new float[capCount];
        for (int k = 0; k < capCount; k++)
        {
            capMid[k] = (capA[k] + capB[k]) * 0.5f;
            float far = (capB[k] - capA[k]).Length() * 0.5f + capR[k] + (faceUp ? UnderDepth : capBack[k] ? BackDepth : 0) * scale + 0.01f;
            capFar[k] = far * far;
            capNear[k] = (far + NearBy * scale) * (far + NearBy * scale);
        }
        if (s_mask.Length != n) s_mask = new uint[n];
        int steps = Math.Clamp((int)MathF.Ceiling(dt / StepSeconds), 1, MaxSteps), first = PinRows * cols;
        float h = dt / steps, keep = MathF.Exp(-Drag * h), fastest = 0;
        var shapes = new Shapes(capA, capB, capMid, capR, capFar, capNear, capBack, weaponFirst, weaponEnd, hipAt, faceUp, chestBack, back, barWide, wall, scale, ground, PushSpeed * scale * h / Iterations);
        Action<int, int> near = (from, to) => Near(shapes, from, to), touch = (from, to) => Touch(shapes, from, to);
        for (int step = 1; step <= steps; step++)
        {
            float share = (float)step / steps, fastest2 = ClothSpeed * scale * h;
            var carried = (s_target[0] - s_lastTarget[0]) / steps;      // the wearer's own way this step
            float calm = MathF.Exp(-SwingLoss * h);
            for (int i = first; i < n; i++)
            {
                var p = s_p[i];
                var v = (p - s_old[i]) * keep;
                var own = (v - carried) * calm;
                v = carried + own;
                float fast = own.Length();
                if (fast > fastest2) v = carried + own * (fastest2 / fast);
                s_old[i] = p;
                p += v;
                p.Y -= Gravity * scale * h * h;
                s_p[i] = p;
            }
            if (settle > 0)
            {
                float pull = 1 - MathF.Exp(-settle * h);
                for (int i = first; i < n; i++) s_p[i] += (Vector3.Lerp(s_lastTarget[i], s_target[i], share) - s_p[i]) * pull;
            }
            for (int i = 0; i < first; i++) s_p[i] = s_old[i] = Vector3.Lerp(s_lastTarget[i], s_target[i], share);

            Split(first, n, near);
            for (int it = 0; it < Iterations; it++)
            {
                for (int r = PinRows; r < rows; r++)
                {
                    bool above = r - 1 < PinRows, above2 = r - 2 < PinRows;
                    float ease = r < PinRows + EaseRows ? 0.35f * (1f - (float)(r - PinRows + 1) / (EaseRows + 1)) : 0;
                    for (int k = 0; k < cols; k++)
                    {
                        int i = r * cols + k;
                        Link(c, i, i - cols, 1f, scale, above);
                        if (k > 0) Link(c, i, i - 1, 1f, scale, false);
                        if (k > 0) Link(c, i, i - cols - 1, Shear, scale, above);
                        if (k + 1 < cols) Link(c, i, i - cols + 1, Shear, scale, above);
                        Link(c, i, i - 2 * cols, BendDown, scale, above2);
                        if (k > 1) Link(c, i, i - 2, BendAcross, scale, false);
                        if (ease > 0) s_p[i] += (Vector3.Lerp(s_lastTarget[i], s_target[i], share) - s_p[i]) * (ease / Iterations);
                    }
                }
                Split(first, n, touch);
            }
            if (capCount > hipAt) for (int i = first; i < n; i++)
                {
                    if (i % cols > 0) Threaded(i, i - 1, capA[hipAt], capB[hipAt], barWide, scale);
                    Threaded(i, i - cols, capA[hipAt], capB[hipAt], barWide, scale);
                }
            // no point further from where its column is pinned than the cloth is long
            for (int i = first; i < n; i++)
            {
                int top = (PinRows - 1) * cols + i % cols;
                var d = s_p[i] - s_p[top];
                float most = c.Reach[i] * scale * Slack, len = d.Length();
                if (len > most) s_p[i] = s_p[top] + d * (most / len);
            }
            if (step == steps)
                for (int i = first; i < n; i++) fastest = MathF.Max(fastest, (s_p[i] - s_old[i]).LengthSquared());
        }
        s_awake = fastest > 0.01f * 0.01f * scale * scale;
        bool finite = true;
        for (int i = 0; i < n && finite; i++) finite = float.IsFinite(s_p[i].X + s_p[i].Y + s_p[i].Z);
        s_target.CopyTo(s_lastTarget, 0);
        if (!finite) { s_target.CopyTo(s_p, 0); s_target.CopyTo(s_old, 0); }
    }

    /// <summary>
    /// What the cape can touch in this frame (world space).
    /// </summary>
    sealed record Shapes(Vector3[] A, Vector3[] B, Vector3[] Mid, float[] R, float[] Far, float[] Near, bool[] Back, int WeaponFirst, int WeaponEnd, int HipAt,
        bool FaceUp, Vector3 ChestBack, Vector3 Behind, Vector3 BarWide, SkirtCloth.SkirtWall? Wall, float Scale, float Ground, float PushMost);

    /// <summary>
    /// The points shared out over a few threads: only for work where each point looks at itself alone.
    /// </summary>
    static void Split(int first, int end, Action<int, int> work)
    {
        const int Parts = 4;
        Parallel.For(0, Parts, part => work(first + (end - first) * part / Parts, first + (end - first) * (part + 1) / Parts));
    }

    /// <summary>
    /// Which shapes each point can meet in this step: the others are not asked again in every pass.
    /// </summary>
    static void Near(Shapes s, int from, int to)
    {
        for (int i = from; i < to; i++)
        {
            uint mask = 0;
            for (int k = 0; k < s.Mid.Length; k++) if ((s_p[i] - s.Mid[k]).LengthSquared() <= s.Near[k]) mask |= 1u << k;
            s_mask[i] = mask;
        }
    }

    /// <summary>
    /// The points pushed out of everything they are in, and off the floor.
    /// </summary>
    static void Touch(Shapes s, int from, int to)
    {
        var (capA, capB, capMid, capR, capFar, _, capBack, weaponFirst, weaponEnd, hipAt, faceUp, chestBack, back, barWide, wall, scale, ground, pushMost) = s;
        int capCount = capA.Length;
        for (int i = from; i < to; i++)
        {
            var p = s_p[i];
            var before = p;
            for (uint left = s_mask[i]; left != 0; left &= left - 1)
            {
                int k = BitOperations.TrailingZeroCount(left);
                if ((p - capMid[k]).LengthSquared() > capFar[k]) continue;      // out of its reach
                p = faceUp ? Behind(p, capA[k], capB[k], capR[k], chestBack, UnderDepth * scale) : capBack[k] ? Behind(p, capA[k], capB[k], capR[k], k >= weaponFirst && k < weaponEnd ? chestBack : back, BackDepth * scale) : Outside(p, capA[k], capB[k], capR[k]);
            }
            if (capCount > hipAt) p = OffScabbard(p, capA[hipAt], capB[hipAt], barWide, scale, ref s_beside[i]);
            if (wall is not null && !faceUp) p = OffSkirt(p, wall);
            var pushed = p - before;
            float far = pushed.Length();
            if (far > pushMost) { pushed *= pushMost / far; p = before + pushed; }
            s_old[i] += pushed;      // pushed, not thrown: the push leaves no speed behind
            if (p.Y < ground)
            {   // on the floor: it drags
                p.Y = ground;
                s_old[i].Y = ground;      // it lands, it does not bounce
                p.X += (s_old[i].X - p.X) * GroundGrip;
                p.Z += (s_old[i].Z - p.Z) * GroundGrip;
            }
            s_p[i] = p;
        }
    }

    /// <summary>
    /// Contact with the scabbard itself: its own length, width and thickness plus the cloth's, nothing around it. A point inside it goes back out on
    /// the side it came from, one that went through it in a step is stopped at the leather. Everything else is left alone.
    /// </summary>
    /// <param name="was">Where the point last was outside it, along the scabbard's width, thickness and length.</param>
    static Vector3 OffScabbard(Vector3 p, Vector3 a, Vector3 b, Vector3 wide, float scale, ref Vector3 was)
    {
        var axis = b - a;
        float length = axis.Length();
        if (length < 1e-4f) return p;
        axis /= length;
        wide = Vector3.Normalize(wide - axis * Vector3.Dot(wide, axis));
        var thin = Vector3.Cross(axis, wide);
        var d = p - a;
        float along = Vector3.Dot(d, axis), u = Vector3.Dot(d, wide), v = Vector3.Dot(d, thin);
        float hu = (HipMount.HalfWide + ScabbardGap) * scale, hv = (HipMount.HalfThick + ScabbardGap) * scale;
        bool known = !float.IsNaN(was.X);
        if (along > 0 && along < length && MathF.Abs(u) < hu && MathF.Abs(v) < hv)
        {
            float side = known && MathF.Abs(was.Y) >= hv ? was.Y : v;
            if (known && MathF.Abs(was.Y) < hv && MathF.Abs(was.X) >= hu) return p + wide * (MathF.CopySign(hu, was.X) - u);
            return p + thin * (MathF.CopySign(hv, side) - v);
        }
        if (known && was.Y * v < 0 && MathF.Abs(was.Y) >= hv)
        {   // on its other side now: through the leather, or round its edge?
            float t = was.Y / (was.Y - v), atU = was.X + (u - was.X) * t, atL = was.Z + (along - was.Z) * t;
            if (MathF.Abs(atU) < hu && atL > 0 && atL < length) return p + thin * (MathF.CopySign(hv, was.Y) - v);
        }
        was = new Vector3(u, v, along);
        return p;
    }

    /// <summary>
    /// Two neighbouring points with the scabbard between them: the cloth would run through the leather there. The one on the outer side comes back to
    /// the side the cape hangs on. Cloth that lies over it or round its end does not meet this: the line between the points misses the leather.
    /// </summary>
    static void Threaded(int i, int j, Vector3 a, Vector3 b, Vector3 wide, float scale)
    {
        var axis = b - a;
        float length = axis.Length();
        if (length < 1e-4f) return;
        axis /= length;
        wide = Vector3.Normalize(wide - axis * Vector3.Dot(wide, axis));
        var thin = Vector3.Cross(axis, wide);
        Vector3 p = s_p[i] - a, q = s_p[j] - a;
        float vp = Vector3.Dot(p, thin), vq = Vector3.Dot(q, thin);
        if (vp * vq >= 0) return;
        var at = p + (q - p) * (vp / (vp - vq));
        float along = Vector3.Dot(at, axis), u = Vector3.Dot(at, wide), hv = (HipMount.HalfThick + ScabbardGap) * scale;
        if (along <= 0 || along >= length || MathF.Abs(u) >= HipMount.HalfWide * scale) return;
        int k = vp < 0 ? i : j;
        var move = thin * (hv - MathF.Min(vp, vq));
        s_p[k] += move; s_old[k] += move;
        s_beside[k] = new Vector3(u, hv * 1.001f, along);
    }

    /// <summary>
    /// The scabbard this frame (world space), for the cape as drawn.
    /// </summary>
    static (Vector3 A, Vector3 B, Vector3 Wide, bool On) s_bar;

    /// <summary>
    /// The cloth's own thickness on the scabbard's leather: 1 cm.
    /// </summary>
    const float ScabbardGap = 0.1f;

    /// <summary>
    /// Where each point of the cape last was beside the scabbard.
    /// </summary>
    static Vector3[] s_beside = [];

    /// <summary>
    /// Brings two points toward their modelled distance by <paramref name="strength"/>; a pinned one does not move.
    /// </summary>
    static void Link(Cloth c, int i, int j, float strength, float scale, bool pinned)
    {
        var d = s_p[i] - s_p[j];
        float len = d.Length();
        if (len < 1e-6f) return;
        float rest = (c.Rest[i] - c.Rest[j]).Length() * scale;
        var move = d * ((len - rest) / len * strength);
        if (pinned) s_p[i] -= move;
        else { s_p[i] -= move * 0.5f; s_p[j] += move * 0.5f; }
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
    /// A point within a rounded bar's outline as seen from <paramref name="back"/>, and no further in front of it than <paramref name="depth"/>,
    /// pushed out to its back side.
    /// </summary>
    static Vector3 Behind(Vector3 p, Vector3 a, Vector3 b, float radius, Vector3 back, float depth)
    {
        var ab = b - a;
        float t = Math.Clamp(Vector3.Dot(p - a, ab) / MathF.Max(ab.LengthSquared(), 1e-8f), 0, 1);
        var from = p - (a + ab * t);
        float along = Vector3.Dot(from, back), side2 = (from - back * along).LengthSquared();
        if (side2 >= radius * radius) return p;
        float need = MathF.Sqrt(radius * radius - side2);
        if (along >= need || along < -depth) return p;
        return p + back * ((need - along) * Math.Clamp((along + depth) / (depth * 0.5f), 0, 1));      // fading out towards the far front
    }

    /// <summary>
    /// The distance from a point to a bar's axis.
    /// </summary>
    static float Distance(Vector3 p, Vector3 a, Vector3 b)
    {
        var ab = b - a;
        float along = Math.Clamp(Vector3.Dot(p - a, ab) / MathF.Max(ab.LengthSquared(), 1e-8f), 0, 1);
        return (p - (a + ab * along)).Length();
    }

    // ---- the cape as drawn: tented over whatever is still in it after the simulation, which eases its pushes and lets a fast leg or the blade through
    const float CalfOff = 1.02f, FootOff = 1.02f, ToeLong = 0.3f, GuardOff = 1.3f, HemOff = 0.3f, BladeOff = 0.7f, OffGap = 0.06f, UnderDepth = 9f, OffSide = 0.35f, OffDepth = 3.5f, OffDepthOver = 5f, OffFall = 0.82f, OffBack = 16f;      // the boots' and the hem's measured size: the cape lies on them, no room kept
    static readonly List<(Vector3 A, Vector3 B, float R)> s_offBars = [];
    static (Vector3 A, Vector3 Ab, Vector3 AbFlat, Vector3 Mid, float PerLength, float R, float Far)[] s_offNow = [];      // the same, made ready: Far = beyond this (squared) from the middle it cannot touch
    static int s_offCount;
    static float[] s_lift = [], s_need = [], s_ease = [];
    static Vector3 s_back;
    static float s_offScale = 1, s_offDt, s_offGround, s_offOver;

    /// <summary>
    /// The bars the drawn cape is kept behind, this frame (world space): lower legs, feet to the tip of the boot, worn weapons to their ends.
    /// </summary>
    static void KeepOff(Cloth c, SkeletonRig rig, ReadOnlySpan<Matrix4x4> palette, Matrix4x4 world, float scale, Vector3 back, float dt)
    {
        s_offBars.Clear();
        s_back = back; s_offScale = scale; s_offDt = dt;
        foreach (string side in (string[])["L", "R"])
        {
            if (rig.Handle($"Bip01 {side} Calf") is not int calf || rig.Handle($"Bip01 {side} Foot") is not int foot || rig.Handle($"Bip01 {side} Toe0") is not int toe) continue;
            Vector3 k = Vector3.Transform(BoneAt(rig, palette, calf), world), a = Vector3.Transform(BoneAt(rig, palette, foot), world), t = Vector3.Transform(BoneAt(rig, palette, toe), world);
            var ahead = t - a;
            if (ahead.LengthSquared() > 1e-8f) t += Vector3.Normalize(ahead) * ToeLong * scale;
            s_offBars.Add((k, a, CalfOff * scale));
            s_offBars.Add((a, t, FootOff * scale));
        }
        foreach (var (a, b) in SkirtCloth.Hems) s_offBars.Add((Vector3.Transform(a, world), Vector3.Transform(b, world), HemOff * scale));
        OffWeapons(world, scale);
        Ready();
    }

    static void OffWeapons(Matrix4x4 world, float scale)
    {
        var at = s_weaponAt;
        if (s_weaponOut || at.Length != s_weapons.Length) return;
        for (int w = 0; w < at.Length; w++)
        {
            var carried = at[w] * world;
            Vector3 a = Vector3.Transform(s_weapons[w].A, carried), b = Vector3.Transform(s_weapons[w].B, carried);
            var way = b - a;
            if (way.LengthSquared() > 1e-8f) way = Vector3.Normalize(way) * (WeaponRadius - 0.2f) * scale;
            s_offBars.Add((a - way, b + way, BladeOff * scale));
            var guarded = s_guarded;
            if (w < guarded.Length && guarded[w]) s_offBars.Add((Vector3.Transform(s_guardA, carried), Vector3.Transform(s_guardB, carried), GuardOff * scale));
        }
    }

    /// <summary>
    /// What every point asks of a bar, worked out once a frame.
    /// </summary>
    static void Ready()
    {
        s_offCount = s_offBars.Count;
        if (s_offNow.Length < s_offCount) s_offNow = new (Vector3, Vector3, Vector3, Vector3, float, float, float)[s_offCount];
        float depth = (OffDepth + OffDepthOver * s_offOver) * s_offScale;
        for (int i = 0; i < s_offCount; i++)
        {
            var (a, b, r) = s_offBars[i];
            var ab = b - a;
            var flat = ab - s_back * Vector3.Dot(ab, s_back);
            float side = r + OffSide * s_offScale, ahead = MathF.Max(depth, r + OffGap * s_offScale), far = ab.Length() * 0.5f + MathF.Sqrt(side * side + ahead * ahead) + 0.01f;
            s_offNow[i] = (a, ab, flat, (a + b) * 0.5f, 1 / MathF.Max(flat.LengthSquared(), 1e-6f), r, far * far);
        }
    }

    /// <summary>
    /// How far a point of the cape is inside a bar (boots, hems, a worn weapon), measured to its back: 0 when it is not.
    /// </summary>
    static float InBars(Vector3 p, Vector3 way, float depth)
    {
        float most = 0, gap = OffGap * s_offScale;
        foreach (ref readonly var bar in s_offNow.AsSpan(0, s_offCount))
        {
            if ((p - bar.Mid).LengthSquared() > bar.Far) continue;
            // seen from behind: the nearest place on the bar, and how far the point is in front of the bar's back there
            var ap = p - bar.A;
            float r = bar.R, t = Math.Clamp(Vector3.Dot(ap, bar.AbFlat) * bar.PerLength, 0, 1);      // AbFlat has nothing along the way
            var from = ap - bar.Ab * t;
            float along = Vector3.Dot(from, way), side2 = (from - way * along).LengthSquared();
            // a part's edge is as deep as its middle: the round only begins a little outside of it
            float beside = MathF.Max(0, MathF.Sqrt(side2) - OffSide * s_offScale);
            side2 = beside * beside;
            if (side2 >= r * r || along < -depth) continue;
            float need = MathF.Sqrt(r * r - side2) + gap - along;
            if (need > 0) most = MathF.Max(most, need * Math.Clamp((along + depth) / (depth * 0.3f), 0, 1));
        }
        return most;
    }

    /// <summary>
    /// Out of the skirt as it hangs now, to the skirt's own surface.
    /// </summary>
    static Vector3 OffSkirt(Vector3 p, SkirtCloth.SkirtWall wall)
    {
        var m = Vector3.Transform(p, s_wallTo);
        float row = m.Y / SkirtCloth.WallCell;
        if (row < 0 || row >= SkirtCloth.WallHigh - 1) return p;
        int near = (int)MathF.Round(row);
        float ax = m.X - wall.X[near], az = m.Z - wall.Z[near], most = s_wallMost + PlateThick;
        if (ax * ax + az * az >= most * most) return p;      // further out than the skirt reaches anywhere
        float reach = SkirtCloth.WallAt(wall, m.X, m.Y, m.Z, out float mx, out float mz), ox = m.X - mx, oz = m.Z - mz, out2 = ox * ox + oz * oz;
        // the hip plates lie on the skirt: as thick as they are, where they are
        float gap = float.Lerp(SkirtGap, PlateThick, Math.Clamp((m.Y - PlatesFrom) / 0.4f, 0, 1));
        if (reach <= SkirtCloth.NoWall * 0.5f || out2 <= 1e-6f || out2 >= (reach + gap) * (reach + gap)) return p;
        float grow = (reach + gap) / MathF.Sqrt(out2);
        m.X = mx + ox * grow; m.Z = mz + oz * grow;
        return Vector3.Transform(m, s_wallBack);
    }

    static SkirtCloth.SkirtWall? s_skirt;
    static Matrix4x4 s_wallTo, s_wallBack;      // world space to the skirt's standing space and back
    static float s_wallMost;

    /// <summary>
    /// How far a point may go within one step and still have its near shapes known.
    /// </summary>
    const float NearBy = 1f;
    static uint[] s_mask = [];

    /// <summary>
    /// How far each point of the sheet is drawn behind where it was simulated: enough to clear every bar, falling off evenly to the points around it.
    /// </summary>
    static void LiftOff(Cloth c)
    {
        int rows = c.Rows, cols = c.Cols, n = rows * cols, first = PinRows * cols;
        if (s_lift.Length != n) { s_lift = new float[n]; s_need = new float[n]; s_ease = new float[n]; }
        Array.Clear(s_need, 0, first);
        Split(first, n, static (from, to) =>
        {
            for (int i = from; i < to; i++) s_need[i] = InBars(s_p[i], s_back, (OffDepth + OffDepthOver * s_offOver) * s_offScale);
        });
        Array.Copy(s_need, s_ease, n);
        for (int pass = 0; pass < 2; pass++)
        {
            for (int i = first; i < n; i++)
            {
                s_ease[i] = MathF.Max(s_ease[i], OffFall * s_ease[i - cols]);
                if (i % cols > 0) s_ease[i] = MathF.Max(s_ease[i], OffFall * s_ease[i - 1]);
            }
            for (int i = n - 1; i >= first; i--)
            {
                if (i + cols < n) s_ease[i] = MathF.Max(s_ease[i], OffFall * s_ease[i + cols]);
                if (i % cols + 1 < cols) s_ease[i] = MathF.Max(s_ease[i], OffFall * s_ease[i + 1]);
            }
        }
        float fade = MathF.Exp(-OffBack * MathF.Max(s_offDt, 0));
        for (int i = first; i < n; i++)
        {
            int k = i % cols;
            float near = (s_ease[i] * 2 + s_ease[i - cols] + s_ease[i + cols < n ? i + cols : i] + s_ease[k > 0 ? i - 1 : i] + s_ease[k + 1 < cols ? i + 1 : i]) / 6;
            s_lift[i] = MathF.Max(MathF.Max(near, s_need[i]), s_lift[i] * fade) * Math.Clamp((i / cols - PinRows + 1) / 2f, 0, 1);
        }
    }

    /// <summary>
    /// Every vertex's offset and normal from the sheet as it lies, into the buffer being built.
    /// </summary>
    static void Shape(Cloth c, Matrix4x4 toBind)
    {
        int n = c.Rows * c.Cols, cols = c.Cols, total = c.Position.Length;
        LiftOff(c);
        for (int i = 0; i < n; i++)
        {
            var p = s_p[i] + s_back * s_lift[i];
            p.Y = MathF.Max(p.Y, MathF.Min(s_p[i].Y, s_offGround));      // not into the floor
            s_bind[i] = Vector3.Transform(p, toBind);
        }
        // shown a little smoother than simulated, down each column: a zigzag from point to point would show as kinks along the edges
        if (s_smooth.Length != n) s_smooth = new Vector3[n];
        s_bind.AsSpan(0, n).CopyTo(s_smooth);
        for (int r = PinRows; r < c.Rows - 1; r++)
            for (int k = 0; k < cols; k++)
            {
                int i = r * cols + k;
                s_bind[i] = s_smooth[i] * 0.5f + (s_smooth[i - cols] + s_smooth[i + cols]) * 0.25f;
            }
        // smoothing can sink it into what it lies on: out to the surface again, on the side of the scabbard it was simulated on
        if (Matrix4x4.Invert(toBind, out var fromBind))
            Split((PinRows + 1) * cols, n, (from, to) =>
            {
              for (int i = from; i < to; i++)
              {
                Vector3 p = Vector3.Transform(s_bind[i], fromBind), q = p;
                if (s_skirt is { } skirt) q = OffSkirt(q, skirt);
                q += s_back * InBars(q, s_back, (OffDepth + OffDepthOver * s_offOver) * s_offScale);
                if (s_bar.On && s_beside.Length == n)
                {
                    var was = s_beside[i];
                    q = OffScabbard(q, s_bar.A, s_bar.B, s_bar.Wide, s_offScale, ref was);
                }
                if (q != p) s_bind[i] = Vector3.Transform(q, toBind);
              }
            });
        Frames(s_bind, c.Rows, cols, s_frameU, s_frameN);
        if (s_build.Length != total * 4)
        {
            s_build = new uint[total * 4];
            s_ready = new uint[total * 4];
            for (int i = 0; i < total; i++) s_build[i * 4 + 3] = s_ready[i * 4 + 3] = 0x80008000u;      // "normal unchanged"
        }
        var words = s_build;
        int chunks = Math.Max(1, Math.Min(Environment.ProcessorCount / 2, 8)), size = (c.Moved.Length + chunks - 1) / chunks;
        Parallel.For(0, chunks, chunk =>
        {
            int end = Math.Min(c.Moved.Length, (chunk + 1) * size);
            for (int j = chunk * size; j < end; j++)
            {
                int v = c.Moved[j];
                At(s_bind, s_frameU, s_frameN, cols, c.Cell[j], c.S[j], c.T[j], out var at, out var fu, out var fn);
                var fb = Vector3.Cross(fn, fu);
                var o = c.Off[j];
                var nl = c.NormalIn[j];
                float u = c.Share[j];
                var delta = (at + fu * o.X + fn * o.Y + fb * o.Z - c.Position[v]) * u;
                var normal = fu * nl.X + fn * nl.Y + fb * nl.Z;
                if (u < 0.999f) normal = Vector3.Lerp(c.Normal[v], normal, u);
                words[v * 4] = BitConverter.SingleToUInt32Bits(delta.X);
                words[v * 4 + 1] = BitConverter.SingleToUInt32Bits(delta.Y);
                words[v * 4 + 2] = BitConverter.SingleToUInt32Bits(delta.Z);
                words[v * 4 + 3] = Oct(normal);
            }
        });
    }

    /// <summary>
    /// A direction packed as the client's offsets hold normals (octahedral, two signed 16 bit numbers).
    /// </summary>
    internal static uint Oct(Vector3 n)
    {
        float sum = MathF.Abs(n.X) + MathF.Abs(n.Y) + MathF.Abs(n.Z);
        if (!(sum > 1e-9f)) return 0x80008000u;
        float x = n.X / sum, y = n.Y / sum;
        if (n.Z < 0)
        {
            float ox = (1 - MathF.Abs(y)) * (x >= 0 ? 1 : -1), oy = (1 - MathF.Abs(x)) * (y >= 0 ? 1 : -1);
            x = ox; y = oy;
        }
        int ix = (int)MathF.Round(Math.Clamp(x, -1, 1) * 32767f), iy = (int)MathF.Round(Math.Clamp(y, -1, 1) * 32767f);
        return (uint)(ushort)(short)ix | ((uint)(ushort)(short)iy << 16);
    }

    internal static void Fail(string where, Exception e)
    {
        s_off = true;
        s_context?.LogError($"vertex cloth off ({where}): {e.GetType().Name}: {e.Message}");
    }

    internal static void Log(string text)
    {
        if (Interlocked.Increment(ref s_logged) <= 40) s_context?.Log(text);
    }
}
