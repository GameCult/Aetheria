/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using GameCult.Caching;
using CultMath;
using static CultMath.math;
using float2 = CultMath.float2;
using Random = CultMath.Random;
using UniRx;
using float4 = CultMath.float4;

public class ItemManager
{
    // The item stream: each lot's quality and each generated fit. Seeded by whoever constructs the manager and reseeded
    // by RunStart at each step of a new run, never by the clock.
    public Random Random;

    private Action<string> _logger;

    public CultCache ItemData { get; }
    public ProvenanceLedger Lots { get; }

    public GameplaySettings GameplaySettings { get; }
    public string ModsRoot { get; }
    public uint InitialSeed { get; }

    private readonly Dictionary<HullData, HullHitModel> _hitModels = new Dictionary<HullData, HullHitModel>();

    public ItemManager(uint seed, CultCache itemData, ProvenanceLedger lots, GameplaySettings settings, Action<string> logger, string modsRoot = null)
    {
        if (seed == 0) throw new ArgumentOutOfRangeException(nameof(seed), "an item stream needs a nonzero seed");
        InitialSeed = seed;
        Random = new Random(seed);
        ItemData = itemData;
        Lots = lots;
        GameplaySettings = settings;
        _logger = logger;
        ModsRoot = modsRoot;
    }

    public void RegisterHitModel(HullData hull, HullHitModel model)
    {
        if (hull == null) throw new ArgumentNullException(nameof(hull));
        if (model == null) throw new ArgumentNullException(nameof(model));
        _hitModels[hull] = model;
    }

    internal void CopyRegisteredHitModelsTo(ItemManager target)
    {
        foreach (var kvp in _hitModels)
            target._hitModels[kvp.Key] = kvp.Value;
    }

