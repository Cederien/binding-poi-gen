using Mutagen.Bethesda;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Cache;
using Mutagen.Bethesda.Plugins.Order;
using Mutagen.Bethesda.Plugins.Records;
using Mutagen.Bethesda.Skyrim;
using Mutagen.Bethesda.Strings;
using Noggog;

namespace BindingPoiGen;

public sealed class GenOptions
{
    public HashSet<string>? WorldspaceFilter;          // editor IDs; null = all
    public HashSet<string> CityTypes = new(StringComparer.OrdinalIgnoreCase) { "LocTypeCity", "LocTypeTown", "LocTypeSettlement" };
    public bool IncludeHouses;
    public bool IncludeBarracks;
    public bool GatesUseDoor;
}

/// <summary>One generated point of interest, in the shape Binding's location_*.json wants.</summary>
public sealed class Poi
{
    public required string Name;
    public string NpcName = "";
    public P3Float Pos;
    public FormKey? Door;
    public bool UseDoor;
    public string Kind = "";          // report only: shop/inn/gate/...
    public string Why = "";           // report only
    public string DedupeKey = "";     // destination location (or cell)
    public string Side = "";          // district: what to call it when it is not the main entrance
    public long DoorRank;             // lower = more likely the main entrance
}

/// <summary>All POIs for one Binding file: location_{LocationName}_{WorldspaceName}.json</summary>
public sealed class PoiGroup
{
    public required string LocationName;
    public required string WorldspaceName;
    public required string WorldspaceEdid;
    public List<Poi> Pois = new();
    public List<string> Skipped = new();
    public string FileName => $"location_{LocationName}_{WorldspaceName}.json";
}

public sealed class Generator
{
    readonly LoadOrder<IModListingGetter<ISkyrimModGetter>> _lo;
    readonly ILinkCache<ISkyrimMod, ISkyrimModGetter> _cache;
    readonly GenOptions _opt;
    readonly List<ISkyrimModGetter> _highToLow;

    static FormKey Sk(uint id) => new(ModKey.FromFileName("Skyrim.esm"), id);

    // location-type keyword -> kind, in order of preference when a location carries several
    static readonly (FormKey kw, string kind)[] LocKinds =
    {
        (Sk(0x0FC1A3), "player home"), (Sk(0x01CD57), "castle"), (Sk(0x01CD56), "temple"),
        (Sk(0x01CD5A), "guild"), (Sk(0x01CB87), "inn"), (Sk(0x01CB86), "shop"),
        (Sk(0x01CD58), "cemetery"), (Sk(0x018EF1), "mine"), (Sk(0x018EF2), "lumber mill"),
        (Sk(0x01CD5B), "ship"), (Sk(0x01CD55), "barracks"), (Sk(0x01CD59), "jail"),
        (Sk(0x01CB85), "house"), (Sk(0x0130DC), "dwelling"),
    };
    static readonly HashSet<string> WantedKinds = new() { "inn", "shop", "temple", "castle", "guild", "cemetery", "player home", "mine", "lumber mill", "ship" };
    static readonly FormKey LocTypeHold = Sk(0x016771);

    static readonly Dictionary<FormKey, string> JobByFaction = new()
    {
        [Sk(0x05091B)] = "innkeeper", [Sk(0x05091D)] = "blacksmith", [Sk(0x05091C)] = "apothecary",
        [Sk(0x0806A9)] = "jeweler", [Sk(0x0806A8)] = "tailor", [Sk(0x051592)] = "fletcher",
        [Sk(0x050921)] = "spells", [Sk(0x051596)] = "merchant", [Sk(0x07F6BE)] = "stall",
        [Sk(0x050920)] = "jarl", [Sk(0x05159A)] = "priest", [Sk(0x050922)] = "steward",
        [Sk(0x05091E)] = "court wizard", [Sk(0x0E3A49)] = "trainer", [Sk(0x0DEE93)] = "server",
    };
    static readonly HashSet<string> ShopJobs = new() { "blacksmith", "apothecary", "jeweler", "tailor", "fletcher", "spells" };

    public Generator(LoadOrder<IModListingGetter<ISkyrimModGetter>> lo, GenOptions opt)
    {
        _lo = lo;
        _opt = opt;
        _cache = lo.ToImmutableLinkCache<ISkyrimMod, ISkyrimModGetter>();
        _highToLow = lo.PriorityOrder.Select(l => l.Mod).Where(m => m != null).Cast<ISkyrimModGetter>().ToList();
    }

