/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System.Numerics;
using System.Runtime.InteropServices;
using Aetheria.Client.Session;
using CultMath;
using Fensalir.Contracts.Input;

namespace Aetheria.Client.Input;

/// <summary>
/// Read-only camera projection snapshot supplied by the renderer so <see cref="PilotInputDriver"/>
/// can unproject mouse cursor coordinates into Sim LH <see cref="PilotCommand.Aim"/> rays.
/// </summary>
public readonly record struct AimCameraContext(
    Matrix4x4 InvViewProj,
    Vector3 CameraPosRh,
    uint ViewportWidth,
    uint ViewportHeight)
{
    public bool IsValid =>
        ViewportWidth > 0u &&
        ViewportHeight > 0u &&
        SimCoord.IsFinite(CameraPosRh) &&
        SimCoord.IsFinite(InvViewProj);
}

// Single-owner input translator: consumes Fensalir InputState buffered events and held keys into Ship.Command.
// Focus-gated before wheel zoom, never drops fast taps or 144Hz click-releases, wires PilotCommand.Aim
// (cursor ray -> target aim -> ship bow forward), queues multi-tap target verbs across sim ticks,
// and cleanly releases controls on focus loss, ship rebind, docking, or ship death without leaking triggers.
public sealed class PilotInputDriver
{
    private const int MaxQueuedTargetVerbs = 16;

    private readonly nint _windowHandle;
    private readonly Queue<TargetVerb> _pendingTargetVerbs = new();

    private Ship _ship;
    private bool _firing;
    private bool _pendingRelease;
    private bool _hasPointerAim;
    private bool _releasedForInactiveShip;
    private double _lastTargetVerbZoneTime = double.NaN;
    private TargetRef _lastTargetAtVerbSend = TargetRef.None;
    private readonly Dictionary<ConstantWeapon, PowerLatchSnapshot> _beamPowerLatch = new();

    private bool _scripted;
    private float2 _scriptedMove;
    private float _scriptedTurn;
    private bool _scriptedFire;
    private float3? _scriptedAim;

    public PilotInputDriver(nint windowHandle = 0)
    {
        _windowHandle = windowHandle;
    }

    public bool Paused { get; private set; }
    public bool QuitRequested { get; private set; }
    public float ZoomDelta { get; private set; }
    public int QueuedTargetVerbCount => _pendingTargetVerbs.Count;

    public void Bind(Ship ship)
    {
        if (!ReferenceEquals(_ship, ship))
        {
            if (_ship != null)
                ReleaseHeldControls(_ship, _ship.Command, forceRelease: true);
            _firing = false;
            _pendingRelease = false;
            _releasedForInactiveShip = false;
            _pendingTargetVerbs.Clear();
            _beamPowerLatch.Clear();
            _lastTargetVerbZoneTime = double.NaN;
            _lastTargetAtVerbSend = TargetRef.None;
        }
        _ship = ship;
    }

    public void ReleaseControls()
    {
        if (_ship == null) return;
        _pendingTargetVerbs.Clear();
        ReleaseHeldControls(_ship, _ship.Command, forceRelease: true);
    }

    public void SetScriptedInput(float2 move, float turn, bool fire, float3? aim = null)
    {
        _scripted = true;
        _scriptedMove = move;
        _scriptedTurn = turn;
        _scriptedFire = fire;
        _scriptedAim = aim;
    }

    public void ClearScriptedInput()
    {
        _scripted = false;
        _scriptedMove = float2.zero;
        _scriptedTurn = 0f;
        _scriptedFire = false;
        _scriptedAim = null;
    }