    public HullHitModel GetHitModel(HullData hull)
    {
        if (hull == null) return null;
        if (_hitModels.TryGetValue(hull, out var cached)) return cached;

        HullHitModel built = null;
        if (hull.Visual.IsSet())
        {
            if (string.IsNullOrEmpty(ModsRoot))
            {
                _logger?.Invoke($"Hull '{hull.Name}' has visual '{hull.Visual.Key.Value}' but ItemManager.ModsRoot is unset; using fallback hit model.");
            }
            else
            {
                var visual = ItemData.Get(hull.Visual)
                    ?? throw new InvalidOperationException($"Hull '{hull.Name}' references missing ShipAuthoring record '{hull.Visual.Key.Value}'.");
                if (string.IsNullOrWhiteSpace(visual.Id) || string.IsNullOrWhiteSpace(visual.ModelAsset))
                    throw new InvalidOperationException($"Hull '{hull.Name}' visual record '{hull.Visual.Key.Value}' has empty Id or ModelAsset.");
                var modelPath = ShipModCatalog.ResolveModAssetPath(ModsRoot, visual.Id, visual.ModelAsset);
                if (!File.Exists(modelPath))
                    throw new FileNotFoundException($"Missing mod GLB model for hull '{hull.Name}' at '{modelPath}'.", modelPath);
                var modDir = Path.Combine(
                    Path.GetFullPath(ModsRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    visual.Id);
                ShipAuthoringStore.Validate(hull, visual);
                var bound = ShipModCatalog.Bind(hull, visual, Array.Empty<FactionProductData>(), modDir, Path.Combine(modDir, "ship.cc"));
                built = ShipModCatalog.BuildHitModel(hull, visual, bound.ModelPath, bound.NodeIndices, GameplaySettings.SchematicCellSize);
            }
        }

        built ??= HullHitModel.BuildFallback(hull, GameplaySettings.SchematicCellSize);
        _hitModels[hull] = built;
        return built;
    }

    // A restore point over everything building items draws or mints: the item stream and the lot ledger, which a run save
    // persists. Rewind puts both back, so a refused build is neither a draw nor a lot.
    public readonly struct Checkpoint
    {
        internal readonly Random Stream;
        internal readonly int NextLot;
        internal Checkpoint(Random stream, int nextLot) { Stream = stream; NextLot = nextLot; }
    }

    public Checkpoint Mark() => new Checkpoint(Random, Lots.NextLot);

    public void Rewind(Checkpoint mark)
    {
        Random = mark.Stream;
        foreach (var id in Lots.Lots.Keys.Where(id => id >= mark.NextLot).ToList()) Lots.Lots.Remove(id);
        Lots.NextLot = mark.NextLot;
    }

    public void Log(string s)
    {
        _logger(s);
    }

    // The one resolution path from an item instance to its design
    public ItemData GetData(ItemInstance item) => ItemData.Get(item.Data);

    public SimpleCommodityData GetData(SimpleCommodity item) => GetData((ItemInstance) item) as SimpleCommodityData;

    public CraftedItemData GetData(CraftedItemInstance item) => GetData((ItemInstance) item) as CraftedItemData;

    public EquippableItemData GetData(EquippableItem item) => GetData((ItemInstance) item) as EquippableItemData;

    public float GetMass(ItemInstance item)
    {
        return item switch
        {
            ICommodityStack stack => GetData(item).Mass * stack.Quantity,
            CraftedItemInstance _ => GetData(item).Mass,
            _ => 0
        };
    }

    public float GetThermalMass(ItemInstance item)
    {
        var data = GetData(item);
        return item switch
        {
            ICommodityStack stack => data.Mass * data.SpecificHeat * stack.Quantity,
            CraftedItemInstance _ => data.Mass * data.SpecificHeat,
            _ => 0
        };
    }

    // The most units of the item one cell holds: the design's MaxStack for a commodity, one for anything else. The one
    // reader of either design's MaxStack outside authoring.
    public int MaxStack(ItemInstance item) => GetData(item) switch
    {
        SimpleCommodityData simple => simple.MaxStack,
        CompoundCommodityData compound => compound.MaxStack,
        _ => 1
    };

    // The one path from a crafted instance to its lot; a simple commodity has no lot.
    public Lot GetLot(CraftedItemInstance item) => Lots[item.Lot];

    // Returns stat when not equipped: a null-entity context with no heat, no power and no modifiers. It says so
    // in its own name (UnequippedStatContext) rather than being a third quiet dialect of the arithmetic.
    public float Evaluate(PerformanceStat stat, EquippableItem item)
    {
        var data = GetData(item);
        var result = stat.Evaluate(new UnequippedStatContext(this, item, data));
        if (float.IsNaN(result))
            throw new InvalidOperationException($"Performance Stat on {data.Name} evaluating as NaN: input data is invalid! Durability: {item.Durability} / {data.Durability}");
        return result;
    }

    // The unequipped case: quality (the lot's effective quality) and durability read live off the item and its lot; heat and modifiers do not
    // exist without an entity, so they resolve as the identity for their term rather than a bespoke formula.
    private sealed class UnequippedStatContext : IStatContext
    {
        private readonly EquippableItem _item;
        private readonly EquippableItemData _data;
        private readonly float _durabilityExponent;
        public Lot Lot { get; }

        public UnequippedStatContext(ItemManager items, EquippableItem item, EquippableItemData data)
        {
            _item = item;
            _data = data;
            Lot = items.GetLot(item);
            _durabilityExponent = lerp(
                items.GameplaySettings.DurabilityQualityMin,
                items.GameplaySettings.DurabilityQualityMax,
                pow(Lot.EffectiveQuality(), items.GameplaySettings.DurabilityQualityExponent));
        }

        public float HeatFactor(float exponent) => 1f;
        public float DurabilityFactor(float exponent) =>
            pow(_item.Durability / _data.Durability, _durabilityExponent * exponent);
        public float ConsumableProgressFactor(float exponent) => 1f;
        public float PowerSupplyFactor(float exponent) => 1f;
        public float ScaleModifier(PerformanceStat stat) => 1f;
        public float ConstantModifier(PerformanceStat stat) => 0f;
    }

    // Price follows effective quality (price-follows-effective-quality), so a sleeper's over-specced parts do not show in it.
    public int GetPrice(CraftedItemInstance item)
    {
        var data = GetData(item);
        return (int) (GameplaySettings.QualityPriceModifier.Evaluate(GetLot(item).EffectiveQuality()) * data.Price);
    }

    // Builds one of a manufacturer's branded products (quality-is-assembly-over-supply-chain): the unit's own quality is its
    // final assembly, drawn from the product's assembly distribution, else its maker's, else AssemblyDistribution's defaults,
    // and each of the design's roles is filled with a part whose quality is drawn from the product's distribution for it.
    // A binned product (maker-design-tiers-allowed) has no distributions of its own: it is its line's, derived here on every
    // mint, with each draw (the assembly and every fill) truncated below the line's mean + Bin.Floor deviations. The lot is
    // still the bin's: its Product, its title and so its brand.
    public int CreateLot(FactionProductData product) => Mint(product, null);

    // The same lot at a stated quality: the assembly and every role fill are that quality and nothing is drawn, so a staged
    // fit does not ride the item stream (ScenarioStage.Fit).
    public int CreateLot(FactionProductData product, float quality) => Mint(product, clamp(quality, .01f, 1));

    private int Mint(FactionProductData product, float? stated)
    {
        var design = ItemData.Get(product.Design);
        var line = product.Bin != null ? ItemData.Get(product.Bin.Line) : null;
        if (product.Bin != null && line == null)
            Log("A binned product names a line the catalog does not hold; it mints as a product with no roles of its own.");
        var source = line ?? product;
        var floor = line != null ? product.Bin.Floor : (float?) null;
        var assembly = source.Assembly ?? ItemData.Get(product.Manufacturer)?.Assembly ?? new AssemblyDistribution();
        var lot = new Lot
        {
            Design = ItemData.RefOf<ItemData>(design),
            Origin = new Attributed { Faction = product.Manufacturer },
            Product = ItemData.RefOf(product),
            Quality = stated ?? clamp(Draw(assembly.Mean, assembly.StandardDeviation, floor), .01f, 1),
            Roles = new List<RoleFill>()
        };
        if (design.Roles != null)
            foreach (var role in design.Roles)
            {
                var build = source.Roles?.FirstOrDefault(b => b.Role == role.Name) ?? new ProductRole();
                lot.Roles.Add(new RoleFill
                {
                    Role = role.Name,
                    Quality = stated ?? clamp(Draw(build.Mean, build.StandardDeviation, floor), .01f, 1)
                });
            }

        return Lots.Add(lot);
    }

    private float Draw(float mean, float deviation, float? floorDeviations) =>
        floorDeviations is { } floor ? Random.NextGaussianAbove(mean, deviation, floor) : Random.NextGaussian(mean, deviation);

    // No branded product: a lot attributed to maker (which may be unset) with no role fills, e.g. console `give`.
    public int CreateLot(CraftedItemData design, CultRecordRef<Faction> maker, float quality)
    {
        var lot = new Lot
        {
            Design = ItemData.RefOf<ItemData>(design),
            Origin = new Attributed { Faction = maker },
            Quality = quality
        };
        return Lots.Add(lot);
    }

    // The one writer of a crafted instance's Data: copied from the lot's design, never independently set.
    public CraftedItemInstance CreateInstance(int lot)
    {
        var l = Lots[lot];
        var design = ItemData.Get(l.Design) as CraftedItemData;
        if (design is EquippableItemData equippableItemData)
        {
            return new EquippableItem
            {
                Data = l.Design, Lot = lot, Durability = equippableItemData.Durability
            };
        }

        if (design is ConsumableItemData)
            return new ConsumableItem { Data = l.Design, Lot = lot };

        return new CompoundCommodity
        {
            Data = l.Design, Lot = lot
        };
    }

    public CraftedItemInstance CreateInstance(FactionProductData product)
    {
        var design = ItemData.Get(product.Design);
        if (design == null)
        {
            _logger($"Product {product.Name} names a design that does not exist!");
            return null;
        }

        return CreateInstance(CreateLot(product));
    }

    // Who made an item and what it is branded as. The maker derives from its lot's provenance and the product is the
    // one its lot records; nothing re-derives it. Null maker (an unset faction) means
    // no brand at all; a set maker whose lot records no product (or one the catalog no longer holds) still shows
    // the maker, with no product name or flavour text.
    public (Faction Maker, FactionProductData Product) Brand(CraftedItemInstance item)
    {
        var lot = GetLot(item);
        var maker = lot.Origin switch
        {
            Attributed attributed => attributed.Faction,
            Produced produced => produced.Faction,
            _ => default
        };
        if (!maker.IsSet()) return (null, null);

        var product = ItemData.Get(lot.Product);
        return (ItemData.Get(maker), product);
    }

    // What the player reads an item as: its lot's product name when it records one,
    // otherwise the design's own name (unbranded and console-given lots, and commodities).
    public string Title(ItemInstance item) =>
        (item is CraftedItemInstance crafted ? Brand(crafted).Product?.Name : null) ?? GetData(item).Name;

    // The tier name and colour follow price, so they hide the same sleepers.
    public (RarityTier tier, int upgrades) GetTier(float quality)
    {
        var tier = GameplaySettings.Tiers[0];
        foreach (var t in GameplaySettings.Tiers)
            if (quality + .001f > t.Quality)
                tier = t;
        int upgrades = (int) ((quality - tier.Quality) / .0499f);
        return (tier, upgrades);
    }

    public (RarityTier tier, int upgrades) GetTier(CraftedItemInstance item) =>
        GetTier(GetLot(item).EffectiveQuality());
}
