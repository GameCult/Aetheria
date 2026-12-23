using System.Collections.Generic;
using System.Linq;
using CultMath;
using CultMath.UnityBridge;
using GameCult.Caching;
using UnityEngine;
using UnityEngine.Rendering;
using static CultMath.math;
using float2 = CultMath.float2;
using float3 = CultMath.float3;
using float4 = CultMath.float4;
using quaternion = CultMath.quaternion;

// The one owner of map-space projection (ruling map-icons-placed-in-2d): where every map icon and belt asteroid is
// drawn, its yaw, its size, its fade, and the contour's depth range (ContourRange, which IsolineView reads). Icons are not world objects: each is a mesh,
// a material instance and an authored rotation read once from the icon child at registration (the child is then
// destroyed), drawn every frame on the Minimap layer at the map plane from sim state through DrawAhead. Roll and
// pitch never reach an icon, and field depth never decides whether one is seen. Both map cameras (the minimap's
// and the map screen's) see these same draws; only the size input differs.
public class MapPresenter
{
    // The map plane. Every map camera is orthographic and looks down from above it, so this height is inside every
    // clip range; the offsets only order overlapping icons (planets under stations under ships, belts under all).
    public const float PlaneY = 0f;
    public const float BeltOffset = -.1f, PlanetOffset = 0f, OrbitalOffset = .1f, ShipOffset = .2f;

    // The one place the heading of an icon is decided (question contact-icon-heading, yaw-for-all): every icon turns
    // with its entity's yaw. Another answer changes only this function.
    public static float IconYaw(Entity entity, quaternion drawnRotation)
    {
        var forward = drawnRotation.ToUnity() * Vector3.forward;
        return Mathf.Atan2(forward.x, forward.z) * Mathf.Rad2Deg;
    }

    private sealed class Icon
    {
        public Mesh Mesh;
        public Material Material;
        public Color Base;
        public Quaternion Authored;
        public float Offset;
        public Entity Entity;
        public CultRecordKey Planet;
        public float Fade;
        public Matrix4x4 Drawn;
    }

    private readonly List<Icon> _icons = new List<Icon>();
    private readonly Dictionary<Entity, Icon> _entityIcons = new Dictionary<Entity, Icon>();
    private readonly HashSet<Entity> _selected = new HashSet<Entity>();
    private readonly List<Ship> _sideShips = new List<Ship>();
    private readonly List<Vector3> _orderVerts = new List<Vector3>();
    private readonly List<Color> _orderColors = new List<Color>();
    private readonly List<int> _orderIndices = new List<int>();
    private readonly MaterialPropertyBlock _ringBlock = new MaterialPropertyBlock();
    private static readonly int ColorProperty = Shader.PropertyToID("_Color");
    private Mesh _ringMesh;
    private Mesh _orderMesh;
    private Material _overlayMaterial;
    private readonly int _layer = LayerMask.NameToLayer("Minimap");
    private float _minimapScale = 1, _mapScreenScale, _tacticalScale;
    private bool _mapScreenOpen;
    private readonly Material _asteroidMaterial;
    private readonly Vector4 _spriteSheet;
    private readonly float _asteroidSize;

    public MapPresenter(Material asteroidMaterial, int spriteColumns, int spriteRows,
        float asteroidSize)
    {
        _asteroidMaterial = asteroidMaterial;
        _spriteSheet = new Vector4(spriteColumns, spriteRows, 0, 0);
        _asteroidSize = asteroidSize;
    }

    // The icon size: the map screen's scale while it is open, else the tactical scale while the schematic shows, else
    // the minimap's zoom.
    // The deepest drawn planet's field depth, at least 1; set by Draw.
    public float ContourRange { get; private set; } = 1f;

