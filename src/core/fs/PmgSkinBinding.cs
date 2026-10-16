using System;
using System.Collections.Generic;

namespace BusDriver.Core.fs;

/// <summary>
/// Binds the vertices of a PMG mesh to the model's <b>bone table</b> (<see cref="PmgBoneTable"/>), so a
/// loader can split (or skin) the mesh per bone and let a <c>.pma</c> animation move it.
///
/// <para><b>The authority is the mesh's own bind table, not the geometry.</b> An animated mesh carries a
/// per-vertex bind table (see <see cref="PmgFile.Mesh.bindBones"/>): a <c>u16</c> <b>bind group</b> per
/// vertex, and for every group <c>unint0</c> bone slots with a quantised weight each. This class uses
/// that table verbatim. The earlier geometric rule ("bind the vertex to the bone whose bind frame has it
/// closest to its origin") is kept only as a documented fallback for a mesh that has bones but no bind
/// table, and as a <b>cross-check</b> — <see cref="MeshBinding.GeometricDisagreements"/> counts the
/// vertices where the two rules disagree, which is exactly the defect the geometric rule caused.</para>
///
/// <para><b>Why the geometric rule was wrong (measured).</b> A bind group is one rigid/skinned part, and
/// the nearest bone is not the owning bone: on <c>crane1a.pmg</c> mesh0 group 0 (1220 vertices) the
/// nearest-bone rule sent 458 vertices to bone 1 (the arm pivot) while the table assigns all of them to
/// bone 0, tearing the crane body between the base and the arm; on <c>heli.pmg</c> it split the 24-vertex
/// main-rotor disc 12/12 between the fuselage and the <i>tail</i> rotor (20/20 animated meshes decode exactly,
/// 101/102 groups sum to weight 255).</para>
///
/// <para><b>Weights.</b> <see cref="MeshBinding"/> exposes up to <see cref="MaxInfluences"/> influences
/// per vertex (<see cref="MeshBinding.VertexBones"/>/<see cref="MeshBinding.VertexWeights"/>). The loader
/// currently realises them as a <b>rigid</b> part on the dominant influence, which is exact wherever the
/// table gives a single 100 % influence (17 of the 20 animated meshes, including every model whose
/// animation is visible in the world: crane1a, crane2a, heli, ufo, restaurant*, waterpump, dollar1) and
/// an approximation elsewhere; <see cref="MeshBinding.MaxSecondaryWeight"/> measures the neglected
/// weight per mesh so the approximation is never silent.</para>
///
/// <para>Engine-agnostic: <c>FsVec</c>/<see cref="Vec3"/> only, no Godot types, no file access.</para>
/// </summary>
public static class PmgSkinBinding {
    /// <summary>Influences exposed per vertex (the shipped tables use at most 5 slots / 5 bones).</summary>
    public const int MaxInfluences = 4;

    /// <summary>Result of binding one mesh.</summary>
    public sealed class MeshBinding {
        /// <summary>
        /// Bone index per vertex (always in <c>0…BoneCount-1</c>; -1 only when the model has no bones).
        /// With a decoded bind table this is the group's <b>dominant</b> influence.
        /// </summary>
        public int[] VertexBone { get; init; } = Array.Empty<int>();

        /// <summary>Number of vertices the binding was computed for (equals the mesh's vertex count).</summary>
        public int VertexCount { get; init; }

        /// <summary>Bones actually used, ascending.</summary>
        public int[] UsedBones { get; init; } = Array.Empty<int>();

        /// <summary>Vertex count per bone (index into <see cref="UsedBones"/>).</summary>
        public int[] GroupSizes { get; init; } = Array.Empty<int>();

        /// <summary>True when the whole mesh went to one bone.</summary>
        public bool IsRigidWhole { get; init; }

        /// <summary>True when a bone table was available and used.</summary>
        public bool HasBones { get; init; }

        /// <summary>
        /// Mean distance from a vertex to the origin of the bone it was bound to, in model units.
        /// Diagnostic only.
        /// </summary>
        public float MeanBindDistance { get; init; }

