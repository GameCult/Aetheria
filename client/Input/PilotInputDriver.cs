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
            _firing = false;
        _ship = ship;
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
            return;

        // Focus gate precedes WheelDelta and all key handling so unfocused scroll/keys never leak into the client.
        if (_windowHandle != 0 && (!inputState.IsFocused || GetForegroundWindow() != _windowHandle))
            return;

        ZoomDelta = inputState.WheelDelta;

        // Drain discrete press edges from buffered PendingEvents so fast taps during frame hitches are never dropped.
        var toggleTarget = false;
        var toggleShield = false;
        var toggleHeatsinks = false;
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
                    toggleTarget = true;
                    break;
                case KeyCode.G:
                    toggleShield = true;
                    break;
                case KeyCode.H:
                    toggleHeatsinks = true;
                    break;
            }
        }

        // While paused, leave Ship.Command (Movement, Turn, held triggers) untouched so unpausing resumes cleanly.
        if (Paused)
            return;

        if (toggleTarget) cmd.Verb(TargetVerb.Next);
        if (toggleShield) cmd.ToggleShield();
        if (toggleHeatsinks) cmd.ToggleHeatsinks();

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

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();
}
