using System;
using CultMath.UnityBridge;
using UniRx;
using UnityEngine;

// Cut 3 (docs/fire-control-cut.md): the raycast, shield branch and SendHit are deleted -- FireControl already
// rolled and, for a velocity-0 weapon like this one, already resolved this shot before the beam was ever
// drawn (a short flight commits and resolves in the same Zone.Update tick as Fire). The beam endpoint is
// presentation, resolved from the committed ShotOutcome's 3D hit point when available or target position
// otherwise -- it no longer decides anything (R8).
public class Laser : MonoBehaviour
{
    public AnimationCurve IntensityCurve;
    public float Duration;
    public LineRenderer LineRenderer;

    private Entity _sourceEntity;
    public Entity SourceEntity
    {
        get => _sourceEntity;
        set
        {
            _sourceEntity = value;
            EnsureShotBound();
        }
    }

    public float Range { get; set; }

    private int _shotId;
    public int ShotId
    {
        get => _shotId;
        set
        {
            _shotId = value;
            EnsureShotBound();
        }
    }

    public Transform TargetTransform { get; set; }

    private float _startTime;
    private int _boundShotId;
    private ShotOutcome _outcome;
    private IDisposable _shotSub;
    private readonly Vector3[] _zeros = {Vector3.zero, Vector3.zero};

    private void OnEnable()
    {
        _startTime = Time.time;
        _boundShotId = 0;
        _outcome = null;
        _shotSub?.Dispose();
        _shotSub = null;
        LineRenderer.SetPositions(_zeros);
    }

    private void OnDisable()
    {
        _shotSub?.Dispose();
        _shotSub = null;
        _outcome = null;
        _boundShotId = 0;
    }

    private void EnsureShotBound()
    {
        if (_shotId == 0 || _sourceEntity?.Zone == null) return;
        if (_boundShotId == _shotId && (_outcome != null || _shotSub != null)) return;
        _shotSub?.Dispose();
        _shotSub = null;
        _outcome = null;
        _boundShotId = _shotId;

        var zone = _sourceEntity.Zone;
        if (zone.TryGetShot(_shotId, out var pending) && pending.Committed && pending.Outcome != null)
        {
            _outcome = pending.Outcome;
            return;
        }
        var targetShotId = _shotId;
        _shotSub = zone.ShotCommitted.Subscribe(outcome =>
        {
            if (outcome.ShotId != targetShotId) return;
            _outcome = outcome;
            _shotSub?.Dispose();
            _shotSub = null;
        });
    }

    private void Update()
    {
        var lerp = (Time.time - _startTime) / Duration;
        if (lerp > 1)
        {
            GetComponent<Prototype>().ReturnToPool();
            return;
        }

        EnsureShotBound();
        LineRenderer.SetPosition(0, transform.position);
        Vector3 endpoint;
        if (_outcome != null && _outcome.Hit && _outcome.HasHitPoint3D && _outcome.Target != null)
            endpoint = DrawAhead.Impact3D(_outcome.Target, _outcome.HitPartIndex, _outcome.HitPointLocal, ActionGameManager.Clock.Lead).ToUnity();
        else if (TargetTransform != null)
            endpoint = TargetTransform.position;
        else
            endpoint = transform.position + transform.forward * Range;
        LineRenderer.SetPosition(1, endpoint);

        LineRenderer.widthMultiplier = IntensityCurve.Evaluate(lerp);
    }
}
