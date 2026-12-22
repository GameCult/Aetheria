/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using TMPro;
using UniRx;
using UniRx.Triggers;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.EventSystems;
using UnityEngine.Experimental.Rendering;
using CultMath;
using UnityEngine.Serialization;
using static CultMath.math;
using int2 = CultMath.int2;

public class InventoryPanel : MonoBehaviour, IPointerClickHandler
{
    public ConfirmationDialog Dialog;
    public RectTransform DragParent;
    public GameSettings Settings;
    public ActionGameManager GameManager;
    public ContextMenu ContextMenu;
    public TextMeshProUGUI Title;
    public TextMeshProUGUI MinTempLabel;
    public TextMeshProUGUI MaxTempLabel;
    public GameObject TemperatureRange;
    public Button Dropdown;
    public Button EditName;
    public Button Current;
    public Button Thermal;
    public Button FaceToggle;
    public TextMeshProUGUI FaceLabel;
    // The grid on the panel's `Cells` object: it owns layout, pixels, point-to-cell and the hovered cell. Flip is its orientation.
    public InventoryGrid Grid;
    // Authored: whether the panel takes pointer input (the menu's panels do, the HUD and the enemy panel do not), and the grid that
    // draws the item being dragged.
    public bool Interactive;
    public InventoryGrid DragGhost;
    public float ThermalToggleRegionSize = .2f;
    public RawImage TemperatureDisplay;
    public Texture2D TemperatureColor;
    public ExponentialLerp TemperatureColorCurve;
    public ExponentialLerp TemperatureAlphaCurve;
    public bool FitToContent;
    public float CellHitPulseTime;
    public Color ToggleEnabledColor;
    public Color ToggleDisabledColor;
    public Color CellBackgroundColor = new Color(0, 0, 0, .75f);
    // The cargo bay's own background, which the cell prototype's colour gave it (the menu's cargo cells were never set to
    // CellBackgroundColor): authored from that colour by the migration.
    public Color CargoBackgroundColor = new Color(0, 0, 0, .85f);
    public float MinTempRange = 1;
    public float DoubleClickTime = .5f;
    public float HitDamageThreshold = 1;
    
    // Subject<InventoryEventData> _onBeginDrag;
    // Subject<InventoryEventData> _onDrag;
    // Subject<InventoryEventData> _onEndDrag;
    Subject<(InventoryEventData data, int clickCount)> _onClick;
    // Subject<InventoryEventData> _onPointerEnter;
    // Subject<InventoryEventData> _onPointerExit;

    private Entity _displayedEntity;
    private EquippedCargoBay _displayedCargo;
    private UnfoldedSchematicLayout _layout;
    private Texture2D _temperatureTexture;

    public ItemInstance FakeItem;
    public Shape FakeOccupancy;
    public Shape IgnoreOccupancy;
    private int _fakePartIndex = -1;
    private int _ignorePartIndex = -1;

    public bool Flip => Grid.Orientation == GridOrientation.UpperRight;

    // The present cells of the shown shape, and the pulse's per-cell background override: RefreshCells reads both.
    private int2[] _cells = Array.Empty<int2>();
    private readonly Dictionary<int2, Color> _pulse = new Dictionary<int2, Color>();
    
    private List<IDisposable> _subscriptions = new List<IDisposable>();
    private Dictionary<int2, int> _cellAnimationSequence = new Dictionary<int2, int>();
    private int _hitSequence = 0;
    private bool _thermal = false;
    private PartFace _face = PartFace.Outer;
    private int _clickCount;
    private int2? _clickCell;
    private float _clickTime;

    private bool _hud;

    public PartFace DisplayedFace => _face;

    public void SetFace(PartFace face)
    {
        if (_layout == null || !_layout.HasTwoSidedParts)
            face = PartFace.Outer;
        if (_face == face) return;
        _face = face;
        SfxHooks.EmitUi(_face == PartFace.Outer ? SfxCue.InventoryFaceToggleFront : SfxCue.InventoryFaceToggleBack);
        UpdateFaceVisuals();
        if (_displayedEntity != null)
            RefreshCells();
    }

    public void ToggleFace() => SetFace(_face == PartFace.Outer ? PartFace.Inner : PartFace.Outer);

    private void UpdateFaceVisuals()
    {
        var showFace = _displayedEntity != null && _layout != null && _layout.HasTwoSidedParts;
        var faceText = _face == PartFace.Outer ? "Front" : "Back";
        if (FaceToggle)
        {
            FaceToggle.gameObject.SetActive(showFace);
            if (showFace && FaceToggle.targetGraphic)
                FaceToggle.targetGraphic.color = _face == PartFace.Inner ? ToggleEnabledColor : ToggleDisabledColor;
        }
        if (FaceLabel)
        {
            FaceLabel.gameObject.SetActive(showFace);
            if (showFace) FaceLabel.text = faceText;
        }
        if (Title && _displayedEntity != null)
            Title.text = showFace ? $"{_displayedEntity.Name} [{faceText}]" : _displayedEntity.Name;
    }
    
    private int2[] _offsets = {
        int2(0, 1),
        int2(1, 0),
        int2(0, -1),
        int2(-1, 0),
        int2(1, 1),
        int2(1, -1),
        int2(-1, -1),
        int2(-1, 1)
    };

