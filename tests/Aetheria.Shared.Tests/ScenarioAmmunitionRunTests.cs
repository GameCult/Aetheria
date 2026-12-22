using System.Collections.Generic;
using System.Linq;
using GameCult.Caching;
using Xunit;

// How much ammunition a staged scenario really spends over a run (ruling ballistics-real-ammo): the crates a scenario authors are pinned to
// this measurement, not to an estimate. A run is RunSeconds of continuous play: the player holds every ammunition-drawing weapon down with its
// hostile-or-flank hull standing in weapon range, an AI shooter fires on its own, and every hull keeps its armour so no shooter or target leaves
// the run early. The draw is counted in crates (one reload per crate) and each drawn crate is put back, so the count is not capped by the stock.
public sealed class ScenarioAmmunitionRunTests : RunStartFixture
{
    // Ceiling of the window: a shooter holding every gun down dies of heat at ~250-270 s, so the draws are bounded by heat death, not by this.
    public const float RunSeconds = 600f;

    // Crates each armed entity of the scenario draws over the run, keyed by (index in the stage's entities, -1 for the player; ammunition name),
    // and the crates each held when the run began.
    private (Dictionary<(int, string), int> drawn, Dictionary<(int, string), int> stocked, Dictionary<(int, string), bool> full) RunAmmunition(Scenario scenario, bool playerFires, bool standNearHostile)
    {
        var (_, arena, staged, failures) = Launch(scenario, Inputs(() => GalaxySeed));
        Assert.Empty(failures);
        arena.Update(0);
        var shooters = staged.Entities.Select((entity, index) => (entity, index)).Append((staged.Player, -1))
            .Where(s => s.Item1.Weapons.Any(weapon => weapon.WeaponData.AmmoType.IsSet())).ToList();
        var drawn = new Dictionary<(int, string), int>();
        var stocked = new Dictionary<(int, string), int>();
        var held = new Dictionary<(int, string), int>();
        // Whether a shooter's hold took no further crate of an ammunition when the run began.
        var full = new Dictionary<(int, string), bool>();
        string NameOf(CultRecordKey key) => _items.ItemData.Get<SimpleCommodityData>(key).Name;
        foreach (var (entity, index) in shooters)
        {
            foreach (var key in entity.Weapons.Where(weapon => weapon.WeaponData.AmmoType.IsSet()).Select(weapon => weapon.WeaponData.AmmoType.Key).Distinct())
            {
                // Whether the hold takes one more crate of this ammunition: a hold that does not is stocked as far as it can be.
                var bay = entity.CargoBays.First();
                var probe = new SimpleCommodity { Data = new CultRecordRef<ItemData>(key), Quantity = 1 };
                full[(index, NameOf(key))] = !bay.TryStore(probe);
                // The probe merged into a stack or became one: take its one unit back, so the run starts from what the scenario laid.
                if (!full[(index, NameOf(key))]) bay.Remove(bay.Cargo.Keys.OfType<SimpleCommodity>().First(stack => stack.Data.Key.Equals(key)), 1);
                stocked[(index, NameOf(key))] = entity.CountItemsInCargo(key);
                // A shooter with no crate cannot reload at all, so a run could not show what it would draw: it is given one to start.
                if (stocked[(index, NameOf(key))] == 0)
                    entity.CargoBays.First().TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(key), Quantity = 1 });
                drawn[(index, NameOf(key))] = 0;
                held[(index, NameOf(key))] = entity.CountItemsInCargo(key);
            }
        }
        var everyone = staged.Entities.Append(staged.Player).ToList();
        var player = staged.Player;
        var sound = everyone.SelectMany(entity => entity.Equipment).ToDictionary(item => item, item => item.EquippableItem.Durability);
        var hostile = standNearHostile ? staged.Entities.First(entity => player.IsHostileTo(entity)) : null;
        for (var tick = 0; tick < System.MathF.Round(RunSeconds / SimClock.GameStep); tick++)
        {
            foreach (var entity in everyone)
                for (var x = 0; x < entity.Armor.GetLength(0); x++)
                    for (var y = 0; y < entity.Armor.GetLength(1); y++)
                        entity.Armor[x, y] = entity.MaxArmor[x, y];
            foreach (var (item, durability) in sound) item.EquippableItem.Durability = durability;
            if (hostile != null) player.Position = hostile.Position + CultMath.math.float3(-200, 0, 0);
            if (playerFires)
                foreach (var weapon in player.Weapons.Where(weapon => weapon.WeaponData.AmmoType.IsSet())) weapon.Activate();
            arena.Update(SimClock.GameStep);
            foreach (var (entity, index) in shooters)
                foreach (var key in entity.Weapons.Where(weapon => weapon.WeaponData.AmmoType.IsSet()).Select(weapon => weapon.WeaponData.AmmoType.Key).Distinct())
                {
                    var slot = (index, NameOf(key));
                    var spent = held[slot] - entity.CountItemsInCargo(key);
                    if (spent <= 0) continue;
                    drawn[slot] += spent;
                    for (var crate = 0; crate < spent; crate++)
                        entity.CargoBays.First().TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(key), Quantity = 1 });
                }
        }
        return (drawn, stocked, full);
    }

    // The most crates each shooter draws in any of the modes, and what it was stocked with.
    private List<(int shooter, string ammo, int drawn, int stocked, bool full)> WorstRun(Scenario scenario, params (bool playerFires, bool standNearHostile)[] modes)
    {
        var worst = new Dictionary<(int, string), (int drawn, int stocked, bool full)>();
        foreach (var (fires, near) in modes)
        {
            var (drawn, stocked, full) = RunAmmunition(scenario, fires, near);
            foreach (var slot in drawn.Keys)
                worst[slot] = (System.Math.Max(drawn[slot], worst.TryGetValue(slot, out var seen) ? seen.drawn : 0), stocked[slot], full[slot]);
        }
        return worst.Select(kv => (kv.Key.Item1, kv.Key.Item2, kv.Value.drawn, kv.Value.stocked, kv.Value.full)).ToList();
    }

    // Six draws exceed their holds (the rest are launchers that draw under a reload): a shooter is stocked exactly to its hold's capacity for an ammunition when its draw exceeds it, and runs dry (Self's stocking ruling,
    // the coordinator's message of 2026-11-28, given in chat and not admitted). Measured draws at the 600 s window with every hull
    // conducting: Arcs turret 110 Ammo, player 230 Ammo; Pursuit pursuer 199 Ammo and 14 Missiles, player 42 Mines and 195 Ammo.
    // Arcs, run to its end twice: the player holding every gun down, and the player standing in the hostile turret's range while the turret
    // shoots. Kills: a crate count nobody measured (the turret's 30 and the player's none were estimates), a scenario shooter stocked below
    // what a run draws so its guns go silent, and a harness that measures nothing.
    [Fact]
    public void ArcsStocksEveryShooterForARun()
    {
        var run = WorstRun(new Arcs(), (true, false), (false, true));
        Assert.Contains(run, r => r.shooter == 2 && r.ammo == "Ammo" && r.drawn > 0);
        Assert.Contains(run, r => r.shooter == -1 && r.ammo == "Ammo" && r.drawn > 0);
        Assert.All(run, r => Assert.True(r.full == r.drawn > r.stocked, $"Arcs shooter {r.shooter} drew {r.drawn} {r.ammo} and was stocked {r.stocked}, hold full: {r.full}"));
    }

    // Pursuit, the player holding every gun down and the pursuer shooting back, then the player idle. Kills: as above, for the Mine Launcher's
    // crates and the pursuer's.
    [Fact]
    public void PursuitStocksEveryShooterForARun()
    {
        var run = WorstRun(new Pursuit(), (true, false), (false, false));
        Assert.Contains(run, r => r.shooter == -1 && r.ammo == "Mines" && r.drawn > 0);
        Assert.Contains(run, r => r.shooter == 0 && r.ammo == "Ammo" && r.drawn > 0);
        Assert.All(run, r => Assert.True(r.full == r.drawn > r.stocked, $"Pursuit shooter {r.shooter} drew {r.drawn} {r.ammo} and was stocked {r.stocked}, hold full: {r.full}"));
    }
}
