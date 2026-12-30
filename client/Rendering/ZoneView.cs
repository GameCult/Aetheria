/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using Aetheria.Client.Session;
using GameCult.Caching;
using Godot;
using UniRx;

namespace Aetheria.Client.Rendering;

// Renders the live Zone: entities (ships, stations, turrets), planets/suns, asteroid belts
// (MultiMeshInstance3D), mines, and floating items. Poses are read purely from DrawAhead.*
// through SimCoord — zero sim mutation.
public partial class ZoneView : Node3D
{
    private Zone _zone;
    private AetheriaSettingsData _settings;
    private HullVisualFactory _factory;
    private readonly CompositeDisposable _subscriptions = new();

    private readonly Dictionary<Entity, Node3D> _entityNodes = new();
    private readonly Dictionary<CultRecordKey, Node3D> _bodyNodes = new();
    private readonly Dictionary<CultRecordKey, (AsteroidBelt Belt, MultiMesh MultiMesh)> _beltMeshes = new();
    private readonly Dictionary<FloatingBodyId, Node3D> _mineNodes = new();
    private readonly Dictionary<FloatingBodyId, Node3D> _lootNodes = new();

    private Mesh _mineMesh;
    private Material _mineMat;
    private Mesh _lootMesh;
    private Material _lootMat;

    public IReadOnlyDictionary<Entity, Node3D> EntityNodes => _entityNodes;

