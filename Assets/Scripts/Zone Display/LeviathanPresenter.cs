/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using Aetheria.FaunaDisplay;
using CultMath;
using GameCult.Caching;
using UnityEngine;
using Object = UnityEngine.Object;

/// <summary>
/// Presentation-only owner of ambient Leviathan wildlife in a loaded zone (ruling cut-t13c-leviathan-zone-authority:
/// ambient-renderer-orbit-for-demo). Derives deterministic closed-form orbital swim paths in the cloud deck from
/// zone seed, planetary wells, and DrawAhead.Time, and drives each SpringRig with the zone's single-owner FlowField
/// parameters and scroll. Never touches sim state and never reads Unity's wall clock.
/// </summary>
public sealed class LeviathanPresenter : IDisposable
{
    public const string LeviathanAssetGuid = "c3c31de84cff91c419b3d8e5f848b0d2";

    private readonly struct SwimTrack
    {
        public readonly SpringRig Rig;
        public readonly CultRecordKey AnchorOrbit;
        public readonly bool HasAnchor;
        public readonly float OrbitRadius;
        public readonly float AngularSpeed;
        public readonly float PhaseOffset;
        public readonly float AltitudeOffset;
        public readonly float VerticalAmplitude;
        public readonly float VerticalFrequency;
        public readonly float VerticalPhase;
        public readonly float Scale;

        public SwimTrack(
            SpringRig rig,
            CultRecordKey anchorOrbit,
            bool hasAnchor,
            float orbitRadius,
            float angularSpeed,
            float phaseOffset,
            float altitudeOffset,
            float verticalAmplitude,
            float verticalFrequency,
            float verticalPhase,
            float scale)
        {
            Rig = rig;
            AnchorOrbit = anchorOrbit;
            HasAnchor = hasAnchor;
            OrbitRadius = orbitRadius;
            AngularSpeed = angularSpeed;
            PhaseOffset = phaseOffset;
            AltitudeOffset = altitudeOffset;
            VerticalAmplitude = verticalAmplitude;
            VerticalFrequency = verticalFrequency;
            VerticalPhase = verticalPhase;
            Scale = scale;
        }
    }

    private readonly List<SwimTrack> _tracks = new List<SwimTrack>();
    private GameObject _root;

    public int Count => _tracks.Count;

    public void Load(Zone zone, Transform parent)
    {
        Clear();
        if (zone == null || zone.Planets.Count == 0 || zone.Pack.Radius <= 0f)
            return;

        var prefab = EngineAssets.Load<GameObject>(LeviathanAssetGuid);
        if (prefab == null)
            return;

        var anchors = CollectPlanetAnchors(zone);
        var state = zone.CombatSeed ^ (uint)(zone.Pack.Planets.Count * 2654435761u);
        if (state == 0u) state = 0x9E3779B9u;

        var count = 2 + (int)(NextUInt(ref state) % 3u);
        var maxRadius = Mathf.Max(140f, (zone.PopulatedRadius > 0f ? zone.PopulatedRadius : zone.Pack.Radius) * 0.8f);

        _root = new GameObject("Leviathans");
        if (parent != null)
            _root.transform.SetParent(parent, false);

        for (var i = 0; i < count; i++)
        {
            var instance = Object.Instantiate(prefab, _root.transform);
            instance.name = $"Leviathan_{i}";
            var rig = instance.GetComponent<SpringRig>();
            if (rig == null)
            {
                DestroyObject(instance);
                continue;
            }
            if (rig.Data == null && rig.Rig != null)
                rig.Initialize();

            var hasAnchor = anchors.Count > 0;
            var anchorKey = default(CultRecordKey);
            var minOrbit = 120f;
            if (hasAnchor)
            {
                var anchor = anchors[i % anchors.Count];
                anchorKey = anchor.Orbit;
                minOrbit = Mathf.Max(90f, anchor.BodyRadius * 3.5f + 50f);
            }

            var orbitRadius = Mathf.Clamp(minOrbit + NextRange(ref state, 40f, 180f), 80f, maxRadius);
            var speedMag = NextRange(ref state, 0.025f, 0.055f);
            var angularSpeed = (NextUInt(ref state) & 1u) == 0u ? speedMag : -speedMag;
            var phaseOffset = NextRange(ref state, 0f, Mathf.PI * 2f);
            var altitudeOffset = -NextRange(ref state, 18f, 40f);
            var verticalAmp = NextRange(ref state, 3.5f, 8.5f);
            var verticalFreq = NextRange(ref state, 1.5f, 2.5f);
            var verticalPhase = NextRange(ref state, 0f, Mathf.PI * 2f);
            var scale = NextRange(ref state, 28f, 46f);

            _tracks.Add(new SwimTrack(
                rig,
                anchorKey,
                hasAnchor,
                orbitRadius,
                angularSpeed,
                phaseOffset,
                altitudeOffset,
                verticalAmp,
                verticalFreq,
                verticalPhase,
                scale));
        }

        if (_tracks.Count == 0 && _root != null)
        {
            DestroyObject(_root);
            _root = null;
        }
    }