    public float IconSize => _mapScreenOpen ? _mapScreenScale : _tacticalScale > 0 ? _tacticalScale : _minimapScale;
    public void SetTacticalScale(float scale) => _tacticalScale = scale;
    public void SetTacticalSelection(IReadOnlyCollection<Entity> selected, IReadOnlyList<Ship> sideShips)
    {
        _selected.Clear();
        if (selected != null)
            foreach (var entity in selected)
                if (entity != null) _selected.Add(entity);

        _sideShips.Clear();
        if (sideShips != null)
            for (var i = 0; i < sideShips.Count; i++)
                if (sideShips[i] != null) _sideShips.Add(sideShips[i]);
    }
    public void SetMinimapScale(float scale) => _minimapScale = scale;
    public void OpenMapScreen(bool open) => _mapScreenOpen = open;

    public void SetMapScreenScale(float scale) => _mapScreenScale = scale;

    // Destroy in play mode, DestroyImmediate where the editor smokes run without one.
    private static void Discard(Object doomed)
    {
        if (Application.isPlaying) Object.Destroy(doomed);
        else Object.DestroyImmediate(doomed);
    }

    public int IconCount => _icons.Count;
    // What the last Draw issued, for the smoke.
    public int IconDraws { get; private set; }
    public int BeltDraws { get; private set; }
    public int LastBeltInstances { get; private set; }
    public bool TryDrawn(CultRecordKey planet, out Matrix4x4 drawn)
    {
        drawn = default;
        var icon = _icons.Find(candidate => candidate.Entity == null && candidate.Planet.Equals(planet));
        if (icon == null) return false;
        drawn = icon.Drawn;
        return true;
    }

    // What a belt's buffer holds on the GPU side, read back.
    public void ReadBelt(CultRecordKey key, float4[] into) => _belts[key].Buffer.GetData(into);

    public bool TryDrawn(Entity entity, out Matrix4x4 drawn, out float alpha)
    {
        drawn = default;
        alpha = 0;
        if (!_entityIcons.TryGetValue(entity, out var icon)) return false;
        drawn = icon.Drawn;
        alpha = icon.Material.GetColor("_Color").a;
        return true;
    }

    // Reads the icon child once (mesh, material, rotation relative to its root) and destroys it: from here on no
    // world transform carries the icon.
    private Icon Take(MeshRenderer renderer, Transform root, float offset)
    {
        var icon = new Icon
        {
            Mesh = renderer.GetComponent<MeshFilter>().sharedMesh,
            Material = Object.Instantiate(renderer.sharedMaterial),
            Authored = Quaternion.Inverse(root.rotation) * renderer.transform.rotation,
            Offset = offset,
            Fade = 1,
        };
        icon.Base = icon.Material.HasProperty("_Color") ? icon.Material.GetColor("_Color") : Color.white;
        Discard(renderer.gameObject);
        _icons.Add(icon);
        return icon;
    }

    public void RegisterEntity(Entity entity, MeshRenderer renderer, Transform root)
    {
        var icon = Take(renderer, root, entity is Ship ? ShipOffset : OrbitalOffset);
        icon.Entity = entity;
        icon.Fade = 0;
        _entityIcons[entity] = icon;
    }

    public void RegisterPlanet(CultRecordKey key, MeshRenderer renderer, Transform root) =>
        Take(renderer, root, PlanetOffset).Planet = key;

    // The entity's fade, applied to its icon the same frame the hull's materials take it.
    public void SetFade(Entity entity, float fade)
    {
        if (_entityIcons.TryGetValue(entity, out var icon)) icon.Fade = fade;
    }

    public void Unregister(Entity entity)
    {
        if (!_entityIcons.Remove(entity, out var icon)) return;
        _icons.Remove(icon);
        Discard(icon.Material);
    }

    private sealed class Belt
    {
        public float4[] Source;
        public ComputeBuffer Buffer;
        public MaterialPropertyBlock Block = new MaterialPropertyBlock();
    }