    public void FeedCommand(InputState inputState = null, AimCameraContext? aimCamera = null)
    {
        ZoomDelta = 0f;
        if (_ship == null) return;
        var cmd = _ship.Command;

        if (_scripted)
        {
            if (!IsShipControllable(_ship))
            {
                ReleaseOnceForInactiveShip(_ship, cmd);
                return;
            }
            _releasedForInactiveShip = false;
            cmd.Movement = _scriptedMove;
            cmd.Turn = TurnCommand.OfRate(_scriptedTurn);
            cmd.Aim = ResolveScriptedAim(_ship, _scriptedAim);
            ApplyFire(_scriptedFire, fireTappedThisFrame: false, cmd, forceRelease: false);
            return;
        }

        if (inputState == null)
        {
            if (IsShipControllable(_ship))
                ReleaseHeldControls(_ship, cmd, forceRelease: true);
            else
                ReleaseOnceForInactiveShip(_ship, cmd);
            return;
        }

        // Focus gate precedes WheelDelta and all key handling so unfocused scroll/keys never leak into the client.
        // Release held controls immediately so thrust/turn/fire never remain latched while unfocused.
        if (!inputState.IsFocused || (_windowHandle != 0 && GetForegroundWindow() != _windowHandle))
        {
            _pendingTargetVerbs.Clear();
            if (IsShipControllable(_ship))
                ReleaseHeldControls(_ship, cmd, forceRelease: true);
            else
                ReleaseOnceForInactiveShip(_ship, cmd);
            return;
        }

        ZoomDelta = inputState.WheelDelta;

        // Drain discrete press edges in arrival order so fast taps during frame hitches are never dropped
        // or collapsed, and keys pressed while paused do not leak into the unpaused state.
        var shieldTaps = 0;
        var heatsinkTaps = 0;
        var stanceTaps = 0;
        var fireTapped = false;
        var shipLive = IsShipControllable(_ship);
        var events = inputState.PendingEvents;
        for (var i = 0; i < events.Count; i++)
        {
            var ev = events[i];
            if (ev.Kind is InputEventKind.PointerMove or InputEventKind.PointerDown or InputEventKind.PointerUp)
                _hasPointerAim = true;

            if (ev.Kind == InputEventKind.PointerDown && ev.MouseButton == MouseButton.Left && !Paused && shipLive)
            {
                fireTapped = true;
                continue;
            }

            if (ev.Kind != InputEventKind.KeyDown || ev.Repeat) continue;

            switch (ev.KeyCode)
            {
                case KeyCode.Escape:
                    if ((ev.Modifiers & KeyModifiers.Shift) != 0)
                    {
                        QuitRequested = true;
                        return;
                    }
                    // Escape toggles pause cleanly (never hard-quits on an accidental single tap).
                    Paused = !Paused;
                    break;
                case KeyCode.P:
                    Paused = !Paused;
                    break;
                case KeyCode.Tab:
                    if (!Paused && shipLive)
                        EnqueueTargetVerb((ev.Modifiers & KeyModifiers.Shift) != 0 ? TargetVerb.Previous : TargetVerb.Next);
                    break;
                case KeyCode.T:
                    if (!Paused && shipLive)
                        EnqueueTargetVerb(TargetVerb.Next);
                    break;
                case KeyCode.G:
                    if (!Paused && shipLive) shieldTaps++;
                    break;
                case KeyCode.H:
                    if (!Paused && shipLive) heatsinkTaps++;
                    break;
                case KeyCode.F:
                    if (!Paused && shipLive) stanceTaps++;
                    break;
                case KeyCode.Space:
                    if (!Paused && shipLive) fireTapped = true;
                    break;
            }
        }

        // If the bound ship died, docked, or left the zone, release controls ONCE and stop mutating Ship.Command
        // (dead ships are no longer stepped by Zone.Update, so writing triggers would leak unboundedly).
        if (!shipLive)
        {
            ReleaseOnceForInactiveShip(_ship, cmd);
            return;
        }
        _releasedForInactiveShip = false;

        // While paused, leave Ship.Command (Movement, Turn, Aim, held triggers) untouched so unpausing resumes cleanly.
        if (Paused)
            return;

        DispatchQueuedTargetVerb(_ship, cmd);
        for (var i = 0; i < shieldTaps; i++) cmd.ToggleShield();
        for (var i = 0; i < heatsinkTaps; i++) cmd.ToggleHeatsinks();
        for (var i = 0; i < stanceTaps; i++) cmd.ToggleStance();

        var moveX = 0f;
        var moveY = 0f;
        if (inputState.IsKeyDown(KeyCode.W) || inputState.IsKeyDown(KeyCode.UpArrow)) moveY += 1f;
        if (inputState.IsKeyDown(KeyCode.S) || inputState.IsKeyDown(KeyCode.DownArrow)) moveY -= 1f;
        if (inputState.IsKeyDown(KeyCode.D) || inputState.IsKeyDown(KeyCode.RightArrow)) moveX += 1f;
        if (inputState.IsKeyDown(KeyCode.A) || inputState.IsKeyDown(KeyCode.LeftArrow)) moveX -= 1f;

        var lenSq = moveX * moveX + moveY * moveY;
        if (lenSq > 1f)
        {
            var inv = 1f / MathF.Sqrt(lenSq);
            moveX *= inv;
            moveY *= inv;
        }
        cmd.Movement = new float2(moveX, moveY);

        var turnRate = 0f;
        if (inputState.IsKeyDown(KeyCode.Q)) turnRate -= 1f;
        if (inputState.IsKeyDown(KeyCode.E)) turnRate += 1f;
        cmd.Turn = TurnCommand.OfRate(turnRate);

        cmd.Aim = ResolveLiveAim(_ship, inputState, aimCamera);

        var wantsFire = inputState.IsKeyDown(KeyCode.Space) || inputState.LeftMouseDown;
        ApplyFire(wantsFire, fireTapped, cmd, forceRelease: false);
    }

