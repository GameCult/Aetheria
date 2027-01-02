using System;
using System.Collections;
using System.Collections.Generic;
using MessagePack;
using Newtonsoft.Json;
using CultMath;
using static CultMath.math;

[Inspectable, MessagePackObject, JsonObject(MemberSerialization.OptIn), RuntimeInspectable]
public class InstantWeaponData : WeaponData
{
    [Inspectable, JsonProperty("count"), Key(17)]
    public PerformanceStat Count = new PerformanceStat();

    [Inspectable, JsonProperty("burstTime"), Key(18)]
    public PerformanceStat BurstTime = new PerformanceStat();
    
    [Inspectable, JsonProperty("cooldown"), Key(19), RuntimeInspectable]
    public PerformanceStat Cooldown = new PerformanceStat();
    
    [Inspectable, JsonProperty("ammoInterval"), Key(20)]  
    public bool SingleAmmoBurst;

    // The fire mode, the one fact creation and the semi-auto catalog check both read: an automatic gun fires every round its
    // cooldown allows while its trigger is held, every other kind is semi-automatic (a press fires one burst).
    [IgnoreMember]
    public virtual bool Automatic => false;

    public override Behavior CreateInstance(EquippedItem item)
    {
        return Automatic ? new AutoWeapon(this, item) : new InstantWeapon(this, item);
    }

    public override Behavior CreateInstance(ConsumableItemEffect item)
    {
        return Automatic ? new AutoWeapon(this, item) : new InstantWeapon(this, item);
    }

    // The shortest cooldown a plain (semi-automatic) gun may be authored with, 0.1 s: about ten presses a second. A faster one
    // is a fire-as-fast-as-you-can-press mechanic, unfriendly to accessibility and a special case for the AI (ruling
    // fire-mode-is-the-design); a gun that cycles faster is an AutoWeapon.
    public const float ShortestSemiAutoCooldown = .1f;

    // The semi-automatic weapons of a catalog (gear and consumables, every kind that is not Automatic: plain, guided, mine,
    // launcher, charged) that cycle faster than a finger should have to: one fault line per weapon.
    public static IEnumerable<string> SemiAutoFaults(IEnumerable<ItemData> catalog)
    {
        foreach (var item in catalog)
        {
            var behaviors = (item as GearData)?.Behaviors ?? (item as ConsumableItemData)?.Behaviors;
            if (behaviors == null) continue;
            foreach (var behavior in behaviors)
                if (behavior is InstantWeaponData weapon && !weapon.Automatic &&
                    Math.Min(weapon.Cooldown.Min, weapon.Cooldown.Max) < ShortestSemiAutoCooldown)
                    yield return $"{item.Name}: a {weapon.GetType().Name} with a {Math.Min(weapon.Cooldown.Min, weapon.Cooldown.Max):0.###} s cooldown, below {ShortestSemiAutoCooldown} s; make it an AutoWeapon or slow it";
        }
    }

    // The one formula of an instant weapon's damage per second at a range; the live weapon calls it with its evaluated
    // stats, the design with its rated ones. A burst's round carries its share of the totals: PerRound, the one divisor
    // UpdateStats and the rated read both use.
    internal static int SafeBurstCount(float burstCount) =>
        float.IsFinite(burstCount) ? max(1, (int) burstCount) : 1;

    internal static float PerRound(float total, float burstCount) => total / SafeBurstCount(burstCount);

    internal static float RangeDamagePerSecond(float damage, float cooldown, float rangeFactor)
    {
        var safeCooldown = float.IsFinite(cooldown) ? max(InstantWeapon.ShortestCycle, cooldown) : InstantWeapon.ShortestCycle;
        return damage * rangeFactor / safeCooldown;
    }

    public override float RatedRangeDamagePerSecond(float range) =>
        RangeDamagePerSecond(PerRound(Damage.Max, Count.Max), Cooldown.Max, RatedRangeFactor(range));
}

public class InstantWeapon : Weapon, IProgressBehavior, IEventBehavior, IPowerConsumer
{
    private InstantWeaponData _data;

