using System;
using System.Collections.Generic;
using System.Linq;
using BusDriver.Core;
using BusDriver.Core.fs;

namespace BusDriver.Smoke;

/// <summary>
/// Verification probe for the <b>shipped</b> linear-blend skinning implementation
/// (<see cref="PmgSkinnedMesh"/>, the class <c>PmgSkinnedMeshInstance</c> renders through).
///
/// <para><b>Owner note.</b> This is the <c>skin-fix</c> teammate's own probe; the pre-existing
/// <c>PmgSkinProbe</c> is owned by the lead. It exists so the acceptance figures are produced by the
/// implementation's owner without touching the lead's file.</para>
///
/// <para><b>Criteria asserted (all over every animation frame).</b></para>
/// <list type="number">
/// <item><b>Main.</b> The shipped LBS output equals the <b>double-precision weighted reference</b>
/// <c>Σ_i w_i · M_i(pose) · (B_i · v)</c>, whose weights are re-derived here straight from the raw PMG
/// bind table (not through any shared helper) — limit <see cref="MaxShipVsReferenceError"/>. The same
/// reference measures the <b>pre-fix rigid</b> realisation (each vertex on its dominant bone), which is
/// what the old renderer produced; that figure is reported as the before value.</item>
/// <item>Frame-0 assembly: the shipped output must land on the source PMG geometry (1e-3).</item>
/// <item>Single-influence vertices are <b>bit-identical</b> to the pre-fix rigid output: error must be
/// exactly 0.</item>
/// <item>Weights are normalised (|Σ w − 1| ≤ <see cref="MaxWeightSumError"/>) and every vertex has at
/// least one non-zero influence.</item>
/// <item>Triangle de-duplication: the shipped path emits the source triangle list once
/// (<c>emitted == source</c>, duplicates 0); the pre-fix rigid split emitted the straddling triangles
/// once per group, which is the "layers" the author saw.</item>
/// </list>
/// </summary>
internal static class PmgSkinningProbe {
    /// <summary>
    /// Largest tolerated deviation of the shipped LBS output from the double-precision weighted
    /// reference, model units. The mesh is emitted as float32 at model coordinates up to ~72 units, so
    /// one ULP of the largest coordinate is ~7.6e-6; the pre-fix rigid realisation misses by 0.997.
    /// </summary>
    const float MaxShipVsReferenceError = 1e-5f;

    /// <summary>Largest tolerated frame-0 deviation from the source geometry (same limit as before).</summary>
    const float MaxFrameZeroDeviation = 1e-3f;

    /// <summary>Largest tolerated |Σ w − 1|.</summary>
    const float MaxWeightSumError = 1e-5f;

    const int MaxInfluences = PmgSkinnedMesh.MaxInfluences;
    const int MinPairs = 5;

    sealed class ModelResult {
        public string PmdPath = "";
        public int Bones;
        public int Meshes;
        public long Vertices;
        public long SkinnedMeshes;
        public long LbsInstances;
        public long RigidEquivalentInstances;
        public long WeightedVertices;
        public long SingleInfluenceVertices;
        public float ShipVsReference;
        public float RigidVsReference;
        public float FrameZero;
        public float SingleInfluenceError;
        public float WeightSumError;
        public long ZeroWeightVertices;
        public long SourceTriangles;
        public long ShipTriangles;
        public long RigidEmittedTriangles;
        public long CappedVertices;
        public float MaxDroppedWeight;
        public int MaxInfluencesUsed;
        public readonly List<string> Problems = new();
    }