        /// <summary>Number of distinct bind groups in the source mesh (0 when the mesh has none).</summary>
        public int SourceBindGroups { get; init; }

        /// <summary>Human-readable reason for the chosen assignment (diagnostics/tests).</summary>
        public string Method { get; init; } = "";

        /// <summary>True when the assignment came from the mesh's own vertex→bone bind table.</summary>
        public bool UsedBindTable { get; init; }

        /// <summary>
        /// Up to <see cref="MaxInfluences"/> bone indices per vertex (flattened, <c>-1</c> = unused),
        /// taken verbatim from the bind table. Empty when the geometric fallback was used.
        /// </summary>
        public int[] VertexBones { get; init; } = Array.Empty<int>();

        /// <summary>
        /// Up to <see cref="MaxInfluences"/> weights per vertex, aligned with
        /// <see cref="VertexBones"/> and summing to 1 for a table-backed binding.
        /// </summary>
        public float[] VertexWeights { get; init; } = Array.Empty<float>();

        /// <summary>
        /// Largest weight that the rigid realisation of the binding <b>ignores</b> (0 when every vertex
        /// has a single 100 % influence, which makes the rigid binding exact).
        /// </summary>
        public float MaxSecondaryWeight { get; init; }

        /// <summary>Vertices whose bind group lists more than one bone.</summary>
        public int WeightedVertexCount { get; init; }

        /// <summary>Vertices whose bind group lists no bone at all (unskinned/static group).</summary>
        public int UnskinnedVertexCount { get; init; }

        /// <summary>
        /// Vertices where the geometric nearest-bone rule picks a different bone than the bind table.
        /// This is the count of vertices the old binding placed on the wrong bone.
        /// </summary>
        public int GeometricDisagreements { get; init; }
    }

    /// <summary>
    /// <b>Skinning weights</b> for a mesh: exactly the per-vertex bone indices and normalized weights a
    /// Godot <see cref="Godot.Skin"/> needs (<c>Mesh.ArrayType.Bones</c>/<c>Weights</c>), taken verbatim
    /// from the mesh's bind table.
    ///
    /// <para><b>Weight rule (the real skin).</b> A vertex <c>v</c> in bind group <c>g</c> is driven by
    /// every used slot of <c>g</c> with weight <c>bindWeights</c>/255 — the table's own blend, which the
    /// rigid per-group split ignored. Two details:</para>
    /// <list type="bullet">
    /// <item>Godot's standard vertex format carries <b>4</b> weights, but <c>flags.pmg</c> uses
    /// <c>stride 5</c>: the <see cref="MaxInfluences"/> largest are kept and renormalized.
    /// <see cref="SkinWeights.MaxDroppedWeight"/> reports the largest discarded share so the truncation
    /// is never silent.</item>
    /// <item>A vertex has <b>one</b> weight list, but the rigid split could use a different group per
    /// emitted copy. <c>bindGroups</c> is per vertex, so the skin uses the vertex's own group — the same
    /// choice the rigid path made for its owning copy.</item>
    /// </list>
    ///
    /// <para>Deterministic: slots are ordered by descending weight then ascending bone index, so equal
    /// weights never flip the influence order.</para>
    /// </summary>
    public sealed class SkinWeights {
        /// <summary>Bone index per vertex, <c>VertexCount * MaxInfluences</c>, <c>-1</c> = unused slot.</summary>
        public int[] Bones { get; init; } = Array.Empty<int>();

        /// <summary>Weight per vertex, aligned with <see cref="Bones"/>; ≥ 0, sums to 1 (or 0 when unused).</summary>
        public float[] Weights { get; init; } = Array.Empty<float>();

        /// <summary>Vertex count the skin was computed for.</summary>
        public int VertexCount { get; init; }

        /// <summary>Vertices driven by more than one bone.</summary>
        public int BlendedVertices { get; init; }

        /// <summary>Vertices whose group names no usable bone (skinned rigidly to bone 0).</summary>
        public int UnskinnedVertices { get; init; }

        /// <summary>
        /// Largest per-vertex share (as a fraction of the vertex's total table weight) that the
        /// <see cref="MaxInfluences"/>-slot Godot vertex format discards. 0 when nothing was discarded.
        /// </summary>
        public float MaxDroppedWeight { get; init; }