    public InventoryPanelTarget Target => 
        _displayedEntity != null ? InventoryPanelTarget.Equipment :
        _displayedCargo != null ? InventoryPanelTarget.Cargo : InventoryPanelTarget.None;

    private void Start()
    {
        if (Thermal)
        {
            UiSfxBinder.AttachControl(Thermal, clickCue: null, hoverCue: SfxCue.UiHover, bindButtonClick: false);
            Thermal.onClick.AddListener(() =>
            {
                SfxHooks.EmitUi(SfxCue.InventoryThermalToggle);
                Display(_displayedEntity, false, !_thermal);
            });
        }

        if (FaceToggle)
        {
            UiSfxBinder.AttachControl(FaceToggle, clickCue: null, hoverCue: SfxCue.UiHover, bindButtonClick: false);
            FaceToggle.onClick.AddListener(ToggleFace);
        }

        UiSfxBinder.BindTree(this);

        if (Current)
        {
            Current.onClick.AddListener(() =>
            {
                if (_displayedEntity != GameManager.CurrentEntity)
                {
                    if(_displayedEntity is Ship ship)
                    {
                        GameManager.CurrentEntity = ship;
                        GameManager.DockingBay.DockedShip = ship;
                        Current.targetGraphic.color = ToggleEnabledColor;
                    }
                    else
                    {
                        Dialog.Clear();
                        Dialog.Title.text = "Can't select entity, you can only pilot a ship!";
                        Dialog.Show();
                        Dialog.MoveToCursor();
                    }
                }
            });
        }

        if (EditName)
        {
            EditName.onClick.AddListener(() =>
            {
                Dialog.Clear();
                var entityName = _displayedEntity.Name;
                Dialog.AddField("Name", () => entityName, s => entityName = s);
                Dialog.Show(() =>
                {
                    _displayedEntity.Name = entityName;
                    UpdateFaceVisuals();
                    SfxHooks.EmitUi(SfxCue.InventoryRename);
                });
                Dialog.MoveToCursor();
            });
        }
        
        if(Dropdown)
        {
            Dropdown.onClick.AddListener(() =>
            {
                ContextMenu.Clear();
                foreach (var entity in GameManager.AvailableEntities())
                {
                    if (entity.CargoBays.Any())
                    {
                        var options = entity.CargoBays
                            .Where(bay => bay != _displayedCargo)
                            .Select<EquippedCargoBay, (string text, Action action, bool enabled)>((bay, index) =>
                                ($"Bay {index+1}", () => Display(bay), true));
                        if(entity != _displayedEntity) options = options.Prepend(("Equipment", () => Display(entity), true));
                        ContextMenu.AddDropdown(entity.Name, options);
                    }
                    else if(entity != _displayedEntity) ContextMenu.AddOption(entity.Name, () => Display(entity));
                }

                if (_displayedEntity != null && _layout != null && _layout.HasTwoSidedParts)
                    ContextMenu.AddOption(_face == PartFace.Outer ? "Show Back Face" : "Show Front Face", ToggleFace);

                if(GameManager.DockingBay!=null && _displayedCargo!=GameManager.DockingBay)
                    ContextMenu.AddOption(GameManager.DockingBay.Name, () => Display(GameManager.DockingBay));

                ContextMenu.Show();
            });
        }
    }

    private void Update()
    {
        if (_displayedEntity != null && TemperatureDisplay)
        {
            var tempRange = _displayedEntity.MaxTemp - _displayedEntity.MinTemp;
            var opacity = smoothstep(0, MinTempRange, tempRange);
            if(MinTempLabel)
            {
                MinTempLabel.text = ActionGameManager.PlayerSettings.FormatTemperature(_displayedEntity.MinTemp);
                MaxTempLabel.text = ActionGameManager.PlayerSettings.FormatTemperature(_displayedEntity.MaxTemp);
            }
            var denom = _displayedEntity.MaxTemp - _displayedEntity.MinTemp;
            for(var x = 0; x < _temperatureTexture.width; x++)
            {
                for (var y = 0; y < _temperatureTexture.height; y++)
                {
                    var atlas = int2(x - 1, y - 1);
                    if (_layout != null && _layout.TryFromUnfolded(atlas, out var pIdx, out var local) &&
                        pIdx >= 0 && pIdx < _displayedEntity.Parts.Length)
                    {
                        var part = _displayedEntity.Parts[pIdx];
                        var temp = denom > 1e-5f ? (part.Temperature[local.x, local.y] - _displayedEntity.MinTemp) / denom : 0f;
                        var color = TemperatureColor.GetPixelBilinear(TemperatureColorCurve.Evaluate(temp), 0);
                        color.a = TemperatureAlphaCurve.Evaluate(temp) * opacity;
                        _temperatureTexture.SetPixel(x, y, color);
                    }
                    else
                        _temperatureTexture.SetPixel(x, y, new Color(0, 0, 0, 0));
                }
            }
            _temperatureTexture.Apply();
            TemperatureDisplay.rectTransform.position = Grid.rectTransform.TransformPoint(Grid.CellRect(int2(-1, -1)).min);
        }
    }

    private void OnDisable()
    {
        Clear();
    }
    

