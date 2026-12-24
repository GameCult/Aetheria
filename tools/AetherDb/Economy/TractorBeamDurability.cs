using System.Linq;

// Fixes Tractor Beam catalog Durability == 0 (which left EquippableItem.IsDestroyed true on tick 1).
// Sets Durability = 50f to match peer 1x1 Tool modules (Capacitor, Launch Baffle, Launch Suppressor, Targeting Computer).
public sealed class TractorBeamDurability : EconomyBatch
{
    private const float TargetDurability = 50f;

    public override void Author(EconomyAuthor author)
    {
        var current = author.Catalog.GetAll<GearData>().Single(g => g.Name == "Tractor Beam");
        if (current.Durability == TargetDurability) return;
        author.Edit<GearData>("Tractor Beam", gear => gear.Durability = TargetDurability);
    }
}
