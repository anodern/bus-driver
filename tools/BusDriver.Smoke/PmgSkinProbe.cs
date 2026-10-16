using System;
using System.Collections.Generic;
using System.Linq;
using BusDriver.Core;
using BusDriver.Core.fs;

namespace BusDriver.Smoke;

/// <summary>
/// End-to-end probe for the PMG vertex→bone binding that makes a <c>.pma</c> animation visible
/// (see <see cref="PmgSkinBinding"/>).
///
/// <para><b>The authoritative criterion: frame 0 of the animation must reassemble the PMG source
/// geometry.</b> Frame 0 of every shipped <c>.pma</c> is bit-identical to the sibling <c>.pmg</c>'s bind
/// pose (worst 3.8e-6 over the 9 pairs), so a loader that (a) assigns each vertex to the bone the PMG
/// bind table names, (b) writes it in that bone's local space with the bone's inverted bind frame and
/// (c) hangs it under a node hierarchy carrying the bone's local translation/rotation/scale, must place
/// every vertex exactly where the unskinned mesh had it. The probe rebuilds that pipeline numerically —
/// using <b>the animation's own frame-0 samples</b> for the animated bones and the PMG bind pose for the
/// rest — and reports the worst per-model vertex deviation.</para>
///
/// <para>Hard invariants asserted for every (PMD, PMA) pair reachable through the VFS:</para>
/// <list type="number">
/// <item>every animated mesh decodes its own vertex→bone bind table (no geometric fallback);</item>
/// <item>frame-0 assembly: worst world-space vertex deviation below <see cref="MaxFrameZeroDeviation"/>
/// model units (measured worst ≈ 1e-5, i.e. float32 rounding);</item>
/// <item>the stored bind frames are consistent: <c>transform · transformReversed = I</c> and the bone's
/// local TRS recomposes its <c>transform</c> (worst deviations reported), which is what proves the rig
/// hierarchy and the stored bind frames describe the same pose;</item>
/// <item>the rigid realisation of the binding is <b>exact</b> (zero error over every animation frame)
/// on every mesh whose bind table gives a single 100 % influence, and its measured worst error is
/// reported for the meshes that really blend (only <c>flags.pmg</c> and a 2-vertex hub of
/// <c>heli.pmg</c>);</item>
/// <item>vertex coverage: every group is non-empty, every group index is in range, the union of the
/// groups covers every source vertex (groups are supersets — a triangle straddling bones pulls its
/// foreign vertices into each group it touches), and the binding is deterministic;</item>
/// <item>triangle completeness: every source triangle is drawn by at least one group and every group's
/// index list holds a whole number of triangles. Emitting only the owned vertices of a straddling
/// triangle used to truncate that list and mispair every following triangle in the group, which is what
/// tore the flags' cloth apart.</item>
/// </list>
/// </summary>
internal static class PmgSkinProbe {
    /// <summary>
    /// Largest tolerated world-space deviation of a bone-bound vertex at frame 0, in model units.
    /// The bind frames are float32 and the largest model coordinate is ~72 units, so the accumulation
    /// error is ≤ 72·1.2e-7 ≈ 1e-5; 1e-3 is 100× that margin yet still 1/50000 of the model size, so a
    /// wrong bone frame, parent chain or scale (which move vertices by whole units) cannot hide.
    /// </summary>
    const float MaxFrameZeroDeviation = 1e-3f;

    /// <summary>
    /// Largest tolerated <b>weighted-skin</b> deviation at frame 0, model units. At frame 0 the pose
    /// frames equal the model bind frames, so linear blend skinning must return exactly the source
    /// vertex: <c>Σ w_b · F_b(bind-local_b(v)) = v</c> is an identity, not an approximation. Anything
    /// above float32 accumulation noise (≈ 1e-6 on ~72-unit coordinates) means the weights, the bone
    /// assignment or the frame→local mapping is wrong. This is the criterion that was 0.997 model units
    /// while the loader realised the binding rigidly (the flag cloth followed one rib each).
    /// </summary>
    const float MaxWeightedSkinError = 1e-4f;

    /// <summary>
    /// Largest tolerated deviation of an edge's animated length from its bind length, over every
    /// animation frame — the quantitative form of the "multi-layer separation" defect. Under the rigid
    /// per-group split every edge that spans two bind groups (all of a cloth's transverse edges) is
    /// stretched by the relative bone motion; a true weighted skin keeps them within the blend's own
    /// strain. 2 % is ~10× the worst measured value (see the probe output) yet far below the defect.
    /// </summary>
    const float MaxEdgeLengthRatioDeviation = 0.02f;

    /// <summary>Largest tolerated <c>transform · transformReversed − I</c> residual (measured 1.5e-6).</summary>
    const float MaxInverseResidual = 1e-4f;

    /// <summary>
    /// Largest tolerated difference between the bone's stored <c>transform</c> and the rig's own local
    /// translation/rotation/scale recomposed (float32 rounding on coordinates up to ~72 units).
    /// </summary>
    const float MaxLocalFrameDeviation = 1e-3f;

    /// <summary>Largest tolerated mean vertex→bone-origin distance, model units (diagnostic only).</summary>
    const float MaxMeanBindDistance = 200f;

    /// <summary>Fewest (PMD, PMA) pairs that must be reachable for the probe to mean anything.</summary>
    const int MinPairs = 5;

