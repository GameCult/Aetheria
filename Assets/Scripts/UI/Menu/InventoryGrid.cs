/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using int2 = CultMath.int2;

// What one cell of an inventory panel draws: the 8-bit edge mask in InventoryPanel's _offsets order (bit 0 up, 1 right, 2 down,
// 3 left, then the four diagonals), whether the cell exists, whether an item sits in it, the 4 conductivity bits of the thermal
// view (up, right, down, left), and the two layer colours as a Graphic's vertex colour (gamma bytes). The panel's match rules
// produce these; the grid only draws them.
public struct CellRecord
{
    public byte Mask;
    public bool Present;
    public bool Item;
    public byte Conductivity;
    public Color32 Icon;
    public Color32 Background;
}

public enum GridOrientation { LowerLeft, UpperRight }

// One quad that draws a whole inventory panel's cells through UI/Inventory Grid (map section IG). It owns the layout of the
// cells, their pixels and the point-to-cell mapping, and decides nothing about a panel: SetCell is the one write path.
// The record texture is a cache of what SetCell was given and is never read back as truth: RecordAt is a display read (the drag
// ghost's copy and the parity harness), and no decision reads it. The cell size, padding and orientation are serialized, authored on
// the object; Resize still overwrites them.
[RequireComponent(typeof(CanvasRenderer))]
public class InventoryGrid : MaskableGraphic, ILayoutElement, ICanvasRaycastFilter, IPointerEnterHandler, IPointerMoveHandler, IPointerExitHandler
{
    public Shader Shader;

    // Look, in texels of the sheet sprite; the shader's constants (IG-G).
    public float RuleInset = 1.5f, RuleWidth = 1f, ArmTexels = 1f, FillInset = 3f, Softness = 1f;
    public float RuleAlpha = .2f, BracketAlpha = 1f, FillAlpha = 13f / 255f;
    // Thermal pipes as fractions of the cell, fitted to the 16 pipe sprites (IG-B4): bars, a blob, and a round fillet between each perpendicular pair; PipeSoft is the edge ramp in canvas units.
    public float BlobRadius = .1272f, PipeHalfWidth = .1261f, Fillet = .1172f, PipeSoft = 1.212f;
    // One texel of the sheet sprite in canvas units, per layer. The icon sheet is 66 pixels per unit: 1.51515 at multiplier 1,
    // 1.01010 at 1.5. The background sheet is 100: 1 at multiplier 1.
    public float IconTexel = TexelOf(66f, 1f), BgTexel = TexelOf(100f, 1f);
    private bool _thermal;
    // The thermal view draws the conducting pipes in place of the item shapes.
    public bool Thermal
    {
        get => _thermal;
        set
        {
            if (_thermal == value) return;
            _thermal = value;
            SetMaterialDirty();
        }
    }

    private int _width, _height;
    [SerializeField] private float _cellSize = 32;
    [SerializeField] private RectOffset _padding = new RectOffset();
    [SerializeField] private GridOrientation _orientation;
    private int2? _hovered;
    private Color32[] _records = new Color32[0];
    private Texture2D _texture;
    private bool _dirty;
    private Material _material;

    // A texel of a sliced sprite in canvas units, as Image computes it: the canvas reference is 100 pixels per unit.
    public static float TexelOf(float spritePixelsPerUnit, float multiplier) => 100f / (spritePixelsPerUnit * multiplier);

    public int Width => _width;
    public int Height => _height;
    public float CellSize => _cellSize;
    public RectOffset Padding => _padding;
    public GridOrientation Orientation => _orientation;
    public override Texture mainTexture => _texture;

    // The hovered present cell changed: (was, now), either null for none. Resize and Clear forget the hovered cell without raising.
    public event Action<int2?, int2?> HoveredCellChanged;

    public void Resize(int width, int height, float cellSize, RectOffset padding, GridOrientation orientation)
    {
        _cellSize = cellSize;
        _padding = padding;
        _orientation = orientation;
        if (width != _width || height != _height || !_texture)
        {
            _width = width;
            _height = height;
            if (_texture) DestroyTexture();
            _texture = new Texture2D(Mathf.Max(3 * width, 1), Mathf.Max(height, 1), TextureFormat.RGBA32, false, true)
            {
                filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave
            };
            _records = new Color32[_texture.width * _texture.height];
        }
        else System.Array.Clear(_records, 0, _records.Length);
        _hovered = null;
        _dirty = true;
        SetAllDirty();
    }

    public void Clear()
    {
        System.Array.Clear(_records, 0, _records.Length);
        _hovered = null;
        _dirty = true;
    }