    public static int Run() {
        GamePaths.MountGameData();
        if (!GamePaths.ValidateBase(out string mountMessage)) {
            Console.WriteLine($"PMG skinning probe: game data not available ({mountMessage})");
            return 1;
        }

        Console.WriteLine($"PMG skinning probe: {mountMessage}");

        List<(string Pmd, string Pma)> pairs = CollectPairs();
        Console.WriteLine($"PMG skinning probe: {pairs.Count} (pmd,pma) pairs");
        if (pairs.Count < MinPairs) {
            Console.WriteLine($"PMG skinning probe: FAIL (only {pairs.Count} pairs, need >= {MinPairs})");
            return 2;
        }

        var results = new List<ModelResult>();
        int failures = 0;

        foreach ((string pmdPath, string pmaPath) in pairs) {
            ModelResult r = new() { PmdPath = pmdPath };
            PmgFile pmg;
            PmaFile pma;
            PmgBoneTable bones;
            try {
                pmg = new PmdFile(pmdPath).pmgFile;
                pma = PmaFile.Load(pmaPath);
                bones = PmgBoneTable.Load(pmgPathToPmg(pmdPath));
            } catch (Exception e) {
                Console.WriteLine($"  FAIL {pmdPath}: {e.GetType().Name}: {e.Message}");
                failures++;
                continue;
            }

            if (bones.Count == 0) {
                r.Problems.Add($"no PMG bone table in {pmgPathToPmg(pmdPath)}");
            }
            if (!pma.HasDecodedChannels) {
                r.Problems.Add($"{pmaPath} has no decodable channels");
            }
            if (r.Problems.Count > 0) {
                failures++;
                results.Add(r);
                continue;
            }

            r.Bones = bones.Count;
            PmgMat4[][] poses = BuildPoses(pma, bones);

            for (int meshIndex = 0; meshIndex < pmg.meshCount; meshIndex++) {
                PmgFile.Mesh mesh = pmg.meshes[meshIndex];
                if (mesh.vertex == null || mesh.vertex.Length == 0) {
                    continue;
                }

                r.Meshes++;
                r.Vertices += mesh.vertex.Length;

                PmgSkinBinding.MeshBinding binding = PmgSkinBinding.Bind(mesh, bones);
                if (!mesh.HasBindTable) {
                    r.Problems.Add($"mesh {meshIndex}: no decoded bind table ({mesh.BindTableReject})");
                }

                PmgSkinnedMesh skin;
                try {
                    skin = new PmgSkinnedMesh(mesh, bones);
                } catch (Exception e) {
                    r.Problems.Add($"mesh {meshIndex}: skin build failed ({e.Message})");
                    continue;
                }

                r.SkinnedMeshes++;
                r.LbsInstances++; // one MeshInstance3D per source mesh
                r.RigidEquivalentInstances += binding.UsedBones.Length; // the old per-bone split
                r.WeightedVertices += skin.WeightedVertexCount;
                r.CappedVertices += skin.CappedVertexCount;
                r.MaxDroppedWeight = Math.Max(r.MaxDroppedWeight, skin.MaxDroppedWeight);
                r.MaxInfluencesUsed = Math.Max(r.MaxInfluencesUsed, skin.MaxInfluencesUsed);

                // (4) weights.
                for (int v = 0; v < skin.VertexCount; v++) {
                    double sum = 0;
                    int used = 0;
                    for (int i = 0; i < MaxInfluences; i++) {
                        if (skin.InfluenceBone(v, i) >= 0) {
                            sum += skin.InfluenceWeight(v, i);
                            used++;
                        }
                    }
                    if (used == 0) {
                        r.ZeroWeightVertices++;
                    } else {
                        r.WeightSumError = Math.Max(r.WeightSumError, (float)Math.Abs(sum - 1.0));
                    }
                    if (used == 1) {
                        r.SingleInfluenceVertices++;
                    }
                }

                // Triangles: the source list once (ship) vs once per touched group (pre-fix rigid).
                long sourceTriangles = 0;
                if (mesh.triangle != null) {
                    for (int i = 0; i + 2 < mesh.triangle.Length; i += 3) {
                        sourceTriangles++;
                    }
                }
                r.SourceTriangles += sourceTriangles;
                r.ShipTriangles += skin.Indices.Length / 3;
                for (int g = 0; g < binding.UsedBones.Length; g++) {
                    PmgSkinBinding.BuildGroupTriangles(mesh, binding, g, out _, out int[] groupIndices);
                    r.RigidEmittedTriangles += groupIndices.Length / 3;
                }

                MeasureMesh(mesh, bones, skin, poses, r);
            }

            if (r.LbsInstances != r.SkinnedMeshes) {
                r.Problems.Add("not exactly one skinned MeshInstance3D per source mesh");
            }
            if (r.ShipTriangles != r.SourceTriangles) {
                r.Problems.Add($"ship triangles {r.ShipTriangles} != source {r.SourceTriangles} (duplicates)");
            }
            if (r.ShipVsReference > MaxShipVsReferenceError) {
                r.Problems.Add($"shipped LBS vs weighted reference {r.ShipVsReference:E3} > {MaxShipVsReferenceError:E1}");
            }
            if (r.FrameZero > MaxFrameZeroDeviation) {
                r.Problems.Add($"frame-0 assembly {r.FrameZero:E3} > {MaxFrameZeroDeviation:E1}");
            }
            if (r.SingleInfluenceError > 0f) {
                r.Problems.Add($"single-influence vertices are not exact ({r.SingleInfluenceError:E3})");
            }
            if (r.WeightSumError > MaxWeightSumError) {
                r.Problems.Add($"weight sums off by {r.WeightSumError:E3}");
            }
            if (r.ZeroWeightVertices > 0) {
                r.Problems.Add($"{r.ZeroWeightVertices} vertices have no influence");
            }

            if (r.Problems.Count > 0) {
                failures++;
            }
            results.Add(r);
        }

        Console.WriteLine();
        Console.WriteLine("PMG skinning probe: shipped PmgSkinnedMesh vs the double-precision weighted reference");
        foreach (ModelResult r in results) {
            Console.WriteLine(
                $"  {(r.Problems.Count == 0 ? "ok  " : "FAIL")} {r.PmdPath,-42} bones={r.Bones,-3} " +
                $"meshes={r.Meshes,-3} verts={r.Vertices,-6} " +
                $"shipVsRef={r.ShipVsReference:E2} (rigidVsRef {r.RigidVsReference:E2}) " +
                $"frame0={r.FrameZero:E2} singleInfluenceErr={r.SingleInfluenceError:E2} " +
                $"wSumErr={r.WeightSumError:E2} tri={r.SourceTriangles}→{r.ShipTriangles} " +
                $"(pre-fix {r.RigidEmittedTriangles}) " +
                $"instances={r.LbsInstances} (pre-fix {r.RigidEquivalentInstances})" +
                (r.Problems.Count == 0 ? "" : "  <<< " + string.Join("; ", r.Problems.Take(4))));
        }

        long totalVertices = results.Sum(r => r.Vertices);
        long totalLbsInstances = results.Sum(r => r.LbsInstances);
        long totalRigidInstances = results.Sum(r => r.RigidEquivalentInstances);
        long totalSourceTriangles = results.Sum(r => r.SourceTriangles);
        long totalShipTriangles = results.Sum(r => r.ShipTriangles);
        long totalRigidTriangles = results.Sum(r => r.RigidEmittedTriangles);
        float worstShip = results.Count == 0 ? 0f : results.Max(r => r.ShipVsReference);
        float worstRigid = results.Count == 0 ? 0f : results.Max(r => r.RigidVsReference);
        float worstFrameZero = results.Count == 0 ? 0f : results.Max(r => r.FrameZero);
        float worstSingleInfluence = results.Count == 0 ? 0f : results.Max(r => r.SingleInfluenceError);
        float worstWeightSum = results.Count == 0 ? 0f : results.Max(r => r.WeightSumError);
        long zeroWeight = results.Sum(r => r.ZeroWeightVertices);
        long weightedVertices = results.Sum(r => r.WeightedVertices);
        long singleInfluence = results.Sum(r => r.SingleInfluenceVertices);
        long cappedVertices = results.Sum(r => r.CappedVertices);
        int maxInfluences = results.Count == 0 ? 0 : results.Max(r => r.MaxInfluencesUsed);
        float maxDropped = results.Count == 0 ? 0f : results.Max(r => r.MaxDroppedWeight);

        Console.WriteLine();
        Console.WriteLine("PMG skinning probe summary");
        Console.WriteLine($"  (pmd,pma) pairs                    : {results.Count}");
        Console.WriteLine($"  source meshes / vertices           : {results.Sum(r => r.SkinnedMeshes)} / {totalVertices}");
        Console.WriteLine($"  MAIN ship LBS vs weighted reference: {worstShip:E3} model units (limit {MaxShipVsReferenceError:E1}); pre-fix rigid {worstRigid:E3}");
        Console.WriteLine($"  frame-0 assembly vs source         : {worstFrameZero:E3} (limit {MaxFrameZeroDeviation:E1})");
        Console.WriteLine($"  single-influence vertices          : {singleInfluence} of {totalVertices}, worst error {worstSingleInfluence:E3} (must be exactly 0)");
        Console.WriteLine($"  weights                            : blended {weightedVertices}, max influences {maxInfluences}, capped {cappedVertices} (worst dropped share {maxDropped:F4}), worst |sum-1| {worstWeightSum:E3}, unweighted {zeroWeight}");
        Console.WriteLine($"  triangles source → ship            : {totalSourceTriangles} → {totalShipTriangles} (duplicates {totalShipTriangles - totalSourceTriangles})");
        Console.WriteLine($"  triangles source → pre-fix rigid   : {totalSourceTriangles} → {totalRigidTriangles} (duplicates {totalRigidTriangles - totalSourceTriangles})");
        Console.WriteLine($"  MeshInstance3D per source mesh     : {totalLbsInstances} for {results.Sum(r => r.SkinnedMeshes)} meshes (pre-fix rigid {totalRigidInstances})");
        Console.WriteLine($"PmgSkinningProbe: {(failures == 0 ? "PASS" : $"FAIL ({failures} problem(s))")}");
        return failures == 0 ? 0 : 3;
    }