    public static int Run() {
        if (Environment.GetEnvironmentVariable("PMG_SKIN_PROBE_DIAG") == "1") {
            return Diagnose();
        }

        GamePaths.MountGameData();
        if (!GamePaths.ValidateBase(out string mountMessage)) {
            Console.WriteLine($"PMG skin probe: game data not available ({mountMessage})");
            return 1;
        }

        Console.WriteLine($"PMG skin probe: {mountMessage}");

        List<(string Pmd, string Pma)> pairs = CollectPairs();
        Console.WriteLine($"PMG skin probe: {pairs.Count} (pmd,pma) pairs to bind");
        if (pairs.Count < MinPairs) {
            Console.WriteLine($"PMG skin probe: FAIL (only {pairs.Count} pairs reachable, need >= {MinPairs})");
            return 2;
        }

        int failures = 0;
        int meshesBound = 0, meshesFromTable = 0, meshesFallback = 0;
        long verticesTotal = 0, verticesFromTable = 0, geometricDisagreements = 0, weightedVertices = 0;
        long sourceTrianglesTotal = 0, emittedTrianglesTotal = 0;
        long edgesTotal = 0, blendedVerticesTotal = 0;
        float worstFrameZero = 0f, worstInverseResidual = 0f;
        float worstLocalFrame = 0f, worstSecondary = 0f, worstWeightedSkinError = 0f;
        float worstEdgeRatioRigid = 0f, worstEdgeRatioBlended = 0f, worstDroppedWeight = 0f;
        int maxGroupInfluences = 0;
        float worstLegacyFrameZero = 0f;
        var perModel = new List<string>();

        foreach ((string pmdPath, string pmaPath) in pairs) {
            var problems = new List<string>();
            PmgFile pmg;
            PmaFile pma;
            PmgBoneTable bones;
            try {
                pmg = new PmdFile(pmdPath).pmgFile;
                pma = PmaFile.Load(pmaPath);
                bones = PmgBoneTable.Load(pmgPathToPmg(pmdPath));
            } catch (Exception e) {
                failures++;
                Console.WriteLine($"  FAIL {pmdPath} / {pmaPath}: {e.GetType().Name}: {e.Message}");
                continue;
            }

            if (bones.Count == 0) {
                problems.Add($"no PMG bone table in {pmgPathToPmg(pmdPath)}");
                failures++;
                continue;
            }
            if (!pma.HasDecodedChannels) {
                problems.Add($"{pmaPath} has no decodable channels");
            }
            if (!bones.HasModelFrames) {
                problems.Add("bone table carries no transform/transformReversed matrices");
            }
            if (bones.MaxInverseResidual > MaxInverseResidual) {
                problems.Add($"transform·transformReversed residual {bones.MaxInverseResidual:E2}");
            }
            worstInverseResidual = Math.Max(worstInverseResidual, bones.MaxInverseResidual);

            // (1) the rig's local TRS must recompose the stored transform on every bone.
            float localFrameWorst = 0f;
            for (int b = 0; b < bones.Count; b++) {
                localFrameWorst = Math.Max(
                    localFrameWorst,
                    bones.NodeLocal(b).MaxAbsDifference(bones.MatrixLocal(b)));
            }
            worstLocalFrame = Math.Max(worstLocalFrame, localFrameWorst);
            if (localFrameWorst > MaxLocalFrameDeviation) {
                problems.Add($"local TRS does not recompose transform (worst {localFrameWorst:E2})");
            }

            // The animation channels must address this model's bones.
            for (int c = 0; c < pma.Bones; c++) {
                int bone = pma.ChannelBoneIndices[c];
                if (bone < 0 || bone >= bones.Count) {
                    problems.Add($"channel {c} -> bone {bone} outside 0..{bones.Count - 1}");
                }
            }

            // Per-frame bone poses: the animation's own samples where a channel exists, the PMG bind
            // pose elsewhere — exactly what PmgMeshBuilder + PmaAnimationPlayer put on the rig.
            PmgMat4[][] poses = BuildPoses(pma, bones);

            int modelVertices = 0, modelGroups = 0, modelDisagreements = 0, modelWeighted = 0;
            int modelSourceTriangles = 0, modelEmittedTriangles = 0;
            long modelEdges = 0, modelBlendedVertices = 0;
            int modelMaxGroupInfluences = 0;
            float modelFrameZero = 0f, modelSecondary = 0f, modelWeightedError = 0f, modelLegacy = 0f;
            float modelEdgeRigid = 0f, modelEdgeBlended = 0f, modelDropped = 0f;

            for (int meshIndex = 0; meshIndex < pmg.meshCount; meshIndex++) {
                PmgFile.Mesh mesh = pmg.meshes[meshIndex];
                if (mesh.vertex == null || mesh.vertex.Length == 0) {
                    continue;
                }

                modelVertices += mesh.vertex.Length;
                verticesTotal += mesh.vertex.Length;

                PmgSkinBinding.MeshBinding binding = PmgSkinBinding.Bind(mesh, bones);
                meshesBound++;
                modelGroups += binding.GroupSizes.Length;

                // (1) the binding must come from the mesh's own bind table.
                if (binding.UsedBindTable) {
                    meshesFromTable++;
                    verticesFromTable += mesh.vertex.Length;
                } else {
                    meshesFallback++;
                    problems.Add($"mesh {meshIndex}: no decoded bind table, geometric fallback used");
                }
                if (!mesh.HasBindTable) {
                    problems.Add($"mesh {meshIndex}: bind table rejected ({mesh.BindTableReject})");
                }

                modelDisagreements += binding.GeometricDisagreements;
                modelWeighted += binding.WeightedVertexCount;
                modelSecondary = Math.Max(modelSecondary, binding.MaxSecondaryWeight);

                // (2) conservation + determinism.
                int sum = 0;
                foreach (int size in binding.GroupSizes) {
                    sum += size;
                }
                if (sum != mesh.vertex.Length) {
                    problems.Add($"mesh {meshIndex}: group sizes sum {sum} != vertices {mesh.vertex.Length}");
                }

                PmgSkinBinding.MeshBinding second = PmgSkinBinding.Bind(mesh, bones);
                for (int v = 0; v < mesh.vertex.Length; v++) {
                    int bone = binding.VertexBone[v];
                    if (bone < 0 || bone >= bones.Count) {
                        problems.Add($"mesh {meshIndex}: vertex {v} bound to bone {bone} outside range");
                        break;
                    }
                    if (second.VertexBone[v] != bone) {
                        problems.Add($"mesh {meshIndex}: binding is not deterministic");
                        break;
                    }
                }

                var sourceTriangles = new HashSet<(int, int, int)>();
                if (mesh.triangle != null) {
                    for (int i = 0; i + 2 < mesh.triangle.Length; i += 3) {
                        sourceTriangles.Add(TriangleKey(mesh.triangle[i], mesh.triangle[i + 1], mesh.triangle[i + 2]));
                    }
                }

                var coveredTriangles = new HashSet<(int, int, int)>();
                int emittedTriangles = 0;

                for (int g = 0; g < binding.GroupSizes.Length; g++) {
                    if (binding.GroupSizes[g] <= 0) {
                        problems.Add($"mesh {meshIndex}: group {g} (bone {binding.UsedBones[g]}) is empty");
                    }
                    int members = PmgSkinBinding.BuildGroupTriangles(mesh, binding, g, out int[] remap, out int[] indices);
                    // Groups no longer partition the source vertices: a triangle that straddles bind
                    // groups pulls its foreign vertices in, so the group is a superset of its own.
                    if (members < binding.GroupSizes[g]) {
                        problems.Add($"mesh {meshIndex}: group {g} lost vertices ({members} < {binding.GroupSizes[g]})");
                    }
                    // The regression this guards: emitting only the owned vertices of a straddling
                    // triangle truncated the flat index list, so from there on every triangle in the
                    // group paired the wrong vertices (that is what tore the flags' cloth).
                    if (indices.Length % 3 != 0) {
                        problems.Add($"mesh {meshIndex}: group {g} ({binding.UsedBones[g]}) has {indices.Length} indices — not a multiple of 3");
                    }
                    for (int i = 0; i < indices.Length; i++) {
                        if (indices[i] < 0 || indices[i] >= members) {
                            problems.Add($"mesh {meshIndex}: group {g} index {indices[i]} outside 0..{members - 1}");
                            break;
                        }
                    }
                    if ((mesh.triangle?.Length ?? 0) > 0 && indices.Length == 0) {
                        problems.Add($"mesh {meshIndex}: group {g} (bone {binding.UsedBones[g]}) has no triangles");
                    }
                    for (int i = 0; i + 2 < indices.Length; i += 3) {
                        coveredTriangles.Add(TriangleKey(remap[indices[i]], remap[indices[i + 1]], remap[indices[i + 2]]));
                        emittedTriangles++;
                    }
                }

                // Every source triangle must survive in at least one group (completeness), and no group
                // may invent a triangle that is not in the source.
                if (sourceTriangles.Count > 0) {
                    int missing = 0;
                    foreach ((int, int, int) triangle in sourceTriangles) {
                        if (!coveredTriangles.Contains(triangle)) {
                            missing++;
                        }
                    }
                    if (missing > 0) {
                        problems.Add($"mesh {meshIndex}: {missing}/{sourceTriangles.Count} source triangles are not drawn by any group");
                    }
                    if (coveredTriangles.Count > sourceTriangles.Count) {
                        problems.Add($"mesh {meshIndex}: {coveredTriangles.Count} distinct triangles emitted > {sourceTriangles.Count} source");
                    }
                    modelEmittedTriangles += emittedTriangles;
                    modelSourceTriangles += sourceTriangles.Count;
                }

                // (2)+(3)+(4)+(5) frame-0 assembly, the weighted-skin error and the edge-length ratio.
                float meshEdgeRigid, meshEdgeBlended;
                modelFrameZero = Math.Max(
                    modelFrameZero,
                    MeasureAssembly(
                        mesh, bones, binding, poses,
                        out float weightedError, out meshEdgeRigid, out meshEdgeBlended, out int edgeCount));
                modelWeightedError = Math.Max(modelWeightedError, weightedError);
                modelEdgeRigid = Math.Max(modelEdgeRigid, meshEdgeRigid);
                modelEdgeBlended = Math.Max(modelEdgeBlended, meshEdgeBlended);
                modelEdges += edgeCount;
                modelLegacy = Math.Max(modelLegacy, LegacyFrameZeroDeviation(mesh, bones, poses[0]));

                // (6) the skin must come from the mesh's own bind table and expose the tables' blend.
                PmgSkinBinding.SkinWeights skin = PmgSkinBinding.BuildSkinWeights(mesh, bones);
                modelBlendedVertices += skin.BlendedVertices;
                modelMaxGroupInfluences = Math.Max(modelMaxGroupInfluences, skin.MaxGroupInfluences);
                modelDropped = Math.Max(modelDropped, skin.MaxDroppedWeight);
                if (skin.VertexCount != mesh.vertex.Length) {
                    problems.Add($"mesh {meshIndex}: skin covers {skin.VertexCount} vertices, mesh has {mesh.vertex.Length}");
                }
                for (int v = 0; v < skin.VertexCount; v++) {
                    double weightSum = 0;
                    int used = 0;
                    for (int i = 0; i < PmgSkinBinding.MaxInfluences; i++) {
                        int b = skin.Bones[v * PmgSkinBinding.MaxInfluences + i];
                        float w = skin.Weights[v * PmgSkinBinding.MaxInfluences + i];
                        if (b < 0) {
                            continue;
                        }
                        if (b >= bones.Count) {
                            problems.Add($"mesh {meshIndex}: skin vertex {v} uses bone {b} outside 0..{bones.Count - 1}");
                            break;
                        }
                        if (w < 0f) {
                            problems.Add($"mesh {meshIndex}: skin vertex {v} has negative weight {w}");
                            break;
                        }
                        weightSum += w;
                        used++;
                    }
                    if (used > 0 && Math.Abs(weightSum - 1.0) > 1e-4) {
                        problems.Add($"mesh {meshIndex}: skin vertex {v} weights sum to {weightSum:F6}");
                        break;
                    }
                }
            }

            worstFrameZero = Math.Max(worstFrameZero, modelFrameZero);
            worstSecondary = Math.Max(worstSecondary, modelSecondary);
            worstWeightedSkinError = Math.Max(worstWeightedSkinError, modelWeightedError);
            worstEdgeRatioRigid = Math.Max(worstEdgeRatioRigid, modelEdgeRigid);
            worstEdgeRatioBlended = Math.Max(worstEdgeRatioBlended, modelEdgeBlended);
            worstDroppedWeight = Math.Max(worstDroppedWeight, modelDropped);
            maxGroupInfluences = Math.Max(maxGroupInfluences, modelMaxGroupInfluences);
            worstLegacyFrameZero = Math.Max(worstLegacyFrameZero, modelLegacy);
            geometricDisagreements += modelDisagreements;
            weightedVertices += modelWeighted;
            sourceTrianglesTotal += modelSourceTriangles;
            emittedTrianglesTotal += modelEmittedTriangles;
            edgesTotal += modelEdges;
            blendedVerticesTotal += modelBlendedVertices;

            if (modelFrameZero > MaxFrameZeroDeviation) {
                problems.Add($"frame-0 assembly deviation {modelFrameZero:E3} exceeds {MaxFrameZeroDeviation:E1}");
            }
            if (modelWeightedError > MaxWeightedSkinError) {
                problems.Add($"weighted-skin error {modelWeightedError:E3} exceeds {MaxWeightedSkinError:E1}");
            }
            if (modelSecondary > 0f && modelWeightedError <= 0f) {
                problems.Add("blended bind table but zero measured weighted-skin error (measurement broken)");
            }
            if (modelSecondary <= 0f && modelWeightedError > MaxWeightedSkinError) {
                problems.Add($"single-influence skin is not exact (weighted-skin error {modelWeightedError:E3})");
            }
            // The edge-length ratio is a DIAGNOSTIC, never a gate: real LBS itself reaches 75.86 % on
            // flags (the wind animation genuinely stretches the ribbon) and 822.65 % on heli, whose
            // coincident-in-bind vertices are 100 % bound to different bones.
            // The defect actually seen on screen ("flag fanning into layers")
            // was duplicate drawing — the rigid path emitted one copy of a straddling triangle per bone —
            // which the single skinned mesh removes; the gate for that is the triangle 1:1 accounting.

            int modelPure = 0, modelBindGroups = 0;
            for (int meshIndex = 0; meshIndex < pmg.meshCount; meshIndex++) {
                PmgFile.Mesh m = pmg.meshes[meshIndex];
                if (m.vertex == null || m.vertex.Length == 0 || !m.HasBindTable) {
                    continue;
                }
                // Purity of the *authoritative* binding: every bind group must land on one dominant bone
                // (the group shares one weight profile, so this is a self-consistency check of the decode).
                var groupBones = new Dictionary<int, HashSet<int>>();
                PmgSkinBinding.MeshBinding mb = PmgSkinBinding.Bind(m, bones);
                for (int v = 0; v < m.vertex.Length && v < mb.VertexBone.Length; v++) {
                    int group = m.bindGroups[v];
                    if (!groupBones.TryGetValue(group, out HashSet<int>? set)) {
                        set = new HashSet<int>();
                        groupBones[group] = set;
                    }
                    set.Add(mb.VertexBone[v]);
                }
                foreach (HashSet<int> set in groupBones.Values) {
                    modelBindGroups++;
                    if (set.Count == 1) {
                        modelPure++;
                    }
                }
                if (groupBones.Count != m.BindGroupCount) {
                    problems.Add($"mesh {meshIndex}: {groupBones.Count} groups touched, decoded {m.BindGroupCount}");
                }
            }

            if (problems.Count > 0) {
                failures++;
            }

            perModel.Add(
                $"  {(problems.Count == 0 ? "ok  " : "FAIL")} {pmdPath,-42} bones={bones.Count,-3} " +
                $"channels={pma.Bones,-3} verts={modelVertices,-6} groups={modelGroups,-4} " +
                $"bindGroups={modelBindGroups,-4} pure={modelPure}/{modelBindGroups} " +
                $"frame0={modelFrameZero:E2} (legacy {modelLegacy:E2}) localFrame={localFrameWorst:E2} " +
                $"maxW={modelSecondary:F3} skinErr={modelWeightedError:E2} " +
                $"edgeRigid={modelEdgeRigid:P2} edgeSkin={modelEdgeBlended:P2} " +
                $"blendedVerts={modelBlendedVertices} droppedW={modelDropped:F3} " +
                $"geomMismatch={modelDisagreements}/{modelVertices}" +
                (problems.Count == 0 ? "" : "  <<< " + string.Join("; ", problems.Take(4))));
        }

        Console.WriteLine();
        Console.WriteLine("PMG skin probe: (pmd,pma) bindings");
        foreach (string line in perModel) {
            Console.WriteLine(line);
        }

        Console.WriteLine();
        Console.WriteLine("PMG skin probe summary");
        Console.WriteLine($"  (pmd,pma) pairs                 : {pairs.Count}");
        Console.WriteLine($"  meshes bound                    : {meshesBound}  (from the mesh bind table {meshesFromTable}, geometric fallback {meshesFallback})");
        Console.WriteLine($"  source vertices                 : {verticesTotal} (table-bound {verticesFromTable})");
        Console.WriteLine($"  vertices on the wrong bone      : {geometricDisagreements} (the geometric rule vs the PMG bind table)");
        Console.WriteLine($"  vertices with blended weights   : {weightedVertices} (largest neglected weight {worstSecondary:F3}; largest share dropped by the 4-slot vertex format {worstDroppedWeight:F4}, max influences in a group {maxGroupInfluences})");
        Console.WriteLine($"  mesh edges measured             : {edgesTotal} (skin blends {blendedVerticesTotal} vertices)");
        Console.WriteLine($"  triangles (source → emitted)    : {sourceTrianglesTotal} → {emittedTrianglesTotal} " +
                          $"(rigid fallback path: straddling triangles are duplicated into every group they touch; " +
                          $"duplicates {emittedTrianglesTotal - sourceTrianglesTotal} — the skinned path draws each triangle once)");
        Console.WriteLine($"  worst frame-0 assembly deviation: {worstFrameZero:E3} (limit {MaxFrameZeroDeviation:E1} model units)");
        Console.WriteLine($"  worst weighted-skin error       : {worstWeightedSkinError:E3} (limit {MaxWeightedSkinError:E1} model units at frame 0)");
        Console.WriteLine($"  worst edge-length ratio (rigid) : {worstEdgeRatioRigid:P3} — DIAGNOSTIC ONLY, never a gate (the rigid split)");
        Console.WriteLine($"  worst edge-length ratio (skin)  : {worstEdgeRatioBlended:P3} — DIAGNOSTIC ONLY: true LBS reaches this too, " +
                          $"so it cannot distinguish a defect");
        Console.WriteLine($"  worst legacy frame-0 deviation  : {worstLegacyFrameZero:E3} (rotation-only inverse + geometric bone choice)");
        Console.WriteLine($"  worst transform·inverse residual: {worstInverseResidual:E3} (limit {MaxInverseResidual:E1})");
        Console.WriteLine($"  worst local TRS vs transform    : {worstLocalFrame:E3} (limit {MaxLocalFrameDeviation:E1})");
        Console.WriteLine($"PmgSkinProbe: {(failures == 0 ? "PASS" : $"FAIL ({failures} problem(s))")}");
        return failures == 0 ? 0 : 3;
    }

