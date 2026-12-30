/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System.Collections.Generic;
using Aetheria.Client.Session;
using Godot;
using UniRx;

namespace Aetheria.Client.Rendering;

// Renders Zone.PendingShots via DrawAhead.Round, Zone.BlastDetonated expanding spheres,
// and Entity.Capabilities.Absorb shield flashes / hull sparks.
public partial class CombatFxView : Node3D
{
    private sealed class ActiveFlash
    {
        public MeshInstance3D Node;
        public StandardMaterial3D Material;
        public float Age;
        public float Duration;
        public float StartScale;
        public float EndScale;
        public Color BaseColor;
    }

    private Zone _zone;
    private readonly CompositeDisposable _subscriptions = new();
    private readonly Dictionary<Entity, System.IDisposable> _entitySubs = new();
    private readonly List<ActiveFlash> _flashes = new();
    private readonly List<MeshInstance3D> _shotPool = new();

    private SphereMesh _shotMesh;
    private StandardMaterial3D _shotMat;
    private SphereMesh _sphereMesh;

    public void Bind(Zone zone)
    {
        ClearAll();
        _zone = zone;

        _shotMesh = new SphereMesh { Radius = 0.28f, Height = 0.9f, RadialSegments = 6, Rings = 4 };
        _shotMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(1.0f, 0.88f, 0.45f),
            EmissionEnabled = true,
            Emission = new Color(1.0f, 0.72f, 0.22f),
            EmissionEnergyMultiplier = 3.5f,
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
        };
        _sphereMesh = new SphereMesh { Radius = 1f, Height = 2f, RadialSegments = 16, Rings = 10 };

        _zone.BlastDetonated
            .Subscribe(OnBlast)
            .AddTo(_subscriptions);

        foreach (var entity in _zone.Entities)
            SubscribeEntity(entity);

        _zone.Entities.ObserveAdd()
            .Subscribe(ev => SubscribeEntity(ev.Value))
            .AddTo(_subscriptions);
        _zone.Entities.ObserveRemove()
            .Subscribe(ev => UnsubscribeEntity(ev.Value))
            .AddTo(_subscriptions);
    }

    public void UpdateFx(float delta, float lead)
    {
        if (_zone == null) return;
        var drawnTime = DrawAhead.Time(_zone, lead);

        var shots = _zone.PendingShots;
        while (_shotPool.Count < shots.Count)
        {
            var mi = new MeshInstance3D { Mesh = _shotMesh, MaterialOverride = _shotMat, Visible = false };
            AddChild(mi);
            _shotPool.Add(mi);
        }

        for (var i = 0; i < _shotPool.Count; i++)
        {
            var mi = _shotPool[i];
            if (i >= shots.Count)
            {
                mi.Visible = false;
                continue;
            }

            var shot = shots[i];
            var pos = DrawAhead.Round(in shot, null, shot.FireOrigin, 0.08f, drawnTime);
            var gPos = SimCoord.ToVector3(pos);
            if (!SimCoord.IsFinite(gPos))
            {
                mi.Visible = false;
                continue;
            }

            mi.Visible = true;
            mi.GlobalPosition = gPos;
        }

        for (var i = _flashes.Count - 1; i >= 0; i--)
        {
            var f = _flashes[i];
            f.Age += delta;
            if (f.Age >= f.Duration)
            {
                f.Node.QueueFree();
                _flashes.RemoveAt(i);
                continue;
            }

            var t = f.Age / f.Duration;
            var s = Mathf.Lerp(f.StartScale, f.EndScale, t);
            f.Node.Scale = Vector3.One * s;
            var c = f.BaseColor;
            c.A = (1f - t) * 0.75f;
            f.Material.AlbedoColor = c;
            f.Material.EmissionEnergyMultiplier = (1f - t) * 3.0f;
        }
    }

    private void SubscribeEntity(Entity entity)
    {
        if (entity == null || _entitySubs.ContainsKey(entity)) return;
        _entitySubs[entity] = entity.Capabilities.Absorb.Subscribe(ev =>
        {
            var pos = SimCoord.ToVector3(ev.Position);
            if (ev.Layer == AbsorbLayer.Shield)
                SpawnFlash(pos, new Color(0.28f, 0.72f, 1.0f), 1.4f, 3.8f, 0.24f);
            else
                SpawnFlash(pos, new Color(1.0f, 0.56f, 0.18f), 0.5f, 2.1f, 0.18f);
        });
    }

    private void UnsubscribeEntity(Entity entity)
    {
        if (entity == null || !_entitySubs.TryGetValue(entity, out var sub)) return;
        _entitySubs.Remove(entity);
        sub.Dispose();
    }

    private void OnBlast(BlastDetonation blast)
    {
        var pos = SimCoord.ToVector3(blast.Center, 0f);
        SpawnFlash(pos, new Color(1.0f, 0.45f, 0.15f), 0.6f, Mathf.Max(2f, blast.Radius), 0.45f);
    }

    private void SpawnFlash(Vector3 position, Color color, float startScale, float endScale, float duration)
    {
        if (!SimCoord.IsFinite(position)) return;
        var mat = new StandardMaterial3D
        {
            AlbedoColor = color,
            EmissionEnabled = true,
            Emission = color,
            EmissionEnergyMultiplier = 3.0f,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
        };
        var node = new MeshInstance3D
        {
            Mesh = _sphereMesh,
            MaterialOverride = mat,
            Scale = Vector3.One * startScale,
        };
        AddChild(node);
        node.GlobalPosition = position;
        _flashes.Add(new ActiveFlash
        {
            Node = node,
            Material = mat,
            Age = 0f,
            Duration = duration,
            StartScale = startScale,
            EndScale = endScale,
            BaseColor = color,
        });
    }

    public void ClearAll()
    {
        _subscriptions.Clear();
        foreach (var sub in _entitySubs.Values) sub.Dispose();
        _entitySubs.Clear();
        foreach (var f in _flashes) f.Node.QueueFree();
        _flashes.Clear();
        foreach (var s in _shotPool) s.QueueFree();
        _shotPool.Clear();
    }

    public override void _ExitTree()
    {
        ClearAll();
        _subscriptions.Dispose();
    }
}
