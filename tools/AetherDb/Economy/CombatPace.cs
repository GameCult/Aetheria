using System;
using System.Linq;

// Combat pacing balance batch (campaign aetheria-teardown, cut t13a; ruling cut-t13a-combat-pace-levers:
// tactical-shields-and-clamp-outliers):
// - Boost Light/Heavy Shield Projector energy reserves ~2.75x so shields anchor maneuvering before break windows.
// - Clamp extreme weapon DPS outliers (raise Autocannon & Guided Missile Launcher; rein in Slug Rifle,
//   Long Slug Rifle, Cell Blaster, Cluster Cannon, Heavy Beam Laser, and Light Laser spikes) toward
//   ~12-25s frigate and ~25-45s cruiser TTK.
// Writes whole values only where they differ so reruns converge cleanly.
public sealed class CombatPace : EconomyBatch
{
    public override void Author(EconomyAuthor author)
    {
        EditShield(author, ShieldCatalog.Light, capMin: 165f, capMax: 500f);
        EditShield(author, ShieldCatalog.Heavy, capMin: 500f, capMax: 1450f);

        EditAutoWeapon(author, "Slug Rifle", dmgMin: 12f, dmgMax: 40f, cdMin: 0.35f, cdMax: 0.18f);
        EditAutoWeapon(author, "Long Slug Rifle", dmgMin: 18f, dmgMax: 55f, cdMin: 0.45f, cdMax: 0.25f);
        EditAutoWeapon(author, "Cell Blaster", dmgMin: 20f, dmgMax: 65f, cdMin: 0.55f, cdMax: 0.30f);
        EditAutoWeapon(author, "Cluster Cannon", dmgMin: 80f, dmgMax: 200f, cdMin: 1.50f, cdMax: 0.75f);
        EditAutoWeapon(author, "Heavy Beam Laser", dmgMin: 90f, dmgMax: 300f, cdMin: null, cdMax: null);
        EditAutoWeapon(author, "Light Laser", dmgMin: 12f, dmgMax: 40f, cdMin: 0.55f, cdMax: 0.30f);
        EditAutoWeapon(author, "Autocannon", dmgMin: 24f, dmgMax: 60f, cdMin: null, cdMax: null);
        EditInstantWeapon(author, "Guided Missile Launcher", dmgMin: 120f, dmgMax: 260f, cdMin: 10f, cdMax: 6f);
    }

    private static void EditShield(EconomyAuthor author, string name, float capMin, float capMax)
    {
        var current = author.Catalog.GetAll<GearData>().Single(g => g.Name == name)
            .Behaviors.OfType<ShieldData>().Single();
        if (current.Capacity.Min == capMin && current.Capacity.Max == capMax) return;
        author.Edit<GearData>(name, gear =>
        {
            var sh = gear.Behaviors.OfType<ShieldData>().Single();
            sh.Capacity.Min = capMin;
            sh.Capacity.Max = capMax;
        });
    }

    private static void EditAutoWeapon(EconomyAuthor author, string name, float dmgMin, float dmgMax, float? cdMin, float? cdMax) =>
        EditInstantWeapon(author, name, dmgMin, dmgMax, cdMin, cdMax);

    private static void EditInstantWeapon(EconomyAuthor author, string name, float dmgMin, float dmgMax, float? cdMin, float? cdMax)
    {
        var current = author.Catalog.GetAll<GearData>().Single(g => g.Name == name)
            .Behaviors.OfType<InstantWeaponData>().Single();
        var sameDmg = current.Damage.Min == dmgMin && current.Damage.Max == dmgMax;
        var sameCd = (!cdMin.HasValue || current.Cooldown.Min == cdMin.Value) && (!cdMax.HasValue || current.Cooldown.Max == cdMax.Value);
        if (sameDmg && sameCd) return;
        author.Edit<GearData>(name, gear =>
        {
            var w = gear.Behaviors.OfType<InstantWeaponData>().Single();
            w.Damage.Min = dmgMin;
            w.Damage.Max = dmgMax;
            if (cdMin.HasValue) w.Cooldown.Min = cdMin.Value;
            if (cdMax.HasValue) w.Cooldown.Max = cdMax.Value;
        });
    }
}