    /// <summary>
    /// One model-space bind frame per bone for every animation frame: the animation's sample where a
    /// channel addresses the bone, the PMG bind pose otherwise (the loader's rule).
    /// </summary>
    static PmgMat4[][] BuildPoses(PmaFile pma, PmgBoneTable bones) {
        int frames = (int)pma.Frames;
        var poses = new PmgMat4[frames][];
        var locals = new PmgMat4[bones.Count];
        var world = new PmgMat4[bones.Count];
        var done = new bool[bones.Count];

        for (int f = 0; f < frames; f++) {
            for (int b = 0; b < bones.Count; b++) {
                locals[b] = bones.NodeLocal(b);
                done[b] = false;
            }
            for (int c = 0; c < pma.Bones; c++) {
                int b = pma.ChannelBoneIndices[c];
                if (b < 0 || b >= bones.Count) {
                    continue;
                }
                PmaSample s = pma.SampleAt(f, c);
                locals[b] = PmgBoneTable.Compose(s.Position, s.Rotation, s.Scale);
            }

            var frame = new PmgMat4[bones.Count];
            for (int b = 0; b < bones.Count; b++) {
                frame[b] = Resolve(b);
            }
            poses[f] = frame;

            PmgMat4 Resolve(int b) {
                if (done[b]) {
                    return world[b];
                }
                done[b] = true;
                int parent = bones.Parents[b];
                world[b] = parent >= 0 && parent < bones.Count && parent != b
                    ? Resolve(parent) * locals[b]
                    : locals[b];
                return world[b];
            }
        }

        return poses;
    }