    public void Clear()
    {
        _displayedCargo = null;
        _displayedEntity = null;
        _layout = null;
        _face = PartFace.Outer;
        FakeItem = null;
        FakeOccupancy = null;
        IgnoreOccupancy = null;
        _fakePartIndex = -1;
        _ignorePartIndex = -1;
        
        Grid.Clear();
        _cells = Array.Empty<int2>();
        _pulse.Clear();

        foreach(var s in _subscriptions)
            s.Dispose();
        
        _subscriptions.Clear();
        
        if (Current) Current.gameObject.SetActive(false);
        if (Thermal) Thermal.gameObject.SetActive(false);
        if (FaceToggle) FaceToggle.gameObject.SetActive(false);
        if (FaceLabel) FaceLabel.gameObject.SetActive(false);
        if (TemperatureRange) TemperatureRange.SetActive(false);
        if(TemperatureDisplay) TemperatureDisplay.gameObject.SetActive(false);
        if (EditName) EditName.gameObject.SetActive(false);

        if(Title)
            Title.text = "None";
    }

    // The cell a pointer press began on: a press that began on the grid began on a present cell (the grid passes empty ones through).
    private bool PressedCell(PointerEventData data, out int2 cell) =>
        Grid.CellAt(data.pressPosition, data.pressEventCamera, out cell, out _);

    // A click counts only when the release is on the cell the press began on.
    private bool ClickedCell(PointerEventData data, out int2 cell)
    {
        cell = default;
        return Grid.CellAt(data.pressPosition, data.pressEventCamera, out var pressed, out _) &&
               Grid.CellAt(data.position, data.pressEventCamera, out cell, out _) && cell.Equals(pressed);
    }

    private void CountClick(int2 v)
    {
        if (!_clickCell.HasValue || !_clickCell.Value.Equals(v) || Time.time - _clickTime > DoubleClickTime)
            _clickCount = 0;
        _clickCell = v;
        _clickTime = Time.time;
        _clickCount++;
    }

    // The drag ghost: a copy of what the item's cells draw (before the source cells are ignored), on the union of their rects, parented
    // under DragParent. Half alpha is its vertex colour.
    private void BeginGhost(Shape occupancy, PointerEventData data, int2 atlasOffset = default)
    {
        var cells = occupancy.Coordinates.ToArray();
        var min = int2(cells.Min(c => c.x), cells.Min(c => c.y));
        var max = int2(cells.Max(c => c.x), cells.Max(c => c.y));
        DragGhost.Resize(max.x - min.x + 1, max.y - min.y + 1, Grid.CellSize, new RectOffset(), Grid.Orientation);
        var bounds = Grid.CellRect(cells[0] + atlasOffset);
        foreach (var v in cells)
        {
            var atlas = v + atlasOffset;
            DragGhost.SetCell(v - min, Grid.RecordAt(atlas));
            var r = Grid.CellRect(atlas);
            bounds = Rect.MinMaxRect(Mathf.Min(bounds.xMin, r.xMin), Mathf.Min(bounds.yMin, r.yMin), Mathf.Max(bounds.xMax, r.xMax), Mathf.Max(bounds.yMax, r.yMax));
        }
        var ghost = DragGhost.rectTransform;
        ghost.SetParent(Grid.rectTransform, false);
        ghost.anchorMin = ghost.anchorMax = Vector2.zero;
        ghost.pivot = Vector2.zero;
        ghost.localRotation = Quaternion.identity;
        ghost.localScale = Vector3.one;
        ghost.sizeDelta = bounds.size;
        ghost.anchoredPosition = bounds.min - Grid.rectTransform.rect.min;
        ghost.SetParent(DragParent, true);
        DragGhost.gameObject.SetActive(true);
        _dragOffset = (Vector2) ghost.position - data.position;
    }

    private void MoveGhost(PointerEventData data)
    {
        if (!DragGhost.gameObject.activeSelf) return;
        var ghost = DragGhost.rectTransform;
        ghost.position = new Vector3(data.position.x + _dragOffset.x, data.position.y + _dragOffset.y, ghost.position.z);
    }

    private void EndGhost() => DragGhost.gameObject.SetActive(false);

