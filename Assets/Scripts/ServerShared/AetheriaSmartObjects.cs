/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.Linq;
using GameCult.Einherjar;

public enum FacilityPower
{
    Offline,
    Brownout,
    Online
}

public enum FacilityTooling
{
    Untooled,
    Tooled,
    RawGround
}

// Mirrors Production.Stall 1-to-1.
public enum FacilityStall
{
    None,
    Inputs,
    Room,
    Unrunnable,
    Barren
}

public enum FacilityVerb
{
    RestorePower,
    StabilizePower,
    RetoolFacility,
    DeliverInputs,
    ClearOutputRoom
}

public enum DockingBayState
{
    Available,
    Occupied,
    BlockedByCargo
}

public enum DockingBayVerb
{
    DockStation,
    UndockStation,
    ClearBayCargo
}

// Static SAS+ smart-object ontology over Aetheria's Facility and DockingBay state, plus VerseGrammar parity export.
// Derived read-only snapshots only; simulation authority stays with Facility, Tooling, Entity.TryDock, and HaulRun.
public static class AetheriaSmartObjects
{
    public const string StationRoleName = "station";
    public static readonly SmartObjectRoleDef StationRole = new SmartObjectRoleDef(StationRoleName);

    public static readonly SmartObjectOntology Ontology;

    public static readonly SmartObjectArchetype<FacilityVerb> FacilityArchetype;
    public static readonly StateVar<FacilityPower> FacilityPowerVar;
    public static readonly StateVar<FacilityTooling> FacilityToolingVar;
    public static readonly StateVar<FacilityStall> FacilityStallVar;

    public static readonly AffordanceHandle<FacilityVerb> RestorePower;
    public static readonly AffordanceHandle<FacilityVerb> StabilizePower;
    public static readonly AffordanceHandle<FacilityVerb> RetoolFacility;
    public static readonly AffordanceHandle<FacilityVerb> DeliverInputs;
    public static readonly AffordanceHandle<FacilityVerb> ClearOutputRoom;

    public static readonly SmartObjectArchetype<DockingBayVerb> DockingBayArchetype;
    public static readonly StateVar<DockingBayState> DockingBayStateVar;

    public static readonly AffordanceHandle<DockingBayVerb> DockStation;
    public static readonly AffordanceHandle<DockingBayVerb> UndockStation;
    public static readonly AffordanceHandle<DockingBayVerb> ClearBayCargo;

    static AetheriaSmartObjects()
    {
        var defaultInteractionRange = new GameplaySettings().DockingDistance;
        var builder = new SmartObjectOntologyBuilder();

        FacilityArchetype = builder.DefineArchetype<FacilityVerb>(interactionRange: defaultInteractionRange);
        FacilityPowerVar = FacilityArchetype.AddStateVar<FacilityPower>();
        FacilityToolingVar = FacilityArchetype.AddStateVar<FacilityTooling>();
        FacilityStallVar = FacilityArchetype.AddStateVar<FacilityStall>();

        FacilityArchetype
            .When(FacilityPowerVar.Is(FacilityPower.Offline), SmartObjectWorldEffects.BlocksNavigation)
            .When(FacilityPowerVar.Is(FacilityPower.Brownout), SmartObjectWorldEffects.BlocksNavigation)
            .When(FacilityStallVar.Is(FacilityStall.Inputs), SmartObjectWorldEffects.BlocksNavigation)
            .When(FacilityStallVar.Is(FacilityStall.Room), SmartObjectWorldEffects.BlocksNavigation)
            .When(FacilityStallVar.Is(FacilityStall.Unrunnable), SmartObjectWorldEffects.BlocksNavigation)
            .When(FacilityStallVar.Is(FacilityStall.Barren), SmartObjectWorldEffects.BlocksNavigation);

        RestorePower = FacilityArchetype.AddAffordance(
            FacilityVerb.RestorePower,
            when: FacilityPowerVar.Is(FacilityPower.Offline),
            then: FacilityPowerVar.Set(FacilityPower.Online));

        StabilizePower = FacilityArchetype.AddAffordance(
            FacilityVerb.StabilizePower,
            when: FacilityPowerVar.Is(FacilityPower.Brownout),
            then: FacilityPowerVar.Set(FacilityPower.Online));

        RetoolFacility = FacilityArchetype.AddAffordance(
            FacilityVerb.RetoolFacility,
            when: FacilityPowerVar.Is(FacilityPower.Online) & FacilityToolingVar.Is(FacilityTooling.Untooled) & FacilityStallVar.Is(FacilityStall.Unrunnable),
            then: FacilityToolingVar.Set(FacilityTooling.Tooled) | FacilityStallVar.Set(FacilityStall.None));

        DeliverInputs = FacilityArchetype.AddAffordance(
            FacilityVerb.DeliverInputs,
            when: FacilityPowerVar.Is(FacilityPower.Online) & FacilityStallVar.Is(FacilityStall.Inputs),
            then: FacilityStallVar.Set(FacilityStall.None));

        ClearOutputRoom = FacilityArchetype.AddAffordance(
            FacilityVerb.ClearOutputRoom,
            when: FacilityPowerVar.Is(FacilityPower.Online) & FacilityStallVar.Is(FacilityStall.Room),
            then: FacilityStallVar.Set(FacilityStall.None));

        DockingBayArchetype = builder.DefineArchetype<DockingBayVerb>(interactionRange: defaultInteractionRange);
        DockingBayStateVar = DockingBayArchetype.AddStateVar<DockingBayState>();

        DockingBayArchetype
            .When(DockingBayStateVar.Is(DockingBayState.Occupied), SmartObjectWorldEffects.BlocksNavigation)
            .When(DockingBayStateVar.Is(DockingBayState.BlockedByCargo), SmartObjectWorldEffects.BlocksNavigation);

        var stationRoles = new[] { StationRole };

        DockStation = DockingBayArchetype.AddAffordance(
            DockingBayVerb.DockStation,
            when: DockingBayStateVar.Is(DockingBayState.Available),
            then: DockingBayStateVar.Set(DockingBayState.Occupied),
            roles: stationRoles);

        UndockStation = DockingBayArchetype.AddAffordance(
            DockingBayVerb.UndockStation,
            when: DockingBayStateVar.Is(DockingBayState.Occupied),
            then: DockingBayStateVar.Set(DockingBayState.Available),
            roles: stationRoles);

        ClearBayCargo = DockingBayArchetype.AddAffordance(
            DockingBayVerb.ClearBayCargo,
            when: DockingBayStateVar.Is(DockingBayState.BlockedByCargo),
            then: DockingBayStateVar.Set(DockingBayState.Available),
            roles: stationRoles);

        Ontology = builder.Build();
    }