    public void Bind(Zone zone, AetheriaSettingsData settings, HullVisualFactory factory)
    {
        ClearAll();
        _zone = zone;
        _settings = settings;
        _factory = factory;

        _mineMesh = new SphereMesh { Radius = 0.7f, Height = 1.4f, RadialSegments = 8, Rings = 6 };
        _mineMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(1.0f, 0.25f, 0.15f),
            EmissionEnabled = true,
            Emission = new Color(1.0f, 0.2f, 0.1f),
            EmissionEnergyMultiplier = 2.0f,
        };
        _lootMesh = new BoxMesh { Size = Vector3.One * 0.9f };
        _lootMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.95f, 0.85f, 0.3f),
            EmissionEnabled = true,
            Emission = new Color(0.95f, 0.8f, 0.2f),
            EmissionEnergyMultiplier = 1.8f,
        };

        BuildBodiesAndBelts();

        foreach (var entity in _zone.Entities)
            AddEntityVisual(entity);

        _zone.Entities.ObserveAdd()
            .Subscribe(ev => AddEntityVisual(ev.Value))
            .AddTo(_subscriptions);
        _zone.Entities.ObserveRemove()
            .Subscribe(ev => RemoveEntityVisual(ev.Value))
            .AddTo(_subscriptions);

        foreach (var mine in _zone.Mines) AddMineVisual(mine);
        _zone.Mines.ObserveAdd().Subscribe(ev => AddMineVisual(ev.Value)).AddTo(_subscriptions);
        _zone.Mines.ObserveRemove().Subscribe(ev => RemoveMineVisual(ev.Value)).AddTo(_subscriptions);

        foreach (var item in _zone.FloatingItems) AddLootVisual(item);
        _zone.FloatingItems.ObserveAdd().Subscribe(ev => AddLootVisual(ev.Value)).AddTo(_subscriptions);
        _zone.FloatingItems.ObserveRemove().Subscribe(ev => RemoveLootVisual(ev.Value)).AddTo(_subscriptions);

        UpdatePoses(0f);
    }

    public void UpdatePoses(float lead)
    {
        if (_zone == null) return;
        var drawnTime = DrawAhead.Time(_zone, lead);

        foreach (var (entity, node) in _entityNodes)
        {
            var pos = DrawAhead.Position(entity, lead);
            var gPos = SimCoord.ToVector3(pos);
            Basis gBasis;
            if (entity is Ship ship)
                gBasis = new Basis(SimCoord.ToQuaternion(DrawAhead.Rotation(ship, lead)));
            else
                gBasis = SimCoord.ToBasis(entity.Direction);

            var t = new Transform3D(gBasis, gPos);
            if (SimCoord.IsFinite(t))
                node.GlobalTransform = t;
        }

        foreach (var (key, node) in _bodyNodes)
        {
            if (!_zone.Planets.TryGetValue(key, out var body) || !body.Orbit.IsSet()) continue;
            var pos2 = DrawAhead.Orbit(_zone, body.Orbit.Key, lead);
            var y = body is SunData ? -40f : -28f;
            node.GlobalPosition = SimCoord.ToVector3(pos2, y);
        }

        foreach (var (key, entry) in _beltMeshes)
        {
            var belt = entry.Belt;
            var mm = entry.MultiMesh;
            var count = mm.InstanceCount;
            for (var i = 0; i < count; i++)
            {
                var pose = _zone.ChunkPose(key, i, drawnTime);
                var wPos = DrawAhead.ChunkAt(_zone, _settings.GameplaySettings, pose, lead);
                var radius = Mathf.Max(0.4f, pose.w);
                var basis = Basis.Identity.Scaled(Vector3.One * radius);
                mm.SetInstanceTransform(i, new Transform3D(basis, SimCoord.ToVector3(wPos)));
            }
        }

        foreach (var mine in _zone.Mines)
        {
            if (!_mineNodes.TryGetValue(mine.Id, out var node)) continue;
            var p = DrawAhead.Position(mine.Body, lead);
            var y = DrawAhead.FloaterHeight(_zone, _settings.GameplaySettings, p, lead);
            node.GlobalPosition = SimCoord.ToVector3(p, y);
        }

        foreach (var item in _zone.FloatingItems)
        {
            if (!_lootNodes.TryGetValue(item.Id, out var node)) continue;
            var p = DrawAhead.Position(item.Body, lead);
            var y = DrawAhead.FloaterHeight(_zone, _settings.GameplaySettings, p, lead);
            node.GlobalPosition = SimCoord.ToVector3(p, y);
        }
    }

    private void BuildBodiesAndBelts()
    {
        var rockMesh = new IcoMeshHelper().CreateRockMesh();
        var rockMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.42f, 0.39f, 0.36f),
            Roughness = 0.9f,
            Metallic = 0.08f,
        };

        foreach (var (key, body) in _zone.Planets)
        {
            if (body is AsteroidBeltData beltData && _zone.AsteroidBelts.TryGetValue(key, out var belt))
            {
                var count = beltData.Asteroids?.Length ?? 0;
                if (count <= 0) continue;
                var mm = new MultiMesh
                {
                    TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
                    Mesh = rockMesh,
                    InstanceCount = count,
                };
                var inst = new MultiMeshInstance3D
                {
                    Name = $"Belt_{body.Name}",
                    Multimesh = mm,
                    MaterialOverride = rockMat,
                };
                AddChild(inst);
                _beltMeshes[key] = (belt, mm);
                continue;
            }

            float radius;
            Color color;
            float emission;
            if (body is SunData sunData)
            {
                radius = Mathf.Clamp(Mathf.Max(18f, sunData.BodyRadiusMultiplier * 28f), 18f, 90f);
                color = new Color(
                    Mathf.Clamp(sunData.LightColor.x > 0 ? sunData.LightColor.x : 1.0f, 0.4f, 1.0f),
                    Mathf.Clamp(sunData.LightColor.y > 0 ? sunData.LightColor.y : 0.85f, 0.4f, 1.0f),
                    Mathf.Clamp(sunData.LightColor.z > 0 ? sunData.LightColor.z : 0.55f, 0.2f, 1.0f));
                emission = 2.6f;
            }
            else if (body is GasGiantData)
            {
                radius = Mathf.Clamp(Mathf.Max(12f, body.BodyRadiusMultiplier * 20f), 12f, 60f);
                color = new Color(0.32f, 0.48f, 0.72f);
                emission = 0.25f;
            }
            else
            {
                radius = Mathf.Clamp(Mathf.Max(8f, body.BodyRadiusMultiplier * 14f), 8f, 45f);
                color = new Color(0.35f, 0.42f, 0.50f);
                emission = 0.08f;
            }

            var meshNode = new MeshInstance3D
            {
                Name = $"Body_{body.Name}",
                Mesh = new SphereMesh { Radius = radius, Height = radius * 2f, RadialSegments = 24, Rings = 14 },
                MaterialOverride = new StandardMaterial3D
                {
                    AlbedoColor = color,
                    Roughness = body is SunData ? 0.2f : 0.75f,
                    EmissionEnabled = emission > 0.1f,
                    Emission = color,
                    EmissionEnergyMultiplier = emission,
                },
            };
            AddChild(meshNode);
            _bodyNodes[key] = meshNode;
        }
    }

    private void AddEntityVisual(Entity entity)
    {
        if (entity == null || _entityNodes.ContainsKey(entity)) return;
        var visual = _factory.CreateEntityVisual(entity);
        AddChild(visual);
        _entityNodes[entity] = visual;
    }

    private void RemoveEntityVisual(Entity entity)
    {
        if (entity == null || !_entityNodes.TryGetValue(entity, out var node)) return;
        _entityNodes.Remove(entity);
        node.QueueFree();
    }

    private void AddMineVisual(Mine mine)
    {
        if (mine == null || _mineNodes.ContainsKey(mine.Id)) return;
        var node = new MeshInstance3D { Name = $"Mine_{mine.Id.Value}", Mesh = _mineMesh, MaterialOverride = _mineMat };
        AddChild(node);
        _mineNodes[mine.Id] = node;
    }

    private void RemoveMineVisual(Mine mine)
    {
        if (mine == null || !_mineNodes.TryGetValue(mine.Id, out var node)) return;
        _mineNodes.Remove(mine.Id);
        node.QueueFree();
    }

    private void AddLootVisual(FloatingItem item)
    {
        if (item == null || _lootNodes.ContainsKey(item.Id)) return;
        var node = new MeshInstance3D { Name = $"Loot_{item.Id.Value}", Mesh = _lootMesh, MaterialOverride = _lootMat };
        AddChild(node);
        _lootNodes[item.Id] = node;
    }

    private void RemoveLootVisual(FloatingItem item)
    {
        if (item == null || !_lootNodes.TryGetValue(item.Id, out var node)) return;
        _lootNodes.Remove(item.Id);
        node.QueueFree();
    }

    public void ClearAll()
    {
        _subscriptions.Clear();
        foreach (var node in _entityNodes.Values) node.QueueFree();
        foreach (var node in _bodyNodes.Values) node.QueueFree();
        foreach (var node in _mineNodes.Values) node.QueueFree();
        foreach (var node in _lootNodes.Values) node.QueueFree();
        _entityNodes.Clear();
        _bodyNodes.Clear();
        _beltMeshes.Clear();
        _mineNodes.Clear();
        _lootNodes.Clear();
        foreach (var child in GetChildren()) child.QueueFree();
    }

    public override void _ExitTree()
    {
        _subscriptions.Dispose();
    }

    private sealed class IcoMeshHelper
    {
        public Mesh CreateRockMesh() => new SphereMesh
        {
            Radius = 1f,
            Height = 2f,
            RadialSegments = 7,
            Rings = 4,
        };
    }
}