    public void Display(Entity entity, bool hud = false, bool thermal = false)
    {
        var preservedFace = entity == _displayedEntity ? _face : PartFace.Outer;
        Clear();

        _subscriptions.Add(entity.Equipment.ObserveAdd().Subscribe(_ => RefreshCells()));
        _subscriptions.Add(entity.Equipment.ObserveRemove().Subscribe(_ => RefreshCells()));

        _thermal = thermal;
        _hud = hud;

        _displayedEntity = entity;
        _displayedCargo = null;

        if (TemperatureRange)
            TemperatureRange.SetActive(true);

        if (EditName)
        {
            EditName.gameObject.SetActive(true);
        }

        var hullData = GameManager.ItemManager.GetData(entity.Hull) as HullData;
        _layout = UnfoldedSchematicLayout.Build(hullData);
        _face = _layout.HasTwoSidedParts ? preservedFace : PartFace.Outer;
        UpdateFaceVisuals();

        var cellSize = Grid.CellSize;
        if (FitToContent)
        {
            var rect = Grid.rectTransform.rect;
            cellSize = (int) min(rect.width / (_layout.Width + 1), rect.height / (_layout.Height + 1));
        }
        Grid.Resize(_layout.Width, _layout.Height, cellSize, Grid.Padding, Grid.Orientation);
        Grid.Thermal = thermal;
        var allCells = new List<int2>();
        for (var p = 0; p < entity.Parts.Length; p++)
        {
            var part = entity.Parts[p];
            if (part.Shape == null) continue;
            foreach (var c in part.Shape.Coordinates)
                allCells.Add(_layout.ToUnfolded(p, c));
        }
        _cells = allCells.ToArray();

        if(TemperatureDisplay)
        {
            _temperatureTexture = new Texture2D(
                _layout.Width + 2,
                _layout.Height + 2,
                TextureFormat.RGBA32,
                false,
                false);
            TemperatureDisplay.gameObject.SetActive(true);
            TemperatureDisplay.texture = _temperatureTexture;
            var tempRect = TemperatureDisplay.rectTransform;
            tempRect.sizeDelta = Grid.CellSize * new Vector2(_layout.Width + 2, _layout.Height + 2);
        }

        if (Current)
        {
            Current.gameObject.SetActive(true);
            Current.targetGraphic.color = entity == GameManager.CurrentEntity ? ToggleEnabledColor : ToggleDisabledColor;
        }
        if (Thermal)
        {
            Thermal.gameObject.SetActive(true);
            Thermal.targetGraphic.color = thermal ? ToggleEnabledColor : ToggleDisabledColor;
        }

        if (Interactive)
        {
            if (!thermal)
            {
                _subscriptions.Add(Grid.OnPointerClickAsObservable()
                    .Subscribe(data =>
                    {
                        if (!ClickedCell(data, out var v)) return;
                        if (!_layout.TryFromUnfolded(v, out var partIndex, out var local)) return;
                        CountClick(v);
                        _onClick?.OnNext((new InventoryEntityEventData(data, local, entity, partIndex), _clickCount));
                    }));
                _subscriptions.Add(Grid.OnBeginDragAsObservable()
                    .Subscribe(data =>
                    {
                        if (!PressedCell(data, out var v)) return;
                        if (!_layout.TryFromUnfolded(v, out var partIndex, out var local)) return;
                        var part = entity.Parts[partIndex];
                        var item = part.GearOccupancy[local.x, local.y];
                        if (item != null)
                        {
                            var originalOccupancy = part.Shape.Inset(item.Data.Shape, item.Position, item.EquippableItem.Rotation);
                            BeginGhost(originalOccupancy, data, _layout.Placements[partIndex].Offset);
                            IgnoreOccupancy = originalOccupancy;
                            _ignorePartIndex = partIndex;
                            RefreshCells();
                            _originalRotation = item.EquippableItem.Rotation;
                            GameManager.BeginDrag(new EquippedItemDragObject(item, entity, item.Position - local));
                            SfxHooks.EmitUi(SfxCue.InventoryPickup);
                        }
                    }));
                _subscriptions.Add(Grid.OnDragAsObservable().Subscribe(MoveGhost));
                _subscriptions.Add(Grid.OnEndDragAsObservable()
                    .Subscribe(data =>
                    {
                        if (!PressedCell(data, out var v)) return;
                        IgnoreOccupancy = null;
                        _ignorePartIndex = -1;
                        if (!GameManager.EndDrag() && _layout.TryFromUnfolded(v, out var partIndex, out var local))
                        {
                            var dragged = entity.Parts[partIndex].GearOccupancy[local.x, local.y];
                            if (dragged != null) dragged.EquippableItem.Rotation = _originalRotation;
                        }
                        EndGhost();
                        RefreshCells();
                    }));
                void Hover(int2? was, int2? now)
                {
                    if (was.HasValue)
                    {
                        if (GameManager.DragObject is ItemDragObject)
                        {
                            FakeItem = null;
                            FakeOccupancy = null;
                            _fakePartIndex = -1;
                            RefreshCells();
                            GameManager.UnregisterDragTarget();
                        }
                    }
                    if (!now.HasValue) return;
                    var v = now.Value;
                    if (!_layout.TryFromUnfolded(v, out var partIndex, out var local)) return;
                    if (!(GameManager.DragObject is ItemDragObject itemDragObject)) return;
                    var item = itemDragObject.Item;
                    var itemData = GameManager.ItemManager.GetData(item);
                    if (!(item is EquippableItem equippableItem)) return;
                    var placementPosition = local + itemDragObject.OriginCellOffset;
                    if (entity.ItemFits(equippableItem, partIndex, placementPosition, out var seated))
                    {
                        FakeItem = item;
                        FakeOccupancy = entity.Parts[partIndex].Shape.Inset(itemData.Shape, placementPosition, seated);
                        _fakePartIndex = partIndex;
                        RefreshCells();
                        GameManager.RegisterDragTarget(drag =>
                        {
                            if (GameManager.DragObject is EquippedItemDragObject equippedItemDragObject)
                            {
                                if(equippedItemDragObject.OriginEntity.TryUnequip(equippedItemDragObject.EquippedItem) == null)
                                {
                                    SfxHooks.EmitUi(SfxCue.InventoryInvalidDrop);
                                    Dialog.Clear();
                                    Dialog.Title.text = "Unable to move item!";
                                    Dialog.AddProperty("Verify that cargo bays are empty before un-equipping them.");
                                    Dialog.Show();
                                    Dialog.MoveToCursor();
                                    FakeOccupancy = null;
                                    _fakePartIndex = -1;
                                    RefreshCells();
                                    return false;
                                }
                            }
                            else if (GameManager.DragObject is ItemInstanceDragObject itemInstanceDragObject)
                                itemInstanceDragObject.OriginInventory.Remove(itemInstanceDragObject.Item);

                            FakeOccupancy = null;
                            _fakePartIndex = -1;
                            var success = entity.TryEquip(equippableItem, partIndex, placementPosition);
                            RefreshCells();
                            SfxHooks.EmitUi(success ? SfxCue.InventoryEquip : SfxCue.InventoryInvalidDrop);
                            return success;
                        });
                    }
                }
                Grid.HoveredCellChanged += Hover;
                _subscriptions.Add(Disposable.Create(() => Grid.HoveredCellChanged -= Hover));
            }
            else
            {
                _subscriptions.Add(Grid.OnPointerClickAsObservable().Subscribe(data =>
                {
                    if (!Grid.CellAt(data.position, data.pressEventCamera, out var v, out var point)) return;
                    if (!_layout.TryFromUnfolded(v, out var partIndex, out var local)) return;
                    var part = entity.Parts[partIndex];
                    if (part.Shape[int2(local.x - 1, local.y)] && point.x < ThermalToggleRegionSize)
                    {
                        part.HullConductivity[local.x - 1, local.y].x = !part.HullConductivity[local.x - 1, local.y].x;
                        RefreshCells(new[] { v, _layout.ToUnfolded(partIndex, int2(local.x - 1, local.y)) });
                    }
                    if (part.Shape[int2(local.x + 1, local.y)] && point.x > 1 - ThermalToggleRegionSize)
                    {
                        part.HullConductivity[local.x, local.y].x = !part.HullConductivity[local.x, local.y].x;
                        RefreshCells(new[] { v, _layout.ToUnfolded(partIndex, int2(local.x + 1, local.y)) });
                    }
                    if (part.Shape[int2(local.x, local.y - 1)] && point.y < ThermalToggleRegionSize)
                    {
                        part.HullConductivity[local.x, local.y - 1].y = !part.HullConductivity[local.x, local.y - 1].y;
                        RefreshCells(new[] { v, _layout.ToUnfolded(partIndex, int2(local.x, local.y - 1)) });
                    }
                    if (part.Shape[int2(local.x, local.y + 1)] && point.y > 1 - ThermalToggleRegionSize)
                    {
                        part.HullConductivity[local.x, local.y].y = !part.HullConductivity[local.x, local.y].y;
                        RefreshCells(new[] { v, _layout.ToUnfolded(partIndex, int2(local.x, local.y + 1)) });
                    }
                }));
            }
        }
        RefreshCells();

        _subscriptions.Add(entity.PartArmorFaceDamage.Subscribe(hit =>
        {
            if (_layout == null || hit.partIndex < 0 || hit.partIndex >= _layout.Placements.Length) return;
            var hitPart = hit.partIndex < entity.Parts.Length ? entity.Parts[hit.partIndex] : null;
            if (hitPart != null && hitPart.IsTwoSided && hit.face != _face) return;
            var hitCells = new[] { _layout.ToUnfolded(hit.partIndex, hit.pos) };
            if (gameObject.activeInHierarchy)
                StartCoroutine(Pulse(hitCells, HitType.Armor, _hitSequence++));
            RefreshCells(hitCells);
        }));

        _subscriptions.Add(entity.ItemDamage.Where(hit=>hit.damage > HitDamageThreshold).Subscribe(hit =>
        {
            if (_layout == null || hit.item.PartIndex < 0 || hit.item.PartIndex >= _layout.Placements.Length) return;
            var hitCells = hit.item.InsetShape.Coordinates
                .Select(c => _layout.ToUnfolded(hit.item.PartIndex, c))
                .ToArray();
            if(gameObject.activeInHierarchy)
                StartCoroutine(Pulse(hitCells, HitType.Armor, _hitSequence++));
            RefreshCells(hitCells);
        }));
    }

