/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using Aetheria.Client.Session;
using Godot;

namespace Aetheria.Client.Rendering;

// Deep-space sky, directional star lighting, ambient fill, star dome MultiMeshInstance3D,
// subtle tactical grid ring around the camera target, and smooth chase camera with zoom.
public partial class SpaceEnvironment : Node3D
{
    public Camera3D Camera { get; private set; }

    private Entity _followTarget;
    private float _lead;
    private float _cameraDistance = 58f;
    private float _cameraPitchDeg = 52f;
    private Vector3 _smoothedFocus = Vector3.Zero;
    private bool _hasSnapped;

    public float CameraDistance
    {
        get => _cameraDistance;
        set => _cameraDistance = Mathf.Clamp(value, 16f, 240f);
    }

    public override void _Ready()
    {
        BuildWorldEnvironment();
        BuildLights();
        BuildStarfield(1600, 650f);
        BuildCamera();
    }

    public void SetFollowTarget(Entity target, bool snapImmediately = false)
    {
        _followTarget = target;
        if (snapImmediately && target != null)
        {
            _smoothedFocus = SimCoord.ToVector3(DrawAhead.Position(target, 0f));
            _hasSnapped = true;
            UpdateCameraTransform(1f);
        }
    }

    public void SetFixedView(Vector3 focus, Vector3 offset)
    {
        _followTarget = null;
        _smoothedFocus = focus;
        Camera.GlobalPosition = focus + offset;
        Camera.LookAt(focus, Vector3.Up);
    }

    public void UpdateView(float delta, float lead)
    {
        _lead = lead;
        if (_followTarget == null) return;
        UpdateCameraTransform(delta);
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        if (@event is InputEventMouseButton mb && mb.Pressed)
        {
            if (mb.ButtonIndex == MouseButton.WheelUp)
                CameraDistance *= 0.88f;
            else if (mb.ButtonIndex == MouseButton.WheelDown)
                CameraDistance *= 1.14f;
        }
    }

    private void BuildWorldEnvironment()
    {
        var skyMat = new ProceduralSkyMaterial
        {
            SkyTopColor = new Color(0.01f, 0.018f, 0.04f),
            SkyHorizonColor = new Color(0.025f, 0.04f, 0.085f),
            GroundBottomColor = new Color(0.008f, 0.012f, 0.025f),
            GroundHorizonColor = new Color(0.02f, 0.032f, 0.07f),
            SunAngleMax = 8f,
        };

        var env = new Godot.Environment
        {
            BackgroundMode = Godot.Environment.BGMode.Sky,
            Sky = new Sky { SkyMaterial = skyMat },
            AmbientLightSource = Godot.Environment.AmbientSource.Color,
            AmbientLightColor = new Color(0.18f, 0.24f, 0.36f),
            AmbientLightEnergy = 0.28f,
            TonemapMode = Godot.Environment.ToneMapper.Aces,
            GlowEnabled = true,
            GlowIntensity = 0.18f,
            GlowBloom = 0.0f,
            GlowHdrThreshold = 1.4f,
        };

        AddChild(new WorldEnvironment { Name = "WorldEnvironment", Environment = env });
    }

    private void BuildLights()
    {
        var sun = new DirectionalLight3D
        {
            Name = "PrimarySunLight",
            LightColor = new Color(1.0f, 0.96f, 0.90f),
            LightEnergy = 1.15f,
            ShadowEnabled = false,
            RotationDegrees = new Vector3(-42f, 38f, 0f),
        };
        AddChild(sun);

        var rim = new DirectionalLight3D
        {
            Name = "FillRimLight",
            LightColor = new Color(0.45f, 0.65f, 1.0f),
            LightEnergy = 0.35f,
            ShadowEnabled = false,
            RotationDegrees = new Vector3(32f, -142f, 0f),
        };
        AddChild(rim);
    }

    private void BuildStarfield(int count, float radius)
    {
        var rng = new RandomNumberGenerator { Seed = 0xAE74E1AUL };
        var mesh = new SphereMesh { Radius = 0.9f, Height = 1.8f, RadialSegments = 6, Rings = 3 };
        var mat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
        };

        var mm = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseColors = true,
            Mesh = mesh,
            InstanceCount = count,
        };

        for (var i = 0; i < count; i++)
        {
            var u = rng.RandfRange(-1f, 1f);
            var theta = rng.RandfRange(0f, Mathf.Tau);
            var s = Mathf.Sqrt(Mathf.Max(0f, 1f - u * u));
            var dir = new Vector3(s * Mathf.Cos(theta), u, s * Mathf.Sin(theta));
            var dist = rng.RandfRange(radius * 0.72f, radius * 1.15f);
            var scale = rng.RandfRange(0.4f, 1.9f);
            var basis = Basis.Identity.Scaled(Vector3.One * scale);
            mm.SetInstanceTransform(i, new Transform3D(basis, dir * dist));

            var tintPick = rng.Randf();
            var brightness = rng.RandfRange(0.55f, 1.0f);
            Color c = tintPick switch
            {
                < 0.25f => new Color(0.75f, 0.85f, 1.0f) * brightness,
                < 0.45f => new Color(1.0f, 0.92f, 0.78f) * brightness,
                < 0.52f => new Color(1.0f, 0.76f, 0.65f) * brightness,
                _ => new Color(0.95f, 0.96f, 1.0f) * brightness,
            };
            mm.SetInstanceColor(i, c);
        }

        AddChild(new MultiMeshInstance3D
        {
            Name = "StarfieldDome",
            Multimesh = mm,
            MaterialOverride = mat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
        });
    }

    private void BuildCamera()
    {
        Camera = new Camera3D
        {
            Name = "MainCamera",
            Fov = 54f,
            Near = 0.5f,
            Far = 4000f,
            Current = true,
        };
        AddChild(Camera);
    }

    private void UpdateCameraTransform(float delta)
    {
        var targetPos = SimCoord.ToVector3(DrawAhead.Position(_followTarget, _lead));
        if (!SimCoord.IsFinite(targetPos)) return;

        if (!_hasSnapped)
        {
            _smoothedFocus = targetPos;
            _hasSnapped = true;
        }
        else
        {
            var alpha = 1f - Mathf.Exp(-8.5f * Mathf.Max(delta, 0.001f));
            _smoothedFocus = _smoothedFocus.Lerp(targetPos, alpha);
        }

        var pitchRad = Mathf.DegToRad(_cameraPitchDeg);
        var offset = new Vector3(
            0f,
            Mathf.Sin(pitchRad) * _cameraDistance,
            -Mathf.Cos(pitchRad) * _cameraDistance);

        Camera.GlobalPosition = _smoothedFocus + offset;
        Camera.LookAt(_smoothedFocus, Vector3.Up);
    }

    public Vector3? ProjectMouseToPlane(float planeY = 0f)
    {
        if (Camera == null) return null;
        var vp = GetViewport();
        if (vp == null) return null;
        var mouse = vp.GetMousePosition();
        var origin = Camera.ProjectRayOrigin(mouse);
        var dir = Camera.ProjectRayNormal(mouse);
        if (Mathf.Abs(dir.Y) < 1e-5f) return null;
        var t = (planeY - origin.Y) / dir.Y;
        if (t < 0f) return null;
        return origin + dir * t;
    }
}
