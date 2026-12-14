using System;
using System.Collections.Generic;
using UnityEngine;

// Presentation-only rig joint driver for GLB mod ships (ruling cut-t6-posed-3d-parts-per-part-schematics).
// Reads Entity.JointPoses every frame and applies matching local rotations onto the bound GLB joint
// transforms using the exact GlbFrame right-handed -> left-handed conversion so rendered petals and
// turrets match ServerShared's HullHitModel BVH transforms 1:1. Never writes back to Entity.JointPoses.
public class RigJointBinder : MonoBehaviour
{
    [Serializable]
    public struct JointBinding
    {
        public string Id;
        public Transform Node;
        public Quaternion RestLocalRotation;
        public Vector3[] AxesSim;
        public float[] Min;
        public float[] Max;
    }

    public JointBinding[] Bindings = Array.Empty<JointBinding>();

    public void Configure(ShipJoint[] joints, IReadOnlyDictionary<string, Transform> jointNodes)
    {
        if (joints == null || joints.Length == 0 || jointNodes == null)
        {
            Bindings = Array.Empty<JointBinding>();
            return;
        }

        var list = new List<JointBinding>(joints.Length);
        for (var i = 0; i < joints.Length; i++)
        {
            var j = joints[i];
            if (j == null || string.IsNullOrEmpty(j.Id)) continue;
            if (!jointNodes.TryGetValue(j.Id, out var node) || node == null) continue;

            var dofs = j.Min?.Length ?? 0;
            var axesSim = new Vector3[dofs];
            var min = new float[dofs];
            var max = new float[dofs];
            for (var d = 0; d < dofs; d++)
            {
                var ax = new System.Numerics.Vector3(j.Axes[3 * d], j.Axes[3 * d + 1], j.Axes[3 * d + 2]);
                var norm = System.Numerics.Vector3.Normalize(ax);
                var sim = GlbFrame.ToSimVector(norm);
                axesSim[d] = new Vector3(sim.x, sim.y, sim.z);
                min[d] = j.Min[d];
                max[d] = d < (j.Max?.Length ?? 0) ? j.Max[d] : j.Min[d];
            }

            list.Add(new JointBinding
            {
                Id = j.Id,
                Node = node,
                RestLocalRotation = node.localRotation,
                AxesSim = axesSim,
                Min = min,
                Max = max
            });
        }

        Bindings = list.ToArray();
    }

    public void Apply(IReadOnlyDictionary<string, float[]> jointPoses)
    {
        if (Bindings == null || Bindings.Length == 0) return;

        for (var i = 0; i < Bindings.Length; i++)
        {
            var binding = Bindings[i];
            if (binding.Node == null) continue;

            var rotSim = Quaternion.identity;
            if (jointPoses != null && jointPoses.TryGetValue(binding.Id, out var angles) && angles != null)
            {
                var dofs = Mathf.Min(angles.Length, binding.AxesSim?.Length ?? 0);
                for (var d = 0; d < dofs; d++)
                {
                    var deg = Mathf.Clamp(angles[d], binding.Min[d], binding.Max[d]);
                    if (Mathf.Abs(deg) <= 1e-6f) continue;
                    // Right-handed glTF rotation (+deg about axis_glb) becomes (-deg about ToSimVector(axis_glb))
                    // under FlipX reflection, and left-multiplying matches row-vector rotGlb *= R_d order.
                    rotSim = Quaternion.AngleAxis(-deg, binding.AxesSim[d]) * rotSim;
                }
            }

            // Row-vector localPosed = rotGlb * RestLocalGlb applies rot first, then rest transform.
            binding.Node.localRotation = binding.RestLocalRotation * rotSim;
        }
    }
}
