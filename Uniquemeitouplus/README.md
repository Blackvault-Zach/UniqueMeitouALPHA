# UniqueMeitou PLUS (work in progress)

A separate mod for Kenshi with the Meitou client. Holy Lord Phoenix gets his own head, body, full plate armour, a fur-collared cape and a skirt of cloth panels. The cape and skirt are simulated in the mod's own code (no LEAF needed), and the Paladin's Cross hangs in a scabbard at his hip.

Unfinished: expect rough edges. Bits of plate, strap or hem still show through the cape in some strides.

## Install

1. Install **UniqueMeitou 0.0.7** or newer from this repository (it holds the Paladin's Cross).
2. Download [`build/UniqueMeitouPLUS-0.0.1.zip`](build/UniqueMeitouPLUS-0.0.1.zip) and extract it into `Kenshi\mods\` so the files sit in `Kenshi\mods\UniqueMeitouPLUS\`.
3. Enable both mods, UniqueMeitou PLUS last.

Two test starts are included: one as Holy Lord Phoenix himself, one as a pilgrim near him.

Built against Meitou 0.42.0; tried in a test scene on 0.47.1.

## Build from source

- .NET SDK with `net11.0`; the `Meitou.References` NuGet package is fetched by the build (`MeitouVersion` in this folder's `Directory.Build.props`).
- `dotnet build Uniquemeitouplus/UniqueMeitouPLUS.csproj`. It then copies the whole mod into `Kenshi\mods\UniqueMeitouPLUS` (path from `KENSHI_PATH`, else the default Steam folder; the game must be closed).
- To install somewhere else: `-p:KenshiDir=<folder that has a mods folder in it>`.
- Keep `<Optimize>true</Optimize>` in the project file: without it the cloth is more than ten times slower.

## Performance: where the time goes

One wearer running, 2560x1440, empty test scene, averages per frame:

| Part | ms | Code |
|---|---|---|
| Cape | 2.5 | `VertexCloth.cs` |
| Skirt and the plates that ride on it | 1.0 | `SkirtCloth.cs`, `PlateLift.cs` |
| Everything else about him on the processor | 0.5 | engine posing, `HipMount.cs` |
| **Processor, total for him** | **4.0** | |
| Graphics, more than his vanilla look | about 1.1 | about 440,000 triangles, 4096 textures |

The mod writes `vertex cloth: x ms a frame` and `skirt cloth: x ms a frame` to the Meitou log once, after its first 600 frames. The skirt line counts only the part the frame waits for.

Already done: one matrix per bone mix instead of per vertex, only vertices that move are uploaded, skirt vertices are placed while the cape is solved, contacts and panels run on several threads.

Not done yet:

- Cheaper cloth at a distance, and none off screen.
- Putting the cloth to sleep when he stands still.
- The links between cloth points (about 0.9 ms) are solved one after another; colouring them would allow threads or SIMD.
- Placing the cape's vertices (about 0.75 ms) on the graphics card.
- Fewer triangles on the chest piece (308,000).

What has to stay: the look, the smooth swing of the cape, and the cape touching what it hits (legs, skirt, scabbard) without passing through it or keeping a visible distance.

## Files

- `UniqueMeitouPLUS.mod`: game data (armour, head, hair, test starts).
- `UniqueMeitouPlusMod.cs`: entry, his head and body.
- `VertexCloth.cs`: the cape. `CapeCloth.cs`: the older cape on bones.
- `SkirtCloth.cs`: the skirt panels. `PlateLift.cs`: shoulder, thigh and hip plates that move with him.
- `HipMount.cs`: sword and scabbard at the hip, arms.
- `assets/`: models (`.mesh`), textures (`.dds`), and the cloth data beside the models: `phoenix_cape.sheet` (cape grid), `phoenix_chest.sheets` (skirt panels), `phoenix_chest.plates` (which vertices belong to which plate).