    // Cut 4 (docs/stats-and-power-cut.md, Cut 4): replaces the direct Entity.TrySpendCapacitorCharge spend at
    // both Trigger() and Execute() below -- the named, temporary exception Cut 3 left standing.
    protected readonly InputCapacitor _capacitor = new InputCapacitor();

    protected int _burstRemaining;
    private bool _burstPaid;
    private bool _burstStarted;
    private float _burstTimer;
    private float _burstInterval;
    private double _perRoundEnergy;
    private double _burstRoundEnergy;
    private double _burstEnergyRemaining;
    private float _requestedFillThisTick;
    protected float _cooldown; // Normalized
    private int _ammo = 0;
    protected bool _coolingDown;
    // Seconds the last countdown ran past zero (less than one step). The next countdown starts that far along, so a held
    // trigger fires Cooldown apart on average at any step, never floor(Cooldown/dt)+1 steps apart.
    private float _overshoot;
    // The shortest cycle a countdown divides by: a cooldown of zero would otherwise fire without end in one step.
    internal const float ShortestCycle = .0005f;

    public float BurstCount { get; protected set; }
    public float BurstTime { get; protected set; }
    public float Cooldown { get; protected set; }
    public virtual bool CanFire
    {
        // A triggered burst that has not yet fired a round is not ready either: its cooldown has not started.
        get => !_coolingDown && (_burstStarted || _burstRemaining == 0);
    }

    public override float DamagePerSecond => Damage / max(ShortestCycle, float.IsFinite(Cooldown) ? Cooldown : ShortestCycle);
    public override float RangeDamagePerSecond(float range)
    {
        return InstantWeaponData.RangeDamagePerSecond(Damage, Cooldown, RangeFactor(range));
    }

    public override int Ammo
    {
        get => _ammo;
    }
    public virtual float Progress => saturate(_cooldown);

    public event Action OnReloadBegin;
    public event Action OnReloadComplete;
    public event Action OnCooldownComplete;
    // Cut 3 (docs/fire-control-cut.md): carries the ShotId FireControl.Fire assigned, so a Unity effect
    // manager can bind its presentation to the one shot it belongs to instead of applying damage itself.
    public event Action<int> OnFire;

    // Whether a down trigger keeps firing: a plain gun is semi-automatic, one burst per press (a held key does not repeat, and
    // an agent presses it again each time it is ready); an AutoWeapon repeats while its trigger is held, every round its
    // cooldown allows at any step length. Fire mode is authored by the kind of the weapon (ruling fire-mode-is-the-design).
    protected virtual bool Repeats => false;

    public virtual void ResetEvents()
    {
        OnReloadBegin = null;
        OnReloadComplete = null;
        OnCooldownComplete = null;
        OnFire = null;
    }

    public InstantWeapon(InstantWeaponData data, EquippedItem item) : base(data, item)
    {
        _data = data;
        _ammo = Magazine;
    }

    public InstantWeapon(InstantWeaponData data, ConsumableItemEffect item) : base(data, item)
    {
        _data = data;
        _ammo = Magazine;
    }

    protected bool Trigger()
    {
        if ((Item != null && !Item.Active.Value) || _coolingDown) return false;
        // Safed: shooter has a target and hasn't declared hostility toward it.
        if (!StanceAllowsFire) return false;
        // Cut 3 (docs/fire-control-cut.md, Q2): arc-gated the same way AI and turret fire are (Weapon.
        // ArcAllowsFire), and applied here because this is the one place every shooter's trigger passes
        // through -- a player's action-bar Activate() reaches this exactly the same way Combat.cs's and
        // TurretController.cs's Activate() calls do.
        if (!ArcAllowsFire) return false;
        // A refused round is free (operator ruling 2026-09-30): no ammo, energy or cooldown is spent on a burst
        // whose first round FireControl would refuse.
        if (FireControl.Refuses(this, Entity)) return false;

        // A burst that pays once (SingleAmmoBurst) pays at its first round that is not refused, in Execute, judged
        // with the Range that round flies with: paying here would judge with the Range of the previous tick, and a
        // Range that fell in between would spend the ammo on rounds Fire then refuses.
        var burstCount = float.IsFinite(BurstCount) ? (int) BurstCount : 0;
        if (burstCount <= 0)
        {
            _burstRemaining = 0;
            _burstInterval = 0f;
            return false;
        }
        _burstPaid = false;
        _burstRemaining = burstCount;
        _burstInterval = BurstTime > 0f && float.IsFinite(BurstTime) ? BurstTime / _burstRemaining : 0f;
        _burstTimer = 0;
        _burstRoundEnergy = 0d;
        _burstEnergyRemaining = 0d;
        // The cooldown starts with the burst's first round that is not refused (Execute), not here: a burst whose
        // every round is refused fires nothing and leaves no cooldown behind.
        _burstStarted = false;
        return true;
    }