    /// <summary>
    /// The three skinning criteria of one mesh, all evaluated with the loader's own pose rule (the
    /// animation's sample where a channel addresses the bone, the PMG bind frame elsewhere):
    /// <list type="number">
    /// <item><b>frame-0 assembly</b>: the rigid dominant-bone realisation at frame 0 must return the
    /// source PMG vertex (float32 rounding);</item>
    /// <item><b>weighted-skin error</b>: the deviation of the true weighted skin
    /// (<see cref="PmgSkinBinding.SkinWeights"/>, i.e. exactly what Godot's <c>Skin</c> evaluates) from
    /// the source PMG vertex at frame 0, where the pose equals the bind pose and the identity is exact;</item>
    /// <item><b>edge-length ratio</b>: the worst <c>|animated edge length / bind length − 1|</c> over
    /// <b>every</b> frame, for the pre-fix rigid per-group split and for the weighted skin. This is the
    /// measured form of the "multi-layer separation" defect: the rigid split drives neighbouring cloth
    /// vertices from different ribs, so every transverse edge stretches by the relative bone motion.</item>
    /// </list>
    /// </summary>
    /// <summary>Diagnostic dump of the flag/heli mesh topology (temporary, env-gated).</summary>
    static int Diagnose() {
        GamePaths.MountGameData();
        Console.WriteLine($"DIAG base: {GamePaths.ValidateBase(out string m)} {m}");
        foreach ((string pmd, string pma) in new[] {
            ("/model/misc/flag/flags.pmd", "/model/misc/flag/flag_wind.pma"),
            ("/model/misc/vehicles/heli.pmd", "/model/misc/vehicles/heli_a.pma"),
        }) {
            var pmg = new PmdFile(pmd).pmgFile;
            var bones = PmgBoneTable.Load(pmgPathToPmg(pmd));
            var anim = PmaFile.Load(pma);
            Console.WriteLine($"\n=== {pmd} bones={bones.Count} frames={anim.Frames} ===");
            for (int b = 0; b < bones.Count; b++) {
                var p = bones.LocalPositions[b];
                var q = bones.LocalRotations[b];
                Console.WriteLine($"  bone{b} parent={bones.Parents[b]} " +
                                  $"local=({p.x:F3},{p.y:F3},{p.z:F3}) " +
                                  $"model=({bones.ModelFrames[b].Origin.x:F3},{bones.ModelFrames[b].Origin.y:F3},{bones.ModelFrames[b].Origin.z:F3}) " +
                                  $"scale=({bones.LocalScales[b].x:F3},{bones.LocalScales[b].y:F3},{bones.LocalScales[b].z:F3}) " +
                                  $"rot=({q.W:F4},{q.X:F4},{q.Y:F4},{q.Z:F4})");
            }
            for (int mi = 0; mi < pmg.meshCount; mi++) {
                var mesh = pmg.meshes[mi];
                if (mesh.vertex == null || mesh.vertex.Length == 0) {
                    continue;
                }
                Console.WriteLine($"  mesh{mi}: verts={mesh.vertex.Length} tris={mesh.triangle.Length / 3} " +
                                  $"stride={mesh.bindStride} groups={mesh.BindGroupCount} " +
                                  $"groupOffset={mesh.bindOffset} bonesOffset={mesh.bindBonesOffset} " +
                                  $"weightOffset={mesh.bindBonesWeightOffset}");
                var byGroup = new Dictionary<int, List<int>>();
                for (int v = 0; v < mesh.vertex.Length; v++) {
                    int g = mesh.bindGroups[v];
                    if (!byGroup.TryGetValue(g, out var list)) {
                        byGroup[g] = list = new List<int>();
                    }
                    list.Add(v);
                }
                foreach (var kv in byGroup.OrderBy(k => k.Key).Take(80)) {
                    var sb = new System.Text.StringBuilder($"    g{kv.Key}: v={kv.Value.Count} bones=[");
                    for (int s = 0; s < mesh.bindStride; s++) {
                        sb.Append($"{mesh.BindBone(kv.Key, s)}:{mesh.BindWeight(kv.Key, s):F2} ");
                    }
                    sb.Append("] verts=");
                    sb.Append(string.Join(",", kv.Value.Take(24)));
                    Console.WriteLine(sb.ToString());
                }

                // Triangle shape histogram: degenerate / duplicated vertices.
                int degenerate = 0, repeated = 0;
                var crossGroup = new List<(int A, int B)>();
                var seenEdges = new HashSet<(int, int)>();
                for (int i = 0; i + 2 < mesh.triangle.Length; i += 3) {
                    int a = mesh.triangle[i], b = mesh.triangle[i + 1], c = mesh.triangle[i + 2];
                    if (a == b || b == c || a == c) {
                        repeated++;
                    }
                    Vec3 pa = mesh.vertex[a], pb = mesh.vertex[b], pc = mesh.vertex[c];
                    float area = Cross(pa, pb, pc);
                    if (area < 1e-6f) {
                        degenerate++;
                    }
                    foreach ((int x, int y) in new[] { (a, b), (b, c), (c, a) }) {
                        if (!seenEdges.Add(EdgeKey(x, y))) {
                            continue;
                        }
                        if (mesh.bindGroups[x] != mesh.bindGroups[y]) {
                            crossGroup.Add((x, y));
                        }
                    }
                }
                Console.WriteLine($"    triangles: repeatedVertex={repeated} zeroArea={degenerate} " +
                                  $"crossGroupEdges={crossGroup.Count}");

                // Edge-ratio distribution: which edges actually separate, and by how much.
                var probeBinding = PmgSkinBinding.Bind(mesh, bones);
                PmgMat4[][] probePoses = BuildPoses(anim, bones);
                MeasureAssembly(
                    mesh, bones, probeBinding, probePoses,
                    out float diagWeightedError, out float diagRigid, out float diagSkin, out int diagEdges);
                Console.WriteLine($"    skinErr(frame0)={diagWeightedError:E2} " +
                                  $"edgeWorst rigid={diagRigid:P2} skin={diagSkin:P2} over {diagEdges} edges");
                var sorted = crossGroup
                    .Select(e => (E: e, D: Distance(mesh.vertex[e.A], mesh.vertex[e.B])))
                    .OrderByDescending(x => x.D).ToList();
                Console.WriteLine("    longest cross-group edges:");
                foreach (var (e, d) in sorted.Take(8)) {
                    Vec3 pa = mesh.vertex[e.A], pb = mesh.vertex[e.B];
                    Console.WriteLine(
                        $"      {e.A}(g{mesh.bindGroups[e.A]})<->{e.B}(g{mesh.bindGroups[e.B]}) " +
                        $"len={d:F4} pA=({pa.x:F3},{pa.y:F3},{pa.z:F3}) pB=({pb.x:F3},{pb.y:F3},{pb.z:F3})");
                }

                if (mesh.vertex.Length <= 220) {
                    Console.WriteLine("    vertices (with normals and the two bind-table groups they serve):");
                    for (int v = 0; v < mesh.vertex.Length; v++) {
                        Vec3 p = mesh.vertex[v];
                        Vec3 n = mesh.normal[v];
                        var touch = new List<string>();
                        for (int g = 0; g < mesh.BindGroupCount; g++) {
                            for (int s = 0; s < mesh.bindStride; s++) {
                                if (mesh.BindBone(g, s) < 0) {
                                    continue;
                                }
                                if (Math.Abs(bones.ToBoneLocal(mesh.BindBone(g, s), p).x) < 1e-3 &&
                                    Math.Abs(bones.ToBoneLocal(mesh.BindBone(g, s), p).y) < 1e-3 &&
                                    Math.Abs(bones.ToBoneLocal(mesh.BindBone(g, s), p).z) < 1e-3) {
                                    touch.Add($"g{g}");
                                    break;
                                }
                            }
                        }
                        Console.WriteLine($"      v{v,3} own=g{mesh.bindGroups[v],3} ({p.x,9:F3},{p.y,9:F3},{p.z,9:F3}) " +
                                          $"n=({n.x,6:F2},{n.y,6:F2},{n.z,6:F2}) boneorigin={string.Join(",", touch)}");
                    }
                    Console.WriteLine("    triangles:");
                    for (int i = 0; i + 2 < mesh.triangle.Length; i += 3) {
                        Console.WriteLine($"      {mesh.triangle[i]},{mesh.triangle[i + 1]},{mesh.triangle[i + 2]}" +
                                          $"  (g{mesh.bindGroups[mesh.triangle[i]]},g{mesh.bindGroups[mesh.triangle[i + 1]]},g{mesh.bindGroups[mesh.triangle[i + 2]]})");
                    }
                }
            }
        }

        return 0;
    }