    internal static bool IsShipControllable(Ship ship)
    {
        if (ship == null || !ship.Active || ship.Parent != null) return false;
        var zone = ship.Zone;
        return zone == null || zone.Entities.Contains(ship);
    }

    private void EnqueueTargetVerb(TargetVerb verb)
    {
        if (verb == TargetVerb.None) return;
        if (_pendingTargetVerbs.Count >= MaxQueuedTargetVerbs)
            _pendingTargetVerbs.Dequeue();
        _pendingTargetVerbs.Enqueue(verb);
    }

    private void DispatchQueuedTargetVerb(Ship ship, PilotCommand cmd)
    {
        if (_pendingTargetVerbs.Count == 0) return;

        var zoneTime = ship.Zone != null ? ship.Zone.ExactTime : double.NaN;
        var currentTarget = ship.Target.Value;

        // PilotCommand.Verb stores a single scalar TargetVerb cleared by PilotApplier.Apply during Zone.Update.
        // At 144Hz (>1 render frame per 30Hz sim tick), only dequeue the next queued tap once the prior sim tick
        // consumed it (zone.ExactTime advanced, or target already changed from a direct PilotApplier.Apply).
        var canDispatch =
            double.IsNaN(_lastTargetVerbZoneTime) ||
            (double.IsFinite(zoneTime) && zoneTime != _lastTargetVerbZoneTime) ||
            !currentTarget.Equals(_lastTargetAtVerbSend);

        if (!canDispatch) return;

        var next = _pendingTargetVerbs.Dequeue();
        cmd.Verb(next);
        _lastTargetVerbZoneTime = double.IsFinite(zoneTime) ? zoneTime : double.NaN;
        _lastTargetAtVerbSend = currentTarget;
    }

    private float3 ResolveLiveAim(Ship ship, InputState inputState, AimCameraContext? aimCamera)
    {
        if (aimCamera is { IsValid: true } cam &&
            (inputState.CursorInside || _hasPointerAim) &&
            TryProjectCursorToSimAim(inputState.MousePosition, cam, ship, out var cursorAim))
        {
            return cursorAim;
        }

        return ComputeFallbackAim(ship);
    }

    private static float3 ResolveScriptedAim(Ship ship, float3? scriptedAim)
    {
        if (scriptedAim is float3 explicitAim && TryNormalizeSim(explicitAim, out var unit))
            return unit;
        return ComputeFallbackAim(ship);
    }

