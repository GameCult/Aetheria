using System;
using System.Collections.Generic;
using System.Linq;

// Combat pacing balance batch (campaign aetheria-teardown, cut t13a; ruling cut-t13a-combat-pace-levers:
// tactical-shields-and-clamp-outliers):
// - Boost Light/Heavy Shield Projector energy reserves so shields anchor maneuvering before break windows
//   while keeping shielded cruiser duels inside the ~25-45s TTK band.
// - Clamp extreme weapon DPS outliers (raise Autocannon; rein in Slug Rifle, Long Slug Rifle, Cell Blaster,
//   Cluster Cannon, Heavy Beam Laser, Charged Scattergun, Charged Scatter Blaster, and Charged Blaster spikes;
//   leave Light Laser and Guided Missile Launcher untouched because DemoTerminus starter mining and
//   Deposits.RigOf depend on them) toward ~12-25s frigate and ~25-45s cruiser TTK.
// Writes whole values only where they differ so reruns converge cleanly.
public sealed class CombatPace : EconomyBatch
{
    public override void Author(EconomyAuthor author)
    {
        EditShield(author, ShieldCatalog.Light, capMin: 165f, capMax: 500f, refillMin: 20f, refillMax: 10f);
        EditShield(author, ShieldCatalog.Heavy, capMin: 470f, capMax: 1350f, refillMin: 30f, refillMax: 15f);

        EditAutoWeapon(author, "Slug Rifle", dmgMin: 48f, dmgMax: 96f, cdMin: 3.10f, cdMax: 2.00f, cdRole: "feed mechanism");
        EditAutoWeapon(author, "Long Slug Rifle", dmgMin: 28f, dmgMax: 80f, cdMin: 0.45f, cdMax: 0.25f, cdRole: "feed mechanism");
        EditAutoWeapon(author, "Cell Blaster", dmgMin: 30f, dmgMax: 90f, cdMin: 0.55f, cdMax: 0.30f);
        EditAutoWeapon(author, "Cluster Cannon", dmgMin: 140f, dmgMax: 210f, cdMin: 0.65f, cdMax: 0.60f);
        EditAutoWeapon(author, "Heavy Beam Laser", dmgMin: 90f, dmgMax: 300f, cdMin: null, cdMax: null);
        EditInstantWeapon(author, "Charged Scattergun", dmgMin: 12f, dmgMax: 30f, cdMin: null, cdMax: null);
        EditInstantWeapon(author, "Charged Scatter Blaster", dmgMin: 24f, dmgMax: 80f, cdMin: null, cdMax: null);
        EditInstantWeapon(author, "Charged Blaster", dmgMin: 24f, dmgMax: 80f, cdMin: null, cdMax: null);
        EditAutoWeapon(author, "Autocannon", dmgMin: 24f, dmgMax: 60f, cdMin: null, cdMax: null);
    }

    private static void EditShield(EconomyAuthor author, string name, float capMin, float capMax, float refillMin, float refillMax)
    {
        var current = author.Catalog.GetAll<GearData>().Single(g => g.Name == name)
            .Behaviors.OfType<ShieldData>().Single();
        if (current.Capacity.Min == capMin && current.Capacity.Max == capMax &&
            current.RefillDuration.Min == refillMin && current.RefillDuration.Max == refillMax) return;
        author.Edit<GearData>(name, gear =>
        {
            var sh = gear.Behaviors.OfType<ShieldData>().Single();
            sh.Capacity.Min = capMin;
            sh.Capacity.Max = capMax;
            sh.RefillDuration.Min = refillMin;
            sh.RefillDuration.Max = refillMax;
        });
    }

    private static void EditAutoWeapon(EconomyAuthor author, string name, float dmgMin, float dmgMax, float? cdMin, float? cdMax, string cdRole = null) =>
        EditInstantWeapon(author, name, dmgMin, dmgMax, cdMin, cdMax, cdRole);

    private static void EditInstantWeapon(EconomyAuthor author, string name, float dmgMin, float dmgMax, float? cdMin, float? cdMax, string cdRole = null)
    {
        var current = author.Catalog.GetAll<GearData>().Single(g => g.Name == name)
            .Behaviors.OfType<InstantWeaponData>().Single();
        var sameDmg = current.Damage.Min == dmgMin && current.Damage.Max == dmgMax;
        var sameCd = (!cdMin.HasValue || current.Cooldown.Min == cdMin.Value) && (!cdMax.HasValue || current.Cooldown.Max == cdMax.Value);
        var qualityTerms = current.Cooldown.Terms?.Where(t => t.Source == StatSource.Quality).ToArray() ?? Array.Empty<StatTerm>();
        var sameCdRole = cdRole == null || (qualityTerms.Length == 1 && qualityTerms[0].Role == cdRole && qualityTerms[0].Exponent > 0f);
        if (sameDmg && sameCd && sameCdRole) return;
        author.Edit<GearData>(name, gear =>
        {
            var w = gear.Behaviors.OfType<InstantWeaponData>().Single();
            w.Damage.Min = dmgMin;
            w.Damage.Max = dmgMax;
            if (cdMin.HasValue) w.Cooldown.Min = cdMin.Value;
            if (cdMax.HasValue) w.Cooldown.Max = cdMax.Value;
            if (cdRole != null)
            {
                w.Cooldown.Terms ??= new List<StatTerm>();
                var existing = w.Cooldown.Terms.Where(t => t.Source == StatSource.Quality).ToArray();
                if (existing.Length != 1 || existing[0].Role != cdRole || existing[0].Exponent <= 0f)
                {
                    w.Cooldown.Terms.RemoveAll(t => t.Source == StatSource.Quality);
                    w.Cooldown.Terms.Add(new StatTerm { Source = StatSource.Quality, Exponent = 1f, Role = cdRole });
                }
            }
        });
    }
}