    private readonly Dictionary<CultRecordKey, Belt> _belts = new Dictionary<CultRecordKey, Belt>();
    private static readonly int BeltProperty = Shader.PropertyToID("_Belt");
    private static readonly int SheetProperty = Shader.PropertyToID("_Sheet");
    private static readonly int PlaneProperty = Shader.PropertyToID("_PlaneY");
    private static readonly int SizeProperty = Shader.PropertyToID("_AsteroidSize");

    // A belt's map sprites: the 3D belt's per-frame float4s (x, y planar, z spin, w size), uploaded as they are.
    public void RegisterBelt(CultRecordKey key, float4[] source) =>
        _belts[key] = new Belt
        {
            Source = source,
            Buffer = new ComputeBuffer(source.Length, 16, ComputeBufferType.Structured, ComputeBufferMode.SubUpdates)
        };

    // One instanced draw per belt: six vertices per asteroid, expanded to a quad on the map plane by the shader.
    private void DrawBelt(Belt belt)
    {
        var upload = belt.Buffer.BeginWrite<float4>(0, belt.Source.Length);
        upload.CopyFrom(belt.Source);
        belt.Buffer.EndWrite<float4>(belt.Source.Length);
        belt.Block.SetBuffer(BeltProperty, belt.Buffer);
        belt.Block.SetVector(SheetProperty, _spriteSheet);
        belt.Block.SetFloat(PlaneProperty, PlaneY + BeltOffset);
        belt.Block.SetFloat(SizeProperty, _asteroidSize);
        var parameters = new RenderParams(_asteroidMaterial)
        {
            layer = _layer, matProps = belt.Block, shadowCastingMode = ShadowCastingMode.Off,
            worldBounds = new Bounds(Vector3.zero, Vector3.one * 1e6f),
        };
        Graphics.RenderPrimitives(parameters, MeshTopology.Triangles, 6, belt.Source.Length);
        BeltDraws++;
        LastBeltInstances = belt.Source.Length;
    }

    // Every registered icon and belt for this frame, from sim state at the drawn time; and the contour's depth range,
    // the deepest drawn planet's field depth (the isolines' normalisation, not a camera bound).
    public void Draw(Zone zone, float lead)
    {
        var size = IconSize;
        IconDraws = BeltDraws = 0;
        var maxDepth = 0f;
        foreach (var icon in _icons)
        {
            float2 planar;
            Quaternion yaw = Quaternion.identity;
            if (icon.Entity != null)
            {
                var drawn = DrawAhead.Position(icon.Entity, lead);
                planar = drawn.xz;
                var rotation = icon.Entity is Ship ship ? DrawAhead.Rotation(ship, lead) : quaternion.identity;
                yaw = Quaternion.Euler(0, IconYaw(icon.Entity, rotation), 0);
            }
            else
            {
                var body = zone.PlanetInstances[icon.Planet];
                planar = DrawAhead.Orbit(zone, body.BodyData.Orbit.Key, lead);
                maxDepth = Mathf.Max(maxDepth, -DrawAhead.Height(zone, planar, lead));
            }

            if (icon.Fade <= .01f) continue;
            if (icon.Material.HasProperty("_Color"))
                icon.Material.SetColor("_Color", new Color(icon.Base.r, icon.Base.g, icon.Base.b, icon.Base.a * icon.Fade));
            var parameters = new RenderParams(icon.Material) { layer = _layer, shadowCastingMode = ShadowCastingMode.Off };
            icon.Drawn = Matrix4x4.TRS(new Vector3(planar.x, PlaneY + icon.Offset, planar.y), yaw * icon.Authored,
                Vector3.one * size);
            Graphics.RenderMesh(parameters, icon.Mesh, 0, icon.Drawn);
            IconDraws++;
        }

        ContourRange = Mathf.Max(maxDepth, 1f);

        foreach (var belt in _belts.Values) DrawBelt(belt);

        if (_tacticalScale > 0 && !_mapScreenOpen && zone != null)
            DrawTacticalOverlays(zone, lead, size);
    }