    /// <summary>
    /// Projects a screen-space mouse cursor position through a Reverse-Z Fensalir camera onto the ship's
    /// horizontal plane (or directly onto the designated target when the cursor ray aims near it across gravity-well slopes)
    /// and returns a unit Sim LH aim direction vector.
    /// </summary>
    public static bool TryProjectCursorToSimAim(
        Vector2 mousePositionPx,
        in AimCameraContext camera,
        Ship ship,
        out float3 simAim)
    {
        simAim = default;
        if (ship == null || !camera.IsValid || !SimCoord.IsFinite(mousePositionPx))
            return false;

        var w = (float)camera.ViewportWidth;
        var h = (float)camera.ViewportHeight;
        if (mousePositionPx.X < -0.5f || mousePositionPx.X > w + 0.5f ||
            mousePositionPx.Y < -0.5f || mousePositionPx.Y > h + 0.5f)
        {
            return false;
        }

        var ndcX = (mousePositionPx.X / w) * 2f - 1f;
        var ndcY = 1f - (mousePositionPx.Y / h) * 2f;

        // Reverse-Z D3D12 depth: z=1.0 is near plane, z=0.01 is far direction (matches AetheriaSky.ps.hlsl).
        var pNear = Vector4.Transform(new Vector4(ndcX, ndcY, 1.0f, 1.0f), camera.InvViewProj);
        var pFar = Vector4.Transform(new Vector4(ndcX, ndcY, 0.01f, 1.0f), camera.InvViewProj);
        if (!float.IsFinite(pNear.W) || !float.IsFinite(pFar.W) ||
            MathF.Abs(pNear.W) <= 1e-6f || MathF.Abs(pFar.W) <= 1e-6f)
        {
            return false;
        }

        var nearWorld = new Vector3(pNear.X, pNear.Y, pNear.Z) / pNear.W;
        var farWorld = new Vector3(pFar.X, pFar.Y, pFar.Z) / pFar.W;
        var rayDelta = farWorld - nearWorld;
        var rayLenSq = rayDelta.LengthSquared();
        if (!(rayLenSq > 1e-8f) || !SimCoord.IsFinite(rayDelta))
            return false;

        var rayDir = rayDelta * (1f / MathF.Sqrt(rayLenSq));
        var shipPosRh = SimCoord.ToVector3(ship.Position);
        if (!SimCoord.IsFinite(shipPosRh))
            return false;

        // If aiming directly at the designated live target across a gravity-well elevation difference,
        // snap 3D aim onto the target vector so LockWeapon lock cones track uphill/downhill cleanly.
        if (ship.Target.Value.Entity is Entity target &&
            target.Active &&
            (ship.Zone == null || ReferenceEquals(target.Zone, ship.Zone)))
        {
            var targetRh = SimCoord.ToVector3(target.Position);
            var camToTarget = targetRh - camera.CameraPosRh;
            var camToTargetLenSq = camToTarget.LengthSquared();
            if (camToTargetLenSq > 1e-4f && SimCoord.IsFinite(camToTarget))
            {
                var cosAngle = Vector3.Dot(rayDir, camToTarget * (1f / MathF.Sqrt(camToTargetLenSq)));
                if (cosAngle >= 0.9945f && TryNormalizeSim(target.Position - ship.Position, out simAim))
                    return true;
            }
        }

        // Intersect cursor ray with the ship's horizontal deck plane y = shipPosRh.Y.
        if (MathF.Abs(rayDir.Y) > 1e-4f)
        {
            var t = (shipPosRh.Y - camera.CameraPosRh.Y) / rayDir.Y;
            if (t > 0.25f && t < 10000f && float.IsFinite(t))
            {
                var hitRh = camera.CameraPosRh + rayDir * t;
                var deltaRh = hitRh - shipPosRh;
                var deltaLenSq = deltaRh.LengthSquared();
                if (deltaLenSq > 1e-4f && SimCoord.IsFinite(deltaRh))
                {
                    var unitRh = deltaRh * (1f / MathF.Sqrt(deltaLenSq));
                    simAim = SimCoord.ToFloat3(unitRh);
                    return true;
                }
            }
        }

        // Horizon fallback: project camera cursor ray horizontally so aiming near/above horizon stays responsive.
        var planarRh = new Vector3(rayDir.X, 0f, rayDir.Z);
        var planarLenSq = planarRh.LengthSquared();
        if (planarLenSq > 1e-6f && SimCoord.IsFinite(planarRh))
        {
            simAim = SimCoord.ToFloat3(planarRh * (1f / MathF.Sqrt(planarLenSq)));
            return true;
        }

        return false;
    }

    /// <summary>
    /// Resolves fallback aim when mouse cursor ray is unavailable: designated target 3D bearing first,
    /// then ship bow heading in Sim LH coordinates. Always returns a finite unit vector.
    /// </summary>
    public static float3 ComputeFallbackAim(Ship ship)
    {
        if (ship == null) return new float3(0f, 0f, 1f);

        if (ship.Target.Value.Entity is Entity target &&
            target.Active &&
            (ship.Zone == null || ReferenceEquals(target.Zone, ship.Zone)))
        {
            if (TryNormalizeSim(target.Position - ship.Position, out var toEntity))
                return toEntity;
        }
        else if (ship.Target.Value.Chunk is ChunkId chunk &&
                 ship.Zone != null &&
                 ship.ItemManager?.GameplaySettings != null &&
                 ship.Zone.ChunkExists(chunk))
        {
            var chunkPos = DrawAhead.Chunk(ship.Zone, ship.ItemManager.GameplaySettings, chunk, 0f);
            if (TryNormalizeSim(chunkPos - ship.Position, out var toChunk))
                return toChunk;
        }

        var fwd = SimCoord.SafeNormalize(ship.Direction);
        return new float3(fwd.X, 0f, fwd.Y);
    }