    public static SmartObjectSnapshot SnapshotOf(FacilityPower power, FacilityTooling tooling, FacilityStall stall) =>
        FacilityArchetype.Snapshot(
            FacilityPowerVar.Set(power) |
            FacilityToolingVar.Set(tooling) |
            FacilityStallVar.Set(stall));

    public static SmartObjectSnapshot SnapshotOf(DockingBayState state) =>
        DockingBayArchetype.Snapshot(DockingBayStateVar.Set(state));

    public static SmartObjectSnapshot SnapshotOf(Facility facility) =>
        facility == null
            ? SnapshotOf(FacilityPower.Offline, FacilityTooling.Untooled, FacilityStall.Unrunnable)
            : SnapshotOf(facility.Item, facility);

    public static SmartObjectSnapshot SnapshotOf(EquippedItem facilityItem, Facility facility = null)
    {
        if (facilityItem == null)
            return SnapshotOf(FacilityPower.Offline, FacilityTooling.Untooled, FacilityStall.Unrunnable);

        if (facility == null && facilityItem.Behaviors != null)
            facility = facilityItem.Behaviors.OfType<Facility>().FirstOrDefault();

        var power = !facilityItem.Active.Value || facilityItem.PowerSupply <= 1e-4f
            ? FacilityPower.Offline
            : facilityItem.PowerSupply < 0.99f
                ? FacilityPower.Brownout
                : FacilityPower.Online;

        var equippable = facilityItem.EquippableItem;
        var catalog = facilityItem.Entity?.ItemManager?.ItemData;
        var isRaw = equippable != null && catalog != null && Tooling.IsRawDesign(catalog, equippable.Data.Key);
        var tooling = isRaw
            ? FacilityTooling.RawGround
            : equippable != null && equippable.Tooling.IsSet()
                ? FacilityTooling.Tooled
                : FacilityTooling.Untooled;

        var stall = MapStall(facility?.Stall ?? Stall.None);
        return SnapshotOf(power, tooling, stall);
    }

    public static SmartObjectSnapshot SnapshotOf(EquippedDockingBay bay)
    {
        if (bay == null) return SnapshotOf(DockingBayState.Occupied);
        if (bay.DockedShip != null) return SnapshotOf(DockingBayState.Occupied);
        if (bay.Cargo.Count > 0) return SnapshotOf(DockingBayState.BlockedByCargo);
        return SnapshotOf(DockingBayState.Available);
    }

    // Mirrors HaulRun.Callable + Entity.TryDock bay selection: first bay with no docked ship, blocked if holding cargo.
    public static SmartObjectSnapshot SnapshotOf(OrbitalEntity station)
    {
        if (station == null || station.DockingBays.Count == 0)
            return SnapshotOf(DockingBayState.Occupied);

        var freeBay = station.DockingBays.FirstOrDefault(bay => bay.DockedShip == null);
        if (freeBay == null) return SnapshotOf(DockingBayState.Occupied);
        if (freeBay.Cargo.Count > 0) return SnapshotOf(DockingBayState.BlockedByCargo);
        return SnapshotOf(DockingBayState.Available);
    }

    public static FacilityStall MapStall(Stall stall)
    {
        switch (stall)
        {
            case Stall.Inputs: return FacilityStall.Inputs;
            case Stall.Room: return FacilityStall.Room;
            case Stall.Unrunnable: return FacilityStall.Unrunnable;
            case Stall.Barren: return FacilityStall.Barren;
            default: return FacilityStall.None;
        }
    }

    public static VerseVerb[] ToVerseVerbs()
    {
        var wireNames = new List<string>(Ontology.AffordanceCount);
        Ontology.GetAllAffordanceWireNames(wireNames);
        var verbs = new VerseVerb[wireNames.Count];
        for (var i = 0; i < wireNames.Count; i++)
        {
            var wireName = wireNames[i];
            if (!Ontology.TryResolveAffordanceWireName(wireName, out var handle))
                throw new InvalidOperationException($"SmartObjectOntology failed to resolve affordance '{wireName}'.");

            var roles = Array.Empty<VerseRole>();
            if (Ontology.TryGetAffordanceRoles(handle, out var roleSpan) && roleSpan.Length > 0)
            {
                roles = new VerseRole[roleSpan.Length];
                for (var r = 0; r < roleSpan.Length; r++)
                {
                    roles[r] = new VerseRole
                    {
                        Name = roleSpan[r].Name,
                        Binds = VerseReferentKind.Place
                    };
                }
            }

            verbs[i] = new VerseVerb
            {
                Name = wireName,
                RenderPath = VerseRenderPath.ShipAction,
                Roles = roles,
                Description = $"Smart object affordance {wireName}."
            };
        }

        VerseGrammarValidation.ValidateAll(verbs);
        return verbs;
    }
}
