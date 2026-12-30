/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using Aetheria.Client.Rendering;
using Aetheria.Client.Session;
using CultMath;
using Godot;

namespace Aetheria.Client.Input;

// Translates Godot input into Ship.Command (PilotCommand) — zero direct sim state mutation.
// Supports scripted override for headless smoke testing.
public partial class PilotInputDriver : Node
{
    public bool Paused { get; private set; }
    public bool FaceAimToggled { get; private set; }

    private Ship _ship;
    private SpaceEnvironment _env;
    private bool _firing;
    private bool _scripted;
    private Vector2 _scriptedMove;
    private float _scriptedTurn;
    private bool _scriptedFire;

    public void Bind(Ship ship, SpaceEnvironment env)
    {
        _ship = ship;
        _env = env;
    }

    public void SetScriptedInput(Vector2 move, float turn, bool fire)
    {
        _scripted = true;
        _scriptedMove = move;
        _scriptedTurn = turn;
        _scriptedFire = fire;
    }

    public void ClearScriptedInput()
    {
        _scripted = false;
        _scriptedMove = Vector2.Zero;
        _scriptedTurn = 0f;
        _scriptedFire = false;
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        if (_ship == null || _scripted) return;
        var cmd = _ship.Command;

        if (@event is InputEventKey key && key.Pressed && !key.Echo)
        {
            switch (key.Keycode)
            {
                case Key.Escape:
                case Key.P:
                    Paused = !Paused;
                    break;
                case Key.Capslock:
                    FaceAimToggled = !FaceAimToggled;
                    break;
                case Key.T:
                    cmd.Verb(TargetVerb.Next);
                    break;
                case Key.G:
                    cmd.ToggleShield();
                    break;
                case Key.H:
                    cmd.ToggleHeatsinks();
                    break;
            }
        }
    }

    public void FeedCommand()
    {
        if (_ship == null) return;
        var cmd = _ship.Command;

        if (_scripted)
        {
            cmd.Movement = new float2(_scriptedMove.X, _scriptedMove.Y);
            cmd.Turn = TurnCommand.OfRate(_scriptedTurn);
            ApplyFire(_scriptedFire, cmd);
            return;
        }

        if (Paused)
        {
            cmd.Movement = float2.zero;
            cmd.Turn = TurnCommand.OfRate(0f);
            ApplyFire(false, cmd);
            return;
        }

        // WASD thrust (sim XZ mapped to float2(x, z)).
        var moveX = 0f;
        var moveY = 0f;
        if (Godot.Input.IsKeyPressed(Key.W)) moveY += 1f;
        if (Godot.Input.IsKeyPressed(Key.S)) moveY -= 1f;
        if (Godot.Input.IsKeyPressed(Key.D)) moveX += 1f;
        if (Godot.Input.IsKeyPressed(Key.A)) moveX -= 1f;

        var move = new Vector2(moveX, moveY);
        if (move.LengthSquared() > 1f) move = move.Normalized();
        cmd.Movement = new float2(move.X, move.Y);

        // Aim on horizontal plane through player ship.
        var aimWorld = _env?.ProjectMouseToPlane(_ship.Position.y);
        if (aimWorld.HasValue)
            cmd.Aim = SimCoord.ToFloat3(aimWorld.Value);

        // Turn: Q = CCW / turn left (-1 in Sim CW convention), E = CW / turn right (+1 in Sim CW convention).
        var faceAim = FaceAimToggled || Godot.Input.IsKeyPressed(Key.Shift);
        var turnRate = 0f;
        if (Godot.Input.IsKeyPressed(Key.Q)) turnRate -= 1f;
        if (Godot.Input.IsKeyPressed(Key.E)) turnRate += 1f;

        if (Mathf.Abs(turnRate) > 0.01f)
        {
            cmd.Turn = TurnCommand.OfRate(turnRate);
        }
        else if (faceAim && aimWorld.HasValue)
        {
            var shipPos = _ship.Position.xz;
            var aimSim = SimCoord.ToFloat2(aimWorld.Value);
            var toAim = new float2(aimSim.x - shipPos.x, aimSim.y - shipPos.y);
            cmd.Turn = TurnCommand.Toward(toAim);
        }
        else
        {
            cmd.Turn = TurnCommand.OfRate(0f);
        }

        var wantsFire = Godot.Input.IsMouseButtonPressed(MouseButton.Left) ||
                        Godot.Input.IsKeyPressed(Key.Space);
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
}