        /// <summary>Largest number of used slots in any single bind group.</summary>
        public int MaxGroupInfluences { get; init; }
    }

    /// <summary>
    /// Computes the true weighted skin of a mesh from its bind table (see <see cref="SkinWeights"/>).
    /// A mesh without a usable bind table falls back to a single 100 % influence per vertex (the
    /// geometric nearest bone when the model has bones, bone 0 otherwise), which is exactly the rigid
    /// binding <see cref="Bind"/> describes.
    /// </summary>
    public static SkinWeights BuildSkinWeights(PmgFile.Mesh mesh, PmgBoneTable bones) {
        if (mesh == null) {
            throw new ArgumentNullException(nameof(mesh));
        }

        int vertexCount = mesh.vertex?.Length ?? 0;
        int boneCount = bones?.Count ?? 0;
        var boneIdx = new int[vertexCount * MaxInfluences];
        var weight = new float[vertexCount * MaxInfluences];
        for (int i = 0; i < boneIdx.Length; i++) {
            boneIdx[i] = -1;
        }

        if (vertexCount == 0) {
            return new SkinWeights { VertexCount = 0 };
        }

        bool fromTable = mesh.HasBindTable && mesh.bindGroups.Length == vertexCount && boneCount > 0;
        int blended = 0, unskinned = 0, maxInfluences = 0;
        float maxDropped = 0f;
        var geometric = fromTable ? null : new int[vertexCount];

        if (!fromTable) {
            for (int v = 0; v < vertexCount; v++) {
                geometric![v] = boneCount == 0 ? -1 : NearestBone(bones!, mesh.vertex![v]);
            }
        }

        // Slots of one group as (bone, weight).
        var accumulate = new Dictionary<int, double>();

        for (int v = 0; v < vertexCount; v++) {
            accumulate.Clear();
            float droppedHere = 0f;

            if (fromTable) {
                int group = mesh.bindGroups[v];
                for (int s = 0; s < mesh.bindStride; s++) {
                    int bone = mesh.BindBone(group, s);
                    if (bone < 0 || bone >= boneCount) {
                        continue;
                    }
                    double w = mesh.BindWeight(group, s);
                    if (w <= 0.0) {
                        continue;
                    }
                    accumulate.TryGetValue(bone, out double existing);
                    accumulate[bone] = existing + w;
                }
            } else if (geometric![v] >= 0) {
                accumulate[geometric[v]] = 1.0;
            }

            if (accumulate.Count == 0) {
                // Unskinned group (waterpump.pmg mesh0 group 1): pin it to bone 0 so the mesh still
                // assembles in model space, exactly as the rigid path did.
                unskinned++;
                boneIdx[v * MaxInfluences] = boneCount > 0 ? 0 : -1;
                weight[v * MaxInfluences] = boneCount > 0 ? 1f : 0f;
                continue;
            }

            maxInfluences = Math.Max(maxInfluences, accumulate.Count);
            if (accumulate.Count > 1) {
                blended++;
            }

            // Deterministic top-4 selection: descending weight, ascending bone index on a tie.
            var ordered = new List<KeyValuePair<int, double>>(accumulate);
            ordered.Sort((a, b) => {
                int byWeight = b.Value.CompareTo(a.Value);
                return byWeight != 0 ? byWeight : a.Key.CompareTo(b.Key);
            });

            double kept = 0.0, all = 0.0;
            for (int i = 0; i < ordered.Count; i++) {
                all += ordered[i].Value;
                if (i < MaxInfluences) {
                    kept += ordered[i].Value;
                } else {
                    droppedHere += (float)ordered[i].Value;
                }
            }

            if (kept <= 0.0) {
                boneIdx[v * MaxInfluences] = ordered[0].Key;
                weight[v * MaxInfluences] = 1f;
                continue;
            }

            for (int i = 0; i < ordered.Count && i < MaxInfluences; i++) {
                boneIdx[v * MaxInfluences + i] = ordered[i].Key;
                weight[v * MaxInfluences + i] = (float)(ordered[i].Value / kept);
            }

            maxDropped = Math.Max(maxDropped, all > 0.0 ? (float)(droppedHere / all) : 0f);
        }

        return new SkinWeights {
            Bones = boneIdx,
            Weights = weight,
            VertexCount = vertexCount,
            BlendedVertices = blended,
            UnskinnedVertices = unskinned,
            MaxDroppedWeight = maxDropped,
            MaxGroupInfluences = maxInfluences,
        };
    }