    private static bool TryNormalizeSim(float3 v, out float3 unit)
    {
        var lenSq = v.x * v.x + v.y * v.y + v.z * v.z;
        if (lenSq > 1e-6f && float.IsFinite(lenSq))
        {
            var inv = 1f / MathF.Sqrt(lenSq);
            unit = new float3(v.x * inv, v.y * inv, v.z * inv);
            return true;
        }
        unit = default;
        return false;
    }

    private void ReleaseOnceForInactiveShip(Ship ship, PilotCommand cmd)
    {
        _pendingTargetVerbs.Clear();
        if (_releasedForInactiveShip) return;
        _releasedForInactiveShip = true;
        ReleaseHeldControls(ship, cmd, forceRelease: true);
    }

    private void ReleaseHeldControls(Ship ship, PilotCommand cmd, bool forceRelease)
    {
        cmd.Movement = float2.zero;
        cmd.Turn = TurnCommand.OfRate(0f);
        ApplyFire(wantsFire: false, fireTappedThisFrame: false, cmd, forceRelease, ship);
    }

    private void ApplyFire(bool wantsFire, bool fireTappedThisFrame, PilotCommand cmd, bool forceRelease, Ship targetShip = null)
    {
        var ship = targetShip ?? _ship;
        if (ship == null) return;

        // Edge case: crisp click+release inside a single frame (IsKeyDown is already false, but KeyDown/PointerDown fired).
        if (!wantsFire && fireTappedThisFrame && !forceRelease)
        {
            _firing = true;
            _pendingRelease = true;
            foreach (var weapon in ship.Weapons)
            {
                if (!cmd.Pulls(weapon))
                    cmd.Pull(weapon);
            }
            return;
        }

        if (wantsFire)
        {
            _pendingRelease = false;
            var wasFiring = _firing;
            _firing = true;
            if (!wasFiring)
                _beamPowerLatch.Clear();
            foreach (var weapon in ship.Weapons)
            {
                if (weapon is ConstantWeapon activeBeam && activeBeam.Firing)
                {
                    _beamPowerLatch.Remove(activeBeam);
                    continue;
                }
                if (cmd.Pulls(weapon)) continue;
                if (!wasFiring)
                {
                    cmd.Pull(weapon);
                }
                else if (!weapon.Firing && CanRePullWhileHeld(ship, weapon))
                {
                    // Re-pull weapons whose Firing state dropped mid-hold (e.g. ConstantWeapon after swinging back into arc
                    // or regaining power, or AutoWeapon after reload) ONLY when stance, arc, and power actually allow firing.
                    cmd.Pull(weapon);
                }
            }
            return;
        }

        if (!_firing && !_pendingRelease)
            return;

        if (!forceRelease)
        {
            // At 144Hz (>1 render frame per 30Hz sim tick), do not append Release behind an unconsumed Pull
            // in the same sim tick or PilotApplier will Activate+Deactivate before Execute(dt) ever runs.
            foreach (var weapon in ship.Weapons)
            {
                if (cmd.Pulls(weapon))
                {
                    _pendingRelease = true;
                    return;
                }
            }
        }

        _firing = false;
        _pendingRelease = false;
        _beamPowerLatch.Clear();
        foreach (var weapon in ship.Weapons)
            cmd.Release(weapon);
    }