    static bool IsDeleted(IMajorRecordGetter r) => (r.MajorRecordFlagsRaw & 0x20) != 0;
    static bool IsInitiallyDisabled(IMajorRecordGetter r) => (r.MajorRecordFlagsRaw & 0x800) != 0;
    static string Str(ITranslatedStringGetter? s) => s?.String?.Trim() ?? "";

    // ------------------------------------------------------------ worldspace scan

    sealed class WsScan
    {
        public required IWorldspaceGetter Ws;
        public Dictionary<P2Int, ICellGetter> CellsByGrid = new();
        public List<IPlacedObjectGetter> TeleportRefs = new();
    }

    WsScan ScanWorldspace(IWorldspaceGetter ws)
    {
        var scan = new WsScan { Ws = ws };
        var seenRefs = new HashSet<FormKey>();
        var seenCells = new HashSet<FormKey>();

        void TakeRefs(IReadOnlyList<IPlacedGetter>? list)
        {
            if (list == null) return;
            foreach (var p in list)
            {
                if (p is not IPlacedObjectGetter r) continue;
                if (!seenRefs.Add(r.FormKey)) continue;          // a higher-priority version was already taken
                if (IsDeleted(r) || IsInitiallyDisabled(r) || r.TeleportDestination == null) continue;
                scan.TeleportRefs.Add(r);
            }
        }

        foreach (var mod in _highToLow)
        {
            if (!mod.Worldspaces.TryGetValue(ws.FormKey, out var mws)) continue;
            if (mws.TopCell != null) TakeRefs(mws.TopCell.Persistent);
            foreach (var block in mws.SubCells)
                foreach (var sub in block.Items)
                    foreach (var cell in sub.Items)
                    {
                        if (seenCells.Add(cell.FormKey) && cell.Grid != null && !IsDeleted(cell))
                            scan.CellsByGrid[cell.Grid.Point] = cell;
                        TakeRefs(cell.Persistent);
                    }
        }
        return scan;
    }

    static readonly FormKey CocMarker = Sk(0x000032);   // COCMarkerHeading
    readonly Dictionary<FormKey, P3Float> _entrance = new();   // interior cell -> its COC marker

    /// <summary>Unique NPCs placed (enabled) in the given interior cells, from the winning ACHRs.
    /// Also notes each cell's COC marker: designers put it at the front entrance.</summary>
    Dictionary<FormKey, List<INpcGetter>> PlacedNpcs(HashSet<FormKey> cells)
    {
        var result = new Dictionary<FormKey, List<INpcGetter>>();
        var seen = new HashSet<FormKey>();
        foreach (var mod in _highToLow)
            foreach (var block in mod.Cells)
                foreach (var sub in block.SubBlocks)
                    foreach (var cell in sub.Cells)
                    {
                        if (!cells.Contains(cell.FormKey)) continue;
                        foreach (var list in new[] { cell.Persistent, cell.Temporary })
                            foreach (var p in list)
                            {
                                if (p is IPlacedObjectGetter o && o.Base.FormKey == CocMarker && o.Placement != null && seen.Add(o.FormKey) && !IsDeleted(o))
                                    _entrance.TryAdd(cell.FormKey, o.Placement.Position);
                                if (p is not IPlacedNpcGetter a || !seen.Add(a.FormKey)) continue;
                                if (IsDeleted(a) || IsInitiallyDisabled(a)) continue;
                                if (!_cache.TryResolve<INpcGetter>(a.Base.FormKey, out var npc)) continue;
                                if (!npc.Configuration.Flags.HasFlag(NpcConfiguration.Flag.Unique)) continue;
                                if (!result.TryGetValue(cell.FormKey, out var l)) result[cell.FormKey] = l = new();
                                l.Add(npc);
                            }
                    }
        return result;
    }

    // ------------------------------------------------------------ helpers

    ILocationGetter? Loc(IFormLinkNullableGetter<ILocationGetter>? link) =>
        link != null && !link.IsNull && _cache.TryResolve<ILocationGetter>(link.FormKey, out var l) ? l : null;

    static bool HasKeyword(ILocationGetter l, FormKey kw) => l.Keywords?.Any(k => k.FormKey == kw) ?? false;