    /// <summary>Bone whose bind frame has <paramref name="point"/> closest to its origin.</summary>
    static int NearestBone(PmgBoneTable bones, Vec3 point) {
        int best = 0;
        float bestDistance = float.PositiveInfinity;
        for (int b = 0; b < bones.Count; b++) {
            Vec3 local = bones.ToBoneLocal(b, point);
            float d = local.x * local.x + local.y * local.y + local.z * local.z;
            if (d < bestDistance) {
                bestDistance = d;
                best = b;
            }
        }
        return best;
    }

    /// <summary>
    /// Binds every vertex of <paramref name="mesh"/> to a bone of <paramref name="bones"/>.
    /// Never throws and never leaves a vertex unassigned when the model has at least one bone.
    /// </summary>
    public static MeshBinding Bind(PmgFile.Mesh mesh, PmgBoneTable bones) {
        if (mesh == null) {
            throw new ArgumentNullException(nameof(mesh));
        }

        int vertexCount = mesh.vertex?.Length ?? 0;
        if (vertexCount == 0 || bones == null || bones.Count == 0) {
            return new MeshBinding {
                VertexCount = vertexCount,
                VertexBone = new int[vertexCount],
                Method = bones == null || bones.Count == 0 ? "no PMG bone table" : "empty mesh",
                SourceBindGroups = mesh.BindGroupCount,
            };
        }

        int boneCount = bones.Count;
        if (mesh.HasBindTable && mesh.bindGroups.Length == vertexCount) {
            return BindFromTable(mesh, bones, vertexCount, boneCount);
        }

        return BindGeometric(mesh, bones, vertexCount, boneCount);
    }

    /// <summary>
    /// The authoritative binding: <c>bindGroups[v]</c> selects the vertex's slot in
    /// <c>bindBones</c>/<c>bindWeights</c>; the rigid realisation puts the vertex on the slot's largest
    /// weight.
    /// </summary>
    static MeshBinding BindFromTable(PmgFile.Mesh mesh, PmgBoneTable bones, int vertexCount, int boneCount) {
        var assigned = new int[vertexCount];
        var influences = new int[vertexCount * MaxInfluences];
        var weights = new float[vertexCount * MaxInfluences];
        for (int i = 0; i < influences.Length; i++) {
            influences[i] = -1;
        }

        float maxSecondary = 0f;
        int weighted = 0, unskinned = 0;
        var top = new int[MaxInfluences];
        var topWeight = new float[MaxInfluences];

        for (int v = 0; v < vertexCount; v++) {
            int group = mesh.bindGroups[v];
            // The dominant influence is chosen over *all* slots (a group may list more bones than
            // MaxInfluences exposes); the exposed influences are the largest MaxInfluences ones.
            int dominant = mesh.DominantBone(group, out float dominantWeight, out float secondaryWeight);
            if (dominant < 0 || dominant >= boneCount) {
                // The group names no bone: the vertices are not skinned at all. Keep them on bone 0's
                // frame so the model still assembles in model space (the loader parents them to a bone).
                unskinned++;
                assigned[v] = 0;
                influences[v * MaxInfluences] = 0;
                weights[v * MaxInfluences] = 1f;
                continue;
            }

            assigned[v] = dominant;
            if (secondaryWeight > 0f) {
                weighted++;
                maxSecondary = MathF.Max(maxSecondary, secondaryWeight);
            }

            for (int i = 0; i < MaxInfluences; i++) {
                top[i] = -1;
                topWeight[i] = 0f;
            }
            for (int s = 0; s < mesh.bindStride; s++) {
                int bone = mesh.BindBone(group, s);
                if (bone < 0 || bone >= boneCount) {
                    continue;
                }
                float w = mesh.BindWeight(group, s);
                for (int i = 0; i < MaxInfluences; i++) {
                    if (w > topWeight[i]) {
                        for (int j = MaxInfluences - 1; j > i; j--) {
                            topWeight[j] = topWeight[j - 1];
                            top[j] = top[j - 1];
                        }
                        topWeight[i] = w;
                        top[i] = bone;
                        break;
                    }
                }
            }
            for (int i = 0; i < MaxInfluences; i++) {
                influences[v * MaxInfluences + i] = top[i];
                weights[v * MaxInfluences + i] = topWeight[i];
            }
        }

        int disagreements = CountGeometricDisagreements(mesh, bones, assigned);

        return Finish(
            mesh, bones, vertexCount, boneCount, assigned,
            usedBindTable: true,
            influences, weights,
            maxSecondary, weighted, unskinned, disagreements,
            $"bind table ({mesh.BindGroupCount} groups, stride {mesh.bindStride}, dominant influence per vertex)");
    }