    private void EnsureOverlayResources()
    {
        if (_overlayMaterial == null)
        {
            var shader = Shader.Find("Sprites/Default") ??
                throw new System.InvalidOperationException("Sprites/Default shader is unavailable for tactical overlays.");
            _overlayMaterial = new Material(shader) { name = "Tactical Overlays" };
        }

        if (_ringMesh == null)
        {
            const int segments = 32;
            var verts = new Vector3[segments];
            var colors = new Color[segments];
            var indices = new int[segments * 2];
            for (var i = 0; i < segments; i++)
            {
                var angle = i * (Mathf.PI * 2f / segments);
                verts[i] = new Vector3(Mathf.Cos(angle), 0f, Mathf.Sin(angle));
                colors[i] = Color.white;
                indices[i * 2] = i;
                indices[i * 2 + 1] = (i + 1) % segments;
            }
            _ringMesh = new Mesh { name = "Tactical Selection Ring" };
            _ringMesh.SetVertices(verts);
            _ringMesh.SetColors(colors);
            _ringMesh.SetIndices(indices, MeshTopology.Lines, 0);
            _ringMesh.RecalculateBounds();
        }

        _orderMesh ??= new Mesh { name = "Tactical Orders" };
    }

    private void AddOrderSegment(Vector3 a, Vector3 b, Color color)
    {
        var baseIndex = _orderVerts.Count;
        _orderVerts.Add(a);
        _orderVerts.Add(b);
        _orderColors.Add(color);
        _orderColors.Add(color);
        _orderIndices.Add(baseIndex);
        _orderIndices.Add(baseIndex + 1);
    }