    private IEnumerator Pulse(int2[] cells, HitType hitType, int sequence)
    {
        foreach (var cell in cells)
        {
            if(_cellAnimationSequence.ContainsKey(cell))
                _cellAnimationSequence[cell] = max(_cellAnimationSequence[cell], sequence);
            else
                _cellAnimationSequence[cell] = sequence;
        }
        var hitColor = hitType switch
        {
            HitType.Armor => Settings.ArmorHitColor,
            HitType.Hardpoint => Settings.HardpointHitColor,
            HitType.Gear => Settings.GearHitColor,
            _ => Color.white
        };
        // The cells this sequence still owns: a later hit on a cell takes it over. The pulse is a background override RefreshCells reads.
        int2[] Owned() => cells.Where(cell => _cellAnimationSequence[cell] == sequence).ToArray();
        float startTime = Time.time;
        while (Time.time - startTime < CellHitPulseTime)
        {
            var lerp = (Time.time - startTime) / CellHitPulseTime;
            var owned = Owned();
            foreach (var cell in owned)
                _pulse[cell] = Color.Lerp(hitColor, CellBackgroundColor, lerp);
            RefreshCells(owned);
            yield return null;
        }
        var still = Owned();
        foreach (var cell in still)
            _pulse.Remove(cell);
        RefreshCells(still);
    }