    /// <summary>
    /// Measures one mesh: the shipped implementation against the double-precision weighted reference
    /// over every frame, the pre-fix rigid realisation against the same reference, the frame-0
    /// reassembly and the single-influence exactness.
    /// </summary>
    static void MeasureMesh(
        PmgFile.Mesh mesh,
        PmgBoneTable bones,
        PmgSkinnedMesh skin,
        PmgMat4[][] poses,
        ModelResult r) {
        int vertexCount = mesh.vertex.Length;
        BuildReference(mesh, bones, out int[] refBone, out double[] refWeight, out double[] refLocal);
        var dominant = new int[vertexCount];
        var dominantLocal = new Vec3[vertexCount];
        for (int v = 0; v < vertexCount; v++) {
            dominant[v] = skin.InfluenceBone(v, 0);
            dominantLocal[v] = bones.ToBoneLocal(dominant[v], mesh.vertex[v]);
        }

        for (int f = 0; f < poses.Length; f++) {
            PmgMat4[] pose = poses[f];
            skin.ApplyPose(pose);

            for (int v = 0; v < vertexCount; v++) {
                ReferencePoint(pose, refBone, refWeight, refLocal, v, out double rx, out double ry, out double rz);

                Vec3 ship = skin.PosedVertices[v];
                r.ShipVsReference = Math.Max(r.ShipVsReference, MaxComponent(ship.x - rx, ship.y - ry, ship.z - rz));

                int influences = 0;
                for (int i = 0; i < MaxInfluences; i++) {
                    if (refBone[v * MaxInfluences + i] >= 0) {
                        influences++;
                    }
                }

                if (influences == 1) {
                    // The pre-fix realisation of a single influence is the rigid single-bone transform;
                    // the shipped implementation must reproduce it bit for bit.
                    Vec3 rigid = pose[dominant[v]].TransformPoint(dominantLocal[v]);
                    r.SingleInfluenceError = Math.Max(
                        r.SingleInfluenceError,
                        MathF.Max(
                            Math.Abs(rigid.x - ship.x),
                            MathF.Max(Math.Abs(rigid.y - ship.y), Math.Abs(rigid.z - ship.z))));
                } else if (influences > 1 && dominant[v] >= 0) {
                    Vec3 rigid = pose[dominant[v]].TransformPoint(dominantLocal[v]);
                    r.RigidVsReference = Math.Max(
                        r.RigidVsReference, MaxComponent(rigid.x - rx, rigid.y - ry, rigid.z - rz));
                }
            }
        }

        if (poses.Length > 0) {
            skin.ApplyPose(poses[0]);
            for (int v = 0; v < vertexCount; v++) {
                Vec3 src = mesh.vertex[v];
                Vec3 p = skin.PosedVertices[v];
                r.FrameZero = Math.Max(r.FrameZero, MaxComponent(p.x - src.x, p.y - src.y, p.z - src.z));
            }
        }
    }