    private float ClampCooldown(float cooldown)
    {
        var floor = _data.Automatic ? ShortestCycle : InstantWeaponData.ShortestSemiAutoCooldown;
        return float.IsFinite(cooldown) ? max(floor, cooldown) : floor;
    }

    protected override void UpdateStats()
    {
        base.UpdateStats();
        BurstCount = Evaluate(_data.Count);
        BurstTime = Evaluate(_data.BurstTime);
        Cooldown = ClampCooldown(Evaluate(_data.Cooldown));

        Damage = InstantWeaponData.PerRound(Damage, BurstCount);
        Heat = InstantWeaponData.PerRound(Heat, BurstCount);
        Energy = InstantWeaponData.PerRound(Energy, BurstCount);
        RefreshInputCapacitor();
    }

    // Cut 4 (docs/stats-and-power-cut.md §7 Q4): capacity and rate, resolved fresh rather than off the cached
    // Energy/Cooldown properties above -- Capacitor.ResolveCapacity's precedent (PowerBus.Step, which calls
    // PowerRequest below, runs before this behaviour's own Execute this tick, so those cached properties would
    // still hold last tick's value). Capacity holds a full burst's energy so multi-round bursts never truncate
    // rounds 2..N on SingleAmmoBurst = false and pay full burst energy on SingleAmmoBurst = true. Default rate
    // keeps sustained burst fire at Cooldown's pace when the bus grants the full request; RateOverride lets an
    // owner replace that (ChargedWeapon does).
    protected virtual float RateOverride => 0f;

    protected virtual int MaxBurstCount(float nominalCount) => InstantWeaponData.SafeBurstCount(nominalCount);

    // Nominal-request ruling (docs/stats-and-power-cut.md, operator ruling 2026-09-19): Count, Energy and
    // Cooldown are all registered request fields (StatValidation.PowerRequestFields) -- read nominally here so
    // the capacitor's own Capacity/Rate this feeds into PowerRequest below never depends on this tick's own
    // grant. Nothing here needs the real, curved value: PowerRequest only ever asks "how much would a full burst
    // cost," and the actual charge added back in Execute is separately scaled by Item.PowerSupply.
    protected void RefreshInputCapacitor()
    {
        var nominalCount = EvaluateNominalPower(_data.Count);
        var baseBurstCount = InstantWeaponData.SafeBurstCount(nominalCount);
        var maxBurstCount = MaxBurstCount(nominalCount);
        var nominalEnergy = EvaluateNominalPower(_data.Energy);
        var safeBurstEnergy = float.IsFinite(nominalEnergy) && nominalEnergy > 0f ? (double)nominalEnergy : 0d;
        _perRoundEnergy = safeBurstEnergy / baseBurstCount;
        var fullBurstEnergyD = maxBurstCount == baseBurstCount
            ? safeBurstEnergy
            : safeBurstEnergy * maxBurstCount / baseBurstCount;
        var fullBurstEnergy = double.IsFinite(fullBurstEnergyD) && fullBurstEnergyD > 0d
            ? (float)Math.Min(fullBurstEnergyD, (double)float.MaxValue)
            : 0f;
        if (fullBurstEnergy > 0f && (double)fullBurstEnergy < fullBurstEnergyD && fullBurstEnergy < float.MaxValue)
            fullBurstEnergy = BitConverter.Int32BitsToSingle(BitConverter.SingleToInt32Bits(fullBurstEnergy) + 1);
        var cooldown = ClampCooldown(EvaluateNominalPower(_data.Cooldown));
        _capacitor.UpdateStats(fullBurstEnergy, cooldown, rateOverride: RateOverride);
    }

