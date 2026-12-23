/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using CultMath;
using CultMath.UnityBridge;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using static CultMath.math;

// Unity input & screen-space marquee/picking bridge over TacticalCommander.
// Routes every input read and action callback through ActionGameManager delegates (ruling tactical-input-hands-off).
public sealed class TacticalCommanderInput : MonoBehaviour
{
    public delegate bool TryReadVector2(InputAction action, out Vector2 value);

    private const float DragThresholdPx = 8f;
    private const float PickRadiusPx = 24f;

    private readonly TacticalCommander _commander = new TacticalCommander();
    private readonly List<Ship> _sideShips = new List<Ship>();

    private Func<InputAction, bool> _held;
    private TryReadVector2 _tryReadPointer;
    private InputAction _selectAction;
    private InputAction _modifierAction;
    private InputAction _pointAction;
    private Camera _camera;
    private Func<bool> _isActive;
    private Func<Zone> _getZone;
    private Func<Ship> _getFlagship;
    private Func<Faction> _getFaction;
    private Func<float> _getLead;
    private Func<bool> _isPointerOverUi;

    private bool _pressed;
    private bool _dragging;
    private float2 _dragStart;
    private float2 _dragCurrent;
    private Texture2D _marqueeTex;

    public IReadOnlyCollection<Entity> Selected => _commander.Selected;
    public IReadOnlyList<Ship> SideShips => _sideShips;
    public Func<Ship, bool> RetreatFilter { get; set; }

    public void Initialize(
        Action<InputAction, Action<InputAction.CallbackContext>, Action<InputAction.CallbackContext>> bind,
        Func<InputAction, bool> held,
        TryReadVector2 tryReadPointer,
        InputAction selectAction,
        InputAction orderAction,
        InputAction retreatAction,
        InputAction modifierAction,
        InputAction pointAction,
        Camera mainCamera,
        Func<bool> isActive,
        Func<Zone> getZone,
        Func<Ship> getFlagship,
        Func<Faction> getFaction,
        Func<float> getLead,
        Func<bool> isPointerOverUi = null)
    {
        _held = held ?? throw new ArgumentNullException(nameof(held));
        _tryReadPointer = tryReadPointer ?? throw new ArgumentNullException(nameof(tryReadPointer));
        _selectAction = selectAction ?? throw new ArgumentNullException(nameof(selectAction));
        _modifierAction = modifierAction ?? throw new ArgumentNullException(nameof(modifierAction));
        _pointAction = pointAction ?? throw new ArgumentNullException(nameof(pointAction));
        _camera = mainCamera;
        _isActive = isActive ?? throw new ArgumentNullException(nameof(isActive));
        _getZone = getZone ?? throw new ArgumentNullException(nameof(getZone));
        _getFlagship = getFlagship ?? throw new ArgumentNullException(nameof(getFlagship));
        _getFaction = getFaction ?? throw new ArgumentNullException(nameof(getFaction));
        _getLead = getLead ?? throw new ArgumentNullException(nameof(getLead));
        _isPointerOverUi = isPointerOverUi;

        if (bind == null) throw new ArgumentNullException(nameof(bind));
        if (orderAction == null) throw new ArgumentNullException(nameof(orderAction));
        if (retreatAction == null) throw new ArgumentNullException(nameof(retreatAction));

        bind(selectAction, OnSelectPressed, OnSelectReleased);
        bind(orderAction, OnOrderPressed, null);
        bind(retreatAction, OnRetreatPressed, null);
    }

    public void TickTactical()
    {
        if (_isActive == null || !_isActive())
        {
            CancelDrag();
            return;
        }

        var zone = _getZone();
        _commander.PruneSelection(zone);
        TacticalCommander.CollectCommandable(zone, _getFlagship(), _getFaction(), _sideShips, null);

        if (!_pressed) return;
        if (!_held(_selectAction))
        {
            CancelDrag();
            return;
        }

        if (_tryReadPointer(_pointAction, out var ptr))
        {
            _dragCurrent = float2(ptr.x, ptr.y);
            if (!_dragging && length(_dragCurrent - _dragStart) >= DragThresholdPx)
                _dragging = true;
        }
    }

    public void CancelDrag()
    {
        _pressed = false;
        _dragging = false;
    }

    public void Clear()
    {
        CancelDrag();
        _commander.Clear();
        _sideShips.Clear();
    }

    public int IssueRetreatOrder(float2 groundXZ, Func<Ship, bool> filter = null)
    {
        var zone = _getZone != null ? _getZone() : null;
        return zone == null ? 0 : _commander.IssueRetreatOrder(zone, groundXZ, filter ?? RetreatFilter).IssuedCount;
    }

    private bool IsPointerOverUi() =>
        _isPointerOverUi != null
            ? _isPointerOverUi()
            : (EventSystem.current != null && EventSystem.current.IsPointerOverGameObject());

    private void OnSelectPressed(InputAction.CallbackContext _)
    {
        if (_isActive == null || !_isActive()) return;
        if (IsPointerOverUi()) return;
        if (!_tryReadPointer(_pointAction, out var ptr)) return;

        _pressed = true;
        _dragging = false;
        _dragStart = float2(ptr.x, ptr.y);
        _dragCurrent = _dragStart;
    }

