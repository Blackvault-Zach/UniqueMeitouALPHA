using System.Reflection;
using HarmonyLib;
using Meitou.Data;
using Meitou.Data.Characters;
using Meitou.Data.Fcs;
using Meitou.Data.Save;
using Meitou.Modding;

namespace UniqueMeitou;

/// <summary>
/// The mod's entry, named by "entry" in meitou.json. The data (UniqueMeitou.mod) adds the new Meitou Falling Sun, Katana, Wakizashi, Exile
/// Plank, Moon Cleaver, Fragment Axe and Staff and gives them to everything that carried the old ones. The code keeps each of them in its own look: old Meitou copies a save holds are
/// converted as each saved item is read, and a character that spawns with one always gets that weapon's own maker and model (the game rolls a
/// character's maker from all its "weapon level" entries for every weapon, so a character with two of these could get one in the other's look).
/// </summary>
public sealed class UniqueMeitouMod : IMod
{
    /// <summary>
    /// The mod's manifest id.
    /// </summary>
    public const string Id = "uniquemeitou";

    /// <summary>
    /// The vanilla Meitou grade (MATERIAL_SPECS_WEAPON).
    /// </summary>
    const string OldModel = "52293-rebirth.mod";

    /// <summary>
    /// One of the mod's weapons: the WEAPON, its model (MATERIAL_SPECS_WEAPON) and its maker (WEAPON_MANUFACTURER) in UniqueMeitou.mod.
    /// </summary>
    readonly record struct Look(string Weapon, string Model, string Maker);

    /// <summary>
    /// Vanilla WEAPON -> the mod's weapon, model and maker.
    /// </summary>
    static readonly Dictionary<string, Look> FromVanilla = new()
    {
        ["52306-rebirth.mod"] = new("1-UniqueMeitou.mod", "2-UniqueMeitou.mod", "3-UniqueMeitou.mod"),    // Falling Sun
        ["476-gamedata.base"] = new("16-UniqueMeitou.mod", "8-UniqueMeitou.mod", "9-UniqueMeitou.mod"),   // Katana (daisho with the wakizashi)
        ["1020-gamedata.base"] = new("7-UniqueMeitou.mod", "8-UniqueMeitou.mod", "9-UniqueMeitou.mod"),   // Wakizashi
        ["56728-Dialogue.mod"] = new("10-UniqueMeitou.mod", "11-UniqueMeitou.mod", "12-UniqueMeitou.mod"), // Exile Plank
        ["52300-rebirth.mod"] = new("18-UniqueMeitou.mod", "19-UniqueMeitou.mod", "20-UniqueMeitou.mod"), // Moon Cleaver
        ["477-gamedata.base"] = new("23-UniqueMeitou.mod", "24-UniqueMeitou.mod", "25-UniqueMeitou.mod"), // Fragment Axe
        ["52302-rebirth.mod"] = new("28-UniqueMeitou.mod", "29-UniqueMeitou.mod", "30-UniqueMeitou.mod"), // Staff
        ["52299-rebirth.mod"] = new("33-UniqueMeitou.mod", "34-UniqueMeitou.mod", "35-UniqueMeitou.mod"), // Paladin's Cross
    };

    /// <summary>
    /// The mod's WEAPON -> its look.
    /// </summary>
    static readonly Dictionary<string, Look> Own = FromVanilla.Values.ToDictionary(l => l.Weapon);

    /// <summary>
    /// Patches the save item reader (every saved item: characters, off-screen squads, containers, machines, the ground) and the character
    /// generator's weapon maker (every character that spawns).
    /// </summary>
    public void Initialize(ModContext context)
    {
        var reader = AccessTools.Method(typeof(SaveInventory), "ItemOf", [typeof(FcsRecord), typeof(List<SaveItem>)]);
        if (reader is null)
            context.LogError("SaveInventory.ItemOf not found: saved Meitou weapons are not converted.");
        else
            context.Harmony.Patch(reader, prefix: new HarmonyMethod(typeof(UniqueMeitouMod), nameof(Convert)));

        var maker = AccessTools.Method(typeof(CharacterGenerator), "MakeWeapon");
        if (maker is null)
            context.LogError("CharacterGenerator.MakeWeapon not found: spawned Meitou weapons are not kept to their own look.");
        else
            context.Harmony.Patch(maker, postfix: new HarmonyMethod(typeof(UniqueMeitouMod), nameof(KeepLook)));
        PointLeafAtKenshi(context);
        Looks.Patch(context);
        context.Log("UniqueMeitou loaded.");
    }

    /// <summary>
    /// Before a saved item is read: an old Meitou Falling Sun, Katana, Wakizashi or Exile Plank becomes the mod's, and one of the mod's weapons
    /// made with another of the mod's looks gets its own back; everything else about the item is kept.
    /// </summary>
    static void Convert(FcsRecord r)
    {
        var s = r.Strings;
        if (!s.TryGetValue("base data sid", out var weapon) || !s.TryGetValue("material sid", out var model)) return;
        if (FromVanilla.TryGetValue(weapon, out var to) && model == OldModel) { }
        else if (!Own.TryGetValue(weapon, out to) || model == to.Model) return;
        s["base data sid"] = to.Weapon;
        s["material sid"] = to.Model;
        s["company sid"] = to.Maker;
    }