    public void SetCell(int2 cell, CellRecord record)
    {
        if (cell.x < 0 || cell.y < 0 || cell.x >= _width || cell.y >= _height) return;
        var at = cell.y * 3 * _width + 3 * cell.x;
        _records[at] = record.Icon;
        _records[at + 1] = record.Background;
        _records[at + 2] = new Color32(record.Mask, (byte) ((record.Present ? 1 : 0) | (record.Item ? 2 : 0)), (byte) (record.Conductivity & 15), 0);
        _dirty = true;
    }

    // The exact inverse of SetCell; absent outside the grid.
    public CellRecord RecordAt(int2 cell)
    {
        if (cell.x < 0 || cell.y < 0 || cell.x >= _width || cell.y >= _height) return default;
        var at = cell.y * 3 * _width + 3 * cell.x;
        var flags = _records[at + 2];
        return new CellRecord
        {
            Icon = _records[at], Background = _records[at + 1], Mask = flags.r,
            Present = (flags.g & 1) != 0, Item = (flags.g & 2) != 0, Conductivity = (byte) (flags.b & 15)
        };
    }

    // Uploads the records when any changed. Once per frame is the contract; edit-mode callers flush by hand.
    public void Flush()
    {
        NoticeLook();
        if (!_dirty || !_texture) return;
        _texture.SetPixelData(_records, 0);
        _texture.Apply(false);
        _dirty = false;
    }

    private void LateUpdate() => Flush();

    // The look fields are plain public fields: a change reaches the material at the next Flush, which marks it dirty. The comparison
    // allocates nothing.
    private const int LookCount = 14;
    private readonly float[] _lookSeen = new float[LookCount];

    private float LookValue(int i)
    {
        switch (i)
        {
            case 0: return RuleInset;
            case 1: return RuleWidth;
            case 2: return ArmTexels;
            case 3: return FillInset;
            case 4: return Softness;
            case 5: return RuleAlpha;
            case 6: return BracketAlpha;
            case 7: return FillAlpha;
            case 8: return BlobRadius;
            case 9: return PipeHalfWidth;
            case 10: return Fillet;
            case 11: return PipeSoft;
            case 12: return IconTexel;
            default: return BgTexel;
        }
    }

    private void NoticeLook()
    {
        var changed = false;
        for (var i = 0; i < LookCount; i++)
        {
            var value = LookValue(i);
            if (value == _lookSeen[i]) continue;
            _lookSeen[i] = value;
            changed = true;
        }
        if (changed) SetMaterialDirty();
    }

    // The block of cells inside this rect as GridLayoutGroup places a middle-centre block with this padding.
    private Rect Block()
    {
        var rect = rectTransform.rect;
        var size = new Vector2(_width, _height) * _cellSize;
        var x = rect.xMin + _padding.left + (rect.width - _padding.horizontal - size.x) * .5f;
        var top = rect.yMax - _padding.top - (rect.height - _padding.vertical - size.y) * .5f;
        return new Rect(x, top - size.y, size.x, size.y);
    }

    protected override void OnPopulateMesh(VertexHelper vh)
    {
        vh.Clear();
        if (_width == 0 || _height == 0) return;
        var b = Block();
        var extent = new Vector2(b.width, b.height);
        var flip = _orientation == GridOrientation.UpperRight;
        UIVertex Vertex(float x, float y)
        {
            var u = new Vector2(x - b.xMin, y - b.yMin);
            if (flip) u = extent - u;
            return new UIVertex { position = new Vector3(x, y), color = color, uv0 = u };
        }
        vh.AddVert(Vertex(b.xMin, b.yMin));
        vh.AddVert(Vertex(b.xMin, b.yMax));
        vh.AddVert(Vertex(b.xMax, b.yMax));
        vh.AddVert(Vertex(b.xMax, b.yMin));
        vh.AddTriangle(0, 1, 2);
        vh.AddTriangle(2, 3, 0);
    }

    public override void SetMaterialDirty()
    {
        PushUniforms(EnsureMaterial());
        base.SetMaterialDirty();
    }

    private Material EnsureMaterial()
    {
        if (!Shader) return null;
        if (!_material || _material.shader != Shader)
        {
            if (_material) DestroyImmediate(_material);
            _material = new Material(Shader) { hideFlags = HideFlags.HideAndDontSave };
        }
        if (m_Material != _material) m_Material = _material;
        return _material;
    }

    protected override void UpdateMaterial()
    {
        PushUniforms(EnsureMaterial());
        base.UpdateMaterial();
    }

    // Under a stencil Mask Unity draws a clone of the material and may hand back one it cached without copying properties
    // again, so the uniforms are written to the material that is actually drawn, here, every time it is asked for.
    public override Material GetModifiedMaterial(Material baseMaterial)
    {
        var drawn = base.GetModifiedMaterial(baseMaterial);
        PushUniforms(drawn);
        return drawn;
    }