    bool HasTownKeyword(ILocationGetter l) =>
        l.Keywords?.Any(k => _cache.TryResolve<IKeywordGetter>(k.FormKey, out var kw) && kw.EditorID != null && _opt.CityTypes.Contains(kw.EditorID)) ?? false;

    /// <summary>A location counts as a town if it or a parent (below hold level) carries a city/town keyword.</summary>
    bool IsTownLocation(ILocationGetter l)
    {
        var cur = l;
        for (int depth = 0; cur != null && depth < 6; depth++)
        {
            if (HasKeyword(cur, LocTypeHold)) return false;
            if (cur.Keywords != null)
                foreach (var k in cur.Keywords)
                    if (_cache.TryResolve<IKeywordGetter>(k.FormKey, out var kw) && kw.EditorID != null && _opt.CityTypes.Contains(kw.EditorID))
                        return true;
            cur = Loc(cur.ParentLocation);
        }
        return false;
    }

    static string? LocationKind(ILocationGetter? l)
    {
        if (l?.Keywords == null) return null;
        foreach (var (kw, kind) in LocKinds)
            if (HasKeyword(l, kw)) return kind;
        return null;
    }

    readonly Dictionary<FormKey, bool> _vendorFaction = new();
    bool IsVendorFaction(FormKey fk)
    {
        if (_vendorFaction.TryGetValue(fk, out var v)) return v;
        v = _cache.TryResolve<IFactionGetter>(fk, out var f) && f.Flags.HasFlag(Faction.FactionFlag.Vendor);
        return _vendorFaction[fk] = v;
    }

    // vanilla lists most Job* factions at rank -1, so for "what is this NPC's job" any listing counts
    static IEnumerable<FormKey> MemberOf(INpcGetter npc) =>
        npc.Factions?.Select(f => f.Faction.FormKey) ?? Enumerable.Empty<FormKey>();

    readonly Dictionary<FormKey, string> _factionEdid = new();
    string FactionEdid(FormKey fk)
    {
        if (_factionEdid.TryGetValue(fk, out var e)) return e;
        e = _cache.TryResolve<IFactionGetter>(fk, out var f) ? f.EditorID ?? "" : "";
        return _factionEdid[fk] = e;
    }
    static IEnumerable<string> JobsOf(INpcGetter npc) =>
        MemberOf(npc).Select(f => JobByFaction.GetValueOrDefault(f)).OfType<string>();
    static readonly FormKey JobBardFaction = Sk(0x053514);

    /// <summary>The person Binding's narration should talk to at this place: scored on being placed there,
    /// owning it, being a vendor, and having the job that fits the place.</summary>
    (string npc, string? job, string note) PickNpc(ICellGetter cell, string? kind, List<INpcGetter>? placed, string placeName)
    {
        var owner = cell.Owner?.FormKey ?? FormKey.Null;
        var cands = new Dictionary<FormKey, INpcGetter>();
        foreach (var n in placed ?? new()) cands[n.FormKey] = n;
        if (!owner.IsNull && _cache.TryResolve<INpcGetter>(owner, out var ownerNpc)) cands[ownerNpc.FormKey] = ownerNpc;

        INpcGetter? best = null; int bestScore = 0; string? bestJob = null;
        foreach (var n in cands.Values)
        {
            if (Str(n.Name) == "") continue;
            int s = 0;
            var factions = MemberOf(n).ToHashSet();
            bool isOwner = n.FormKey == owner || factions.Contains(owner);
            bool isPlaced = placed?.Contains(n) ?? false;
            bool vendor = factions.Any(IsVendorFaction);
            var jobs = JobsOf(n).ToHashSet();
            if (isOwner) s += 30;
            if (isPlaced) s += 20;
            if (vendor) s += 40;
            if (factions.Contains(JobBardFaction)) s -= 30;
            var first = Str(n.Name).Split(' ', '-')[0];
            if (first.Length >= 3 && placeName.Contains(first, StringComparison.OrdinalIgnoreCase)) s += 25;   // "Elgrim's Elixirs"
            s += kind switch
            {
                "castle" => (jobs.Contains("jarl") ? 100 : jobs.Contains("steward") ? 40 : 0)
                            + (factions.Any(f => FactionEdid(f).Contains("JarlOwnership", StringComparison.OrdinalIgnoreCase)) ? 15 : 0),
                "temple" or "cemetery" => jobs.Contains("priest") ? 60 : 0,
                "inn" => jobs.Contains("innkeeper") ? 80 : 0,
                "shop" => jobs.Overlaps(ShopJobs) || jobs.Contains("merchant") ? 40 : 0,
                _ => jobs.Count > 0 ? 10 : 0,
            };
            // an NPC that is neither the owner nor placed here is just a faction member elsewhere
            if (!isOwner && !isPlaced) continue;
            // nobody with no job/vendor/owner tie to the place: no name (narration then talks about the place)
            if (!vendor && jobs.Count == 0 && n.FormKey != owner) continue;
            if (s > bestScore) { best = n; bestScore = s; bestJob = jobs.FirstOrDefault(j => ShopJobs.Contains(j)) ?? jobs.FirstOrDefault(); }
        }
        return best == null ? ("", null, "") : (Str(best.Name), bestJob, $"npc score {bestScore}");
    }