    public void Display(EquippedCargoBay cargo)
    {
        Clear();

        _subscriptions.Add(cargo.Cargo.ObserveAdd().Subscribe(_ => RefreshCells()));
        _subscriptions.Add(cargo.Cargo.ObserveRemove().Subscribe(_ => RefreshCells()));

        _displayedCargo = cargo;
        _displayedEntity = null;

        if(Title)
            Title.text = cargo.Name;

        // FakeOccupancy = new Shape(cargo.Data.InteriorShape.Width, cargo.Data.InteriorShape.Height);
        // IgnoreOccupancy = new Shape(cargo.Data.InteriorShape.Width, cargo.Data.InteriorShape.Height);
        var interior = cargo.Data.InteriorShape;
        Grid.Thermal = false;
        Grid.Resize(interior.Width, interior.Height, Grid.CellSize, Grid.Padding, Grid.Orientation);
        _cells = interior.AllCoordinates.Where(v => interior[v]).ToArray();
        if (Interactive)
        {
            _subscriptions.Add(Grid.OnPointerClickAsObservable()
                .Subscribe(data =>
                {
                    if (!ClickedCell(data, out var v)) return;
                    CountClick(v);
                    _onClick?.OnNext((new InventoryCargoEventData(data, v, cargo), _clickCount));
                }));
            _subscriptions.Add(Grid.OnBeginDragAsObservable()
                .Subscribe(data =>
                {
                    if (!PressedCell(data, out var v)) return;
                    //Debug.Log("Inventory Drag Start");
                    var item = cargo.Occupancy[v.x, v.y];
                    if (item != null)
                    {
                        var itemPosition = cargo.Cargo[item];
                        var itemData = GameManager.ItemManager.GetData(item);
                        var originalOccupancy = cargo.Data.InteriorShape.Inset(itemData.Shape, itemPosition, item.Rotation);
                        BeginGhost(originalOccupancy, data);
                        IgnoreOccupancy = originalOccupancy;
                        RefreshCells();
                        _originalRotation = item.Rotation;
                        GameManager.BeginDrag(new ItemInstanceDragObject(item, cargo, cargo.Cargo[item] - v));
                        SfxHooks.EmitUi(SfxCue.InventoryPickup);
                    }
                }));
            _subscriptions.Add(Grid.OnDragAsObservable().Subscribe(MoveGhost));
            _subscriptions.Add(Grid.OnEndDragAsObservable()
                .Subscribe(data =>
                {
                    //Debug.Log("Inventory Drag End");
                    IgnoreOccupancy = null;
                    GameManager.EndDrag();
                    EndGhost();
                    RefreshCells();
                }));
            void Hover(int2? was, int2? now)
            {
                if (was.HasValue)
                {
                    if (GameManager.DragObject is ItemDragObject)
                    {
                        FakeItem = null;
                        FakeOccupancy = null;
                        RefreshCells();
                        GameManager.UnregisterDragTarget();
                    }
                }
                if (!now.HasValue) return;
                var v = now.Value;
                //Debug.Log("Inventory Pointer Enter");
                if (!(GameManager.DragObject is ItemDragObject itemDragObject)) return;
                var item = itemDragObject.Item;
                var itemData = GameManager.ItemManager.GetData(item);
                var placementPosition = v + itemDragObject.OriginCellOffset;
                if (cargo.ItemFits(item, placementPosition))
                {
                    FakeItem = item;
                    FakeOccupancy = cargo.Data.InteriorShape.Inset(itemData.Shape, placementPosition, item.Rotation);
                    RefreshCells();
                    GameManager.RegisterDragTarget(drag =>
                    {
                        //Debug.Log("Inventory Drag Callback");
                        var unequipped = false;
                        if (GameManager.DragObject is EquippedItemDragObject equippedItemDragObject)
                        {
                            if(equippedItemDragObject.OriginEntity.TryUnequip(equippedItemDragObject.EquippedItem) == null)
                            {
                                SfxHooks.EmitUi(SfxCue.InventoryInvalidDrop);
                                Dialog.Clear();
                                Dialog.Title.text = "Unable to move item!";
                                Dialog.AddProperty("Verify that cargo bays are empty before un-equipping them.");
                                Dialog.Show();
                                Dialog.MoveToCursor();
                                FakeOccupancy = null;
                                RefreshCells();
                                return false;
                            }
                            unequipped = true;
                        }
                        else if (GameManager.DragObject is ItemInstanceDragObject itemInstanceDragObject)
                            itemInstanceDragObject.OriginInventory.Remove(itemInstanceDragObject.Item);
                        cargo.TryStore(item, placementPosition);
                        FakeOccupancy = null;
                        SfxHooks.EmitUi(unequipped ? SfxCue.InventoryUnequip : SfxCue.InventoryDrop);
                        return true;
                    });
                }
            }
            Grid.HoveredCellChanged += Hover;
            _subscriptions.Add(Disposable.Create(() => Grid.HoveredCellChanged -= Hover));
        }
        RefreshCells();
    }

    private ItemInstance EffectiveEntityItem(HullPartState part, int2 local)
    {
        if (_fakePartIndex == part.Index && (FakeOccupancy?[local] ?? false)) return FakeItem;
        if (_ignorePartIndex == part.Index && (IgnoreOccupancy?[local] ?? false)) return null;
        return part.GearOccupancy[local.x, local.y]?.EquippableItem;
    }