    /// <summary>
    /// The weighted reference for one vertex, in double precision, from weights re-derived from the raw
    /// PMG bind table (independent of <see cref="PmgSkinBinding.BuildSkinWeights"/> and of
    /// <see cref="PmgSkinnedMesh"/>).
    /// </summary>
    static void BuildReference(
        PmgFile.Mesh mesh,
        PmgBoneTable bones,
        out int[] refBone,
        out double[] refWeight,
        out double[] refLocal) {
        int n = mesh.vertex.Length;
        refBone = new int[n * MaxInfluences];
        refWeight = new double[n * MaxInfluences];
        refLocal = new double[n * MaxInfluences * 3];
        for (int i = 0; i < refBone.Length; i++) {
            refBone[i] = -1;
        }

        var merged = new Dictionary<int, double>();
        var ordered = new List<KeyValuePair<int, double>>();
        for (int v = 0; v < n; v++) {
            merged.Clear();
            int group = mesh.bindGroups[v];
            for (int s = 0; s < mesh.bindStride; s++) {
                int b = mesh.BindBone(group, s);
                if (b < 0 || b >= bones.Count) {
                    continue;
                }
                double w = mesh.BindWeight(group, s);
                if (w <= 0.0) {
                    continue;
                }
                merged.TryGetValue(b, out double existing);
                merged[b] = existing + w;
            }

            ordered.Clear();
            foreach (KeyValuePair<int, double> entry in merged) {
                ordered.Add(entry);
            }
            // Deterministic: descending weight, ascending bone index on a tie (same rule as the skin).
            ordered.Sort((a, b) => {
                int byWeight = b.Value.CompareTo(a.Value);
                return byWeight != 0 ? byWeight : a.Key.CompareTo(b.Key);
            });

            double kept = 0.0;
            for (int i = 0; i < ordered.Count && i < MaxInfluences; i++) {
                kept += ordered[i].Value;
            }
            if (kept <= 0.0) {
                // A bind group that names no bone (waterpump.pmg mesh0 group 1). The binding authority
                // pins such a vertex to bone 0 with weight 1 (the previous rigid path did the same, so
                // the model still assembles in model space); the reference must mirror that rule.
                if (bones.Count > 0) {
                    refBone[v * MaxInfluences] = 0;
                    refWeight[v * MaxInfluences] = 1.0;
                    double px0 = mesh.vertex[v].x, py0 = mesh.vertex[v].y, pz0 = mesh.vertex[v].z;
                    PmgMat4 bind0 = bones.ModelFramesInverse[0];
                    refLocal[(v * MaxInfluences) * 3 + 0] = bind0[0, 0] * px0 + bind0[0, 1] * py0 + bind0[0, 2] * pz0 + bind0[0, 3];
                    refLocal[(v * MaxInfluences) * 3 + 1] = bind0[1, 0] * px0 + bind0[1, 1] * py0 + bind0[1, 2] * pz0 + bind0[1, 3];
                    refLocal[(v * MaxInfluences) * 3 + 2] = bind0[2, 0] * px0 + bind0[2, 1] * py0 + bind0[2, 2] * pz0 + bind0[2, 3];
                }
                continue;
            }

            for (int i = 0; i < ordered.Count && i < MaxInfluences; i++) {
                int b = ordered[i].Key;
                refBone[v * MaxInfluences + i] = b;
                refWeight[v * MaxInfluences + i] = ordered[i].Value / kept;
                double px = mesh.vertex[v].x, py = mesh.vertex[v].y, pz = mesh.vertex[v].z;
                PmgMat4 bind = bones.ModelFramesInverse[b];
                refLocal[(v * MaxInfluences + i) * 3 + 0] = bind[0, 0] * px + bind[0, 1] * py + bind[0, 2] * pz + bind[0, 3];
                refLocal[(v * MaxInfluences + i) * 3 + 1] = bind[1, 0] * px + bind[1, 1] * py + bind[1, 2] * pz + bind[1, 3];
                refLocal[(v * MaxInfluences + i) * 3 + 2] = bind[2, 0] * px + bind[2, 1] * py + bind[2, 2] * pz + bind[2, 3];
            }
        }
    }