    static P3Float InFront(IPlacedObjectGetter r, float dist)
    {
        var pos = r.Placement?.Position ?? default;
        float rz = r.Placement?.Rotation.Z ?? 0;
        return new P3Float(pos.X + MathF.Sin(rz) * dist, pos.Y + MathF.Cos(rz) * dist, pos.Z);
    }

    string DoorText(IPlacedObjectGetter r)
    {
        var d = _cache.TryResolve<IDoorGetter>(r.Base.FormKey, out var x) ? x : null;
        return $"{r.EditorID} {d?.EditorID} {d?.Model?.File}";
    }
    static bool Has(string text, params string[] words) => words.Any(w => text.Contains(w, StringComparison.OrdinalIgnoreCase));

    static string SideHint(string text) =>
        Has(text, "sewer", "trapdoor", "grate", "hatch", "manhole", "barrel", "cellar") ? "hatch" : Has(text, "secret", "hidden") ? "hidden door" : "";
    string SideEntranceHint(Candidate c)
    {
        var hint = SideHint(DoorText(c.Ref));
        return hint != "" ? hint : Has(DoorText(c.Ref), "gate") ? "gate" : "side entrance";
    }

    /// <summary>Lower = more likely the main entrance. In this order: not a sewer/cellar/hidden door, the main gate or
    /// else any gate (towns only; Riften's and Whiterun's main gates are locked, the guards open them), not locked, closest to the interior's COC marker, from the plugin that made the place, lowest FormID.</summary>
    long EntranceRank(Candidate c)
    {
        var text = DoorText(c.Ref);
        long rank = c.Ref.FormKey.ID;
        if (c.Ref.FormKey.ModKey != c.DestCell.FormKey.ModKey) rank += 1L << 24;
        if (c.DestWs != null) { rank += (Has(text, "maingate", "frontgate") ? 0L : Has(text, "gate") ? 1L : 2L) << 37; }
        else if (_entrance.TryGetValue(c.DestCell.FormKey, out var coc))
        {
            // inside spot of the door, in steps of 64 units
            var inside = c.Ref.TeleportDestination!.Position;
            rank += (long)Math.Min(1000, (Dist(inside, coc) + Math.Abs(inside.Z - coc.Z)) / 64) << 25;
        }
        if ((c.Ref.Lock ?? c.DestRef.Lock) != null) rank += 1L << 36;
        if (SideHint(text) != "") rank += 1L << 39;
        return rank;
    }

    static string Compass(float dx, float dy)
    {
        var a = Math.Atan2(dx, dy) * 180 / Math.PI;   // 0 = north (+Y)
        if (a < 0) a += 360;
        string[] n = { "North", "Northeast", "East", "Southeast", "South", "Southwest", "West", "Northwest" };
        return n[(int)Math.Round(a / 45.0) % 8];
    }

    // ------------------------------------------------------------ main

    sealed class Candidate
    {
        public required IPlacedObjectGetter Ref;
        public required IWorldspaceGetter Ws;
        public required PoiGroup Group;
        public required IPlacedObjectGetter DestRef;
        public required ICellGetter DestCell;
        public IWorldspaceGetter? DestWs;
    }

