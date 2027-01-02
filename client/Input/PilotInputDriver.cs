/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System.Runtime.InteropServices;
using CultMath;
using Fensalir.Contracts.Input;

namespace Aetheria.Client.Input;

// Single-owner input translator: consumes Fensalir InputState buffered events and held keys into Ship.Command.
// Focus-gated before wheel zoom, never drops fast taps via GetAsyncKeyState, and preserves ship commands while paused.
// Supports scripted input for headless capture & automated verification.
public sealed class PilotInputDriver
{
    private readonly nint _windowHandle;
    private Ship _ship;
    private bool _firing;
    private bool _scripted;
    private float2 _scriptedMove;
    private float _scriptedTurn;
    private bool _scriptedFire;

    public PilotInputDriver(nint windowHandle = 0)
    {
        _windowHandle = windowHandle;
    }

    public bool Paused { get; private set; }
    public bool QuitRequested { get; private set; }
    public float ZoomDelta { get; private set; }

    public void Bind(Ship ship)
    {
        if (!ReferenceEquals(_ship, ship))
        {
            if (_ship != null && _firing)
                ReleaseWeapons(_ship, _ship.Command);
            _firing = false;
        }
        _ship = ship;
    }

    public void ReleaseControls()
    {
        if (_ship == null) return;
        ReleaseHeldControls(_ship.Command);
    }

    public void SetScriptedInput(float2 move, float turn, bool fire)
    {
        _scripted = true;
        _scriptedMove = move;
        _scriptedTurn = turn;
        _scriptedFire = fire;
    }

    public void ClearScriptedInput()
    {
        _scripted = false;
        _scriptedMove = float2.zero;
        _scriptedTurn = 0f;
        _scriptedFire = false;
    }

    public void FeedCommand(InputState inputState = null)
    {
        ZoomDelta = 0f;
        if (_ship == null) return;
        var cmd = _ship.Command;

        if (_scripted)
        {
            cmd.Movement = _scriptedMove;
            cmd.Turn = TurnCommand.OfRate(_scriptedTurn);
            ApplyFire(_scriptedFire, cmd);
            return;
        }

        if (inputState == null)
        {
            ReleaseHeldControls(cmd);
            return;
        }

        // Focus gate precedes WheelDelta and all key handling so unfocused scroll/keys never leak into the client.
        // Release held controls immediately so thrust/turn/fire never remain latched while unfocused.
        if (!inputState.IsFocused || (_windowHandle != 0 && GetForegroundWindow() != _windowHandle))
        {
            ReleaseHeldControls(cmd);
            return;
        }

        ZoomDelta = inputState.WheelDelta;

        // Drain discrete press edges in arrival order so fast taps during frame hitches are never dropped
        // or collapsed, and keys pressed while paused do not leak into the unpaused state.
        var targetTaps = 0;
        var shieldTaps = 0;
        var heatsinkTaps = 0;
        var events = inputState.PendingEvents;
        for (var i = 0; i < events.Count; i++)
        {
            var ev = events[i];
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
                case KeyCode.T:
                    if (!Paused) targetTaps++;
                    break;
                case KeyCode.G:
                    if (!Paused) shieldTaps++;
                    break;
                case KeyCode.H:
                    if (!Paused) heatsinkTaps++;
                    break;
            }
        }

        // While paused, leave Ship.Command (Movement, Turn, held triggers) untouched so unpausing resumes cleanly.
        if (Paused)
            return;

        for (var i = 0; i < targetTaps; i++) cmd.Verb(TargetVerb.Next);
        for (var i = 0; i < shieldTaps; i++) cmd.ToggleShield();
        for (var i = 0; i < heatsinkTaps; i++) cmd.ToggleHeatsinks();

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

        var wantsFire = inputState.IsKeyDown(KeyCode.Space) || inputState.LeftMouseDown;
        ApplyFire(wantsFire, cmd);
    }

    private void ReleaseHeldControls(PilotCommand cmd)
    {
        cmd.Movement = float2.zero;
        cmd.Turn = TurnCommand.OfRate(0f);
        ApplyFire(false, cmd);
    }

    private void ApplyFire(bool wantsFire, PilotCommand cmd)
    {
        if (wantsFire == _firing) return;
        _firing = wantsFire;
        foreach (var weapon in _ship.Weapons)
        {
            if (wantsFire) cmd.Pull(weapon);
            else cmd.Release(weapon);
        }
    }

    private static void ReleaseWeapons(Ship ship, PilotCommand cmd)
    {
        foreach (var weapon in ship.Weapons)
            cmd.Release(weapon);
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();
}
