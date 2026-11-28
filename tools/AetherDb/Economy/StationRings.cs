using System;
using GameCult.Caching;

// Economy content: which ring of a faction's territory each station kind sits in (aetheria-living-world, cut region-chain-deck; ruling
// demo-chain-spans-the-region). StationDeck places a faction's stations by StationKindData.Ring, 0 at its frontier and higher toward
// its home: raw extraction at the edge, processing and agriculture behind it, fabrication and munitions-works deeper, and the depot,
// trade hub and shipyard at the heart. The rings are first drafts and sim-tuned knobs like prices (ruling
// economy-numbers-are-sim-tuned-knobs). Writes a kind only where its Ring differs, so a rerun touches nothing.
public sealed class StationRings : EconomyBatch
{
    private static readonly (string Kind, int Ring)[] Table =
    {
        ("mining", 0), ("volatiles", 0),
        ("agriculture", 1), ("processing", 1),
        ("fabrication", 2), ("munitions-works", 2),
        ("depot", 3), ("trade-hub", 3), ("shipyard", 3),
    };

    public override void Author(EconomyAuthor author)
    {
        foreach (var (id, ring) in Table)
        {
            var key = StationKindData.KeyOf(id);
            var kind = author.Catalog.Get<StationKindData>(key) ?? throw new InvalidOperationException($"The catalog holds no station kind '{id}'.");
            if (kind.Ring == ring) continue;
            kind.Ring = ring;
            author.Put(kind, key);
        }
    }
}