    public void RefreshCells() => RefreshCells(_cells);

    // The one place a cell's record is composed: the match rules, GetColor (with the selection highlight, which the next refresh clears),
    // the pulse's background override. The grid draws it.
    public void RefreshCells(IEnumerable<int2> cells, bool highlight = false)
    {
        if (_displayedEntity != null && _layout != null)
        {
            foreach (var v in cells)
            {
                if (!_layout.TryFromUnfolded(v, out var partIndex, out var local)) continue;
                if (partIndex < 0 || partIndex >= _displayedEntity.Parts.Length) continue;
                var part = _displayedEntity.Parts[partIndex];
                if (!part.Shape[local]) continue;

                var spriteIndex = 0;
                var interior = part.InteriorCells[local];
                var item = EffectiveEntityItem(part, local);
                var hardpoint = part.Hardpoints[local.x, local.y];

                bool HardpointMatch(int2 offset)
                {
                    var l2 = local + offset * (Flip ? -1 : 1);
                    return !(
                        part.Shape[l2] &&
                        part.Hardpoints[l2.x, l2.y] == hardpoint &&
                        EffectiveEntityItem(part, l2) == item
                    );
                }

                bool NoHardpointMatch(int2 offset)
                {
                    var l2 = local + offset * (Flip ? -1 : 1);
                    return !(
                        part.Shape[l2] && (
                            !interior && !part.InteriorCells[l2] && part.Hardpoints[l2.x, l2.y] == null ||
                            interior && item != null &&
                            EffectiveEntityItem(part, l2) == item
                        )
                    );
                }

                if (hardpoint != null)
                {
                    for(int i = 0; i < 8; i++)
                        if (HardpointMatch(_offsets[i]))
                            spriteIndex += 1 << i;
                }
                else
                {
                    for(int i = 0; i < 8; i++)
                        if (NoHardpointMatch(_offsets[i]))
                            spriteIndex += 1 << i;
                }

                var bgSpriteIndex = spriteIndex;

                if (item != null)
                    spriteIndex += 1 << 8;

                if (_thermal)
                {
                    bool ThermalMatch(int2 offset)
                    {
                        if (!part.Shape[local + offset]) return false;
                        var i = (offset.x, offset.y);
                        return i switch
                        {
                            (1, 0) => part.HullConductivity[local.x, local.y].x,
                            (-1, 0) => part.HullConductivity[local.x - 1, local.y].x,
                            (0, 1) => part.HullConductivity[local.x, local.y].y,
                            (0, -1) => part.HullConductivity[local.x, local.y - 1].y,
                            _ => false
                        };
                    }
                    spriteIndex = 0;
                    for(int i = 0; i < 4; i++)
                        if (ThermalMatch(_offsets[i]))
                            spriteIndex += 1 << i;
                }
            
                Grid.SetCell(v, new CellRecord
                {
                    Mask = (byte) bgSpriteIndex, Present = true, Item = !_thermal && item != null,
                    Conductivity = (byte) (_thermal ? spriteIndex : 0), Icon = GetColor(v, highlight),
                    Background = _pulse.TryGetValue(v, out var pulse) ? pulse : CellBackgroundColor
                });
            }
        }
        else if(_displayedCargo != null)
        {
            var interior = _displayedCargo.Data.InteriorShape;
            foreach (var v in cells)
            {
                if (!interior[v]) continue;

                var spriteIndex = 0;
                var item = FakeOccupancy?[v]??false ? FakeItem : IgnoreOccupancy?[v]??false ? null : _displayedCargo.Occupancy[v.x, v.y];

                bool ItemMatch(int2 offset)
                {
                    var v2 = v + offset;
                    return !_displayedCargo.Data.InteriorShape[v2] || item == null ||
                           (FakeOccupancy?[v2]??false ? FakeItem : IgnoreOccupancy?[v2]??false ? null : _displayedCargo.Occupancy[v2.x, v2.y]) != item;
                }

                for(int i = 0; i < 8; i++)
                    if (ItemMatch(_offsets[i]))
                        spriteIndex += 1 << i;
                
                var bgSpriteIndex = spriteIndex;

                if (item != null)
                    spriteIndex += 1 << 8;
            
                Grid.SetCell(v, new CellRecord
                {
                    Mask = (byte) bgSpriteIndex, Present = true, Item = item != null, Icon = GetColor(v, highlight),
                    Background = CargoBackgroundColor
                });
            }
        }
    }

    // Refreshes the cells the item really occupies with the highlight colour; the next refresh of them clears it.
    public void SetHighlight(ItemInstance item, bool on)
    {
        if (item == null) return;
        ItemInstance Occupant(int2 v)
        {
            if (_displayedEntity != null)
            {
                if (_layout != null && _layout.TryFromUnfolded(v, out var partIndex, out var local) &&
                    partIndex >= 0 && partIndex < _displayedEntity.Parts.Length)
                    return _displayedEntity.Parts[partIndex].GearOccupancy[local.x, local.y]?.EquippableItem;
                return null;
            }
            return _displayedCargo?.Occupancy[v.x, v.y];
        }
        RefreshCells(_cells.Where(v => Occupant(v) == item).ToArray(), on);
    }

