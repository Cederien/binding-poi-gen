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
* **Places with their own worldspace** (a walled city seen from outside, Gray Quarter, Dragonsreach porch) — walk
  to the door only. Every entrance gets its own entry: `Solitude (main entrance)`, `Solitude (east side entrance)`.
* Several doors into one building: only the main entrance is kept.
* How the main entrance is picked, most important first: not a sewer, cellar or hidden door; for towns the door
  that is a main/front gate, then any gate; not locked; for buildings the door nearest the interior's COC marker
  (designers put it at the front door); then the place's own plugin and the lowest FormID.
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

### MO2, as an executable

1. Put `BindingPoiGen.exe` anywhere outside the game folder, e.g. `<MO2>\tools\BindingPoiGen\`.
2. In MO2: *Executables → Edit → + → Add from file*, pick the exe. *Arguments* can stay empty, or take any
   option below (e.g. `--walled-cities`).
3. Run it. It finds the MO2 instance and the selected profile by itself and writes the mod
   `Binding POIs - Generated`, or, on a re-run, the enabled mod it wrote last time (it recognizes it by
   the report file, so you can rename the mod).
4. First run only: enable the new mod **below** BindingUpdated (so it wins).

Needs 0.2.0 or later; older versions crash when MO2 starts them.

### MO2, from a command line

Reads the instance from disk; MO2 can be open or closed:

    BindingPoiGen.exe --mo2 "C:\Modding\MO2" [--profile "My Profile"]

It writes the same mod folder as above. Re-run after changing city mods.
If you edited POIs in-game, those edits sit in Overwrite; they were merged into the output, so you can
delete the Overwrite copies afterwards (or leave them — they win either way).

### Vortex / manual installs

    BindingPoiGen.exe [--data "D:\Steam\steamapps\common\Skyrim Special Edition\Data"] [--plugins "%LOCALAPPDATA%\Skyrim Special Edition\Plugins.txt"]

### Options

| option | |
|---|---|
| `--out <folder>` | output mod folder. Default with MO2: the enabled mod an earlier run wrote, else `mods\Binding POIs - Generated`; otherwise `.\Binding POIs - Generated` |
| `--walled-cities` | only Whiterun, Solitude, Windhelm, Markarth, Riften |
| `--worldspaces A,B` | only these worldspaces (editor IDs, e.g. `Tamriel` for villages) |
| `--include-houses` | also private homes |
| `--include-barracks` | also guard barracks |
| `--gates-use-door` | walking to a gate also goes through it |
| `--no-merge` | ignore existing files |
| `--merge-radius <n>` | default 400 |
| `--no-pause` | don't wait for Enter at the end (it waits when double-clicked or started by MO2) |

`BindingPoiGen_report.txt` in the output folder lists every POI with the reason it was picked,
and every door that was skipped and why.

## Build

    dotnet publish -c Release -o publish

(.NET 9 SDK, Mutagen 0.52.)

## License

MIT, see [LICENSE](LICENSE).