    private double BurstEnergyFor(int rounds)
    {
        if (rounds <= 0) return 0d;
        var nominalCount = EvaluateNominalPower(_data.Count);
        var baseBurstCount = InstantWeaponData.SafeBurstCount(nominalCount);
        var nominalEnergy = EvaluateNominalPower(_data.Energy);
        var safeBurstEnergy = float.IsFinite(nominalEnergy) && nominalEnergy > 0f ? (double)nominalEnergy : 0d;
        if (safeBurstEnergy <= 0d) return 0d;
        return rounds == baseBurstCount
            ? safeBurstEnergy
            : safeBurstEnergy * rounds / baseBurstCount;
    }

    // What the capacitor asks the bus for this step: a weapon held through it may fire several rounds in it, so it asks for
    // the step's whole inflow; any other tops up to one activation.
    private float Fill(float dt) => Repeats ? _capacitor.RequestedStepFill(dt) : _capacitor.RequestedFill(dt);

    // Cut 4: the request PowerBus needs before Execute runs, mirroring EnergyDraw's IPowerConsumer pattern.
    // P0 #6 conservation: snapshot the exact fill amount billed by PowerBus so a mid-tick Activate() (e.g. from
    // TurretController flipping Repeats from false to true after PowerBus.Step) can never fabricate unbilled charge.
    public float PowerRequest(float dt)
    {
        RefreshInputCapacitor();
        var req = Fill(dt);
        _requestedFillThisTick = float.IsFinite(req) && req > 0f ? req : 0f;
        return _requestedFillThisTick;
    }

    // Cut 5 (docs/stats-and-power-cut.md §1.3, PowerTiers.cs): Low -- offense. The ruling's own example of what
    // a reactor throttle should sacrifice first.
    public int DefaultPowerTier => PowerTiers.Low;

    // Cut 4: whole-or-nothing against this behaviour's own input capacitor -- the operator's ruling ("no item
    // ever receives a fraction of a shot") means a fire attempt only ever succeeds when the required energy is
    // covered in full. A consumable-hosted instance (Item == null) has no PowerBus entry (Behaviors.cs: "no
    // PowerBus entry ... always succeeds"), so nothing would ever fill this capacitor -- bypass it entirely
    // rather than starving such an instance forever.
    protected bool CanSpendActivationEnergy() => Item == null || _capacitor.Capacity <= 0f || _capacitor.CanSpend(_capacitor.Capacity);

    protected bool TrySpendActivationEnergy() => Item == null || _capacitor.TrySpend(_capacitor.Capacity);

    private bool CanSpendEnergy(double cost) => Item == null || cost <= 0d || _capacitor.CanSpend(cost);

    private bool TrySpendEnergy(double cost) => Item == null || cost <= 0d || _capacitor.TrySpend(cost);

    // Ends the countdown once it is below zero, keeping what it ran past zero (at most one step) for the next one.
    // True when it ended the countdown now.
    private bool FinishCountdown(float dt)
    {
        if (!_coolingDown || !(_cooldown < 0)) return false;
        _overshoot = min(-_cooldown * CountdownSpan, dt);
        _coolingDown = false;
        if (Magazine > 0 && _ammo == 0 && TakeReloadRound())
        {
            _ammo = Magazine;
            OnReloadComplete?.Invoke();
        }
        else
            OnCooldownComplete?.Invoke();
        return true;
    }