    public List<PoiGroup> Run()
    {
        var groups = new Dictionary<string, PoiGroup>(StringComparer.OrdinalIgnoreCase);
        var worldspaces = _lo.PriorityOrder.Worldspace().WinningOverrides()
            .Where(w => !IsDeleted(w))
            .Where(w => _opt.WorldspaceFilter == null || (w.EditorID != null && _opt.WorldspaceFilter.Contains(w.EditorID)))
            .ToList();
        Log.Info($"scanning {worldspaces.Count} worldspace(s)");

        // pass 1: teleport doors standing in town locations, with their destination
        var cands = new List<Candidate>();
        foreach (var ws in worldspaces)
        {
            var wsName = Str(ws.Name);
            var t0 = DateTime.Now;
            var scan = ScanWorldspace(ws);
            Log.Info($"  {ws.EditorID} \"{wsName}\": {scan.CellsByGrid.Count} cells, {scan.TeleportRefs.Count} teleport doors ({(DateTime.Now - t0).TotalSeconds:F1}s)");
            if (scan.TeleportRefs.Count == 0) continue;
            var wsLoc = Loc(ws.Location);

            foreach (var r in scan.TeleportRefs)
            {
                var pos = r.Placement?.Position ?? default;
                var grid = new P2Int((int)Math.Floor(pos.X / 4096f), (int)Math.Floor(pos.Y / 4096f));
                scan.CellsByGrid.TryGetValue(grid, out var extCell);
                var here = Loc(extCell?.Location) ?? wsLoc;
                if (here == null) continue;
                var hereName = Str(here.Name);
                if (hereName == "" || !IsTownLocation(here)) continue;

                var key = $"{hereName}|{wsName}";
                if (!groups.TryGetValue(key, out var g))
                    groups[key] = g = new PoiGroup { LocationName = hereName, WorldspaceName = wsName, WorldspaceEdid = ws.EditorID ?? "" };

                string refId = $"{r.FormKey.ID:X6}:{r.FormKey.ModKey.FileName}";
                if (!_cache.TryResolve<IDoorGetter>(r.Base.FormKey, out var doorBase)) continue;   // prison markers etc.
                if ((doorBase.EditorID ?? "").Contains("Invisible", StringComparison.OrdinalIgnoreCase) ||
                    (doorBase.Model?.File.ToString() ?? "").Contains("invisible", StringComparison.OrdinalIgnoreCase))
                { g.Skipped.Add($"{refId}: invisible door"); continue; }
                var destKey = r.TeleportDestination!.Door.FormKey;
                if (!_cache.TryResolveContext<IPlacedObject, IPlacedObjectGetter>(destKey, out var destCtx))
                { g.Skipped.Add($"{refId}: destination door {destKey} not found"); continue; }
                if (destCtx.Parent?.Record is not ICellGetter destCellAny)
                { g.Skipped.Add($"{refId}: destination has no parent cell"); continue; }
                var destCell = _cache.TryResolve<ICellGetter>(destCellAny.FormKey, out var wc) ? wc : destCellAny;
                IWorldspaceGetter? destWs = null;
                if (!destCell.Flags.HasFlag(Cell.Flag.IsInteriorCell))
                {
                    // the context chain is ref -> cell -> (subblock/block) -> worldspace; find the worldspace
                    for (var c = destCtx.Parent; c != null; c = c.Parent)
                        if (c.Record is IWorldspaceGetter w) { destWs = _cache.TryResolve<IWorldspaceGetter>(w.FormKey, out var ww) ? ww : w; break; }
                }
                cands.Add(new Candidate { Ref = r, Ws = ws, Group = g, DestRef = destCtx.Record, DestCell = destCell, DestWs = destWs });
            }
        }

        // pass 2: who is placed inside those interiors
        var t1 = DateTime.Now;
        var placed = PlacedNpcs(cands.Where(c => c.DestWs == null).Select(c => c.DestCell.FormKey).ToHashSet());
        Log.Info($"  indexed NPCs in {placed.Count} destination interiors ({(DateTime.Now - t1).TotalSeconds:F1}s)");

        foreach (var c in cands)
        {
            var poi = MakePoi(c, placed);
            if (poi != null) c.Group.Pois.Add(poi);
        }
        foreach (var g in groups.Values) Finish(g);
        return groups.Values.Where(g => g.Pois.Count > 0).OrderBy(g => g.FileName).ToList();
    }

