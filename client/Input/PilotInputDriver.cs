/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System.Runtime.InteropServices;
using CultMath;
using Fensalir.Contracts.Input;

namespace Aetheria.Client.Input;

// Translates Win32 / Fensalir InputState keyboard input into Ship.Command (PilotCommand).
// Supports scripted input for headless capture & automated verification.
public sealed class PilotInputDriver
{
    private const int VK_ESCAPE = 0x1B;
    private const int VK_TAB = 0x09;
    private const int VK_SPACE = 0x20;
    private const int VK_LEFT = 0x25;
    private const int VK_UP = 0x26;
    private const int VK_RIGHT = 0x27;
    private const int VK_DOWN = 0x28;
    private const int VK_A = 0x41;
    private const int VK_D = 0x44;
    private const int VK_E = 0x45;
    private const int VK_G = 0x47;
    private const int VK_H = 0x48;
    private const int VK_P = 0x50;
    private const int VK_Q = 0x51;
    private const int VK_S = 0x53;
    private const int VK_T = 0x54;
    private const int VK_W = 0x57;

    private readonly nint _windowHandle;
    private Ship _ship;
    private bool _firing;
    private bool _scripted;
    private float2 _scriptedMove;
    private float _scriptedTurn;
    private bool _scriptedFire;

    private bool _prevTab;
    private bool _prevT;
    private bool _prevG;
    private bool _prevH;
    private bool _prevP;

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
        ZoomDelta = inputState?.WheelDelta ?? 0f;
        if (_ship == null) return;
        var cmd = _ship.Command;

        if (_scripted)
        {
            cmd.Movement = _scriptedMove;
            cmd.Turn = TurnCommand.OfRate(_scriptedTurn);
            ApplyFire(_scriptedFire, cmd);
            return;
        }

        // Gate global Win32 key polling on foreground window focus so typing in another app
        // never drives the ship or quits the client with Esc.
        if (_windowHandle != 0 && GetForegroundWindow() != _windowHandle)
        {
            _prevTab = false;
            _prevT = false;
            _prevG = false;
            _prevH = false;
            _prevP = false;
            cmd.Movement = float2.zero;
            cmd.Turn = TurnCommand.OfRate(0f);
            ApplyFire(false, cmd);
            return;
        }

        if (IsVkDown(VK_ESCAPE))
        {
            QuitRequested = true;
            return;
        }

        var pDown = IsVkDown(VK_P);
        if (pDown && !_prevP) Paused = !Paused;
        _prevP = pDown;

        var tabDown = IsVkDown(VK_TAB);
        var tDown = IsVkDown(VK_T);
        var gDown = IsVkDown(VK_G);
        var hDown = IsVkDown(VK_H);
        var prevTab = _prevTab;
        var prevT = _prevT;
        var prevG = _prevG;
        var prevH = _prevH;
        _prevTab = tabDown;
        _prevT = tDown;
        _prevG = gDown;
        _prevH = hDown;

        if (Paused)
        {
            cmd.Movement = float2.zero;
            cmd.Turn = TurnCommand.OfRate(0f);
            ApplyFire(false, cmd);
            return;
        }

        if ((tabDown && !prevTab) || (tDown && !prevT))
            cmd.Verb(TargetVerb.Next);
        if (gDown && !prevG) cmd.ToggleShield();
        if (hDown && !prevH) cmd.ToggleHeatsinks();

        var moveX = 0f;
        var moveY = 0f;
        if (IsVkDown(VK_W) || IsVkDown(VK_UP) || (inputState?.IsKeyDown(KeyCode.W) ?? false)) moveY += 1f;
        if (IsVkDown(VK_S) || IsVkDown(VK_DOWN) || (inputState?.IsKeyDown(KeyCode.S) ?? false)) moveY -= 1f;
        if (IsVkDown(VK_D) || IsVkDown(VK_RIGHT) || (inputState?.IsKeyDown(KeyCode.D) ?? false)) moveX += 1f;
        if (IsVkDown(VK_A) || IsVkDown(VK_LEFT) || (inputState?.IsKeyDown(KeyCode.A) ?? false)) moveX -= 1f;

        var lenSq = moveX * moveX + moveY * moveY;
        if (lenSq > 1f)
        {
            var inv = 1f / MathF.Sqrt(lenSq);
            moveX *= inv;
            moveY *= inv;
        }
        cmd.Movement = new float2(moveX, moveY);

        var turnRate = 0f;
        if (IsVkDown(VK_Q)) turnRate -= 1f;
        if (IsVkDown(VK_E)) turnRate += 1f;
        cmd.Turn = TurnCommand.OfRate(turnRate);

        var wantsFire = IsVkDown(VK_SPACE) || (inputState?.LeftMouseDown ?? false);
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

    private static bool IsVkDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();
}