    /// <summary>
    /// Fallback for a mesh with bones but no bind table: the bone whose bind frame has the vertex
    /// closest to its origin. Documented as unreliable — it is the rule that mis-bound crane1a and heli.
    /// </summary>
    static MeshBinding BindGeometric(PmgFile.Mesh mesh, PmgBoneTable bones, int vertexCount, int boneCount) {
        var assigned = new int[vertexCount];
        for (int v = 0; v < vertexCount; v++) {
            Vec3 p = mesh.vertex[v];
            int best = 0;
            float bestDistance = float.PositiveInfinity;
            for (int b = 0; b < boneCount; b++) {
                Vec3 local = bones.ToBoneLocal(b, p);
                float d = local.x * local.x + local.y * local.y + local.z * local.z;
                if (d < bestDistance) {
                    bestDistance = d;
                    best = b;
                }
            }
            assigned[v] = best;
        }

        return Finish(
            mesh, bones, vertexCount, boneCount, assigned,
            usedBindTable: false,
            Array.Empty<int>(), Array.Empty<float>(),
            0f, 0, 0, 0,
            mesh.BindGroupCount > 1
                ? $"GEOMETRIC FALLBACK: per-vertex nearest bone ({mesh.BindGroupCount} bind groups)"
                : "GEOMETRIC FALLBACK: per-vertex nearest bone (no bind table)");
    }

    static MeshBinding Finish(
        PmgFile.Mesh mesh,
        PmgBoneTable bones,
        int vertexCount,
        int boneCount,
        int[] assigned,
        bool usedBindTable,
        int[] influences,
        float[] weights,
        float maxSecondary,
        int weighted,
        int unskinned,
        int geometricDisagreements,
        string method) {
        var used = new List<int>();
        var sizes = new List<int>();
        var index = new int[boneCount];
        for (int b = 0; b < boneCount; b++) {
            index[b] = -1;
        }
        for (int v = 0; v < vertexCount; v++) {
            int b = assigned[v];
            if (index[b] < 0) {
                index[b] = used.Count;
                used.Add(b);
                sizes.Add(0);
            }
            sizes[index[b]]++;
        }

        double total = 0;
        for (int v = 0; v < vertexCount; v++) {
            int b = assigned[v];
            if (b < 0 || b >= boneCount) {
                continue;
            }
            Vec3 local = bones.ToBoneLocal(b, mesh.vertex[v]);
            total += Math.Sqrt(local.x * local.x + local.y * local.y + local.z * local.z);
        }

        return new MeshBinding {
            VertexBone = assigned,
            VertexCount = vertexCount,
            UsedBones = used.ToArray(),
            GroupSizes = sizes.ToArray(),
            IsRigidWhole = used.Count == 1,
            HasBones = true,
            MeanBindDistance = vertexCount > 0 ? (float)(total / vertexCount) : 0f,
            SourceBindGroups = mesh.BindGroupCount,
            Method = method,
            UsedBindTable = usedBindTable,
            VertexBones = influences,
            VertexWeights = weights,
            MaxSecondaryWeight = maxSecondary,
            WeightedVertexCount = weighted,
            UnskinnedVertexCount = unskinned,
            GeometricDisagreements = geometricDisagreements,
        };
    }