    private void DrawTacticalOverlays(Zone zone, float lead, float size)
    {
        EnsureOverlayResources();
        var worldBounds = new Bounds(Vector3.zero, Vector3.one * 1e6f);

        _ringBlock.SetColor(ColorProperty, Color.cyan);
        var ringParams = new RenderParams(_overlayMaterial)
        {
            layer = _layer,
            matProps = _ringBlock,
            shadowCastingMode = ShadowCastingMode.Off,
            worldBounds = worldBounds,
        };

        foreach (var e in _selected)
        {
            if (e == null || !zone.Entities.Contains(e) || e.Parent != null) continue;
            var planar = DrawAhead.Position(e, lead).xz;
            var matrix = Matrix4x4.TRS(
                new Vector3(planar.x, PlaneY + ShipOffset + 0.02f, planar.y),
                Quaternion.identity,
                Vector3.one * (size * 1.4f));
            Graphics.RenderMesh(ringParams, _ringMesh, 0, matrix);
        }

        _orderVerts.Clear();
        _orderColors.Clear();
        _orderIndices.Clear();
        var orderY = PlaneY + ShipOffset + 0.01f;

        for (var i = 0; i < _sideShips.Count; i++)
        {
            var ship = _sideShips[i];
            if (ship == null || !zone.Entities.Contains(ship) || ship.Parent != null) continue;
            var maybeOrder = zone.OrderOf(ship);
            if (!maybeOrder.HasValue || maybeOrder.Value.Kind == FleetOrderKind.None) continue;

            var order = maybeOrder.Value;
            float2 endXZ;
            Color color;
            switch (order.Kind)
            {
                case FleetOrderKind.MoveTo:
                    endXZ = order.Point;
                    color = new Color(0.15f, 0.9f, 0.85f, 1f);
                    break;
                case FleetOrderKind.Retreat:
                    endXZ = order.Point;
                    color = new Color(1f, 0.72f, 0.15f, 1f);
                    break;
                case FleetOrderKind.FocusFire:
                    if (!TacticalCommander.TryGetContactPosition(zone, ship, order.Target, out endXZ)) continue;
                    color = new Color(1f, 0.25f, 0.25f, 1f);
                    break;
                default:
                    continue;
            }

            var isSelected = _selected.Contains(ship);
            var unpiloted = zone.FlightOf(ship) == null && !zone.Agents.Any(a => ReferenceEquals(a.Ship, ship));
            color.a = (isSelected ? 0.95f : 0.35f) * (unpiloted ? 0.55f : 1f);

            var startXZ = DrawAhead.Position(ship, lead).xz;
            var delta = endXZ - startXZ;
            var dist = length(delta);
            if (dist > 1e-3f)
            {
                if (unpiloted)
                {
                    var dir = delta / dist;
                    var step = Mathf.Max(dist / 32f, Mathf.Max(size * 0.8f, 6f));
                    var dash = step * 0.6f;
                    for (var d = 0f; d < dist; d += step)
                    {
                        var dEnd = Mathf.Min(d + dash, dist);
                        var p0 = startXZ + dir * d;
                        var p1 = startXZ + dir * dEnd;
                        AddOrderSegment(new Vector3(p0.x, orderY, p0.y), new Vector3(p1.x, orderY, p1.y), color);
                    }
                }
                else
                {
                    AddOrderSegment(new Vector3(startXZ.x, orderY, startXZ.y), new Vector3(endXZ.x, orderY, endXZ.y), color);
                }
            }

            if (order.Kind == FleetOrderKind.FocusFire)
            {
                var r = Mathf.Max(size * 0.7f, 6f);
                var n = new Vector3(endXZ.x, orderY, endXZ.y + r);
                var ePt = new Vector3(endXZ.x + r, orderY, endXZ.y);
                var sPt = new Vector3(endXZ.x, orderY, endXZ.y - r);
                var wPt = new Vector3(endXZ.x - r, orderY, endXZ.y);
                AddOrderSegment(n, ePt, color);
                AddOrderSegment(ePt, sPt, color);
                AddOrderSegment(sPt, wPt, color);
                AddOrderSegment(wPt, n, color);
            }
            else
            {
                const int ringSegments = 16;
                var r = Mathf.Max(order.ArrivalRadius, size * 0.45f);
                for (var s = 0; s < ringSegments; s++)
                {
                    if (unpiloted && (s & 1) == 1) continue;
                    var a0 = s * (Mathf.PI * 2f / ringSegments);
                    var a1 = (s + 1) * (Mathf.PI * 2f / ringSegments);
                    var p0 = new Vector3(endXZ.x + Mathf.Cos(a0) * r, orderY, endXZ.y + Mathf.Sin(a0) * r);
                    var p1 = new Vector3(endXZ.x + Mathf.Cos(a1) * r, orderY, endXZ.y + Mathf.Sin(a1) * r);
                    AddOrderSegment(p0, p1, color);
                }
            }
        }

        if (_orderVerts.Count > 0)
        {
            _orderMesh.Clear();
            _orderMesh.SetVertices(_orderVerts);
            _orderMesh.SetColors(_orderColors);
            _orderMesh.SetIndices(_orderIndices, MeshTopology.Lines, 0);
            _orderMesh.RecalculateBounds();
            var orderParams = new RenderParams(_overlayMaterial)
            {
                layer = _layer,
                shadowCastingMode = ShadowCastingMode.Off,
                worldBounds = worldBounds,
            };
            Graphics.RenderMesh(orderParams, _orderMesh, 0, Matrix4x4.identity);
        }
    }

    public void Clear()
    {
        foreach (var icon in _icons) Discard(icon.Material);
        _icons.Clear();
        _entityIcons.Clear();
        foreach (var belt in _belts.Values) belt.Buffer.Release();
        _belts.Clear();
        _selected.Clear();
        _sideShips.Clear();
        if (_ringMesh != null) { Discard(_ringMesh); _ringMesh = null; }
        if (_orderMesh != null) { Discard(_orderMesh); _orderMesh = null; }
        if (_overlayMaterial != null) { Discard(_overlayMaterial); _overlayMaterial = null; }
    }
}