    private void OnSelectReleased(InputAction.CallbackContext _)
    {
        if (!_pressed) return;
        var wasDragging = _dragging;
        var start = _dragStart;
        var end = _tryReadPointer(_pointAction, out var ptr) ? float2(ptr.x, ptr.y) : _dragCurrent;
        _pressed = false;
        _dragging = false;

        if (_isActive == null || !_isActive() || _camera == null) return;
        var zone = _getZone();
        if (zone == null) return;

        var additive = _held(_modifierAction);
        var lead = _getLead();
        if (wasDragging)
        {
            _commander.SelectInRect(
                zone, _getFlagship(), _getFaction(), start, end, additive,
                ProjectToScreen, MapPresenter.PlaneY, MapPresenter.ShipOffset, MapPresenter.OrbitalOffset, lead);
        }
        else
        {
            _commander.SelectAt(
                zone, _getFlagship(), _getFaction(), end, PickRadiusPx, additive,
                ProjectToScreen, MapPresenter.PlaneY, MapPresenter.ShipOffset, MapPresenter.OrbitalOffset, lead);
        }
    }

    private void OnOrderPressed(InputAction.CallbackContext _)
    {
        if (_isActive == null || !_isActive() || _camera == null) return;
        if (IsPointerOverUi()) return;
        var zone = _getZone();
        if (zone == null || !_tryReadPointer(_pointAction, out var ptr)) return;

        var screenPt = float2(ptr.x, ptr.y);
        if (!TryScreenPointToMapPlane(screenPt, out var groundXZ)) return;

        var forceRetreat = _held(_modifierAction);
        _commander.IssueContextOrder(
            zone, _getFlagship(), _getFaction(), screenPt, PickRadiusPx, groundXZ, forceRetreat,
            ProjectToScreen, MapPresenter.PlaneY, MapPresenter.ShipOffset, RetreatFilter);
    }

    private void OnRetreatPressed(InputAction.CallbackContext _)
    {
        if (_isActive == null || !_isActive() || _camera == null) return;
        if (IsPointerOverUi()) return;
        var zone = _getZone();
        if (zone == null || !_tryReadPointer(_pointAction, out var ptr)) return;

        var screenPt = float2(ptr.x, ptr.y);
        if (!TryScreenPointToMapPlane(screenPt, out var groundXZ)) return;

        _commander.IssueRetreatOrder(zone, groundXZ, RetreatFilter);
    }

    private bool TryScreenPointToMapPlane(float2 screenPoint, out float2 groundXZ)
    {
        groundXZ = default;
        if (_camera == null) return false;
        var ray = _camera.ScreenPointToRay(new Vector3(screenPoint.x, screenPoint.y, 0f));
        return TacticalCommander.TryIntersectMapPlane(
            ray.origin.ToCultMath(), ray.direction.ToCultMath(), MapPresenter.PlaneY, out groundXZ);
    }

    private float2? ProjectToScreen(float3 worldPos)
    {
        if (_camera == null) return null;
        var screen = _camera.WorldToScreenPoint(new Vector3(worldPos.x, worldPos.y, worldPos.z));
        return screen.z > 0f ? float2(screen.x, screen.y) : (float2?) null;
    }

    private void OnGUI()
    {
        if (!_dragging || _isActive == null || !_isActive()) return;

        if (_marqueeTex == null)
        {
            _marqueeTex = new Texture2D(1, 1, TextureFormat.RGBA32, false);
            _marqueeTex.SetPixel(0, 0, Color.white);
            _marqueeTex.Apply();
        }

        var minX = Mathf.Min(_dragStart.x, _dragCurrent.x);
        var maxX = Mathf.Max(_dragStart.x, _dragCurrent.x);
        var minY = Mathf.Min(_dragStart.y, _dragCurrent.y);
        var maxY = Mathf.Max(_dragStart.y, _dragCurrent.y);
        var rect = new Rect(minX, Screen.height - maxY, maxX - minX, maxY - minY);

        var prev = GUI.color;
        GUI.color = new Color(0f, 0.9f, 1f, 0.18f);
        GUI.DrawTexture(rect, _marqueeTex);

        GUI.color = new Color(0f, 0.95f, 1f, 0.85f);
        const float border = 1.5f;
        GUI.DrawTexture(new Rect(rect.xMin, rect.yMin, rect.width, border), _marqueeTex);
        GUI.DrawTexture(new Rect(rect.xMin, rect.yMax - border, rect.width, border), _marqueeTex);
        GUI.DrawTexture(new Rect(rect.xMin, rect.yMin, border, rect.height), _marqueeTex);
        GUI.DrawTexture(new Rect(rect.xMax - border, rect.yMin, border, rect.height), _marqueeTex);
        GUI.color = prev;
    }

    private void OnDestroy()
    {
        if (_marqueeTex != null)
        {
            Destroy(_marqueeTex);
            _marqueeTex = null;
        }
    }
}