    Poi? MakePoi(Candidate c, Dictionary<FormKey, List<INpcGetter>> placed)
    {
        var r = c.Ref; var g = c.Group; var destCell = c.DestCell;
        string refId = $"{r.FormKey.ID:X6}:{r.FormKey.ModKey.FileName}";

        // where to stand: the spot the game puts you when you come OUT of that door (navmeshed by design)
        P3Float stand = c.DestRef.TeleportDestination?.Door.FormKey == r.FormKey
            ? c.DestRef.TeleportDestination!.Position
            : InFront(r, 120);
        // which of several doors is the main entrance: see EntranceRank
        long rank = EntranceRank(c);

        if (c.DestWs != null)
        {
            if (c.DestWs.FormKey == c.Ws.FormKey) return null;
            var parentWs = c.Ws.Parent?.Worldspace.FormKey;
            if (parentWs != null && c.DestWs.FormKey == parentWs.Value)
                return new Poi
                {
                    Name = "Gate", Pos = stand, Door = r.FormKey, UseDoor = _opt.GatesUseDoor, Kind = "gate",
                    Why = $"leads out to {c.DestWs.EditorID}", DedupeKey = c.DestWs.FormKey.ToString(), DoorRank = rank,
                };
            // a district/porch with its own worldspace (Gray Quarter, Dragonsreach porch, ...)
            var destName = Str(Loc(destCell.Location)?.Name);
            if (destName == "" || destName == g.LocationName) destName = Str(c.DestWs.Name);
            if (destName == "") { g.Skipped.Add($"{refId}: leads to unnamed worldspace {c.DestWs.EditorID}"); return null; }
            return new Poi
            {
                Name = destName, Pos = stand, Door = r.FormKey, UseDoor = false, Kind = "district",
                Side = SideEntranceHint(c),
                Why = $"leads to worldspace {c.DestWs.EditorID} (walk to the door only)", DedupeKey = c.DestWs.FormKey.ToString(), DoorRank = rank,
            };
        }

        var destLoc = Loc(destCell.Location);
        // some mods give every interior the town's own location: it does not tell which doors lead into the same house
        bool townWide = destLoc != null && (Str(destLoc.Name) == g.LocationName || HasTownKeyword(destLoc));
        var kind = LocationKind(destLoc);
        placed.TryGetValue(destCell.FormKey, out var placedHere);
        string cellName = Str(destCell.Name), locName = townWide && Str(destCell.Name) != "" ? "" : Str(destLoc?.Name);
        var (npc, job, npcNote) = PickNpc(destCell, kind, placedHere, cellName + " " + locName);
        string name = cellName != "" && (cellName.Contains(' ') || locName == "") ? cellName : locName != "" ? locName : cellName;
        if (name == "") { g.Skipped.Add($"{refId}: unnamed interior {destCell.EditorID}"); return null; }

        // a locked door nobody works behind (quest gates, sealed vaults, a key-only sanctum) is no walk target.
        // Shop and inn doors carry lock data too: their owners' packages unlock them during business hours.
        var lk = r.Lock ?? c.DestRef.Lock;
        if (lk != null && string.IsNullOrEmpty(npc))
        {
            g.Skipped.Add($"{name} {refId}: locked door, nobody works there to open it ({(int)lk.Level switch { 255 => "requires key", _ => lk.Level.ToString() }}{(lk.Key.IsNull ? "" : ", key")})");
            return null;
        }

        // several cells under one location (a temple and a mod's baths below it): the door into the cell named like
        // the location is the main entrance, whatever its FormID
        if (locName != "" && !string.Equals(cellName, locName, StringComparison.OrdinalIgnoreCase)) rank += 1L << 40;

        bool publicFlag = destCell.Flags.HasFlag(Cell.Flag.PublicArea);
        string why;
        if (kind != null && WantedKinds.Contains(kind)) why = $"location type {kind}";
        else if (kind == "barracks" && _opt.IncludeBarracks) why = "barracks";
        else if (kind == null && job != null && (ShopJobs.Contains(job) || job is "merchant" or "innkeeper")) { kind = job == "innkeeper" ? "inn" : "shop"; why = $"{npc} works here ({job})"; }
        else if (kind == null && publicFlag) { kind = "public"; why = "public-area cell"; }
        else if (_opt.IncludeHouses) why = "--include-houses";
        else { g.Skipped.Add($"{name}: {kind ?? "no type"}, private ({destCell.EditorID})"); return null; }

        // a label for the LLM narration: "Warmaiden's (blacksmith)", "The Bannered Mare (inn)"
        string label = kind == "shop" ? (job != null && ShopJobs.Contains(job) ? job : "shop")
                     : kind is "inn" or "temple" or "castle" or "guild" or "cemetery" or "mine" or "lumber mill" ? kind
                     : "";
        if (label != "" && !name.Contains(label, StringComparison.OrdinalIgnoreCase)) name = $"{name} ({label})";

        return new Poi
        {
            Name = name, NpcName = npc, Pos = stand, Door = r.FormKey, UseDoor = true, Kind = kind ?? "",
            Why = why + (npcNote != "" ? $", {npcNote}" : ""), DedupeKey = (townWide ? destCell.FormKey : destLoc?.FormKey ?? destCell.FormKey).ToString(), DoorRank = rank,
        };
    }