    public Color GetColor(int2 position, bool highlight = false)
    {
        if (_displayedEntity != null)
        {
            if (_layout == null || !_layout.TryFromUnfolded(position, out var partIndex, out var local) ||
                partIndex < 0 || partIndex >= _displayedEntity.Parts.Length)
                return Color.clear;
            var part = _displayedEntity.Parts[partIndex];
            var interior = part.InteriorCells[local];
            var hardpoint = part.Hardpoints[local.x, local.y];
            var item = EffectiveEntityItem(part, local) as EquippableItem;

            if (_hud)
            {
                var armorLayer = part.ArmorFor(_face);
                var maxArmorLayer = part.MaxArmorFor(_face);
                if (armorLayer[local.x, local.y] > .01f)
                    return Settings.ArmorGradient.Evaluate(armorLayer[local.x, local.y] / maxArmorLayer[local.x, local.y]);

                if (item != null) return Settings.DurabilityGradient.Evaluate(item.Durability / _displayedEntity.ItemManager.GetData(item).Durability);
                return float3(.25f).ToColor();
            }

            if (hardpoint == null)
            {
                if(!interior)
                    return Color.white;
                
                if (item == null)
                {
                    return float3(.25f).ToColor();
                }
                
                if(highlight)
                    return Color.white;
                
                return float3(.5f).ToColor();
            }

            var tint = hardpoint.TintColor;
            
            if (part.IsTwoSided && hardpoint.Face != _face)
                tint *= .35f;
            else if (!highlight || item == null)
                tint *= .7071f;

            return tint.ToColor();
        }
        else
        {
            var item = FakeOccupancy?[position] ?? false ? FakeItem : IgnoreOccupancy?[position] ?? false ? null : _displayedCargo.Occupancy[position.x, position.y];
        
            if (item == null)
                return Color.white * .25f;

            var c = float3(1);
            if (GameManager.ItemManager.GetData(item) is EquippableItemData equippable)
                c = HardpointData.GetColor(equippable.HardpointType);
            
            if(!highlight)
                c *= .7071f;

            return c.ToColor();
        }
    }

    public bool CanDropItem(ItemInstance item)
    {
        if (_displayedEntity != null && item is EquippableItem equippableItem)
        {
            for (var p = 0; p < _displayedEntity.Parts.Length; p++)
                if (_displayedEntity.TryFindSpace(equippableItem, p, out _)) return true;
            return false;
        }

        if (_displayedCargo != null)
        {
            return _displayedCargo.TryFindSpace(item);
        }

        return false;
    }

    public bool DropItem(ItemInstance item)
    {
        if (_displayedEntity != null && item is EquippableItem equippableItem)
        {
            return _displayedEntity.TryEquip(equippableItem);
        }

        if(_displayedCargo != null)
        {
            return _displayedCargo.TryStore(item);
        }

        return false;
    }

    public Subject<PointerEventData> OnBackgroundClick = new Subject<PointerEventData>();
    private Vector2 _dragOffset;
    private ItemRotation _originalRotation;

    public Subject<(InventoryEventData data, int clickCount)> OnClickAsObservable() => _onClick ?? (_onClick = new Subject<(InventoryEventData data, int clickCount)>());
    // public UniRx.IObservable<InventoryEventData> OnBeginDragAsObservable() => _onBeginDrag ?? (_onBeginDrag = new Subject<InventoryEventData>());
    // public UniRx.IObservable<InventoryEventData> OnDragAsObservable() => _onDrag ?? (_onDrag = new Subject<InventoryEventData>());
    // public UniRx.IObservable<InventoryEventData> OnEndDragAsObservable() => _onEndDrag ?? (_onEndDrag = new Subject<InventoryEventData>());
    // public UniRx.IObservable<InventoryEventData> OnPointerEnterAsObservable() => _onPointerEnter ?? (_onPointerEnter = new Subject<InventoryEventData>());
    // public UniRx.IObservable<InventoryEventData> OnPointerExitAsObservable() => _onPointerExit ?? (_onPointerExit = new Subject<InventoryEventData>());
    
    public void OnPointerClick(PointerEventData eventData)
    {
        OnBackgroundClick.OnNext(eventData);
    }
}

public abstract class InventoryEventData
{
    protected InventoryEventData(PointerEventData pointerEventData, int2 position)
    {
        PointerEventData = pointerEventData;
        Position = position;
    }

    public PointerEventData PointerEventData { get; }
    public int2 Position { get; }
}

public class InventoryEntityEventData : InventoryEventData
{
    public InventoryEntityEventData(PointerEventData pointerEventData, int2 position, Entity entity, int partIndex = 0) : 
        base(pointerEventData, position)
    {
        Entity = entity;
        PartIndex = partIndex;
    }

    public Entity Entity { get; }
    public int PartIndex { get; }
}

public class InventoryCargoEventData : InventoryEventData
{
    public InventoryCargoEventData(PointerEventData pointerEventData, int2 position, EquippedCargoBay cargoBay) : 
        base(pointerEventData, position)
    {
        CargoBay = cargoBay;
    }

    public EquippedCargoBay CargoBay { get; }
}

public enum InventoryPanelTarget
{
    None,
    Cargo,
    Equipment
}