    /// <summary>
    /// Counts the vertices where the geometric nearest-bone rule ("the bone whose bind frame has the
    /// vertex closest to its origin") picks a bone other than the one the mesh's bind table assigns —
    /// i.e. how many vertices the pre-bind-table binding placed on the wrong bone.
    /// </summary>
    public static int CountGeometricDisagreements(PmgFile.Mesh mesh, PmgBoneTable bones, int[] authoritative) {
        if (mesh?.vertex == null || bones == null || bones.Count == 0 || authoritative == null) {
            return 0;
        }

        int disagreements = 0;
        for (int v = 0; v < mesh.vertex.Length && v < authoritative.Length; v++) {
            Vec3 p = mesh.vertex[v];
            int best = 0;
            float bestDistance = float.PositiveInfinity;
            for (int b = 0; b < bones.Count; b++) {
                Vec3 local = bones.ToBoneLocal(b, p);
                float d = local.x * local.x + local.y * local.y + local.z * local.z;
                if (d < bestDistance) {
                    bestDistance = d;
                    best = b;
                }
            }
            if (best != authoritative[v]) {
                disagreements++;
            }
        }
        return disagreements;
    }

    /// <summary>
    /// Model-space bind frame of a bone: the accumulated local rotation down the parent chain (the bone
    /// record's <c>+0x98</c> quaternion and <c>+0xA8</c> translation). Rotation only, so it is exact for
    /// the shipped models (whose bone scales are uniform); use
    /// <see cref="PmgBoneTable.ModelFrame"/> / <see cref="PmgBoneTable.ToBoneLocal"/> when the full
    /// affine frame (including a bone scale) is needed.
    /// </summary>
    public static void ModelFrame(PmgBoneTable bones, int bone, out Vec3 position, out PmaQuat rotation) {
        var chain = new List<int>();
        int b = bone;
        int guard = 0;
        while (b >= 0 && b < bones.Count && guard++ <= bones.Count) {
            chain.Add(b);
            b = bones.Parents[b];
        }

        position = new Vec3(0, 0, 0);
        rotation = PmaQuat.Identity;
        for (int i = chain.Count - 1; i >= 0; i--) {
            int j = chain[i];
            Vec3 t = bones.LocalPositions[j];
            Vec3 rotated = Rotate(rotation, t);
            position = new Vec3(position.x + rotated.x, position.y + rotated.y, position.z + rotated.z);
            rotation = Multiply(rotation, bones.LocalRotations[j]);
        }
    }

    /// <summary>Inverse of <see cref="ModelFrame"/>: model-space point → bone-local point.</summary>
    public static Vec3 ToBoneLocal(PmgBoneTable bones, int bone, Vec3 modelPoint) =>
        bones.ToBoneLocal(bone, modelPoint);