    /// <summary>
    /// After a spawning character's weapon got its maker: one of the mod's weapons gets its own maker and model whatever was rolled, and an old
    /// Meitou Falling Sun, Katana, Wakizashi or Exile Plank (vanilla Meitou model, from another mod's character) becomes the mod's. Runs once per
    /// weapon at spawn only.
    /// </summary>
    static void KeepLook(GameDatabase db, GameRecord weapon, ref LoadoutWeapon? __result)
    {
        if (__result is not { } made) return;
        Look to;
        if (Own.TryGetValue(weapon.StringId, out to)) { if (made.Model?.StringId == to.Model) return; }
        else if (!FromVanilla.TryGetValue(weapon.StringId, out to) || made.Model?.StringId != OldModel) return;
        if (db.Find(to.Weapon) is not { } newWeapon || db.Find(to.Maker) is not { } maker || db.Find(to.Model) is not { } model) return;
        int level = maker.GetReferences("weapon models").Where(m => m.TargetStringId == to.Model).Select(m => m.Values.Value0).FirstOrDefault();
        __result = made with { Weapon = newWeapon, Manufacturer = maker, Model = model, Level = level > 0 ? level : made.Level };
    }

    // ---- LEAF from the Workshop: it looks for Kenshi's mods.cfg two folders above its own folder, which is only Kenshi when LEAF sits in
    // Kenshi\mods\LEAF; from workshop\content\233860\<id> it finds none and reads only its built-in leaf.json, never this mod's (the weapon
    // cloths). Until LEAF fixes that, its Kenshi folder is set to the real one before the first character is built (every mod is initialized by
    // then), and its read leaf.json list is dropped so it is read again from there. Once per run; nothing changes when LEAF is not loaded or
    // already finds mods.cfg.

    /// <summary>
    /// Kenshi's folder (this mod sits in Kenshi\mods\UniqueMeitou).
    /// </summary>
    static string s_kenshi = "";

    /// <summary>
    /// The mod's context, for the log.
    /// </summary>
    static ModContext? s_context;

    /// <summary>
    /// Whether LEAF has been looked at (once per run).
    /// </summary>
    static int s_leafDone;

    /// <summary>
    /// Patches the character builder so LEAF is pointed at Kenshi before the first character.
    /// </summary>
    static void PointLeafAtKenshi(ModContext context)
    {
        s_context = context;
        s_kenshi = Path.GetFullPath(Path.Combine(context.Folder, "..", ".."));
        var build = AccessTools.Method("Meitou.Game.Rendering.Characters.CharacterContent:Build");
        if (build is null)
        {
            context.LogError("CharacterContent.Build not found: LEAF from the Workshop will not read this mod's leaf.json.");
            return;
        }
        context.Harmony.Patch(build, prefix: new HarmonyMethod(typeof(UniqueMeitouMod), nameof(AimLeaf)));
    }

    /// <summary>
    /// Before a character is built, the first time only: LEAF's Kenshi folder becomes the real one if it has no mods.cfg there.
    /// </summary>
    static void AimLeaf()
    {
        if (Interlocked.Exchange(ref s_leafDone, 1) == 1) return;
        try
        {
            if (!File.Exists(Path.Combine(s_kenshi, "data", "mods.cfg")))
            {
                s_context?.Log("LEAF: no mods.cfg at " + s_kenshi + "; LEAF left as it is.");
                return;
            }
            Type? leaf = null, decide = null;
            foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (a.GetName().Name != "LEAFMeitou") continue;
                leaf = a.GetType("PZA.LEAF.Meitou.Cloth.Leaf");
                // The leaf.json list: LeafJsonRules in LEAF 0.6.21-bodypart.17 (the Workshop build), ClothDecide in older sources.
                decide = a.GetType("PZA.LEAF.Meitou.Cloth.LeafJsonRules") ?? a.GetType("PZA.LEAF.Meitou.Cloth.ClothDecide");
                break;
            }
            if (leaf is null || decide is null)
            {
                s_context?.Log("LEAF: not loaded; nothing to point.");
                return;
            }
            string? missing;
            try { missing = LeafRing.Patch(s_context!.Harmony, leaf.Assembly); }
            catch (Exception e) { missing = e.GetType().Name + ": " + e.Message; }
            s_context?.Log(missing is null ? "LEAF: the Moon Cleaver's knot slides round its ring." : "LEAF: the Moon Cleaver's knot stays put on its ring; not found: " + missing);
            try { missing = FingerRing.Patch(s_context!.Harmony, leaf.Assembly); }
            catch (Exception e) { missing = e.GetType().Name + ": " + e.Message; }
            s_context?.Log(missing is null ? "LEAF: the Fragment Axe's ring and finger swing." : "LEAF: the Fragment Axe's ring is left to LEAF's own springs; not found: " + missing);
            try { missing = TailWind.Patch(s_context!.Harmony, leaf.Assembly); }
            catch (Exception e) { missing = e.GetType().Name + ": " + e.Message; }
            s_context?.Log(missing is null ? "LEAF: the Staff's cloths flutter in the wind." : "LEAF: the Staff's cloths take LEAF's own wind; not found: " + missing);
            var dir = leaf.GetField("KenshiDir", BindingFlags.Public | BindingFlags.Static);
            var files = decide.GetField("s_files", BindingFlags.NonPublic | BindingFlags.Static);
            if (dir?.GetValue(null) is not string current || files is null)
            {
                s_context?.Log("LEAF: its Kenshi folder or leaf.json list not found (another LEAF version); left as it is.");
                return;
            }
            if (File.Exists(Path.Combine(current, "data", "mods.cfg")))
            {
                s_context?.Log("LEAF: already reads mods.cfg from " + current + ".");
                return;
            }
            dir.SetValue(null, s_kenshi);
            files.SetValue(null, null);
            s_context?.Log("LEAF: its Kenshi folder was " + current + " (no mods.cfg); set to " + s_kenshi + ", leaf.json files read again from there.");
        }
        catch (Exception e)
        {
            s_context?.LogError("LEAF: pointing it at Kenshi failed: " + e.GetType().Name + ": " + e.Message);
        }
    }
}