    // A reload pays a round (ruling ballistics-real-ammo): one unit of the weapon's AmmoType leaves the cargo as the magazine refills,
    // and with none to take the magazine stays empty. A weapon with no AmmoType reloads free.
    private bool TakeReloadRound()
    {
        if (!_data.AmmoType.IsSet()) return true;
        var cargo = Entity.FindItemInCargo(_data.AmmoType.Key);
        if (cargo == null) return false;
        if (cargo.ItemsOfType[_data.AmmoType.Key][0] is SimpleCommodity simpleCommodity) cargo.Remove(simpleCommodity, 1);
        return true;
    }

    private float CountdownSpan
    {
        get
        {
            var span = Magazine > 0 && _ammo == 0 ? _data.ReloadTime : Cooldown;
            return float.IsFinite(span) ? max(ShortestCycle, span) : ShortestCycle;
        }
    }

    // A countdown that starts outside a round (a charge failing) carries the last one's overshoot like every restart.
    protected void StartCountdown()
    {
        _cooldown = 1 - TakeOvershoot() / CountdownSpan;
        _coolingDown = true;
    }

    private float TakeOvershoot()
    {
        var overshoot = _overshoot;
        _overshoot = 0;
        return overshoot;
    }

    // A weapon that names an AmmoType is magazine-fed whatever MagazineSize says: its magazine is at least one round, every round
    // leaves it and the reload takes a crate. A weapon with no AmmoType and a magazine of one or none fires free.
    private int Magazine => _data.AmmoType.IsSet() ? max(1, _data.MagazineSize) : _data.MagazineSize;

    private bool UseAmmo(float dt)
    {
        if (!_data.AmmoType.IsSet() && _data.MagazineSize <= 1) return true;
        
        if (_ammo > 0)
        {
            _ammo--;
            return true;
        }
        
        // The reload starts only if a round is there to load; FinishCountdown takes it.
        var hasAmmo = !_data.AmmoType.IsSet() || Entity.CountItemsInCargo(_data.AmmoType.Key) > 0;
        if(hasAmmo)
        {
            OnReloadBegin?.Invoke();
            _cooldown = 1 - (_burstTimer + TakeOvershoot()) / CountdownSpan;
            _coolingDown = true;
            _firing = false;
        }
        _burstRemaining = 0;
        return false;

    }

    public override bool Execute(float dt)
    {
        try { return Step(dt); }
        finally { _capacitor.Settle(); }
    }