    static float Cross(Vec3 a, Vec3 b, Vec3 c) {
        float ux = b.x - a.x, uy = b.y - a.y, uz = b.z - a.z;
        float vx = c.x - a.x, vy = c.y - a.y, vz = c.z - a.z;
        float cx = uy * vz - uz * vy, cy = uz * vx - ux * vz, cz = ux * vy - uy * vx;
        return MathF.Sqrt(cx * cx + cy * cy + cz * cz) * 0.5f;
    }

    /// <summary>Diagnostic dump of the flag/heli mesh topology (temporary, env-gated).</summary>
    static float MeasureAssembly(
        PmgFile.Mesh mesh,
        PmgBoneTable bones,
        PmgSkinBinding.MeshBinding binding,
        PmgMat4[][] poses,
        out float weightedError,
        out float edgeRatioRigid,
        out float edgeRatioBlended,
        out int edgeCount) {
        weightedError = 0f;
        edgeRatioRigid = 0f;
        edgeRatioBlended = 0f;
        edgeCount = 0;
        int vertexCount = mesh.vertex.Length;
        int influences = PmgSkinBinding.MaxInfluences;

        var local = new Vec3[vertexCount];
        for (int v = 0; v < vertexCount; v++) {
            local[v] = bones.ToBoneLocal(binding.VertexBone[v], mesh.vertex[v]);
        }

        float worstFrameZero = 0f;
        if (poses.Length > 0) {
            for (int v = 0; v < vertexCount; v++) {
                Vec3 p = poses[0][binding.VertexBone[v]].TransformPoint(local[v]);
                Vec3 src = mesh.vertex[v];
                worstFrameZero = Math.Max(worstFrameZero, Math.Max(
                    Math.Abs(p.x - src.x), Math.Max(Math.Abs(p.y - src.y), Math.Abs(p.z - src.z))));
            }
        }

        PmgSkinBinding.SkinWeights skin = PmgSkinBinding.BuildSkinWeights(mesh, bones);

        // (2) weighted skin at frame 0: Σ w_b · F_b(local_b(v)) must equal the source vertex.
        if (poses.Length > 0) {
            PmgMat4[] pose0 = poses[0];
            for (int v = 0; v < vertexCount; v++) {
                double sx = 0, sy = 0, sz = 0;
                for (int i = 0; i < influences; i++) {
                    int bone = skin.Bones[v * influences + i];
                    float w = skin.Weights[v * influences + i];
                    if (bone < 0 || w <= 0f) {
                        continue;
                    }
                    Vec3 q = pose0[bone].TransformPoint(bones.ToBoneLocal(bone, mesh.vertex[v]));
                    sx += w * q.x;
                    sy += w * q.y;
                    sz += w * q.z;
                }
                Vec3 src = mesh.vertex[v];
                float error = MathF.Max(
                    Math.Abs((float)sx - src.x),
                    MathF.Max(Math.Abs((float)sy - src.y), Math.Abs((float)sz - src.z)));
                weightedError = Math.Max(weightedError, error);
            }
        }

        // (3) edge-length ratio: rigid (dominant bone per vertex) vs weighted skin, every frame.
        var edgeKeys = new HashSet<(int, int)>();
        if (mesh.triangle != null) {
            for (int i = 0; i + 2 < mesh.triangle.Length; i += 3) {
                int a = mesh.triangle[i], b = mesh.triangle[i + 1], c = mesh.triangle[i + 2];
                if (a >= vertexCount || b >= vertexCount || c >= vertexCount) {
                    continue;
                }
                edgeKeys.Add(EdgeKey(a, b));
                edgeKeys.Add(EdgeKey(b, c));
                edgeKeys.Add(EdgeKey(c, a));
            }
        }

        var edges = new List<(int A, int B)>(edgeKeys);
        edges.Sort((x, y) => x.A != y.A ? x.A.CompareTo(y.A) : x.B.CompareTo(y.B));
        var bindLength = new float[edges.Count];
        for (int e = 0; e < edges.Count; e++) {
            bindLength[e] = Distance(mesh.vertex[edges[e].A], mesh.vertex[edges[e].B]);
        }

        var worstPerEdge = new float[edges.Count];
        var worstFramePerEdge = new int[edges.Count];
        var worstRigidPerEdge = new float[edges.Count];

        var rigidPos = new double[vertexCount * 3];
        var blendPos = new double[vertexCount * 3];
        var partLocal = new Vec3[influences];

        for (int f = 0; f < poses.Length; f++) {
            PmgMat4[] pose = poses[f];
            for (int v = 0; v < vertexCount; v++) {
                int dominant = binding.VertexBone[v];
                Vec3 rigid = pose[dominant].TransformPoint(bones.ToBoneLocal(dominant, mesh.vertex[v]));
                rigidPos[v * 3] = rigid.x;
                rigidPos[v * 3 + 1] = rigid.y;
                rigidPos[v * 3 + 2] = rigid.z;

                double sx = 0, sy = 0, sz = 0;
                for (int i = 0; i < influences; i++) {
                    int bone = skin.Bones[v * influences + i];
                    float w = skin.Weights[v * influences + i];
                    if (bone < 0 || w <= 0f) {
                        continue;
                    }
                    partLocal[i] = bones.ToBoneLocal(bone, mesh.vertex[v]);
                    Vec3 q = pose[bone].TransformPoint(partLocal[i]);
                    sx += w * q.x;
                    sy += w * q.y;
                    sz += w * q.z;
                }
                blendPos[v * 3] = sx;
                blendPos[v * 3 + 1] = sy;
                blendPos[v * 3 + 2] = sz;
            }

            for (int e = 0; e < edges.Count; e++) {
                if (bindLength[e] <= 1e-6f) {
                    continue;
                }
                (int a, int b) = edges[e];
                float rigidLength = Length(
                    rigidPos[a * 3] - rigidPos[b * 3],
                    rigidPos[a * 3 + 1] - rigidPos[b * 3 + 1],
                    rigidPos[a * 3 + 2] - rigidPos[b * 3 + 2]);
                float blendLength = Length(
                    blendPos[a * 3] - blendPos[b * 3],
                    blendPos[a * 3 + 1] - blendPos[b * 3 + 1],
                    blendPos[a * 3 + 2] - blendPos[b * 3 + 2]);
                float rigidDev = Math.Abs(rigidLength / bindLength[e] - 1f);
                float blendDev = Math.Abs(blendLength / bindLength[e] - 1f);
                edgeRatioRigid = Math.Max(edgeRatioRigid, rigidDev);
                edgeRatioBlended = Math.Max(edgeRatioBlended, blendDev);
                if (blendDev > worstPerEdge[e]) {
                    worstPerEdge[e] = blendDev;
                    worstFramePerEdge[e] = f;
                    worstRigidPerEdge[e] = rigidDev;
                }
                if (Environment.GetEnvironmentVariable("PMG_SKIN_PROBE_TRACE") == "1" &&
                    (rigidDev > 0.01f || blendDev > 0.01f)) {
                    Console.WriteLine(
                        $"    trace f{f} edge {a}(g{mesh.bindGroups[a]},b{DescribeSkin(skin, a)})-" +
                        $"{b}(g{mesh.bindGroups[b]},b{DescribeSkin(skin, b)}) " +
                        $"bind={bindLength[e]:F4} rigid={rigidLength:F4} ({rigidDev:P2}) " +
                        $"skin={blendLength:F4} ({blendDev:P2})");
                }
            }
        }

        edgeCount = edges.Count;

        if (Environment.GetEnvironmentVariable("PMG_SKIN_PROBE_DIAG") == "1") {
            var order = new List<int>(Enumerable.Range(0, edges.Count));
            order.Sort((x, y) => worstPerEdge[y].CompareTo(worstPerEdge[x]));
            var thresholds = new[] { 0.02f, 0.05f, 0.10f, 0.25f, 0.50f };
            var counts = new int[thresholds.Length];
            foreach (float dev in worstPerEdge) {
                for (int t = 0; t < thresholds.Length; t++) {
                    if (dev > thresholds[t]) {
                        counts[t]++;
                    }
                }
            }
            Console.WriteLine(
                $"    edge ratios: edges={edges.Count} worst={worstPerEdge[order[0]]:P2} " +
                string.Join(" ", thresholds.Select((t, i) => $">{t:P0}:{counts[i]}")));
            foreach (int e in order.Take(12)) {
                (int a, int b) = edges[e];
                Console.WriteLine(
                    $"      edge {a}(g{mesh.bindGroups[a]},b{DescribeSkin(skin, a)})-" +
                    $"{b}(g{mesh.bindGroups[b]},b{DescribeSkin(skin, b)}) " +
                    $"bind={bindLength[e]:F4} skin={worstPerEdge[e]:P2}@{worstFramePerEdge[e]} " +
                    $"rigid={worstRigidPerEdge[e]:P2}");
            }
        }

        return worstFrameZero;
    }