    static void ReferencePoint(
        PmgMat4[] pose,
        int[] refBone,
        double[] refWeight,
        double[] refLocal,
        int v,
        out double x,
        out double y,
        out double z) {
        double sx = 0, sy = 0, sz = 0;
        for (int i = 0; i < MaxInfluences; i++) {
            int b = refBone[v * MaxInfluences + i];
            if (b < 0 || b >= pose.Length) {
                continue;
            }
            double w = refWeight[v * MaxInfluences + i];
            int o = (v * MaxInfluences + i) * 3;
            double px = refLocal[o], py = refLocal[o + 1], pz = refLocal[o + 2];
            PmgMat4 m = pose[b];
            sx += w * (m[0, 0] * px + m[0, 1] * py + m[0, 2] * pz + m[0, 3]);
            sy += w * (m[1, 0] * px + m[1, 1] * py + m[1, 2] * pz + m[1, 3]);
            sz += w * (m[2, 0] * px + m[2, 1] * py + m[2, 2] * pz + m[2, 3]);
        }
        x = sx;
        y = sy;
        z = sz;
    }

    static float MaxComponent(double x, double y, double z) =>
        (float)Math.Max(Math.Abs(x), Math.Max(Math.Abs(y), Math.Abs(z)));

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
            Console.WriteLine($"PMG skinning probe: mover.def unavailable ({e.Message})");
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

    static string pmgPathToPmg(string pmdPath) =>
        pmdPath.EndsWith(".pmd", StringComparison.OrdinalIgnoreCase) ? pmdPath[..^4] + ".pmg" : pmdPath + ".pmg";
}