    public void Present(Zone zone, double drawnTime, Camera lodCamera)
    {
        if (_tracks.Count == 0 || zone == null)
            return;

        var flow = FlowField.FlowParameters.From(zone.Settings?.Flow);
        var flowScroll = FlowField.Scroll(flow, drawnTime);

        for (var i = 0; i < _tracks.Count; i++)
        {
            var track = _tracks[i];
            if (track.Rig == null)
                continue;

            var center = track.HasAnchor
                ? zone.OrbitPositionAt(track.AnchorOrbit, drawnTime)
                : default(CultMath.float2);

            var angle = track.PhaseOffset + drawnTime * track.AngularSpeed;
            var cosA = (float)Math.Cos(angle);
            var sinA = (float)Math.Sin(angle);

            var planar = new CultMath.float2(
                center.x + cosA * track.OrbitRadius,
                center.y + sinA * track.OrbitRadius);

            var vPhase = angle * track.VerticalFrequency + track.VerticalPhase;
            var surfaceY = zone.GetHeight(planar, drawnTime);
            var y = surfaceY + track.AltitudeOffset + (float)Math.Sin(vPhase) * track.VerticalAmplitude;

            var dx = -sinA * track.OrbitRadius * track.AngularSpeed;
            var dz = cosA * track.OrbitRadius * track.AngularSpeed;
            var dy = (float)Math.Cos(vPhase) * track.VerticalAmplitude * track.VerticalFrequency * track.AngularSpeed;

            var forward = new Vector3(dx, dy, dz);
            var rotation = forward.sqrMagnitude > 1e-6f
                ? Quaternion.LookRotation(forward.normalized, Vector3.up)
                : Quaternion.identity;

            track.Rig.LodCamera = lodCamera;
            var lod = track.Rig.Present(drawnTime, new Vector3(planar.x, y, planar.y), rotation, track.Scale, flow, flowScroll);
            if (track.Rig.Renderer != null)
                track.Rig.Renderer.enabled = lod != SpringLod.Hidden;
        }
    }

    public void Clear()
    {
        for (var i = 0; i < _tracks.Count; i++)
        {
            var rig = _tracks[i].Rig;
            if (rig != null)
            {
                rig.Release();
                DestroyObject(rig.gameObject);
            }
        }
        _tracks.Clear();

        if (_root != null)
        {
            DestroyObject(_root);
            _root = null;
        }
    }

    public void Dispose() => Clear();

    private readonly struct PlanetAnchor
    {
        public readonly CultRecordKey Orbit;
        public readonly float BodyRadius;

        public PlanetAnchor(CultRecordKey orbit, float bodyRadius)
        {
            Orbit = orbit;
            BodyRadius = bodyRadius;
        }
    }

    private static List<PlanetAnchor> CollectPlanetAnchors(Zone zone)
    {
        var anchors = new List<PlanetAnchor>();
        foreach (var bodyRef in zone.Pack.Planets)
        {
            if (!zone.PlanetInstances.TryGetValue(bodyRef.Key, out var planet) || planet == null)
                continue;
            if (planet.BodyData == null || planet.BodyData is AsteroidBeltData)
                continue;
            if (!planet.BodyData.Orbit.IsSet())
                continue;
            anchors.Add(new PlanetAnchor(planet.BodyData.Orbit.Key, planet.BodyRadius));
        }
        return anchors;
    }

    private static uint NextUInt(ref uint state)
    {
        state ^= state << 13;
        state ^= state >> 17;
        state ^= state << 5;
        return state;
    }

    private static float NextRange(ref uint state, float min, float max) =>
        min + (NextUInt(ref state) / (float)uint.MaxValue) * (max - min);

    private static void DestroyObject(Object obj)
    {
        if (obj == null) return;
        if (Application.isPlaying) Object.Destroy(obj);
        else Object.DestroyImmediate(obj);
    }
}
