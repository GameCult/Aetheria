<!-- Prose map for campaign aetheria-living-world. Economy section by Modeling modeling-ag9-economy, session self-2026-10-27-ag9, read at master 30030af6e (after merges 1ed357902 cut-economy-checks and 30030af6e cut-recipe-role-inputs). Target in force: aetheria-living-world:target:r2. -->
# Aetheria living world: map

Target: `aetheria-living-world:target:r2`. Its prose (`docs/aetheria-living-world-target.md`, cited at d61948f6) is on branch `eureka/aetheria-living-world-target` only, not on master (see Stale and missing). Prior art: `docs/research/2026-10-22-crafting-chains-prior-art.md`, `docs/research/2026-10-23-recipe-graph-structure-prior-art.md`. Rulings the economy code answers to: `salvage-by-input-role`, `ores-fill-metal-roles`, `ores-are-regional`, `draw-is-one-use`, `consumer-demand-shared-only`, `upkeep-leads-to-output`, `consumer-goods-share-gear-components` (all `aetheria-living-world:ruling:`).

This page maps what is live. Of the target's invariants, the catalog checks (L-recipe, L-one-kind-list, L-lore, L-source-sink, L-productive, L-deep report, L-consumer-demand role half) are live. Nothing in the running simulation is: no stock ledger, grades, lots, allocators, obligations, workforce or gate flow exists in code yet.

## The economy: catalog records and checks

### Records (catalog, `GameData/Aetheria.cc`, registered in `AetheriaStores.CatalogTypes`)

All in `Assets/Scripts/ServerShared/Recipes.cs` unless noted.

- **`RecipeData`** (`aetheria.recipedata` v1, key `recipe:<output key>`). The one record of what a recipe makes and takes. Keys: 0 Output, 1 OutputCount, 2 Inputs (`CommodityCount`: named commodities), 3 Cycle, 4 Workforce, 5 Upkeep (`CommodityCount`), 6 StationKind, 7 LoreHook, 8 Fills (role names this commodity fills), 9 RoleInputs (`ItemRole` {Name, Count}, the type `CraftedItemData.Roles` uses; additive, an older record reads an empty list).
- **`CommodityCount`** {Commodity, Count}. Names one commodity, never "commodity or role" (forbidden: a role field here).
- **`OutsideMarketData`** / **`OutsideMarketRow`** (`outside-market:<id>`): the region gate's rows {Commodity, Price, Buys, Sells, RatePerHour}.
- Read beside them, owned elsewhere: `CraftedItemData.Roles` (`ItemData.cs`; designs and `CompoundCommodityData`), `FactionProductData` with `LoadoutGenerator.IsOffered`, `WeaponData.AmmoType`, `StationKindData`.

### Where a recipe's role slots live (two stores, one reader)

A recipe takes roles from exactly one of two places:

1. **The output's own roles** when the output is a `CraftedItemData` with roles (`Recipes.IsRoleRecipe`): every gear and hull design, and every consumer good (a `CompoundCommodityData` with roles; `Recipes.IsConsumerGood` = commodity output and role recipe).
2. **`RecipeData.RoleInputs`** for every other recipe: an intermediate commodity that takes a role, for example iron taking 2 x iron-ore, which hematite or ilmenite fills.

`Recipes.RoleInputsOf(catalog, recipe)` is the only reader of a recipe's role slots and picks between them. L-recipe refuses a role recipe that also carries RoleInputs, so the two stores never both speak for one recipe. Consequence to keep in mind: a commodity recipe whose slots come from RoleInputs is not a consumer good; only a commodity whose item carries Roles is.

### Owners

| what | owner | notes |
|---|---|---|
| what a recipe makes and takes | `RecipeData` | role slots never copied into Inputs |
| a recipe's role slots | `Recipes.RoleInputsOf` | sole reader; `Recipes.RolesOf(output)` is read directly only by L-recipe's design-shape checks and by `DesignRoles` (roles a design demands, not slots) |
| who may fill a role | `Recipes.Fillers(catalog, role)` | commodity recipes whose Fills name the role, ordinal by key; derived per call |
| which designs need a recipe and demand roles | `EconomyChecks.OfferedDesigns` | offered by some faction (`LoadoutGenerator.IsOffered`), Station and Turret hulls excluded |
| which roles some design demands | `EconomyChecks.DesignRoles` | offered designs plus every design a recipe makes, recipe or no |
| which commodities a weapon draws | `EconomyChecks.Drawn` | sole reader of offered designs' `WeaponData.AmmoType`; shared by SourceSink and ConsumerDemand |
| what the gate buys and sells | `EconomyChecks.Gate` | from `OutsideMarketData` rows |
| every economy rule | `EconomyChecks` (`Assets/Scripts/ServerShared/EconomyChecks.cs`) | `Check` runs Recipe, Lore, SourceSink, Productive, ConsumerDemand and reports Deep |
| catalog report and authoring | `tools/AetherDb/EconomyCommand.cs` (`economy report`, `economy author <batch>` dry run and apply) | calls `EconomyChecks.Check`; prints recipe lines through `RoleInputsOf`; authoring batches in `tools/AetherDb/Economy/` (Munitions) |
| which filler a running facility consumes | **unowned** | decided at production time by the production organ of cut facilities-and-setting; nothing stores it today, and no record may (forbidden writer below) |

