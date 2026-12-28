# UniqueMeitou (alpha)

Unique models for Meitou-grade weapons in Kenshi, for the Meitou client.

| Weapon | Carried by |
|---|---|
| Falling Sun | Mad Cat-Lon |
| Katana | Koin |
| Wakizashi (with a black cloth tied below the saya mouth) | Lady Kana, Slave Mistress Grace, Slave Mistress Ren |
| Exile Plank (with a cloth wrap) | Gorrillo |
| Moon Cleaver (with a black cloth hanging from a ring on the pommel) | The Preacher |
| Fragment Axe (carved dark wood with obsidian teeth, and a ring of severed fingers on the handle) | Esata the Stone Golem, Mukai The Mountain |
| Staff (carved indigo and gold waves, with a cloth tied at each end) | Spider Foreman |
| Paladin's Cross (ornate gold cross hilt, black leather and gold wire grip, ruby in the pommel) | Holy Lord Phoenix |

The katana and wakizashi share their fittings (saya, tsuka, tsuba), so together they form a daisho.

- Every Meitou copy of these weapons uses the new model and texture, whoever carries it.
- Meitou copies already in a save are converted when the save loads.
- The wakizashi, Exile Plank, Moon Cleaver and Staff cloths and the Fragment Axe's ring need **LEAF** installed and enabled; LEAF hangs and swings them, and the Staff's cloths stream in the wind. Without LEAF the weapons show without their cloth or ring.
- Adds a test start, **UniqueMeitou Test**, at The Hub with a squad carrying all seven weapons.

## Install

1. Download [`release/UniqueMeitou-0.0.7.zip`](release/UniqueMeitou-0.0.7.zip).
2. Extract it into `Kenshi\mods\` so the files sit in `Kenshi\mods\UniqueMeitou\`.
3. Enable **UniqueMeitou** in the mod list.
4. Optional: subscribe to and enable **LEAF** for the cloths and rings.

Requires Meitou 0.31.0 or newer.

## Build from source

- .NET SDK with `net11.0`, and the `Meitou.References` NuGet package (version set by `MeitouVersion` in `Directory.Build.props`).
- `dotnet build UniqueMeitou/UniqueMeitou.csproj`. After a build it copies the mod into `Kenshi\mods\UniqueMeitou` (path from `KENSHI_PATH`, else the default Steam folder; the game must be closed).

## UniqueMeitou PLUS (work in progress)

A separate mod in [`Uniquemeitouplus/`](Uniquemeitouplus/): the carrier of the Paladin's Cross in his own armour, with simulated cloth. It needs this mod.

## Files

- `UniqueMeitou/UniqueMeitou.mod`: the game data (weapons, their textures and makers, the carriers, the test start).
- `UniqueMeitou/UniqueMeitouMod.cs`, `LeafRing.cs`, `FingerRing.cs`, `TailWind.cs`, `Looks.cs`: the code part (save conversion, how the Moon Cleaver's ring, the Fragment Axe's ring and the Staff's cloths move, how the metal and detail are drawn).
- `UniqueMeitou/assets/`: models (`.mesh`), textures (`.dds`), cloth rigs (`.skeleton`) and the LEAF rules (`leaf.json`).