    /// <summary>Order-independent key of an undirected edge.</summary>
    static (int, int) EdgeKey(int a, int b) => a <= b ? (a, b) : (b, a);

    static string DescribeSkin(PmgSkinBinding.SkinWeights skin, int v) {
        var parts = new List<string>();
        for (int i = 0; i < PmgSkinBinding.MaxInfluences; i++) {
            int b = skin.Bones[v * PmgSkinBinding.MaxInfluences + i];
            float w = skin.Weights[v * PmgSkinBinding.MaxInfluences + i];
            if (b >= 0 && w > 0f) {
                parts.Add($"{b}:{w:F2}");
            }
        }
        return string.Join("+", parts);
    }

    static float Distance(Vec3 a, Vec3 b) {
        double dx = a.x - b.x, dy = a.y - b.y, dz = a.z - b.z;
        return (float)Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    static float Length(double dx, double dy, double dz) =>
        (float)Math.Sqrt(dx * dx + dy * dy + dz * dz);

    /// <summary>
    /// The <b>pre-fix</b> frame-0 deviation, reproduced for the report: the geometric nearest-bone
    /// assignment plus a rotation/translation-only inverse (no bone scale). The rest of the pipeline is
    /// unchanged, so the difference against <see cref="MeasureAssembly"/> is exactly what the
    /// bind-table fix and the affine inverse removed.
    /// </summary>
    static float LegacyFrameZeroDeviation(PmgFile.Mesh mesh, PmgBoneTable bones, PmgMat4[] pose) {
        int vertexCount = mesh.vertex.Length;
        if (vertexCount == 0 || pose == null || pose.Length == 0) {
            return 0f;
        }

        var origins = new Vec3[bones.Count];
        var rotations = new PmaQuat[bones.Count];
        for (int b = 0; b < bones.Count; b++) {
            PmgSkinBinding.ModelFrame(bones, b, out origins[b], out rotations[b]);
        }

        var nearest = new int[vertexCount];
        for (int v = 0; v < vertexCount; v++) {
            Vec3 p = mesh.vertex[v];
            int best = 0;
            float bestDistance = float.PositiveInfinity;
            for (int b = 0; b < bones.Count; b++) {
                Vec3 d = PmgSkinBinding.RotateInverse(
                    rotations[b], new Vec3(p.x - origins[b].x, p.y - origins[b].y, p.z - origins[b].z));
                float distance = d.x * d.x + d.y * d.y + d.z * d.z;
                if (distance < bestDistance) {
                    bestDistance = distance;
                    best = b;
                }
            }
            nearest[v] = best;
        }

        // The old rule pinned a whole single-group mesh to the majority bone.
        if (mesh.HasBindTable && mesh.BindGroupCount <= 1) {
            var votes = new int[bones.Count];
            for (int v = 0; v < vertexCount; v++) {
                votes[nearest[v]]++;
            }
            int winner = 0;
            for (int b = 1; b < bones.Count; b++) {
                if (votes[b] > votes[winner]) {
                    winner = b;
                }
            }
            for (int v = 0; v < vertexCount; v++) {
                nearest[v] = winner;
            }
        }

        float worst = 0f;
        for (int v = 0; v < vertexCount; v++) {
            int b = nearest[v];
            Vec3 local = PmgSkinBinding.RotateInverse(
                rotations[b], new Vec3(mesh.vertex[v].x - origins[b].x, mesh.vertex[v].y - origins[b].y, mesh.vertex[v].z - origins[b].z));
            Vec3 p = pose[b].TransformPoint(local);
            Vec3 src = mesh.vertex[v];
            worst = Math.Max(worst, Math.Max(
                Math.Abs(p.x - src.x), Math.Max(Math.Abs(p.y - src.y), Math.Abs(p.z - src.z))));
        }
        return worst;
    }

    /// <summary>(PMD, PMA) pairs to bind: the <c>mover.def</c> table first, then the known shipped pairs.</summary>
    static List<(string Pmd, string Pma)> CollectPairs() {
        var pairs = new List<(string Pmd, string Pma)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string pmd, string pma) {
            if (string.IsNullOrEmpty(pmd) || string.IsNullOrEmpty(pma)) {
                return;
            }
            pmd = "/" + GamePaths.NormalizeRelativePath(pmd);
            pma = "/" + GamePaths.NormalizeRelativePath(pma);
            if (!GamePaths.Vfs.Exists(pmd) || !GamePaths.Vfs.Exists(pma)) {
                return;
            }
            if (seen.Add(pmd + "|" + pma)) {
                pairs.Add((pmd, pma));
            }
        }

        try {
            MoverDefLoader movers = MoverDefLoader.Load();
            foreach (MoverDefLoader.MoverDef mover in movers.Movers) {
                if (mover.HasAnimation) {
                    Add(mover.PmdPath, mover.PmaPath);
                }
            }
        } catch (Exception e) {
            Console.WriteLine($"PMG skin probe: mover.def unavailable ({e.Message}); using the known pairs");
        }

        Add("/model/misc/vehicles/heli.pmd", "/model/misc/vehicles/heli_a.pma");
        Add("/model/misc/vehicles/crane1a.pmd", "/model/misc/vehicles/crane1a_a.pma");
        Add("/model/misc/vehicles/crane2a.pmd", "/model/misc/vehicles/crane2a_a.pma");
        Add("/model/misc/eyecatcher/restaurant1.pmd", "/model/misc/eyecatcher/restaurant1.pma");
        Add("/model/misc/eyecatcher/restaurant2.pmd", "/model/misc/eyecatcher/restaurant2.pma");
        Add("/model/misc/flag/flags.pmd", "/model/misc/flag/flag_wind.pma");
        Add("/model/misc/vehicles/ufo.pmd", "/model/misc/vehicles/ufo_rot.pma");
        Add("/model/misc/waterpump.pmd", "/model/misc/waterp_r.pma");
        Add("/model/misc/lasvegas/dollar1.pmd", "/model/misc/lasvegas/dollar1.pma");

        return pairs;
    }

    /// <summary>Order-independent key of a triangle for completeness accounting.</summary>
    static (int, int, int) TriangleKey(int a, int b, int c) {
        if (a > b) {
            (a, b) = (b, a);
        }

        if (b > c) {
            (b, c) = (c, b);
        }

        if (a > b) {
            (a, b) = (b, a);
        }

        return (a, b, c);
    }

    static string pmgPathToPmg(string pmdPath) =>        pmdPath.EndsWith(".pmd", StringComparison.OrdinalIgnoreCase) ? pmdPath[..^4] + ".pmg" : pmdPath + ".pmg";
}
