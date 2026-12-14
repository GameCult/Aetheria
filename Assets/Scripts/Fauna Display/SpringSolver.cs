/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Aetheria.FaunaDisplay
{
    // The three jobs one whale runs each frame, in order: PoseJob (every bone at its swimming-body pose, springs at rest),
    // SpringSolveJob (the VRM SpringBone step over chains, then the interpolated drawn pose, overwriting the spring bones; skipped when frozen) and SkinJob
    // (skin = rootInverse x boneWorld x bindPose for every bone). Bone worlds are position + rotation with a uniform scale;
    // the solver works in world space so a swimming root drags the tendrils.

    [BurstCompile(CompileSynchronously = true, DisableSafetyChecks = true)]
    public struct PoseJob : IJob
    {
        [ReadOnly] public NativeArray<int> order, parent, spine;
        [ReadOnly] public NativeArray<float3> restPos;
        [ReadOnly] public NativeArray<quaternion> restRot;
        public SwimSettings swim;
        public double time;
        public float3 rootPos;
        public quaternion rootRot;
        public float scale;
        public NativeArray<float3> bonePos;
        public NativeArray<quaternion> boneRot;

        public void Execute()
        {
            for (int n = 0; n < order.Length; n++)
            {
                int i = order[n], p = parent[i];
                quaternion local = spine[i] >= 0 ? math.mul(restRot[i], SwimPose.Rotation(time, spine[i], swim)) : restRot[i];
                quaternion pr = p < 0 ? rootRot : boneRot[p];
                float3 pp = p < 0 ? rootPos : bonePos[p];
                bonePos[i] = pp + math.mul(pr, restPos[i] * scale);
                boneRot[i] = math.mul(pr, local);
            }
        }
    }

    [BurstCompile(CompileSynchronously = true, DisableSafetyChecks = true)]
    public struct SpringSolveJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<int> chainStart, chainLen, chainBone, chainColStart, chainColLen, chainCol;
        [ReadOnly] public NativeArray<float3> restPos;
        [ReadOnly] public NativeArray<quaternion> restRot;
        [ReadOnly] public NativeArray<SpringJointParams> param;
        [ReadOnly] public NativeArray<SpringCollider> colliders;
        // The bone positions drawn last frame; a reset seeds from them when seedDrawn (a return to Full part way through the ease), from rest otherwise.
        [ReadOnly] public NativeArray<float3> drawn;
        public bool seedDrawn;
        // Bone-indexed. A chain writes only its own bones; colliders read body bones only.
        [NativeDisableParallelForRestriction] public NativeArray<float3> bonePos, simPos, simPrev;
        [NativeDisableParallelForRestriction] public NativeArray<quaternion> boneRot;
        public int substeps;
        public float step, scale, frac, blend;
        public bool reset;
        public FlowField.FlowParameters flow;
        public float2 flowScroll;
        public float flowDrag;

        public void Execute(int c)
        {
            int start = chainStart[c], len = chainLen[c];
            if (reset)
                for (int k = 0; k < len; k++)
                {
                    int bone = chainBone[start + k];
                    simPos[bone] = simPrev[bone] = seedDrawn ? drawn[bone] : bonePos[bone];
                }
            int root = chainBone[start];
            float3 headPos0 = bonePos[root];
            quaternion headRest0 = boneRot[root];
            bool applyFlow = flowDrag > 0f && flow.GlobalAmplitude != 0f && flow.GlobalScale > 0f;
            var scroll = new CultMath.float2(flowScroll.x, flowScroll.y);

            // The fixed steps: the VRM SpringBone step per joint, head to tip, against the body as posed this frame.
            // Every bone in chainBone is a non-body tendril bone (!isBody), already simulated in world space.
            for (int s = 0; s < substeps; s++)
            {
                float3 headPos = headPos0;
                quaternion headRest = headRest0;
                for (int k = 1; k < len; k++)
                {
                    int bone = chainBone[start + k];
                    var jp = param[start + k - 1];
                    float3 p = simPos[bone];
                    float seg = math.length(restPos[bone]) * scale;
                    float3 axis = math.normalizesafe(restPos[bone], new float3(0, -1, 0));
                    float3 target = headPos + math.mul(headRest, restPos[bone] * scale);
                    float3 flowPush = float3.zero;
                    if (applyFlow)
                    {
                        var sampled = FlowField.Global(flow, new CultMath.float3(p.x, p.y, p.z), scroll);
                        var candidate = new float3(sampled.x, sampled.y, sampled.z) * (flowDrag * step);
                        if (math.all(math.isfinite(candidate)))
                            flowPush = candidate;
                    }
                    float3 np = p + (p - simPrev[bone]) * (1f - jp.DragForce)               // inertia
                                + (target - p) * math.saturate(jp.Stiffness * step)         // pull to the rest direction from the parent's current rotation
                                + jp.GravityDir * (jp.GravityPower * step * scale)          // gravity
                                + flowPush;                                                  // volumetric flow drag (tendrils only)
                    np = Reproject(headPos, np, seg, math.mul(headRest, axis));
                    float hit = jp.HitRadius * scale;
                    int cs = chainColStart[c], cn = chainColLen[c];
                    for (int q = 0; q < cn; q++) np = PushOut(np, colliders[chainCol[cs + q]], hit);
                    np = Reproject(headPos, np, seg, math.mul(headRest, axis));
                    simPrev[bone] = p;
                    simPos[bone] = np;
                    headRest = math.mul(Aim(headRest, axis, np - headPos), restRot[bone]);
                    headPos = np;
                }
            }

            // The pose drawn: the last two fixed steps blended by the leftover fraction of a step (so a frame that owes no
            // step still moves), then pushed out of the colliders and the lengths held again from this frame's head. The state itself is not touched.
            float3 head = headPos0;
            quaternion rest = headRest0;
            for (int k = 1; k < len; k++)
            {
                int bone = chainBone[start + k];
                float seg = math.length(restPos[bone]) * scale;
                float3 axis = math.normalizesafe(restPos[bone], new float3(0, -1, 0));
                var jp = param[start + k - 1];
                float3 fall = math.mul(rest, axis);
                float3 p = Reproject(head, math.lerp(math.lerp(simPrev[bone], simPos[bone], frac), bonePos[bone], blend), seg, fall);   // blend: weight toward rest (bonePos still holds it)
                int cs = chainColStart[c], cn = chainColLen[c];
                // A blend of two pushed-out points can dip into a collider; two rounds of push-out and length settle it.
                for (int round = 0; round < 2 && cn > 0; round++)
                {
                    for (int q = 0; q < cn; q++) p = PushOut(p, colliders[chainCol[cs + q]], jp.HitRadius * scale);
                    p = Reproject(head, p, seg, fall);
                }
                quaternion aimed = Aim(rest, axis, p - head);
                boneRot[chainBone[start + k - 1]] = aimed;
                bonePos[bone] = p;
                head = p;
                rest = math.mul(aimed, restRot[bone]);
            }
            boneRot[chainBone[start + len - 1]] = rest;
        }

        // The head's rotation once its bone axis (in its rest frame) points along dir.
        static quaternion Aim(quaternion headRest, float3 axis, float3 dir)
        {
            float3 from = math.mul(headRest, axis);
            return math.mul(FromTo(from, math.normalizesafe(dir, from)), headRest);
        }

        static float3 Reproject(float3 head, float3 p, float length, float3 fallback) => head + math.normalizesafe(p - head, fallback) * length;

        float3 PushOut(float3 p, SpringCollider col, float hit)
        {
            float3 origin = bonePos[col.Bone], center = origin + math.mul(boneRot[col.Bone], col.Offset * scale);
            float3 nearest = center;
            if (col.Capsule)
            {
                float3 tail = origin + math.mul(boneRot[col.Bone], col.Tail * scale), axis = tail - center;
                nearest = center + axis * math.saturate(math.dot(p - center, axis) / math.max(math.lengthsq(axis), 1e-12f));
            }
            float3 d = p - nearest;
            float r = col.Radius * scale + hit, l = math.length(d);
            return l < r ? nearest + (l > 1e-9f ? d / l : new float3(0, 1, 0)) * r : p;
        }

        static quaternion FromTo(float3 a, float3 b)
        {
            float d = math.dot(a, b);
            if (d < -0.99999f)
            {
                float3 axis = math.normalize(math.cross(a, math.abs(a.x) < 0.9f ? new float3(1, 0, 0) : new float3(0, 1, 0)));
                return new quaternion(axis.x, axis.y, axis.z, 0);
            }
            float3 c = math.cross(a, b);
            return math.normalize(new quaternion(c.x, c.y, c.z, 1f + d));
        }
    }

    // The renderer's bounds: every bone's place in the whale's object space, min and max.
    [BurstCompile(CompileSynchronously = true, DisableSafetyChecks = true)]
    public struct BoundsJob : IJob
    {
        [ReadOnly] public NativeArray<float3> bonePos;
        public float3 rootPos;
        public quaternion rootRot;
        public float scale;
        public NativeArray<float3> minMax;

        public void Execute()
        {
            quaternion inverse = math.inverse(rootRot);
            float3 min = new float3(float.MaxValue), max = new float3(float.MinValue);
            for (int i = 0; i < bonePos.Length; i++)
            {
                float3 local = math.mul(inverse, bonePos[i] - rootPos) / scale;
                min = math.min(min, local); max = math.max(max, local);
            }
            minMax[0] = min; minMax[1] = max;
        }
    }

    [BurstCompile(CompileSynchronously = true, DisableSafetyChecks = true)]
    public struct SkinJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<float3> bonePos;
        [ReadOnly] public NativeArray<quaternion> boneRot;
        [ReadOnly] public NativeArray<float4x4> bind;
        public float4x4 rootInverse;
        public float scale;
        [WriteOnly] public NativeArray<float4x4> skin;

        public void Execute(int i) =>
            skin[i] = math.mul(rootInverse, math.mul(float4x4.TRS(bonePos[i], boneRot[i], new float3(scale)), bind[i]));
    }
}
