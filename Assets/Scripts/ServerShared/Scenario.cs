using System;
using System.Collections.Generic;

// A scenario is one way to set up a new run (docs/scenarios-cut.md, R): a script, compiled with the game, that says
// which galaxy to generate and what the run starts with. New Game lists them (Scenarios). RunStart runs one: it
// generates the galaxy through GalaxyStage, the arena under Ambient, and admits what Stage placed through a
// ScenarioStage. A scenario only declares; once staged, everything it placed is ordinary run state.
public abstract class Scenario
{
    public abstract string Name { get; }

    // The scenario's stable identity: kebab-case, unique across Scenarios, never shown to the player, recorded by
    // matches and replays. Name is display only.
    public abstract string Id { get; }

    // The conditions and what to verify in them, shown under the scenario's button.
    public abstract string Brief { get; }

    // Zero draws the seed from the clock, so each launch is a new galaxy. Anything else fixes the galaxy, its
    // background, its arena and every fit, each item's maker and workmanship included, so every launch has the same
    // layout.
    public virtual uint Seed => 0;

    // False: the arena keeps its planets, orbits and stations but generates no ship or turret, so nothing wanders into
    // the scenario's conditions.
    public virtual bool Ambient => true;

    // False: the scenario is a simulation. It starts through RunSave.Beside, so the saved run stays in the store and
    // stays resumable; it is never captured or committed, and its records are discarded when it ends. The one
    // declaration: nothing tests a scenario's type to decide saving.
    public virtual bool Saved => true;

    // Optional APR survival mode metadata; null for standard scenarios.
    public virtual AprScenarioSpec AprSpec => null;

    // The arena's ambient stations, in slot order after its story stations, whatever the deal gives its zone (ZoneGenerator):
    // given orders are exactly its ambient stations, its story stations staying. Empty: its dealt stations (StationDeck).
    public virtual IReadOnlyList<EntranceStationOrder> EntranceStations => EntranceStationOrder.Any;

    // Whether the entrance station buys the player's sorties (ruling entrance-tooling-by-sortie-yield): its ingredient bays are fitted to hold
    // StationWants.EntranceSorties sorties of the ore its ground yields, not only the cycles its tooling runs.
    public virtual bool BuysSorties(OrbitalEntity station) => false;

    // Whether RunStart.GenerateArena should probe EntranceCandidates for a qualifying opening zone before locking galaxy.Entrance.
    // False keeps galaxy.Entrance as generated and draws the arena from ArenaStep directly.
    public virtual bool HasEntrancePreference => false;

    // Ordered candidate zones to probe when HasEntrancePreference is true.
    public virtual IEnumerable<GalaxyZone> EntranceCandidates(Galaxy galaxy) => new[] { galaxy.Entrance };

    // Whether a candidate zone's generated bodies/belts/lighting qualify as the scenario's opening entrance.
    public virtual bool QualifiesEntrance(Galaxy galaxy, Zone zone, ItemManager itemManager) => true;

    // Declarative fallback run when no candidate in EntranceCandidates qualified: repairs the chosen entrance pack
    // (for example placing a sun-lit belt) without distorting procgen odds across the galaxy.
    public virtual void EnsureEntrance(Galaxy galaxy, ZonePack pack, ZoneGenerationSettings zoneSettings, PlanetSettings planetSettings, ItemManager itemManager) { }

    // Which galaxy the run is in: stage.Main() or stage.Cast(cast).
    public abstract Galaxy Generate(GalaxyStage stage);

    // What the run starts with: exactly one stage.Player, and anything else the scenario places.
    public abstract void Stage(ScenarioStage stage);
}

// A run-start placement's stance toward the player. Hostile is written as an override both ways; Neutral writes nothing,
// so the faction rule and grudges decide.
public enum ScenarioStance
{
    Neutral,
    Hostile
}

// One station a scenario's entrance zone must hold. Faction is a cast name Galaxy.ResolveFaction resolves (null: the zone's
// structure faction); Kind is a station-kind id, StationKindData.KeyOf (null: the faction's first StationKinds.PoolOf kind).
public sealed class EntranceStationOrder
{
    public string Faction { get; }
    public string Kind { get; }

    public EntranceStationOrder(string faction, string kind) { Faction = faction; Kind = kind; }

    // One default order: the zone's structure faction, its first pool kind.
    public static readonly IReadOnlyList<EntranceStationOrder> Any = new[] { new EntranceStationOrder(null, null) };
    public static readonly IReadOnlyList<EntranceStationOrder> None = Array.Empty<EntranceStationOrder>();
}
