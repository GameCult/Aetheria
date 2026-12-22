using System.Collections.Generic;
using CultMath.UnityBridge;
using UnityEngine;

// How one entity's landed impacts look and feel: the hull reaction at the drawn impact point, and the player's camera
// kick. The simulation publishes each impact once on the entity's Capabilities (FireControl); Feedback.Cue decides how
// hard it reads and whether the camera feels it, DrawAhead.Carried decides where it is drawn; this decides nothing.
// The hull effect is drawn only where the player's instruments place the ship (ActionGameManager.DrawsAt).
// The shield ripple is ShieldManager's. Everything here is display-only and runs in real time.
public class ImpactPresenter : MonoBehaviour, IAbsorbPresenter
{
    public Entity Entity;
    public Zone Zone;
    public ZoneRenderer ZoneRenderer;

    private readonly List<Prototype> _live = new List<Prototype>();

    public void Absorb(AbsorbEvent e)
    {
        if (this == null) return;
        var feedback = ImpactFeedback.Instance;
        if (feedback == null) return;

        var manager = ActionGameManager.Instance;
        if (e.Chunk is ChunkId chunk)
        {
            if (Zone == null || ZoneRenderer == null) return;

            var perspective = ZoneRenderer.PerspectiveEntity;
            if (perspective != null && !perspective.ChunkVisible(chunk)) return;

            var cue = Feedback.Cue(e, Zone.ChunkMaxHitpoints(chunk), false,
                ActionGameManager.PlayerSettings.GraphicsSettings.ScreenShake, feedback.IntensityScale);

            if (e.Layer == AbsorbLayer.Hull && feedback.HullEffect != null)
            {
                var gameplaySettings = ZoneRenderer.Settings != null
                    ? ZoneRenderer.Settings.GameplaySettings
                    : manager?.Settings?.GameplaySettings;
                var point = e.Position.ToUnity();
                if (gameplaySettings != null)
                {
                    var chunkPlanarPos = Zone.ChunkPose(chunk.Field, chunk.Index).xy;
                    var offset = e.Position.xz - chunkPlanarPos;
                    var drawnCenter = DrawAhead.Chunk(Zone, gameplaySettings, chunk, ActionGameManager.Clock.Lead);
                    point = new Vector3(drawnCenter.x + offset.x, drawnCenter.y, drawnCenter.z + offset.y);
                }
                SpawnHullImpact(feedback, point, cue.Intensity);
            }
            return;
        }

        if (Entity == null) return;

        var entityCue = Feedback.Cue(e, Entity.EquippedHull.Data.Durability,
            manager != null && Entity == manager.CurrentEntity,
            ActionGameManager.PlayerSettings.GraphicsSettings.ScreenShake, feedback.IntensityScale);
        var entityPoint = DrawAhead.Carried(Entity, entityCue.Position, ActionGameManager.Clock.Lead).ToUnity();

        if (e.Layer == AbsorbLayer.Hull && feedback.HullEffect != null && ActionGameManager.DrawsAt(Entity))
            SpawnHullImpact(feedback, entityPoint, entityCue.Intensity);

        if (entityCue.Shake > 0f)
            feedback.Kick(entityPoint, new Vector3(entityCue.Direction.x, 0f, entityCue.Direction.z), entityCue.Shake);
    }

    private void SpawnHullImpact(ImpactFeedback feedback, Vector3 point, float intensity)
    {
        _live.RemoveAll(live => live == null || !live.gameObject.activeSelf);
        var effect = feedback.HullEffect.Instantiate<Prototype>();
        var size = Mathf.Max(feedback.MinEffectScale, intensity);
        effect.transform.SetParent(transform, false);
        effect.transform.position = point;
        effect.transform.localScale = Vector3.one * (size / Mathf.Max(transform.lossyScale.x, 1e-3f));
        _live.Add(effect);
    }

    public void ClearEffects()
    {
        foreach (var live in _live)
            if (live != null && live.gameObject.activeSelf) live.ReturnToPool();
        _live.Clear();
    }

    // A live effect is a pooled child of this instance; hand it back before the instance takes it down with it.
    private void OnDestroy()
    {
        ClearEffects();
        Entity = null;
        Zone = null;
        ZoneRenderer = null;
    }
}
