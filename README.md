# BindingPoiGen

Generates the point-of-interest files Binding's leash walks use
(`SKSE\Plugins\StorageUtilData\bindingupdated\location_<Location>_<Worldspace>.json`)
from **your own load order**, so city overhauls (JK's, SurWR, Enhanced Solitude, Ultimate Markarth, …)
are covered without walking every street with the in-game editor.

One self-contained `BindingPoiGen.exe` — no .NET, Python or anything else to install.

## What it generates

For every town/city location (location keyword `LocTypeCity`, `LocTypeTown` or `LocTypeSettlement`):

* **Shops, inns, temples, palaces, guild halls, cemeteries, mines, player homes** — every exterior door
  into such an interior (decided by the interior's location type, then by who works there).
  * walk target = the spot the game puts you when you come *out* of that door (always on navmesh)
  * `door_ref` = that door, `use_door` = 1 (they go inside)
  * a locked door with nobody working behind it (quest gates, key-only sanctums, private manors) is skipped;
    shop and inn doors stay, their owners unlock them during business hours
  * `npc_name` = the jarl / innkeeper / shopkeeper placed there, when one can be told apart
  * name = the interior's name plus a hint for the narration: `Warmaiden's (blacksmith)`, `The Bannered Mare (inn)`
* **City gates** — doors out to the parent worldspace, named by direction. They walk *to* the gate but
  don't go through (`--gates-use-door` changes that).
* **Districts with their own worldspace** (Gray Quarter, Dragonsreach porch) — walk to the door only.
* Several doors into one place: the main entrance is kept — the door into the cell named like the
  location first (Temple of Dibella over a mod's baths below it), then the destination's own plugin, lowest FormID.
* Entries are ordered as a walking route (nearest next stop), which Binding's walk event follows.

Not generated (add these in-game with Binding's POI editor): exit points for unwalled towns,
outdoor spots (forges, stalls, trees, wells), interiors such as Dragonsreach's throne.

## Merging with existing files

Existing `location_*.json` files (shipped with Binding, or your own edits in MO2's Overwrite) are
**kept as they are** and only extended: a generated POI is skipped when an existing entry uses the same
door or stands within 400 units (`--merge-radius`). Entries you deleted in-game stay deleted.
The tool's own earlier output (the `--out` folder) and ESLifier's remapped copies of it are not merged:
those are regenerated.
Older hand-written files get the per-entry keys Binding's editor writes (`_deleted`, `_fixed_leash`, …).

## Usage

MO2 (reads the instance from disk; MO2 can be open or closed):

    BindingPoiGen.exe --mo2 "C:\Modding\MO2" [--profile "My Profile"] --out "C:\Modding\MO2\mods\Binding POIs - Generated"

Then enable the new mod in MO2 **below** BindingUpdated (so it wins). Re-run after changing city mods.
If you edited POIs in-game, those edits sit in Overwrite; they were merged into the output, so you can
delete the Overwrite copies afterwards (or leave them — they win either way).

Vortex / manual installs (or added as an MO2 executable, which uses MO2's virtual Data folder):

    BindingPoiGen.exe [--data "D:\Steam\steamapps\common\Skyrim Special Edition\Data"] [--plugins "%LOCALAPPDATA%\Skyrim Special Edition\Plugins.txt"]

Options:

| option | |
|---|---|
| `--out <folder>` | output mod folder (default `.\Binding POIs - Generated`) |
| `--walled-cities` | only Whiterun, Solitude, Windhelm, Markarth, Riften |
| `--worldspaces A,B` | only these worldspaces (editor IDs, e.g. `Tamriel` for villages) |
| `--include-houses` | also private homes |
| `--include-barracks` | also guard barracks |
| `--gates-use-door` | walking to a gate also goes through it |
| `--no-merge` | ignore existing files |
| `--merge-radius <n>` | default 400 |

`BindingPoiGen_report.txt` in the output folder lists every POI with the reason it was picked,
and every door that was skipped and why.

## Build

    dotnet publish -c Release -o publish

(.NET 9 SDK, Mutagen 0.52.)

## License

MIT, see [LICENSE](LICENSE).