    void Finish(PoiGroup g)
    {
        if (g.Pois.Count == 0) return;
        float cx = g.Pois.Average(p => p.Pos.X), cy = g.Pois.Average(p => p.Pos.Y);

        // several doors into one place: keep the main entrance
        var keep = new List<Poi>();
        foreach (var grp in g.Pois.Where(p => p.Kind != "gate").GroupBy(p => p.DedupeKey))
        {
            var ordered = grp.OrderBy(p => p.DoorRank).ToList();
            keep.Add(ordered[0]);
            // a walled town: its other entrances are places of their own, named so nobody takes them for the gate
            if (ordered[0].Kind == "district")
            {
                var place = ordered[0].Name;
                var entrances = new List<Poi> { ordered[0] };
                foreach (var e in ordered.Skip(1).ToList())
                {
                    if (entrances.Any(k => Dist(k.Pos, e.Pos) < 1500 && Math.Abs(k.Pos.Z - e.Pos.Z) < 1000)) continue;
                    entrances.Add(e); keep.Add(e); ordered.Remove(e);
                    e.Why += ", further entrance";
                }
                float ex = entrances.Average(e => e.Pos.X), ey = entrances.Average(e => e.Pos.Y);
                foreach (var e in entrances.Skip(1)) e.Name = $"{place} ({Compass(e.Pos.X - ex, e.Pos.Y - ey).ToLowerInvariant()} {e.Side})";
                if (entrances.Count > 1) { ordered[0].Name = $"{place} (main entrance)"; ordered[0].Why += ", main entrance"; }
            }
            foreach (var extra in ordered.Skip(1)) g.Skipped.Add($"{extra.Name}: extra door {extra.Door} (kept {ordered[0].Door})");
        }
        // gates: merge gate doors closer than 1500 units, then name by compass direction
        var gates = new List<Poi>();
        foreach (var gate in g.Pois.Where(p => p.Kind == "gate").OrderBy(p => p.DoorRank))
        {
            if (gates.Any(k => Dist(k.Pos, gate.Pos) < 1500)) { g.Skipped.Add($"gate door {gate.Door}: next to another gate"); continue; }
            gates.Add(gate);
        }
        if (gates.Count == 1) gates[0].Name = $"{g.LocationName} City Gate";
        else foreach (var gate in gates) gate.Name = $"{g.LocationName} {Compass(gate.Pos.X - cx, gate.Pos.Y - cy)} Gate";
        foreach (var dup in keep.Concat(gates).GroupBy(p => p.Name).Where(x => x.Count() > 1))
        {
            int n = 1;
            foreach (var p in dup) p.Name = $"{p.Name} {n++}";
        }

        // order as a walking route (Binding's walk goes poi -> next index): nearest-neighbour tour from a gate
        var all = keep.Concat(gates).ToList();
        var route = new List<Poi>();
        var cur = gates.FirstOrDefault() ?? all.OrderByDescending(p => Dist(p.Pos, new P3Float(cx, cy, 0))).First();
        while (all.Count > 0)
        {
            all.Remove(cur);
            route.Add(cur);
            if (all.Count == 0) break;
            var c = cur;
            cur = all.OrderBy(p => Dist(p.Pos, c.Pos)).First();
        }
        g.Pois = route;
    }

    public static float Dist(P3Float a, P3Float b) =>
        MathF.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
}