    private bool CanRePullWhileHeld(Ship ship, Weapon weapon)
    {
        if (ship == null || weapon == null) return false;
        if (!weapon.StanceAllowsFire || !weapon.ArcAllowsFire) return false;
        if (FireControl.Refuses(weapon, ship)) return false;
        if (weapon.Item != null &&
            (weapon.Item.EquippableItem.IsDestroyed ||
             (!weapon.Item.Active.Value && weapon.Item.DurabilityOnline.Value)))
            return false;

        if (weapon is ConstantWeapon cw)
        {
            // While reloading a magazine-fed beam, wait for reload to finish instead of re-pulling every tick.
            if (cw.Progress > 0f) return false;

            if (cw.Item != null)
            {
                var bus = ship.PowerBus;
                var availNow = ComputeAvailableEnergy(ship);
                var minHigherNow = ComputeMinHigherTierRatio(bus, cw);

                // If the beam just dropped Firing with PowerSupply <= 1e-4f, latch its power snapshot so we never
                // oscillate at 15 Hz on exact higher-tier saturation or trickle reactors after PowerBus resets
                // the idle demand==0 tier to PowerSupply=1f on the following tick.
                var demandNow = bus != null && float.IsFinite(bus.TotalDemand) ? bus.TotalDemand : 0f;
                if (cw.Item.PowerSupply <= 1e-4f)
                {
                    if (!_beamPowerLatch.ContainsKey(cw))
                    {
                        var ownStepDemand = cw.Data is ConstantWeaponData cwdOwn
                            ? MathF.Max(0f, cw.Item.EvaluateNominalPower(cwdOwn.Energy)) * SimClock.GameStep
                            : 0f;
                        var estOtherDemand = MathF.Max(0f, demandNow - ownStepDemand);
                        _beamPowerLatch[cw] = new PowerLatchSnapshot(
                            HasIdleBaseline: false,
                            AvailableEnergy: availNow,
                            IdleDemand: estOtherDemand,
                            MinHigherTierRatio: minHigherNow);
                    }
                    return false;
                }

                if (_beamPowerLatch.TryGetValue(cw, out var latch))
                {
                    if (!latch.HasIdleBaseline)
                    {
                        var improvedFromDrop = availNow > latch.AvailableEnergy + 1e-5f
                            || demandNow < latch.IdleDemand - 1e-5f
                            || minHigherNow > latch.MinHigherTierRatio + 1e-4f;
                        if (!improvedFromDrop)
                        {
                            // First idle tick after StopFiring: lock in true idle demand (excluding cw's own draw)
                            // so exact higher-tier saturation does not look like a demand drop.
                            _beamPowerLatch[cw] = new PowerLatchSnapshot(
                                HasIdleBaseline: true,
                                AvailableEnergy: availNow,
                                IdleDemand: demandNow,
                                MinHigherTierRatio: minHigherNow);
                            return false;
                        }
                    }
                    else
                    {
                        var improved = availNow > latch.AvailableEnergy + 1e-5f
                            || demandNow < latch.IdleDemand - 1e-5f
                            || minHigherNow > latch.MinHigherTierRatio + 1e-4f;
                        if (!improved)
                            return false;
                    }
                }

                if (cw.Data is ConstantWeaponData cwd && HasPowerBusStepped(bus))
                {
                    var nominalEnergy = cw.Item.EvaluateNominalPower(cwd.Energy);
                    if (float.IsFinite(nominalEnergy) && nominalEnergy > 1e-6f)
                    {
                        var minStepEnergy = nominalEnergy * SimClock.GameStep * 1e-4f;
                        if (!(availNow > minStepEnergy))
                            return false;
                        if (minHigherNow < 1f - 1e-4f)
                            return false;
                    }
                }

                _beamPowerLatch.Remove(cw);
            }
        }

        return true;
    }

    private static float ComputeAvailableEnergy(Ship ship)
    {
        var bus = ship.PowerBus;
        var available = bus != null && float.IsFinite(bus.TotalGeneration) ? bus.TotalGeneration : 0f;
        var equip = ship.Equipment;
        for (var i = 0; i < equip.Count; i++)
        {
            var behaviors = equip[i]?.Behaviors;
            if (behaviors == null) continue;
            for (var b = 0; b < behaviors.Length; b++)
            {
                if (behaviors[b] is Capacitor cap && float.IsFinite(cap.Charge) && cap.Charge > 0f)
                    available += cap.Charge;
            }
        }
        return available;
    }

    private static float ComputeMinHigherTierRatio(PowerBus bus, ConstantWeapon cw)
    {
        if (bus == null || cw.Item == null) return 1f;
        var tier = cw.Item.EquippableItem.PowerTier;
        if (tier == PowerTiers.Unassigned) tier = cw.DefaultPowerTier;
        tier = Math.Clamp(tier, 0, PowerTiers.Count - 1);
        var ratios = bus.TierGrantRatio;
        var minRatio = 1f;
        for (var t = 0; t < tier; t++)
        {
            if (!float.IsNaN(ratios[t]) && ratios[t] < minRatio)
                minRatio = ratios[t];
        }
        return minRatio;
    }

    private readonly record struct PowerLatchSnapshot(
        bool HasIdleBaseline,
        float AvailableEnergy,
        float IdleDemand,
        float MinHigherTierRatio);

    private static bool HasPowerBusStepped(PowerBus bus)
    {
        if (bus == null) return false;
        if (bus.TotalGeneration > 0f || bus.TotalDemand > 0f) return true;
        var ratios = bus.TierGrantRatio;
        for (var i = 0; i < ratios.Length; i++)
        {
            if (!float.IsNaN(ratios[i])) return true;
        }
        return false;
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();
}
