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
    // SpringSolveJob (the VRM SpringBone step over chains, overwriting the spring bones; skipped when frozen) and SkinJob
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
        // Bone-indexed. A chain writes only its own bones; colliders read body bones only.
        [NativeDisableParallelForRestriction] public NativeArray<float3> bonePos, simPos, simPrev;
        [NativeDisableParallelForRestriction] public NativeArray<quaternion> boneRot;
        public int substeps;
        public float step, scale;
        public bool reset;

        public void Execute(int c)
        {
            int start = chainStart[c], len = chainLen[c];
            if (reset)
                for (int k = 0; k < len; k++)
                {
                    int bone = chainBone[start + k];
                    simPos[bone] = simPrev[bone] = bonePos[bone];
                }
            int root = chainBone[start];
            float3 headPos0 = bonePos[root];
            quaternion headRest0 = boneRot[root];

            // With no substeps due the loop still runs once without integrating, to publish the held state.
            int passes = math.max(substeps, 1);
            for (int pass = 0; pass < passes; pass++)
            {
                bool integrate = pass < substeps;
                float3 headPos = headPos0;
                quaternion headRest = headRest0;
                for (int k = 1; k < len; k++)
                {
                    int bone = chainBone[start + k];
                    float3 p = simPos[bone];
                    float seg = math.length(restPos[bone]) * scale;
                    float3 axis = math.normalizesafe(restPos[bone], new float3(0, -1, 0));
                    float3 np = p;
                    if (integrate)
                    {
                        var jp = param[start + k - 1];
                        float3 target = headPos + math.mul(headRest, restPos[bone] * scale);
                        np = p + (p - simPrev[bone]) * (1f - jp.DragForce)                 // inertia
                             + (target - p) * math.saturate(jp.Stiffness * step)           // pull to the rest direction from the parent's current rotation
                             + jp.GravityDir * (jp.GravityPower * step * scale);           // gravity
                        np = Reproject(headPos, np, seg, math.mul(headRest, axis));
                        float hit = jp.HitRadius * scale;
                        int cs = chainColStart[c], cn = chainColLen[c];
                        for (int q = 0; q < cn; q++) np = PushOut(np, colliders[chainCol[cs + q]], hit);
                        np = Reproject(headPos, np, seg, math.mul(headRest, axis));
                        simPrev[bone] = p;
                        simPos[bone] = np;
                    }
                    quaternion aimed = math.mul(FromTo(math.mul(headRest, axis), math.normalizesafe(np - headPos, math.mul(headRest, axis))), headRest);
                    boneRot[chainBone[start + k - 1]] = aimed;
                    bonePos[bone] = np;
                    headPos = np;
                    headRest = math.mul(aimed, restRot[bone]);
                }
                boneRot[chainBone[start + len - 1]] = headRest;
            }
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