    /// <summary>
    /// Triangle list of one bound group: a triangle is kept when <b>at least one</b> of its three
    /// vertices belongs to the group, and the group's vertices are re-indexed densely
    /// (<paramref name="remap"/> = source vertex indices, ascending). Keeping boundary triangles in
    /// every adjacent group means the split seam stays closed — vertices are <b>duplicated, never
    /// dropped</b>, which is the standard rigid-part split for a model whose parts share vertices along
    /// their joint.
    /// </summary>
    /// <param name="mesh">Source mesh; its <c>triangle</c> array is the triangle list.</param>
    /// <param name="binding">Binding produced by <see cref="Bind"/> for the same mesh.</param>
    /// <param name="groupIndex">Index into <see cref="MeshBinding.UsedBones"/>.</param>
    /// <param name="remap">Source vertex index per group-local vertex index.</param>
    /// <param name="indices">Group-local triangle indices, referencing the same order as <paramref name="remap"/>.</param>
    /// <returns>The number of distinct source vertices in the group.</returns>
    public static int BuildGroupTriangles(
        PmgFile.Mesh mesh,
        MeshBinding binding,
        int groupIndex,
        out int[] remap,
        out int[] indices) {
        if (mesh == null) {
            throw new ArgumentNullException(nameof(mesh));
        }
        if (binding == null) {
            throw new ArgumentNullException(nameof(binding));
        }
        if (groupIndex < 0 || groupIndex >= binding.UsedBones.Length) {
            throw new ArgumentOutOfRangeException(nameof(groupIndex));
        }

        int bone = binding.UsedBones[groupIndex];
        int vertexCount = mesh.vertex?.Length ?? 0;

        var members = new List<int>();
        var dense = new int[vertexCount];
        for (int v = 0; v < vertexCount; v++) {
            dense[v] = -1;
        }
        // Ascending source order keeps the output mesh deterministic.
        for (int v = 0; v < vertexCount; v++) {
            if (binding.VertexBone[v] == bone) {
                dense[v] = members.Count;
                members.Add(v);
            }
        }

        var triangles = new List<int>();
        if (mesh.triangle != null) {
            for (int i = 0; i + 2 < mesh.triangle.Length; i += 3) {
                int a = mesh.triangle[i];
                int b = mesh.triangle[i + 1];
                int c = mesh.triangle[i + 2];
                if (a >= vertexCount || b >= vertexCount || c >= vertexCount) {
                    continue;
                }
                if (binding.VertexBone[a] != bone && binding.VertexBone[b] != bone && binding.VertexBone[c] != bone) {
                    continue;
                }

                // A triangle that straddles bind groups is emitted *complete*: the vertices owned by
                // neighbouring bones are pulled in as extra members and re-expressed in this bone's
                // space by the caller. Emitting only the owned vertices (the previous behaviour) both
                // dropped the face and desynchronised the group's index list — every following triangle
                // then paired the wrong vertices. On flags.pmg 192 of 222 triangles span bones and 12
                // groups ended up with a non-multiple-of-3 index list, which is what made the flag cloth
                // look torn/incomplete.
                triangles.Add(Member(dense, members, a));
                triangles.Add(Member(dense, members, b));
                triangles.Add(Member(dense, members, c));
            }
        }

        remap = members.ToArray();
        indices = triangles.ToArray();
        return members.Count;
    }

    /// <summary>Group-local index of a source vertex, appending it as an extra member when needed.</summary>
    static int Member(int[] dense, List<int> members, int vertex) {
        if (dense[vertex] >= 0) {
            return dense[vertex];
        }

        int index = members.Count;
        dense[vertex] = index;
        members.Add(vertex);
        return index;
    }

    // ---- small quaternion helpers (PmaQuat itself is a read-only data type) ----------------------

    /// <summary>Rotate a vector by a (w,x,y,z) unit quaternion: <c>v + 2w(q×v) + 2q×(q×v)</c>.</summary>
    public static Vec3 Rotate(PmaQuat q, Vec3 v) {
        float tx = 2f * (q.Y * v.z - q.Z * v.y);
        float ty = 2f * (q.Z * v.x - q.X * v.z);
        float tz = 2f * (q.X * v.y - q.Y * v.x);
        return new Vec3(
            v.x + q.W * tx + (q.Y * tz - q.Z * ty),
            v.y + q.W * ty + (q.Z * tx - q.X * tz),
            v.z + q.W * tz + (q.X * ty - q.Y * tx));
    }

    /// <summary>Rotate a vector by the inverse (conjugate) of a unit quaternion.</summary>
    public static Vec3 RotateInverse(PmaQuat q, Vec3 v) => Rotate(new PmaQuat(q.W, -q.X, -q.Y, -q.Z), v);

    /// <summary>Hamilton product <c>a * b</c> in (w,x,y,z) order.</summary>
    public static PmaQuat Multiply(PmaQuat a, PmaQuat b) => new(
        a.W * b.W - a.X * b.X - a.Y * b.Y - a.Z * b.Z,
        a.W * b.X + a.X * b.W + a.Y * b.Z - a.Z * b.Y,
        a.W * b.Y - a.X * b.Z + a.Y * b.W + a.Z * b.X,
        a.W * b.Z + a.X * b.Y - a.Y * b.X + a.Z * b.W);
}