    // One step of rounds. A round is due at a moment inside the step (_burstTimer is how long ago, at the step's end), and a
    // cooldown that ends inside the step while the trigger is held starts the next burst at that moment, so a gun fires
    // every round its cooldown allows in a step, each with its own roll, however short the cooldown or long the step.
    private bool Step(float dt)
    {
        base.Execute(dt);
        // Cut 4 + P0 #6: credit only the exact fill PowerBus requested and billed in PowerRequest(dt), scaled by
        // this tick's Item.PowerSupply, so mid-tick Activate() after PowerBus.Step can never fabricate energy.
        if (Item != null)
        {
            var billedFill = _requestedFillThisTick;
            _requestedFillThisTick = 0f;
            var supply = float.IsFinite(Item.PowerSupply) ? saturate(Item.PowerSupply) : 0f;
            var grant = billedFill * supply;
            if (float.IsFinite(grant) && grant > 0f)
                _capacitor.AddStepCharge(grant, dt);
        }
        var ended = false;
        var retriggered = false;
        if (_coolingDown)
        {
            _cooldown -= dt / CountdownSpan;
            ended = FinishCountdown(dt);
        }

        _burstTimer += dt;
        while (true)
        {
        while (_burstRemaining > 0 && _burstTimer > 0)
        {
            // A fused round whose arming distance Range cannot reach is refused, per round, before anything is
            // spent (operator ruling 2026-09-30): it costs no ammo, energy, sound, heat, wear or visibility.
            // The decision is FireControl's; Fire makes the same one.
            var refused = FireControl.Refuses(this, Entity);
            // Ammo and energy are consumed atomically here, per round, or once per burst at its first unrefused round
            // (SingleAmmoBurst). Verify energy availability without spending before UseAmmo so an empty magazine or
            // reload never burns capacitor charge, and an undercharged capacitor never burns magazine ammo.
            if (!refused && !_burstPaid)
            {
                double requiredEnergy;
                double spendEnergy;
                if (_data.SingleAmmoBurst)
                {
                    var burstCost = BurstEnergyFor(_burstRemaining);
                    requiredEnergy = burstCost;
                    spendEnergy = burstCost;
                }
                else if (!_burstStarted)
                {
                    var burstCost = BurstEnergyFor(_burstRemaining);
                    requiredEnergy = burstCost;
                    spendEnergy = _burstRemaining == 1 ? burstCost : Math.Min(_perRoundEnergy, burstCost);
                }
                else
                {
                    var roundCost = _burstRemaining == 1
                        ? _burstEnergyRemaining
                        : Math.Min(_burstRoundEnergy, _burstEnergyRemaining);
                    requiredEnergy = roundCost;
                    spendEnergy = roundCost;
                }

                if (!CanSpendEnergy(requiredEnergy) || !UseAmmo(dt))
                {
                    _burstRemaining = 0;
                    _burstEnergyRemaining = 0d;
                    return false;
                }
                TrySpendEnergy(spendEnergy);
                if (!_data.SingleAmmoBurst)
                {
                    if (!_burstStarted)
                    {
                        _burstRoundEnergy = _perRoundEnergy;
                        _burstEnergyRemaining = Math.Max(0d, requiredEnergy - spendEnergy);
                    }
                    else
                    {
                        _burstEnergyRemaining = Math.Max(0d, _burstEnergyRemaining - spendEnergy);
                    }
                }
            }
            if (!refused)
            {
                _burstPaid = _data.SingleAmmoBurst;
                if (!_burstStarted)
                {
                    _burstStarted = true;
                    _cooldown = 1 - (_burstTimer + TakeOvershoot()) / CountdownSpan;
                    // The round starts the cooldown after this tick's decrement above: charge the tick and the last
                    // countdown's overshoot to it, so the cadence stays Cooldown
                    _coolingDown = true;
                }
            }
            else if (_burstStarted && !_data.SingleAmmoBurst && _burstEnergyRemaining > 0d)
            {
                _burstEnergyRemaining = Math.Max(0d, _burstEnergyRemaining - _burstRoundEnergy);
            }

            _burstRemaining--;
            _burstTimer -= _burstInterval;
            if (refused) continue;
            // Cut 3: this is fire authority's one entry point. FireControl.Fire freezes the payload snapshot
            // (Q6 -- the gun's own stats at this exact instant, base.Execute(dt) above already refreshed them
            // this tick) and queues a PendingShot; nothing downstream re-evaluates a stat.
            // Cut 4 fix: FireControl.Fire must run whether or not anything is listening -- inlined into
            // `OnFire?.Invoke(...)` it looked equivalent but was not. C#'s null-conditional short-circuits the
            // whole expression, argument included, whenever OnFire has no subscriber (a headless run with no
            // Unity EntityInstance wiring, docs/headless-playground-cut.md), so a shot silently never fired.
            // Evaluate it into a local first.
            var shotId = FireControl.Fire(this, Item, Entity, age: _burstTimer + _burstInterval);
            OnFire?.Invoke(shotId);
            CauseWearDamage(1);
            AddHeat(Heat);
            Entity.SetSignature(this, Spectrum.Band(SpectralBand.Flash, Visibility), Item);
        }
        // A cooldown shorter than the step it started in is over in that step.
        ended |= FinishCountdown(dt);
        // The trigger is held and the weapon is ready: the next burst starts now, at the moment the cooldown ended (what it
        // ran past zero is how long ago, at the step's end), or at the step's start when the weapon was already ready.
        if (!Repeats || _burstRemaining > 0 || !CanFire || (retriggered && !_burstStarted)) break;
        retriggered = true;
        Trigger();
        if (_burstRemaining == 0) break;
        if (ended)
        {
            _burstTimer = TakeOvershoot();
            ended = false;
        }
        else _burstTimer = dt;
        }
        return true;
    }

    internal override void Activate()
    {
        if(CanFire)
            Trigger();
        base.Activate();
    }
}