    private void PushUniforms(Material m)
    {
        if (!m) return;
        m.SetVector("_GridCells", new Vector4(_width, _height, 0, 0));
        m.SetFloat("_CellSize", _cellSize);
        m.SetFloat("_Flip", _orientation == GridOrientation.UpperRight ? 1 : 0);
        m.SetFloat("_Thermal", _thermal ? 1 : 0);
        m.SetFloat("_IconTexel", IconTexel);
        m.SetFloat("_BgTexel", BgTexel);
        m.SetFloat("_RuleInset", RuleInset);
        m.SetFloat("_RuleWidth", RuleWidth);
        m.SetFloat("_ArmTexels", ArmTexels);
        m.SetFloat("_FillInset", FillInset);
        m.SetFloat("_Softness", Softness);
        m.SetFloat("_RuleAlpha", RuleAlpha);
        m.SetFloat("_BracketAlpha", BracketAlpha);
        m.SetFloat("_FillAlpha", FillAlpha);
        m.SetFloat("_BlobRadius", BlobRadius);
        m.SetFloat("_PipeHalfWidth", PipeHalfWidth);
        m.SetFloat("_Fillet", Fillet);
        m.SetFloat("_PipeSoft", PipeSoft);
    }

    // The cell under a screen point and where in it (0..1, screen-aligned, y up), or false outside the block.
    public bool CellAt(Vector2 screen, Camera camera, out int2 cell, out Vector2 inCell01)
    {
        cell = default;
        inCell01 = default;
        if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(rectTransform, screen, camera, out var local)) return false;
        var b = Block();
        var g = local - b.min;
        if (_orientation == GridOrientation.UpperRight) g = new Vector2(b.width, b.height) - g;
        var f = g / _cellSize;
        var c = new int2(Mathf.FloorToInt(f.x), Mathf.FloorToInt(f.y));
        if (c.x < 0 || c.y < 0 || c.x >= _width || c.y >= _height) return false;
        cell = c;
        var within = new Vector2(f.x - c.x, f.y - c.y);
        inCell01 = _orientation == GridOrientation.UpperRight ? Vector2.one - within : within;
        return true;
    }

    // The cell's rect in this rect's local space; defined for cells outside the grid too (the temperature display sits at (-1, -1)).
    public Rect CellRect(int2 cell)
    {
        var b = Block();
        return _orientation == GridOrientation.UpperRight
            ? new Rect(b.xMax - (cell.x + 1) * _cellSize, b.yMax - (cell.y + 1) * _cellSize, _cellSize, _cellSize)
            : new Rect(b.xMin + cell.x * _cellSize, b.yMin + cell.y * _cellSize, _cellSize, _cellSize);
    }

    // Empty cells pass the click through to whatever lies behind, as the panel background does today.
    public bool IsRaycastLocationValid(Vector2 screen, Camera camera)
    {
        if (!CellAt(screen, camera, out var cell, out _)) return false;
        return (_records[cell.y * 3 * _width + 3 * cell.x + 2].g & 1) != 0;
    }

    // Pointer move reaches the grid while another object owns a drag (the input module sends it to every hovered object), so the
    // hovered cell follows the pointer through a foreign drag with no polling.
    public void OnPointerEnter(PointerEventData data) => Hover(data);
    public void OnPointerMove(PointerEventData data) => Hover(data);

    public void OnPointerExit(PointerEventData data) => SetHovered(null);

    private void Hover(PointerEventData data) =>
        SetHovered(IsRaycastLocationValid(data.position, data.enterEventCamera) && CellAt(data.position, data.enterEventCamera, out var cell, out _) ? cell : (int2?) null);

    private void SetHovered(int2? now)
    {
        var was = _hovered;
        if (was.HasValue == now.HasValue && (!was.HasValue || was.Value.Equals(now.Value))) return;
        _hovered = now;
        HoveredCellChanged?.Invoke(was, now);
    }

    public float minWidth => _padding.horizontal + _width * _cellSize;
    public float preferredWidth => minWidth;
    public float flexibleWidth => -1;
    public float minHeight => _padding.vertical + _height * _cellSize;
    public float preferredHeight => minHeight;
    public float flexibleHeight => -1;
    public int layoutPriority => 1;
    public void CalculateLayoutInputHorizontal() { }
    public void CalculateLayoutInputVertical() { }

    private void DestroyTexture()
    {
        if (Application.isPlaying) Destroy(_texture); else DestroyImmediate(_texture);
        _texture = null;
    }

    protected override void OnDestroy()
    {
        if (_texture) DestroyTexture();
        if (_material) DestroyImmediate(_material);
        base.OnDestroy();
    }
}