### Rules and what each reads

All rules but Recipe read recipes through `AllRecipes`/`Sound`, which drops null lists and entries without changing the stored record; Recipe alone names malformations.

- **L-recipe (`Recipe`)**: every commodity and every offered design has a recipe (pending faults); each recipe is well formed; Fills only on commodities; no RoleInputs on a role recipe; every role in `RoleInputsOf` has at least one filler. **L-one-kind-list** is raised here too (no faction places the recipe's station kind).
- **L-lore (`Lore`)**: a commodity's recipe has a lore hook.
- **L-source-sink (`SourceSink`)**: source is a grounded chain (`Depths` seeded with what the gate sells) or a gate sale. Sink is any of: a recipe's Inputs or Upkeep take it; it fills a role in `DesignRoles` or in any recipe's `RoleInputsOf`; an offered weapon draws it; the gate buys it. Consumer goods skip the sink half until needs tables exist.
- **L-deep (`Deep`)**: steps from extraction, a role as deep as its shallowest filler (`Candidate`). Reported, refuses nothing.
- **L-productive (`Productive`)**: spectral radius of the input matrix (Inputs, upkeep, workforce load, role inputs at their worst filler) below 1, naming the cycle; members ordinal-sorted, message in cycle order.
- **L-consumer-demand (`ConsumerDemand`, role half)**: for each non-raw, non-consumer commodity, walk forward over `takenBy` edges (Inputs, Upkeep, and an edge from each filler of every role in `RoleInputsOf`, commodity recipes only). If the reach contains a consumer good, it passes. Otherwise its uses are the distinct `DesignRoles` its reach fills, plus each drawn commodity in reach (a draw is one use), plus "upkeep" if anything in reach is upkeep. Fault when there are two or more uses or any upkeep. "Shared" is derived on every check; there is no stored flag or exemption list. The gate counts as no use. The needs-table half waits on cut 7.

### Derived state (never stored)

Role slots per recipe (`RoleInputsOf`), fillers per role, `OfferedDesigns`, `DesignRoles`, `Drawn`, gate sets, depths, the consumer-demand reach and uses, and the productivity matrix are all recomputed on every `Check`. No cache.

### Forbidden writers

- No rule reads `RolesOf(output)` for role slots; only `RoleInputsOf` does.
- `CommodityCount` gains no role field.
- No stored filler choice on `RecipeData` or any catalog record.
- No second "designs that demand roles" set: Recipe, SourceSink and ConsumerDemand read `OfferedDesigns`/`DesignRoles`.
- No stored "shared" flag or consumer-demand exemption list.
- `EconomyChecks` never writes the catalog. Only `economy author` apply (through `EconomyCommand`, after its held-fault checks) and the AetherDb catalog tools write `RecipeData`.

### Shared paths

`economy report`, `economy author` dry run and apply, and the planned Open/Compose wiring all call `EconomyChecks.Check`. Depth, source, sink, productivity, consumer demand and L-recipe all read role slots through `RoleInputsOf`. `EconomyCommand` refuses an authoring batch that introduces a fault or raises a held cycle's radius beyond relative noise (`RiseNoise` = 1e-12); an unknown batch name is refused without echoing it.

### Verification layer

- Unit: `tests/Aetheria.Shared.Tests/` `EconomyChecksTests`, `EconomyChecksFurtherTests`, `EconomyNullGuardTests`, `RecipeSchemaTests`, `RecipeRoleInputTests`, on `EconomyFixture` (Gear/Hull builders, EditRecipe, Reopen, Healthy).
- Command against the shipped catalog: `EconomyCommandTests` runs `Run`'s report and author dry-run branches against `GameData/Aetheria.cc`, asserts the output equals `Report`/`Author`, Console stays silent, and the catalog stays byte-identical.
- Suite: `Aetheria.Shared.Tests` on Yggdrasil (2848 green at dc4838bd9). The whole-suite Stryker run is infeasible (times out at 14400 s); mutation runs use a throwaway slim project over the six economy test files, never committed.
- The shipped catalog report is the content-level check: at 30030af6e it reports 146 faults (cut report total; 124 L-recipe + 18 L-source-sink + 4 L-consumer-demand by arithmetic from the h1 split, not separately reported. The consumer-demand four: Ballistic Powder, Nitric Acid, Nitrocellulose, Potassium Nitrate; Rocket Motor's no-sink line is gone).
- Untriaged: mutation survivors off the diffs' lines in `EconomyChecks.cs` (Productive numerics, the message join) and `EconomyCommand.cs` (apply and atomicity strings).

### Cut line for the next economy cuts

- facilities-and-setting: owns filler choice at production time and must read slots through `RoleInputsOf` and fillers through `Fillers`; it must not store the choice on the recipe.
- needs tables (cut 7): the needs half of L-consumer-demand and the consumer-good sink in SourceSink.
- Open follow-up: `recipe-less-design-roles` (pre-existing, left alone by cut-economy-checks h2).

## Body facts: player loop (nibu-imagination, 2026-11-27, at 305d9cde7)

Probe: a throwaway env-gated test in a detached worktree (removed), on the shipped catalog through the RunStartTests fixture. Spec: `aetheria-living-world:cut_spec:cut-economy-balance-player-loop.r1`.

- Mining sortie, DemoTerminus seeds 1 2 3 69 97: the driver holds the ship 40 units off each rock in index order and fires every weapon, with at most 60 s a rock and a 900 s cap. Seed 1 (2x Light Laser, Metallic belt) broke 32 rocks in 155 sim-s, filled the 16-cell hold, got 130 units, and sells for 1088 (about 420 credits a sim-minute). Seeds 2, 3, 69 and 97 (Cell Blaster fits) broke 1 to 6 rocks in 900 s and sell for 8 to 233. Follow-up `demo-starter-fit-cannot-mine`.
- Cost, measured as two interleaved repetitions over the five seeds: a median 0.0625 wall-s per sim-second (eight 900 s runs took 51.5 to 61.1 s each). A launch takes a median 141 ms after a 455 ms first warm-up.
- Determinism: one ItemManager shared across launches changes same-seed results (seed 97 sold for 233 then 63), so each sample needs its own ItemManager.
- Offered-design ladders (dearest over cheapest offered design, authored prices): ExplosivelyPropelled 30x, Laser 3.6x, MicroMissile 3.3x, ParticleProjection 2.3x, Reactor 14.4x, Sensors 30x, Radiator 10x, Thruster 10x, Tool 6x, CargoBay 14x, Hull/Ship 1.3x. Nine offered designs have recipes. At design-bills (nibu/design-bills) those nine are priced from their chains (ExplosivelyPropelled ladder 10.6x, LMG 2756 to Charged Scattergun 29221, top gun 18.8 sorties on the one measured sortie) and StartingCredits is 4000, which buys one upgrade, not the ladder; the 57 offered designs without a recipe keep their rescaled authored prices and ladders. Before design-bills the ExplosivelyPropelled ladder was an authored 30x and StartingCredits (150000) covered every offered design.
- `economy balance` at head: median implied wage 0.00722 per worker-second, 70 links, 23 faults. At design-bills: 74 links, 14 faults (H-wage on ores only); `economy balance --loop` adds the H-ladder band (10-30x, Weapon/* and Gear/* only) and the H-afford band (10-20 sorties to the dearest design of a category), both reported against one measured sortie.

## Body facts: zone body identity (nibu-imagination, 2026-11-27, at d3e51f22d and e32b04d5d)

Probe: throwaway tests `ZzZoneKeyProbe` / `ZzZoneKeyOverlapProbe` in a detached worktree at e32b04d5d (the player-loop head), two processes each, shipped catalog. Spec: `aetheria-living-world:cut_spec:cut-zone-body-sites.r1`.

- Identity now: `ZoneGenerator` writes each body and orbit with a keyless `cache.Upsert`; CultCache mints `Guid.NewGuid().ToString("N")` for a document it holds no handle for (`CultCache.CreateStoredDocument`). A body's `Name` ([CultName]) is the key's first eight characters. Nothing reads a body's `Name`; nothing calls `GetByName` on a body type. CultCache refuses shared index values, not shared names.
- Three readers hash a body's key and so carry its randomness: `FireControl.Extract` (ore weights: StableHash of `field:index:ore`), `Entity.ByIndexThenField` (chunk tie-break on `CultRecordKey.GetHashCode`, which is .NET's process-randomized string hash, so the order differs between processes even for one key) and `DrawAhead.DrawListOf` (which rock meshes a belt draws). `FieldKinds.Ensure` already takes a seed-derived site (`{seed}:belt:{index}`, `:swarm:`, `:lane:`), except on first load of a kindless belt, where `Zone` passes the key.
- Readers that keep keys as opaque identity: `ZonePack.Planets`/`Orbits`, `ChunkId.Field`, `ChunkWearPack.Field`, `Zone.Planets`/`AsteroidBelts`, `ZoneRenderer._beltDraw`, `WellNode`. No CultNet contract and nothing in `native/aetherlight` names a body.
- The run store holds two runs at once: `RunSave.Replace` starts a new run with the saved run's records still stored and, on success, removes the saved keys; `RunSave.Beside` runs a simulation beside it. Every scenario but InfiniteFunLand is `Saved` with a fixed `Seed`, so replaying one while its save exists generates the same zone seed into the same keyspace. A key that is a pure function of the seed would be upserted over the saved run's body, and Replace would then delete the new run's body.
- Baseline at e32b04d5d, DemoTerminus seed 1, cap 300 s, starter fit, two calls in each of two processes: rocks 32/32/32/31, units 131/133/131/129, hold full 160.42/160.42/160.42/148.28 s, sell 1255/3099/1261/1577. Seed 2: sell 16/16 in one process and 11/11 in the other.
- Prototype (a persisted `BodyData.Site` that the generator writes, `SiteOr(key)` in Extract, tie-break and DrawAhead, names from `StableHash(Site)`): seed 1 rocks 32, units 131, hold full 160.42 s and sell 1734 in all four samples. Seed 2 sold 13 in all four.
- Same seed generated twice into one store (the shape of Replace), prototype: 11 bodies, then 22. Keys are disjoint, both generations' sites and names are equal, the first generation's documents are still held at their keys, and the duplicate names are admitted.

## Body facts: compound stacks (nibu-imagination, 2026-11-27, at 6702b01bf)

Probe: throwaway test `ZzImagStackProbe` in the detached worktree `F:\aeth-wt\imag-compound-stacks` (CultLib 7225835d, CultMath f1edfa45), with `CompoundCommodity` given `[Key(13)] Quantity { get; set; } = 1`, `SimpleCommodity.Quantity` made a property and `CompoundCommodityData` given `[Key(12)] MaxStack = 10`; reverted after. Spec: `aetheria-living-world:cut_spec:cut-compound-commodity-stacks.r2`.

- A pre-cut `CompoundCommodity` (union arm 1, 12 slots, lot in slot 11, hand-written bytes) reads with `Lot` 42 and `Quantity` 1: a missing trailing key keeps the property initializer. A new one round-trips `Lot` 7, `Quantity` 5 (22 bytes); its JSON gains `"quantity"`.
- `SimpleCommodity.Quantity` as an auto-property writes the same three-slot array as the field (`92 00 93 A5 probe 00 09`), and all eight `FungibleCommodityTests` pass with it, the pre-ruling 3- and 12-slot reads included.
- The shipped catalog loads with the extra `CompoundCommodityData` slot: 63 compound records, every `MaxStack` 10 (CultCache `CompatibleDrift` defaults the missing slot; precedent `HullData.Kind`, fba7bd1b4, added a slot with no catalog rewrite). Simple records: `MaxStack` 10 on 47, 5 on 3.
- Keys taken on the item side: `ItemInstance` 0-1; `CraftedItemInstance` 2, 9, 10 retired, 11 `Lot`; `EquippableItem` 7, 8, 12; keys 3-6 held fields removed before 2026-09 (Ingredients, Name, Blueprint, SourceEntity). So `CompoundCommodity.Quantity` takes 13. On the design side `CraftedItemData` holds 9 (`Roles`) and `CompoundCommodityData` retired 10 and 11, so its `MaxStack` takes 12.
- No live path mints more than one compound unit per lot today: `ItemManager.CreateInstance(int lot)` returns one unit, station stock draws only equippables (`LoadoutGenerator` 142-150), and the only other compound source is the debug console (`ActionGameManager` 606). Stacking matters once a producer mints a lot of N units; the cut builds the bay rule ahead of it, as ruling compound-commodities-stack-by-lot orders.
- Bay entry points at base: `EquippedCargoBay` has typed public overloads for `SimpleCommodity` and `CraftedItemInstance` (Entity.cs 2477-2740). A `CompoundCommodity` binds statically to the crafted overloads, so any stack rule added beside them can be bypassed by a caller holding a typed compound; the cut makes the typed entries private behind the `ItemInstance` dispatchers.
- Diamond: the only raw recipe with a compound output (Diamond, `station-kind:mining`, no inputs, workforce 12, cycle 1200); its record key is minted (`8776c2fd-...`), and a recipe key is `recipe:<output key>`. Gun Barrel (fabrication) takes Gun Forging x1 and Diamond x1. `EconomyChecks` L-source-sink and L-consumer-demand would judge a Cut Diamond that nothing uses.

## Body facts: commodity stacking (nibu-imagination, 2026-11-27, at 587d19f52)

Probe: throwaway test `ZzImagCommodProbe` in the detached worktree `F:\aeth-wt\imag-commod-lots` (CultLib 7225835d), shipped catalog through `AetherDb.Open()`, plus source reads. Spec: `aetheria-living-world:cut_spec:cut-simple-commodities-fungible.r1`.

- Serialization: `CultUnionGuard` (CultLib `GameCult.Caching.MessagePack/CultUnionGuard.cs`) refuses an undeclared union arm on read ("Union Provenance has no arm for key 7"). So deleting the `Extracted` arm (key 2) outright would make every run ledger saved with a mined stack unloadable. An arm with fewer fields than the payload reads it (Attributed, one field, read a three-slot payload), and a concrete item reads an array longer than its keys, skipping the extra slots (CompoundCommodity read 14 slots and took slot 11). So an empty retired arm loads old Extracted lots, and a SimpleCommodity without key 11 loads an old lot-stamped stack.
- CultCache's schema id is a fingerprint of a document's top-level members only (`CultCache.BuildSemanticFingerprint`): `ProvenanceLedger` is `NextLot` plus `Dictionary<int, Lot>`, so reshaping a provenance arm or an item instance changes no schema id.
- Shipped catalog: 50 simple and 63 compound commodities. The 19 commodities field kinds yield (Regolith, Troilite, Nickel-Iron, Pentlandite, Chalcopyrite, Sperrylite, Ilmenite, Anorthite, Native Copper, Orthoclase, Uraninite, Brannerite, Monazite, Columbite, Wolframite, Magnetite, Sylvite, Native Gold, Isoferroplatinum) are exactly the simple commodities with a raw recipe at `station-kind:mining`. Water, Methane and Ammonia are raw at `volatiles` and no field yields them. Diamond is a compound commodity with a raw mining recipe and no field yields it. Mining Rights, Travel Permit, Local Newscast and SpaceCast are compound.
- Lot writers on simple stacks at base: only `FireControl.Extract` (via `ItemManager.ExtractedLot`). Copiers: bay split (`EquippedCargoBay.Remove`), restore split (`EntitySerializer.RestoreStack`/`SpillOversize`). Readers: the bay's merge test (two sites), `StationServices.OreStacks`, `EconomyLoop.Ammunition`, `RunSave.Commit` roots, `CargoGain.Lot` (no reader outside tests). `Produced` has no writer; `Brand` and `Reachable` read it.

## Body facts: the demo region (nibu-imagination, 2026-11-28, at 016219f53)

Probes: throwaway RunStartTests facts `ZzRegionCensus`, `ZzRegionCost` and `ZzRegionBuildable` in the detached worktree `F:\aeth-wt\imag-region` (CultLib 7225835d, CultMath f1edfa45), Debug, Starfire, shipped catalog; never committed. Ruling `demo-chain-spans-the-region`.

- The demo galaxy is one region of 64 zones (`DemoTerminus.Cast.ZoneCount`), four factions: Pirates (influence 2), Zhestokost, Lucent Media, Aeronautics Unlimited (3 each). The entrance is 0 jumps, the exit (Zhestokost home and boss zone) 6 to 13 jumps away by seed (seeds 1, 2, 3, 69, 97).
- Fieldable kinds (`StationKinds.FieldableKindsOf`): Pirates mining, processing; AU mining, trade-hub; Lucent mining only; Zhestokost agriculture, depot, fabrication, mining, munitions-works, processing, volatiles. Shipyard, habitat and power kinds have no facilities and no faction fields them.
- Generation already places a chain across the region. Seed 1 totals: Lucent mining 14, AU mining 6, AU trade-hub 7, Pirates mining 4, Pirates processing 5, Zhestokost volatiles 4, agriculture 1, processing 1, depot 1, and no fabrication or munitions-works at all; seed 2 has Zhestokost fabrication 2 and munitions-works 4. Each station's kind is a hash pick (`StationKinds.Choose`, ZoneGenerator 483), so no chain link is guaranteed on any seed. Zhestokost structures appear only deep (DemoPressure grace gives grace zones to the nearest non-antagonist, ZoneGenerator 300-302), so chemistry, munitions and fabrication sit near the boss.
- Belts: four field kinds; province types (Shattered Core, Chondrite Plain, Basalt Shards, Evolved Crust, Primitive Reach) decide the regional ores, so the region's 19 field raws exist in some zone but not near every refinery. No field yields Diamond; Water, Methane and Ammonia come only from the Volatiles Skimmer.
- Buildability (`ZzRegionBuildable`, raws from every belt over the five seeds, facilities of every fieldable kind): every simple commodity but Animal Products, Bacteria, Fungi and Hydrogen closes inside the region, Ammo, Mines and Missiles included. Of the offered designs only Autocannon, Charged Scattergun, Cluster Cannon and Mine Launcher close. Five ballistic weapons (Light Machine Gun, Slug Rifle, Long Slug Rifle, Flak Gun, Point Defense Gun) fail only on a barrel role that needs Diamond. Every hull, facility, reactor, drive, shield, sensor, bay, radiator and energy or missile weapon has no recipe (follow-up `design-bills-remaining`).
- What simulates when: a zone is generated on first entry (`ActionGameManager.PopulateLevel` 852-862) and kept as a live `Zone` afterwards, but only the player's zone steps (`ActionGameManager` 1630-1641, one `SimClock`). A never-visited zone has no stations at all; a visited zone is frozen. Haulers fly inside one zone: `HaulRun.Station(Zone, orbit)` scans one zone, and the haul order names orbits.
- Cost of holding every zone live (`ZzRegionCost`, seeds 1-3, medians): generating a zone 50-89 ms, building its `Zone` 2-4 ms, 3.7-6.1 s for the 63 non-entrance zones, +37-43 MiB managed; one off-screen pass calling `Facility.Execute(60)` on every facility (28-36) 0.003 ms while idle; `RunSave.Capture` of 64 live zones 2-3 ms, `RunSave.Commit` 113-153 ms. No entrance-only baseline was paired, so the save figures are absolutes, not a delta.
- Conjuring sites (ruling `economy-is-never-faked`, `demo-conjures-only-at-the-gate`): `LoadoutGenerator.GenerateShipLoadout` (ZoneGenerator enemies 548-551, wanderers 561-566, DemoPressure raiders 537-541, `ScenarioStage.Generated` for the player and the hauler), `GenerateTurretLoadout` (406), `GenerateStationLoadout` (94-158: hull, hardpoint gear, facilities, docking bay, heater, interior, `StockConsumables`, the 16-pick gear stock), the boss (`Loadouts.BossOf`, ZoneGenerator 505-524), the ruled opening stock (`demo-fabricator-opening-stock`) and the gate's scarce-metal sale (`scarce-metal-fallback`). `Zone.DropLoot` only releases what a dead entity held, so it conjures nothing itself.

## Body facts: the station deck (nibu-imagination, 2026-11-28, at 62919ee99)

Probes: throwaway `ZzDeckProbe` and `ZzDeckCost` (partial `RunStartTests`, `RegionRun` over seeds 1, 2, 3, 69, 97) and a scratch log line in `ZoneGenerator` after the rail candidates, in the detached worktree `F:\aeth-wt\imag-deck` (CultLib 7225835d, CultMath f1edfa45), Debug, Starfire, shipped catalog; never committed. Ruling `demo-chain-spans-the-region`, follow-up `region-chain-deck`.

- Kind facilities (catalog): mining Extraction Rig, volatiles Volatiles Skimmer, fabrication Fabrication Line (no recipe runs on any of the three); agriculture Algae Vats (Algae); munitions-works Munitions Line (Ammo, Explosive Fill, Mines, Missiles, Nitrocellulose); processing Refinery (18 recipes) then Silo; trade-hub Silo. No kind lists two recipe facilities. The Silo is `SiloData : CargoBayData` with no `FacilityData`, so `RegionClock.AdvanceFacilities` never runs it: it is not a facility for span order (finding `cut-region-strategic-tick.s1.span-order-multi-facility`).
- Zhestokost fields agriculture, fabrication, munitions-works, processing and volatiles only by stand-in to its depot hull; depot and mining are its own models. Pirates field mining and processing (the Seized Refinery package), AU mining and trade-hub, Lucent mining. Unchanged from the region facts above.
- Stations per faction territory (structure faction, `ZoneGenerator` 293-302): Zhestokost holds 13-18 zones and 7-17 stations, all at depth 0.5 or deeper; Pirates 19-33 zones, 9-12 stations, depth 0-0.5; AU 7-16 zones, 1-15 stations (seed 97: one station); Lucent 6-20 zones, mining only. Station count is `random.NextFloat() * (presence + 1)` drawn in the zone's stream (305), so a zone's count is not known before it is generated.
- Rails: 3-10 zones a seed have no rail candidate at all; `Take(stationCount)` (346) silently drops a station there unless it is an entrance order. No zone on the five seeds has a single childless root, so the order shortfall path (348-371) seats any card count on every zone probed.
- Cost: `StationKinds.FieldableKindsOf` for the four demo factions, 1.84-1.95 ms per call (five rounds of 20, seed 1), so a deal recomputed per generated zone costs about 0.12 s a demo run against 3.7-6.1 s of `Materialize`.

## Habitats and populations: target shape (nibu-imagination, 2026-11-28, at 5224d3838)

Rulings: `blooms-come-in-standard-size-classes` (supersedes the one-size half of `bloom-is-a-converted-asteroid`, which refined `habitats-are-hulls-with-largest-facility-rows` for Blooms), `habitats-are-hulls-with-largest-facility-rows` (planetary habitats), `mass-populations-live-in-blooms`, `planetary-habitats-are-populations-too`, `installed-gear-decides-what-a-station-buys`, `hardpoint-size-is-size-class`, `economy-is-never-faked`, `demo-hulls-staged`, `demo-chain-spans-the-region`. In flight beside it: `cut-region-chain-deck.r2` (the deal) and `cut-region-drain-harness.r2` (`balance --region`).

**Shape.** A Bloom is a body: an asteroid converted in place, kept as the body it was (its orbit, rail, `Site` and mass), with a Bloom class. Its economy is an installation seated on that body: an `OrbitalEntity` whose hull is its class's standard layout. A class's layout is one `HullData` (`HullType.Station`, `Kind` `bloom`) shared by every Bloom of that class, and its Facility rows grow in count and size class with the class (ruling `hardpoint-size-is-size-class`). The body and the installation are two facets of one Bloom with one owner each: the body owns orbit, mass, radius and render; the installation owns gear, stock, faction and docking. They are joined by the body's orbit record, which is the key stations and haul orders already use. What differs between two Blooms of one class is the seed fit and the spire and docking design, each made for its class (question `bloom-spire-variant-home`).

A planetary habitat stays a hull of its own with several largest-class Facility rows (ruling `habitats-are-hulls-with-largest-facility-rows`). The vault says only that Lucent holds Venus cloud cities and contested surface-processing sites (`Territories`, `Lucent Media`), nothing against a hull. It is seated on a direct low orbit of a planet or gas giant.

Fit stays loose (`HardpointData.Takes`): a large row takes station plant too, and plant of a large class fits nowhere smaller. Heavy manufacturing lives on Blooms and planetary habitats because a recipe names one facility design (`RecipeData.Facility`, L-recipe): a recipe whose facility is large-class runs only where such rows exist. No size-class field is added; a row's class is its footprint.

**A population is installed gear.** One behaviour, `HabitationData` (a capacity and a consumption table of commodity, rate per occupant and basic or lifestyle), goes on any design. A station's Crew Quarters (interior gear, one per station, as the heater is) and a Bloom's Housing District (a large Facility-row design) are designs of it. The occupants' state lives on the installed unit (`EquippableItem`, key 15) and is written only by the behaviour's step.

### Which bodies can become a Bloom (probe `ZzBloomSizeProbe`)

No belt rock is large enough. Belt rocks are mineable chunks of 3 to 6 world units (`PlanetSettings.AsteroidSize`, 3 + 3 s^2), against a station hull's reach of 13.4 to 14.4. They span 2x, not an order of magnitude. The bodies that span one are the rocky `PlanetData` bodies: radius 0.4 to 16.8 (`BodyRadius` = 3 m^0.25; mass 0.0003 to 992), median 10 to 11, p10 about 6.5, on every seed. Gas giants are 16.9 to 25.2. So the Bloom sources the region generates are its small rocky bodies, and which of them count as asteroids is question `bloom-source-bodies`.

Bloom classes (first draft; the bands, row counts and footprints are knobs, ruling `economy-numbers-are-sim-tuned-knobs`), by the source body's radius:

| Class | Source body radius | Rocky bodies per region, seeds 1, 2, 3, 69, 97 (zones holding one) | Facility rows | Spire row |
|---|---|---|---|---|
| Bloom I | 2 to 5 | 7-16, 2-4% (6-10 zones) | 3 x 4x4 | 4x4 |
| Bloom II | 5 to 8 | 42-106, 17-24% (26-39 zones) | 4 x 6x6 | 6x6 |
| Bloom III | 8 to 10 | 47-90, 18-21% (29-39 zones) | 6 x 6x6, 2 x 8x8 | 8x8 |

Bodies of radius 10 or more (129-289 a region, 48-58 zones) stay planets under this draft: the hosts of planetary habitats.

An 8x8 row would be the first footprint above the 6x6 Large Cargo Bay. Radius alone spans 5x over these bands; the cylinder, its rows and its populations span far more (row area 48 to 344 cells, and capacity grows faster than area by the size-class rule).

World scale is stylized: a median planet (radius 11) is drawn smaller than Zenith (reach 14.4). A Bloom drawn at its body's radius would be smaller than a station. How a Bloom reads on screen is shown through follow-up `bloom-habitat-models`, not settled here.

### Model table

| Kind | What names it | Lifecycle | Who decides |
|---|---|---|---|
| Bloom body | The source `PlanetData` with its minted key and persisted `Site`, gaining a Bloom class (follow-up `bloom-sites`) | Marked once by generation; destroyed only with its zone | Generation writes it. The body keeps orbit, mass, well, radius and render |
| Bloom class layout | One `HullData` per class, `HullType.Station`, `Kind` `bloom`, with the class's Facility rows and its spire row | Authored by the hull packager; every Bloom of the class names it | The package. Forbidden: Facility rows varied within a class |
| Bloom installation | The `OrbitalEntity` seated on the Bloom body's orbit, at the body (no Lagrange offset) | Seated with its body by generation and seeded once; gear changes later only by install orders (target r3) | The economy. Its identity is its orbit, as every station's is |
| Spire and docking design | Recommended: a docking design (`DockingBayData` gear) made for one class's spire row, in shapes, sizes and luxury levels (question `bloom-spire-variant-home`) | Chosen by generation's fit, later by install orders | The installed gear |
| Planetary habitat | Its own `HullData`, `HullType.Station`, `Kind` `planetary-habitat`, with several 6x6 Facility rows. The installation is the `OrbitalEntity` the deal seats on a direct low orbit of its rail body | As a station | As a station |
| Habitat kind | `station-kind:bloom`, `station-kind:planetary-habitat`. `Facilities` is the seed fit, filled into the rows the class has; `Ring` (the deck's) is placement | Authored by an economy batch | The catalog. What a habitat is for is its installed gear, not its kind |
| Facility row size class | The row's `Shape` footprint: 2x2 station plant, 4x4, 6x6, 8x8 | Authored per hull | The hull. Forbidden: a stored size-class field |
| Habitation module design | A `GearData` with `HabitationData` { Capacity, Table }: Crew Quarters (interior, Tool), Housing Districts (one per row class) | Authored by an economy batch | The catalog. The module design carries the table (target r3); there is no needs-table or population-kind record |
| Population | The installed unit, holding `Habitants` { Size, Owed[] } | Null before its first step, which reads as full capacity with nothing owed. Each step accrues Size x rate x dt per row, takes the whole units held, and drops unmet whole units as a shortfall. Size stays at capacity until follow-up population-dynamics | `Habitation.Execute` alone. Forbidden: any other writer of Size or Owed |
| Shortfall | Derived per step: the rows that went unmet | Never stored. Reported as records once the seam runs | Derived |
| Workforce | A population's occupants of a kind (human first) | Gates facility throughput in follow-up workforce-gates-facilities; zone-local (L-zone-crew) | Derived from populations. Forbidden: a staffing number seeded on a facility (idea `facility-production-map.rejected-interim-crew-gate`) |

The player docks at the installation's docking bay, approached at the spire on the cylinder's axis (lore `Bloom Habitat Anatomy`: docking at the axis hubs).

### Authority map (cut habitation-gear)

- Owner: `Habitation.Execute` owns what occupants consume and the state they keep; `Upkeep.Advance` is its pure step.
- Inputs: the module design (`HabitationData`), the unit's `Habitants`, elapsed sim time, and the host's hold (`IProductionHold`).
- Outputs: the new `Habitants`, the step's shortfall, and the units taken from the hold.
- Derived: what a station buys gains the goods its installed habitation tables name (`StationWants`); a module table is a sink (L-source-sink).
- Forbidden writers: `IPopulationAssignment`, `Entity.PopulationAssignments` and `Entity.AssignedPopulation` (dead, deleted first); any station-level consumption rate; a needs-table or population-kind record.
- Shared paths: on screen `EquippedItem.Update` calls `Execute`. Off screen `RegionClock.AdvanceInstalled` (renamed from `AdvanceFacilities`) calls it with the missed span. `balance --drain` and `balance --region` reach it through `Zone.AdvanceTo`.
- Deletion line: the dead population interface and its two Entity members go before `HabitationData` is added.

### Who gets what in the demo region (follow-ups bloom-sites, habitat-hulls)

Each territory-holding faction gets one habitat, dealt by the deck at the top of its ring gradient (a knob). Aeronautics Unlimited gets a Bloom II or III (its ramp; lore `Bloom`: AU's ramp offices control the berths) with Housing Districts and the region's first Slipway. Zhestokost gets a state Bloom near its home with Housing and a Slipway. Lucent Media gets a planetary habitat on a gas giant (lore `Territories`: Venus cloud cities) with Housing and an urban district. Pirates get a seized Bloom I (lore `Megas`: inhabited cavities in manufactured habitats) with Housing and a plain spire. Stations keep 2x2 plant.

Lore drift: the vault's `Bloom` note says no universal Bloom plan emerged, which ruling `blooms-come-in-standard-size-classes` replaces with standard classes (follow-up `bloom-lore-standard-classes`, for the lore owner).

### Body facts (probes `ZzHabitatProbe`, `ZzBigGearProbe`, `ZzBloomSizeProbe`, throwaway, in `F:\aeth-wt\planets-blooms-map`, CultLib 7225835d, CultMath f1edfa45, Debug, Starfire, shipped catalog; never committed)

- Station hulls: Zenith 12x12 (128 cells, trade-hub, reach 14.4) has one 2x2 Facility row; Arsenal Depot 14x12 (116, depot, 14.1) and the Seized Refinery 12x12 (103, processing, 13.4) have two. Each has one 4x4 Reactor row. The largest ship hull is 19x30 (376 cells).
- Facility gear: the six recipe facilities and the Silo are all 2x2. Gear footprints of 3x3 or more: six 4x4 station reactors, the Medium Docking Bay and the Industrial Thermostatic Heater (4x4 Tool), the Large Cargo Bay (6x6 Tool), two 3x3 reactors, a 3x3 beam and a 3x3 bay.
- Station kinds with no facilities: administrative, black-market, depot, habitat-support, power, research, residential, salvage, shipyard, urban, waystation. The description of `residential` already reads "A bloom".
- Population code: `IPopulationAssignment` (Behaviors.cs 127-130) has no implementer; `Entity.PopulationAssignments` and `AssignedPopulation` have no reader outside Entity.cs.
- `EquippableItem` keys 7, 8, 12 and 14 are taken (14 is `Run`; 13 is `CompoundCommodity`'s), so `Habitants` takes 15.
- Rocks: 5218-10581 per region in 66-133 belts (19-598 a belt, median 52-60); every belt's largest rock is 4.4-6.0 units.
- Bodies over seeds 1, 2, 3, 69 and 97: 227-490 rocky planets and 115-194 gas giants per region; 1-5 zones have no rocky body and 2-18 no gas giant. Each faction's nearest-zone territory holds rocky bodies and gas giants on every seed (Lucent 42-110 and 24-39).
- `Water`, `Oxygen` and `Algae` are catalog commodities with recipes (volatiles, processing, agriculture; `MunitionsFeed`), so a basic table closes inside the region.

Prior art (research `planets-blooms-map.prior-art`): X4 habitat modules on any station; Victoria 3 pops in buildings; Starsector ship production as a colony's heavy industry (Orbital Works upgrades Heavy Industry, and its demand scales with colony size).

## Stale and missing

- `docs/aetheria-living-world-target.md` (the target r2 DocRef, commit d61948f6) lives only on `origin/eureka/aetheria-living-world-target`; master has no copy. The target r2 statement of L-recipe ("inputs are commodities except in gear, hull and consumer-good recipes, which take roles") and L-roles are already contradicted by live code: intermediate commodities take roles through `RecipeData.RoleInputs` (ruling `ores-fill-metal-roles`). The next target revision should restate them.
- `docs/item-provenance-substrate.md` line 70 says no recipe model exists in live C#. True when written; `RecipeData`, `Recipes` and `EconomyChecks` now exist. It is a dated substrate snapshot, so the line stands as history, but a reader should not take it as current.
