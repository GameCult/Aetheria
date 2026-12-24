/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.Linq;
using GameCult.Caching;
using MessagePack;

// The run's lot ledger: one run-scoped global document, LotId -> Lot. The live instance is ItemManager.Lots.
[CultDocument("aetheria.provenanceledger", "1"), CultGlobal, MessagePackObject]
public class ProvenanceLedger
{
    [Key(0)] public int NextLot = 1;
    [Key(1)] public Dictionary<int, Lot> Lots = new Dictionary<int, Lot>();

    // The only way a lot enters the ledger.
    public int Add(Lot lot)
    {
        var id = NextLot++;
        Lots[id] = lot;
        return id;
    }

    // Absent lots throw: a dangling LotId is corruption, and it must be loud. No try-variant.
    public Lot this[int id]
    {
        get
        {
            if (!Lots.TryGetValue(id, out var lot))
                throw new InvalidOperationException($"Lot {id} is not in the provenance ledger.");
            return lot;
        }
    }

    // A new ledger holding only lots reachable from roots, closed over Produced.Facility and Produced.Inputs. Never
    // mutates this: the live ledger keeps unreachable lots, because a floor pickup can still be collected after a save.
    // An input whose lot is RetiredExtracted names a lot RunSave.Commit drops (no item roots it), so the reached copy of
    // the Produced lot omits it rather than name a lot the saved ledger lacks (finding input-keeps-retired-lot).
    public ProvenanceLedger Reachable(IEnumerable<int> roots)
    {
        var reached = new Dictionary<int, Lot>();
        var pending = new Queue<int>(roots);
        while (pending.Count > 0)
        {
            var id = pending.Dequeue();
            if (reached.ContainsKey(id)) continue;
            var lot = this[id];
            var roles = lot.Roles;
            if (lot.Roles != null)
            {
                var anyRetired = false;
                foreach (var fill in lot.Roles)
                {
                    if (fill == null || fill.InputLot == 0) continue;
                    if (this[fill.InputLot].Origin is RetiredExtracted) anyRetired = true;
                    else pending.Enqueue(fill.InputLot);
                }
                if (anyRetired)
                {
                    roles = lot.Roles.Select(fill => fill == null ? null : new RoleFill
                    {
                        Role = fill.Role,
                        Quality = fill.Quality,
                        Id = fill.Id,
                        InputLot = fill.InputLot != 0 && this[fill.InputLot].Origin is RetiredExtracted ? 0 : fill.InputLot
                    }).ToList();
                }
            }
            if (lot.Origin is Produced produced)
            {
                var inputs = produced.Inputs?.Where(input => !(this[input].Origin is RetiredExtracted)).ToArray();
                var inputsChanged = inputs != null && inputs.Length != produced.Inputs.Length;
                if (inputsChanged || !ReferenceEquals(roles, lot.Roles))
                    lot = new Lot
                    {
                        Design = lot.Design, Quality = lot.Quality, Roles = roles, Product = lot.Product, Id = lot.Id,
                        Origin = new Produced { Faction = produced.Faction, Station = produced.Station, Facility = produced.Facility, Inputs = inputs }
                    };
                reached[id] = lot;
                pending.Enqueue(produced.Facility);
                if (inputs != null)
                    foreach (var input in inputs)
                        pending.Enqueue(input);
            }
            else
            {
                if (!ReferenceEquals(roles, lot.Roles))
                    lot = new Lot
                    {
                        Design = lot.Design, Quality = lot.Quality, Roles = roles, Product = lot.Product, Id = lot.Id,
                        Origin = lot.Origin
                    };
                reached[id] = lot;
            }
        }

        return new ProvenanceLedger { NextLot = NextLot, Lots = reached };
    }
}

// One lot: the design it built, who made it and from what, its final assembly quality, how well each design role
// was filled, and the branded product it was made as. Immutable once minted; instances carry a LotId, never a copy.
[MessagePackObject]
public class Lot
{
    [Key(0)] public CultRecordRef<ItemData> Design;
    [Key(1)] public Provenance Origin;
    [Key(2)] public float Quality;
    [Key(3)] public List<RoleFill> Roles;

    // The product the lot was made as: the one owner of which product names its units. Unset for unbranded lots
    // (console give, presets), which brand their maker only.
    [Key(4)] public CultRecordRef<FactionProductData> Product;

    // The quality a stat reads for one of the design's roles: the part's, capped by the lot's own final assembly
    // (quality-lean-assembly-hard-ceiling), so a part better than its assembly is worth the assembly. An unnamed role, a
    // design without roles, and a role without a fill read the item's effective quality.
    public float QualityForRole(string role)
    {
        if (string.IsNullOrEmpty(role) || Roles == null) return EffectiveQuality();
        foreach (var fill in Roles)
            if (fill.Role == role) return Math.Min(fill.Quality, Quality);
        return EffectiveQuality();
    }

    // The item's one quality (effective-quality-mean-of-roles): the mean over its role fills of the part capped by the final
    // assembly. Price, tier, heat, durability and wear all read it; a roleless lot reads its assembly.
    public float EffectiveQuality()
    {
        if (Roles == null || Roles.Count == 0) return Quality;
        var sum = 0f;
        foreach (var fill in Roles) sum += Math.Min(fill.Quality, Quality);
        return sum / Roles.Count;
    }

    // Element identity: minted by the cache on write; "" means unset.
    [Key(5)] [CultElementId] public string Id = "";
}

// One filled slot: the design's role name and how good the part that went into it turned out to be. Stats read it through
// Lot.QualityForRole and Lot.EffectiveQuality, capped by the lot's assembly; the raw value is kept for disassembly (named-components-after-demo).
[MessagePackObject]
public class RoleFill
{
    [Key(0)] public string Role;
    [Key(1)] public float Quality;

    // Element identity: minted by the cache on write; "" means unset.
    [Key(2)] [CultElementId] public string Id = "";

    // Lot ID of the consumed CompoundCommodity or source lot that filled this role; 0 for simple or unlinked inputs.
    [Key(3)] public int InputLot;
}

// Who built a lot, where, and from what. Terminus mints Attributed placeholders; Produced is the forward shape for
// backward generation, next scope.
[Union(0, typeof(Attributed)),
 Union(1, typeof(Produced)),
 Union(2, typeof(RetiredExtracted))]
public abstract class Provenance { }

// The Terminus placeholder: only the faction is known. No other level of the crafting pyramid is generated yet.
[MessagePackObject]
public class Attributed : Provenance
{
    [Key(0)] public CultRecordRef<Faction> Faction;
}

// Built in place at a station, from a factory item's own lot and a set of input lots. Inputs names the compound input
// lots; a simple input carries no lot and is not named per unit.
[MessagePackObject]
public class Produced : Provenance
{
    [Key(0)] public CultRecordRef<Faction> Faction;
    [Key(1)] public int Station;
    [Key(2)] public int Facility;
    [Key(3)] public int[] Inputs;
}

// Key 2 held a per-source lot on mined simple commodities until ruling simple-commodities-fungible; nothing constructs or
// reads it. It is declared only because CultUnionGuard refuses an undeclared arm, so a run ledger saved before the ruling
// still loads, and RunSave.Commit drops those lots because no item roots them. Never reuse key 2.
[MessagePackObject]
public class RetiredExtracted : Provenance { }
