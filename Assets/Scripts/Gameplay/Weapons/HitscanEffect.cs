using System;
using CultMath.UnityBridge;
using UniRx;
using UnityEngine;

// Cut 4 (docs/fire-control-cut.md): the raycast, shield branch and SendHit are deleted -- FireControl already
// decided this shot's fate before Fire() was ever called (R8), the same as Laser/Lightning (Cut 3). What is
// left is pure endpoint presentation: draw to the committed 3D hit point when available, target position
// when there is one, or out to Range otherwise.
public class HitscanEffect : MonoBehaviour
{
    public float Duration;
    public AnimationCurve IntensityCurve;
    public LineRenderer Line;
    public ParticleSystem LineEffect;
    public Prototype HitEffect;

    public int ShotId { get; set; }
    public Entity SourceEntity { get; set; }
    public float Range { get; set; }
    public Transform TargetTransform { get; set; }

    private float _startTime;
    private bool _active = false;
    private ShotOutcome _outcome;
    private IDisposable _shotSub;

    public void Fire()
    {
        _startTime = Time.time;
        _shotSub?.Dispose();
        _shotSub = null;
        _outcome = null;

        var zone = SourceEntity?.Zone;
        if (zone != null && ShotId != 0)
        {
            if (zone.TryGetShot(ShotId, out var pending) && pending.Committed && pending.Outcome != null)
            {
                _outcome = pending.Outcome;
            }
            else
            {
                var targetShotId = ShotId;
                _shotSub = zone.ShotCommitted.Subscribe(outcome =>
                {
                    if (outcome.ShotId != targetShotId) return;
                    _outcome = outcome;
                    _shotSub?.Dispose();
                    _shotSub = null;
                    if (_active && TryResolveOutcomePoint(outcome, out var hitPoint))
                        ApplyEndpoint(hitPoint);
                });
            }
        }

        ApplyEndpoint(TryResolveOutcomePoint(_outcome, out var initialHit) ? initialHit : (Vector3?)null);
        LineEffect.Play(true);
        _active = true;
    }

    private static bool TryResolveOutcomePoint(ShotOutcome outcome, out Vector3 point)
    {
        if (outcome != null && outcome.Hit && outcome.HasHitPoint3D && outcome.Target != null)
        {
            point = DrawAhead.Impact3D(outcome.Target, outcome.HitPartIndex, outcome.HitPointLocal, ActionGameManager.Clock.Lead).ToUnity();
            return true;
        }
        point = default;
        return false;
    }

    private void ApplyEndpoint(Vector3? hitWorld)
    {
        float length;
        if (hitWorld.HasValue)
        {
            var delta = hitWorld.Value - transform.position;
            length = delta.magnitude;
            if (length > 1e-4f)
                transform.rotation = Quaternion.LookRotation(delta / length);
        }
        else
        {
            length = TargetTransform != null
                ? Vector3.Distance(transform.position, TargetTransform.position)
                : Range;
        }

        Line.SetPosition(1, Vector3.forward * length);
        var emission = LineEffect.emission;
        emission.rateOverTimeMultiplier = length;
        var shape = LineEffect.shape;
        shape.position = Vector3.forward * (length / 2);
        shape.scale = Vector3.one * (length / 2);
    }

    private void OnDisable()
    {
        _shotSub?.Dispose();
        _shotSub = null;
        _outcome = null;
        _active = false;
    }

    void Update()
    {
        if (!_active) return;
        var lerp = (Time.time - _startTime) / Duration;
        if (lerp > 1)
        {
            GetComponent<Prototype>().ReturnToPool();
            return;
        }
        
        Line.widthMultiplier = IntensityCurve.Evaluate(lerp);
    }
}
