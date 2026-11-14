using System;
using System.Collections.Generic;
using System.IO;
using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver;

public static class PmgMeshBuilder {

    public sealed class BuildReport {
        public string PmdPath = "";
        public string FullPmdPath = "";
        public bool PmdFileExists;
        public bool PmgFileExists;
        public int PmgGroupCount;
        public int PmgMeshCount;
        public int PmgLocatorCount;
        public int VisualMeshInstances;
        public int ColliderMeshes;
        public int LocatorNodes;
        public int MeshBuildErrors;
        public int MaterialsApplied;
        public int MaterialsMissing;
        public int MaterialErrors;
        /// <summary>Decal meshes whose shipped uniform-black COLOR0 was replaced by white (see above).</summary>
        public int DecalVertexColorFixups;
        public readonly List<string> Groups = new();

        /// <summary>Variant names resolved and applied as a group-visibility filter (0 = no filtering).</summary>
        public int VariantsApplied;

        /// <summary>PMG groups skipped because the selected PMD variants hide them.</summary>
        public int GroupsHidden;

        /// <summary>Resolved variant names, in selection order.</summary>
        public readonly List<string> SelectedVariants = new();

        /// <summary>Bones in the model's PMG bone table (0 when the model has none).</summary>
        public int PmgBoneCount;

        /// <summary>Active meshes split into per-bone groups.</summary>
        public int SkinnedMeshes;

        /// <summary>Groups (bones) the active meshes were split into.</summary>
        public int SkinGroups;

        /// <summary>Vertices in the source meshes that were bound.</summary>
        public int SkinnedSourceVertices;

        /// <summary>Vertices in the emitted per-bone meshes (boundary vertices are duplicated per group).</summary>
        public int SkinnedEmittedVertices;

        /// <summary>Source meshes rendered as <b>one</b> CPU linear-blend-skinned MeshInstance3D.</summary>
        public int SkinnedLbsMeshes;

        /// <summary>
        /// MeshInstance3D the <b>pre-LBS rigid split</b> would have created for the same meshes (one per
        /// bone each): the before/after of the "one instance per source mesh" criterion.
        /// </summary>
        public int SkinnedRigidEquivalentInstances;

        /// <summary>Source meshes still realised as rigid per-bone parts (no decoded bind table).</summary>
        public int SkinnedRigidFallbackMeshes;

        /// <summary>Vertices with two or more bone influences (the ones rigid segmentation moved).</summary>
        public int SkinnedWeightedVertices;

        /// <summary>Vertices that lost at least one influence to the 4-influence cap.</summary>
        public int SkinnedCappedVertices;

        /// <summary>Largest weight the 4-influence cap discarded (0 when nothing was discarded).</summary>
        public float SkinnedMaxDroppedWeight;

        /// <summary>Sum of the weight the 4-influence cap discarded over every skinned vertex.</summary>
        public double SkinnedDroppedWeightTotal;

        /// <summary>Largest influence count any skinned vertex uses (1…4).</summary>
        public int SkinnedMaxInfluences;

        /// <summary>True when a rig (<c>PmaRig</c>) was created with one node per bone.</summary>
        public bool RigCreated;

        /// <summary>
        /// Frame-0 acceptance figure: the largest distance between a bone-bound vertex's <b>world</b>
        /// position, obtained by composing the actual <see cref="Node3D"/> transforms of the bone rig
        /// (Godot's own composition of Position/Quaternion/Scale down the parent chain), and its
        /// position in the source PMG mesh. It is 0 up to float32 rounding for every animated model, and
        /// it is the only check that also covers Godot's node arithmetic (the engine-free probe in
        /// <c>tools/BusDriver.Smoke</c> can only re-do the same maths itself).
        /// </summary>
        public float FrameZeroWorstDeviation;

        /// <summary>Vertices the frame-0 assembly check covered.</summary>
        public int FrameZeroVerticesChecked;
    }

    /// <summary>Node name of the generated bone rig (same name the animation player looks for).</summary>
    public const string RigNodeName = PmaAnimationPlayer.RigNodeName;

    public static Node3D Build(
        string pmdPath,
        int lookIndex = 0,
        Node3D? parent = null,
        bool flipZ = false,
        bool includeCollision = true,
        IReadOnlyList<string>? variants = null) {
        return BuildInternal(pmdPath, lookIndex, parent, flipZ, includeCollision, null, null, variants);
    }

    /// <summary>
    /// Builds a model with its active meshes split per bone under a <c>PmaRig</c> (see
    /// <see cref="BuildWithReport(string, bool, PmgBoneTable?, out BuildReport, int, bool, IReadOnlyList{string}?)"/>).
    /// </summary>
    public static Node3D Build(
        string pmdPath,
        int lookIndex,
        Node3D? parent,
        bool flipZ,
        bool includeCollision,
        PmgBoneTable? bones,
        IReadOnlyList<string>? variants = null) {
        return BuildInternal(pmdPath, lookIndex, parent, flipZ, includeCollision, null, bones, variants);
    }

    /// <summary>
    /// Builds a model and, when <paramref name="bones"/> is supplied, splits every active mesh into one
    /// <see cref="MeshInstance3D"/> per PMG bone under a generated <c>PmaRig</c> — so the rig a
    /// <c>.pma</c> animation drives is the rig the mesh actually hangs from (see
    /// <see cref="PmgSkinBinding"/> for the vertex→bone rule and its evidence).
    /// <para>
    /// <paramref name="variants"/> optionally names PMD variants (e.g. the Scania truck's
    /// <c>a_cabin</c> + <c>chs_4x2</c>) whose union of visible groups is kept; groups hidden by all of
    /// them are skipped. Omitted/empty keeps the old "render every group" behaviour.
    /// </para>
    /// </summary>
    public static Node3D BuildWithReport(
        string pmdPath,
        bool flipZ,
        out BuildReport report,
        int lookIndex = 0,
        bool includeCollision = true,
        IReadOnlyList<string>? variants = null) {
        report = new BuildReport { PmdPath = pmdPath };
        return BuildInternal(pmdPath, lookIndex, null, flipZ, includeCollision, report, null, variants);
    }

    /// <summary>Bone-aware variant of <see cref="BuildWithReport(string, bool, out BuildReport, int, bool, IReadOnlyList{string}?)"/>.</summary>
    public static Node3D BuildWithReport(
        string pmdPath,
        bool flipZ,
        PmgBoneTable? bones,
        out BuildReport report,
        int lookIndex = 0,
        bool includeCollision = true,
        IReadOnlyList<string>? variants = null) {
        report = new BuildReport { PmdPath = pmdPath };
        return BuildInternal(pmdPath, lookIndex, null, flipZ, includeCollision, report, bones, variants);
    }

    static Node3D BuildInternal(
        string pmdPath,
        int lookIndex,
        Node3D? parent,
        bool flipZ,
        bool includeCollision,
        BuildReport? report,
        PmgBoneTable? bones,
        IReadOnlyList<string>? variants) {
        report ??= new BuildReport { PmdPath = pmdPath };
        var normalized = GamePaths.NormalizeRelativePath(pmdPath);
        report.FullPmdPath = normalized;
        report.PmdFileExists = GamePaths.Vfs.Exists(normalized);
        report.PmgFileExists = GamePaths.Vfs.Exists(normalized.Replace(".pmd", ".pmg", StringComparison.OrdinalIgnoreCase));

        if (!report.PmdFileExists) {
            throw new FileNotFoundException($"PMD not found: {normalized}");
        }

        var pmd = Cache.LoadPmd(pmdPath);
        var pmg = pmd.pmgFile;
        report.PmgGroupCount = pmg.groupCount;
        report.PmgMeshCount = pmg.meshCount;
        report.PmgLocatorCount = pmg.locatorCount;
        report.PmgBoneCount = bones?.Count ?? 0;

        int[] variantIndices = ResolveVariants(pmd, variants, report);

        var rootName = pmdPath.Substring(pmdPath.LastIndexOf('/') + 1).Replace(".pmd", "");
        var root = new Node3D { Name = rootName };
        parent?.AddChild(root);

        // One Node3D per PMG bone, laid out with the bind transform and the PMG parent hierarchy, so a
        // mesh parented to a bone moves exactly with that bone when the animation writes its pose.
        Node3D?[]? boneNodes = null;
        Transform3D[]? boneWorld = null;
        if (bones != null && bones.Count > 0) {
            boneNodes = BuildRig(root, bones, flipZ);
            boneWorld = AccumulateRigTransforms(root, bones, boneNodes);
            report.RigCreated = true;
        }

        for (int groupIndex = 0; groupIndex < pmg.groupCount; groupIndex++) {
            var group = pmg.groups[groupIndex];
            string groupName = group.name.Text;
            bool isCollider = IsCollider(groupName);
            int groupVisual = 0;
            int groupColl = 0;
            int groupLoc = group.locatorCount;

            // PMD variant masks: one model can carry every cab/chassis variant (Scania truck.pmd has
            // 4x2/6x2/6x4 chassis and a/b/c/UK/EU/yetd cabs in one file). Render only the union of the
            // variants the vehicle definition actually selects.
            if (variantIndices.Length > 0 && !pmd.IsGroupVisible(variantIndices, groupIndex)) {
                report.GroupsHidden++;
                report.Groups.Add(
                    $"'{groupName}': hidden by variant(s) [{string.Join(", ", report.SelectedVariants)}]");
                continue;
            }

            var groupNode = new Node3D { Name = groupName };
            root.AddChild(groupNode);

            for (int meshIndex = 0; meshIndex < group.meshCount; meshIndex++) {
                int meshId = group.meshID + meshIndex;
                var pmgMesh = pmg.meshes[meshId];
                var meshNode = group.meshCount > 1 || group.locatorCount > 1
                    ? new Node3D { Name = $"{groupName} {meshIndex}" }
                    : groupNode;

                if (meshNode != groupNode) {
                    groupNode.AddChild(meshNode);
                }

                ArrayMesh arrayMesh;
                if (isCollider) {
                    try {
                        arrayMesh = BuildArrayMesh(pmgMesh, flipZ);
                    } catch (Exception e) {
                        report.MeshBuildErrors++;
                        GD.PushWarning($"PmgMeshBuilder: mesh {meshId} group '{groupName}' in {pmdPath}: {e.Message}");
                        continue;
                    }
                    if (includeCollision) {
                        var body = new StaticBody3D { Name = "mesh" };
                        body.AddChild(new CollisionShape3D {
                            Shape = arrayMesh.CreateTrimeshShape(),
                        });
                        meshNode.AddChild(body);
                        groupColl++;
                        report.ColliderMeshes++;
                    }
                    continue;
                }

                int materialId = pmgMesh.material;
                string matPath = ResolveMatPath(pmd, lookIndex, materialId, pmdPath);
                Material? material = null;
                if (string.IsNullOrEmpty(matPath)) {
                    report.MaterialsMissing++;
                } else {
                    try {
                        MatFile matFile = Cache.LoadMat(matPath);
                        // Data quirk: the crossing-prefab road-marking decal meshes store
                        // COLOR0 = 0xFF000000 (black RGB, full alpha) as an "unpainted" marker; the
                        // marking colour comes from the texture. Multiplying that black into ALBEDO
                        // turns white/wide line decals black. Other shipped meshes with black COLOR0
                        // (signboards, vehicle trim, tree shadows) are intentional dark parts and stay
                        // untouched because this rule only applies to decal-over materials.
                        if (IsUnpaintedDecalMesh(matFile, pmgMesh)) {
                            for (int v = 0; v < pmgMesh.color.Length; v++) {
                                pmgMesh.color[v] = 0xFFFFFFFFu;
                            }
                            report.DecalVertexColorFixups++;
                        }
                        material = MatMaterialFactory.Create(matFile);
                        report.MaterialsApplied++;
                    } catch (Exception e) {
                        report.MaterialErrors++;
                        GD.PushWarning($"PmgMeshBuilder: material {matPath}: {e.Message}");
                    }
                }

                try {
                    arrayMesh = BuildArrayMesh(pmgMesh, flipZ);
                } catch (Exception e) {
                    report.MeshBuildErrors++;
                    GD.PushWarning($"PmgMeshBuilder: mesh {meshId} group '{groupName}' in {pmdPath}: {e.Message}");
                    continue;
                }

                if (boneNodes != null && pmgMesh.vertex != null && pmgMesh.vertex.Length > 0) {
                    // The mesh's own bind table is the skinning authority. With one, the whole source mesh
                    // becomes ONE MeshInstance3D whose vertices are blended across the bones the table
                    // names (linear blend skinning) — a triangle spanning two bones now deforms instead of
                    // being snapped onto one of them, which is what separated the flag cloth into layers.
                    if (pmgMesh.HasBindTable) {
                        PmgSkinnedMeshInstance? skinned = PmgSkinnedMeshInstance.TryCreate(
                            pmgMesh, bones!, boneNodes, root, flipZ, material, out string skinReason);
                        if (skinned != null) {
                            meshNode.AddChild(skinned);
                            groupVisual++;
                            report.VisualMeshInstances++;
                            report.SkinnedMeshes++;
                            report.SkinnedLbsMeshes++;
                            report.SkinnedSourceVertices += pmgMesh.vertex.Length;
                            report.SkinnedEmittedVertices += pmgMesh.vertex.Length;
                            report.SkinnedWeightedVertices += skinned.Skin.WeightedVertexCount;
                            report.SkinnedCappedVertices += skinned.Skin.CappedVertexCount;
                            report.SkinnedMaxInfluences = Math.Max(
                                report.SkinnedMaxInfluences, skinned.Skin.MaxInfluencesUsed);
                            report.SkinnedMaxDroppedWeight = MathF.Max(
                                report.SkinnedMaxDroppedWeight, skinned.Skin.MaxDroppedWeight);
                            report.SkinnedDroppedWeightTotal += skinned.Skin.DroppedWeightTotal;

                            // Exactly one MeshInstance3D per source mesh now; the rigid split emitted one
                            // per distinct dominant bone.
                            report.SkinnedRigidEquivalentInstances += CountDominantBones(skinned.Skin);

                            if (boneWorld != null) {
                                VerifyFrameZeroSkinned(skinned, pmgMesh, bones!, boneWorld, flipZ, report);
                            }
                            continue;
                        }

                        GD.PushWarning(
                            $"PmgMeshBuilder: mesh {meshId} group '{groupName}' in {pmdPath}: linear blend " +
                            $"skinning unavailable ({skinReason}); keeping the rigid per-bone fallback.");
                    }

                    // Fallback (kept): a mesh with bones but no decoded bind table, or one whose skin
                    // could not be built, is split per bone by the geometric rule and parented to the
                    // bone node it was assigned to.
                    report.SkinnedRigidFallbackMeshes++;
                    var binding = PmgSkinBinding.Bind(pmgMesh, bones!);
                    int emitted = 0;
                    for (int g = 0; g < binding.UsedBones.Length; g++) {
                        int bone = binding.UsedBones[g];
                        if (bone < 0 || bone >= boneNodes.Length || boneNodes[bone] == null) {
                            continue;
                        }

                        int members = PmgSkinBinding.BuildGroupTriangles(pmgMesh, binding, g, out int[] remap, out int[] indices);
                        if (members == 0 || indices.Length == 0) {
                            continue;
                        }

                        ArrayMesh partMesh;
                        try {
                            partMesh = BuildBoundArrayMesh(pmgMesh, remap, indices, bone, bones!, flipZ);
                        } catch (Exception e) {
                            report.MeshBuildErrors++;
                            GD.PushWarning(
                                $"PmgMeshBuilder: mesh {meshId} bone {bone} in {pmdPath}: {e.Message}");
                            continue;
                        }

                        var partInstance = new MeshInstance3D {
                            Mesh = partMesh,
                            Name = $"mesh_bone{bone}",
                        };
                        if (material != null) {
                            partInstance.MaterialOverride = material;
                        }
                        boneNodes[bone]!.AddChild(partInstance);
                        groupVisual++;
                        emitted += members;
                        report.VisualMeshInstances++;
                        report.SkinGroups++;

                        if (boneWorld != null) {
                            VerifyFrameZero(pmgMesh, remap, bone, bones!, boneWorld, flipZ, report);
                        }
                    }

                    report.SkinnedMeshes++;
                    report.SkinnedSourceVertices += pmgMesh.vertex.Length;
                    report.SkinnedEmittedVertices += emitted;
                    continue;
                }

                var meshInstance = new MeshInstance3D {
                    Mesh = arrayMesh,
                    Name = "mesh",
                };
                if (material != null) {
                    meshInstance.MaterialOverride = material;
                }
                meshNode.AddChild(meshInstance);
                groupVisual++;
                report.VisualMeshInstances++;
            }

            for (int i = 0; i < group.locatorCount; i++) {
                var locator = pmg.locators[group.locatorID + i];
                var r = locator.rotation;
                var locNode = new Node3D {
                    Name = locator.name.Text,
                    Position = FsVec.ToGodot(locator.position),
                    Quaternion = new Quaternion(r.x, r.y, r.z, r.w),
                    Scale = Vector3.One * locator.scale,
                };
                groupNode.AddChild(locNode);
                report.LocatorNodes++;
            }

            report.Groups.Add(
                $"'{groupName}': meshes={group.meshCount} visual={groupVisual} coll={groupColl} locators={groupLoc}");
        }

        if (boneNodes != null && report.FrameZeroVerticesChecked > 0) {
            // One line per animated model: the frame-0 assembly is exact when this is at float32 noise
            // level. A wrong bind frame, parent chain or bone scale makes it jump by model units.
            GD.Print(
                $"PmgMeshBuilder: '{normalized}' frame-0 assembly verified on " +
                $"{report.FrameZeroVerticesChecked} skinned vertices, worst deviation " +
                $"{report.FrameZeroWorstDeviation:E3} model units.");
        }

        if (report.SkinnedLbsMeshes > 0 || report.SkinnedRigidFallbackMeshes > 0) {
            GD.Print(
                $"PmgMeshBuilder: '{normalized}' skinning: linear-blend meshes={report.SkinnedLbsMeshes} " +
                $"(ONE MeshInstance3D per source mesh; the rigid split would have emitted " +
                $"{report.SkinnedRigidEquivalentInstances}), rigid-fallback meshes=" +
                $"{report.SkinnedRigidFallbackMeshes}, weighted vertices=" +
                $"{report.SkinnedWeightedVertices}, max influences={report.SkinnedMaxInfluences}, " +
                $"capped vertices={report.SkinnedCappedVertices} " +
                $"(dropped weight total {report.SkinnedDroppedWeightTotal:F4}, worst " +
                $"{report.SkinnedMaxDroppedWeight:F4}).");
        }

        return root;
    }

    /// <summary>
    /// Resolves requested variant names to PMD variant indices. Unknown names warn and are ignored; an
    /// empty result means "no variant filtering" (every PMG group renders, the pre-variant behaviour).
    /// </summary>
    static int[] ResolveVariants(PmdFile pmd, IReadOnlyList<string>? variants, BuildReport report) {
        if (variants == null || variants.Count == 0) {
            return Array.Empty<int>();
        }

        var indices = new List<int>(variants.Count);
        foreach (string name in variants) {
            if (string.IsNullOrWhiteSpace(name)) {
                continue;
            }

            int index = pmd.GetVariantIndex(name.Trim());
            if (index < 0) {
                GD.PushWarning(
                    $"PmgMeshBuilder: '{report.PmdPath}' has no variant '{name}' " +
                    $"(the model declares {pmd.variantCount}).");
                continue;
            }

            if (!indices.Contains(index)) {
                indices.Add(index);
                report.SelectedVariants.Add(pmd.variants[index].Text);
            }
        }

        report.VariantsApplied = indices.Count;
        if (indices.Count > 0) {
            GD.Print($"PmgMeshBuilder: '{report.PmdPath}' variant filter = [{string.Join(", ", report.SelectedVariants)}]");
        }

        return indices.ToArray();
    }

    /// <summary>
    /// Accumulates each bone node's transform relative to <paramref name="root"/> by composing the
    /// actual <see cref="Node3D.Transform"/> values down the PMG parent chain — i.e. exactly what Godot
    /// does when it renders a child of that node. Comparing this with the PMG bone record's
    /// <c>transform</c> (and with the bone-local vertices) is the end-to-end frame-0 criterion.
    /// </summary>
    static Transform3D[] AccumulateRigTransforms(Node3D root, PmgBoneTable bones, Node3D?[] boneNodes) {
        var world = new Transform3D[bones.Count];
        var done = new bool[bones.Count];

        Transform3D Resolve(int bone) {
            if (bone < 0 || bone >= bones.Count || boneNodes[bone] == null) {
                return Transform3D.Identity;
            }
            if (done[bone]) {
                return world[bone];
            }
            done[bone] = true; // set first: a cyclic parent chain must not recurse forever.
            int parent = bones.Parents[bone];
            Transform3D local = boneNodes[bone]!.Transform;
            world[bone] = parent >= 0 && parent < bones.Count && parent != bone
                ? Resolve(parent) * local
                : local;
            return world[bone];
        }

        for (int b = 0; b < bones.Count; b++) {
            Resolve(b);
        }

        _ = root;
        return world;
    }

    /// <summary>
    /// Distinct dominant bones the pre-LBS rigid split would have grouped a mesh's vertices into — i.e.
    /// the number of <see cref="MeshInstance3D"/> it used to emit for that one source mesh.
    /// </summary>
    static int CountDominantBones(PmgSkinnedMesh skin) {
        var bones = new HashSet<int>();
        for (int v = 0; v < skin.VertexCount; v++) {
            int bone = skin.InfluenceBone(v, 0);
            if (bone >= 0) {
                bones.Add(bone);
            }
        }
        return bones.Count;
    }

    /// <summary>
    /// Frame-0 assembly check for a <b>linear-blend-skinned</b> mesh: the skinned vertices are produced
    /// from the bone matrices composed out of the actual Godot rig node transforms
    /// (<see cref="AccumulateRigTransforms"/>), so any error in the bind frames, the parent chain, the
    /// node composition or the scale handling shows up here as a whole-unit deviation. At the bind pose
    /// <c>M_i · transformReversed_i = I</c> for every bone, so a correct pipeline reproduces the source
    /// PMG geometry exactly.
    /// </summary>
    static void VerifyFrameZeroSkinned(
        PmgSkinnedMeshInstance instance,
        PmgFile.Mesh pmgMesh,
        PmgBoneTable bones,
        Transform3D[] boneWorld,
        bool flipZ,
        BuildReport report) {
        var matrices = new PmgMat4[bones.Count];
        for (int b = 0; b < bones.Count; b++) {
            matrices[b] = PmgSkinnedMeshInstance.ToModelMatrix(boneWorld[b], flipZ);
        }

        PmgSkinnedMesh skin = instance.Skin;
        skin.ApplyPose(matrices);

        float worst = report.FrameZeroWorstDeviation;
        for (int v = 0; v < skin.VertexCount && v < pmgMesh.vertex.Length; v++) {
            Vec3 p = pmgMesh.vertex[v];
            var expected = new Vector3(p.x, p.y, flipZ ? -p.z : p.z);
            Vec3 actual = skin.PosedVertices[v];
            float deviation = (new Vector3(actual.x, actual.y, actual.z) - expected).Length();
            if (deviation > worst) {
                worst = deviation;
            }
            report.FrameZeroVerticesChecked++;
        }
        report.FrameZeroWorstDeviation = worst;
    }

    /// <summary>
    /// Frame-0 assembly check for one emitted bone group: every vertex was written in bone-local space
    /// (<see cref="PmgBoneTable.ToBoneLocal"/> of the source vertex), so Godot must render it back onto
    /// the source position when the bone chain is at its bind pose. Any error in the bind frames, the
    /// parent chain, the node transform composition or the scale handling shows up here.
    /// </summary>
    static void VerifyFrameZero(
        PmgFile.Mesh pmgMesh,
        int[] remap,
        int bone,
        PmgBoneTable bones,
        Transform3D[] boneWorld,
        bool flipZ,
        BuildReport report) {
        Transform3D world = boneWorld[bone];
        float worst = report.FrameZeroWorstDeviation;
        for (int i = 0; i < remap.Length; i++) {
            int source = remap[i];
            if (source < 0 || source >= pmgMesh.vertex.Length) {
                continue;
            }
            Vec3 p = pmgMesh.vertex[source];
            var expected = new Vector3(p.x, p.y, flipZ ? -p.z : p.z);
            Vec3 local = bones.ToBoneLocal(bone, flipZ ? new Vec3(p.x, p.y, -p.z) : p);
            Vector3 actual = world * new Vector3(local.x, local.y, local.z);
            float deviation = (actual - expected).Length();
            if (deviation > worst) {
                worst = deviation;
            }
            report.FrameZeroVerticesChecked++;
        }
        report.FrameZeroWorstDeviation = worst;
    }

    /// <summary>
    /// Creates the <c>PmaRig</c> under <paramref name="root"/>: one <see cref="Node3D"/> per PMG bone,
    /// named <c>Bone{index}</c>, with the bone's bind transform and the PMG parent chain.
    /// </summary>
    static Node3D?[] BuildRig(Node3D root, PmgBoneTable bones, bool flipZ) {
        var rig = new Node3D { Name = RigNodeName };
        root.AddChild(rig);

        var nodes = new Node3D?[bones.Count];
        for (int b = 0; b < bones.Count; b++) {
            var node = new Node3D { Name = $"{PmaAnimationPlayer.BoneNodePrefix}{b}" };
            ApplyBoneBind(node, bones, b, flipZ);
            nodes[b] = node;
        }

        for (int b = 0; b < bones.Count; b++) {
            int parent = bones.Parents[b];
            Node3D parentNode = parent >= 0 && parent < bones.Count && nodes[parent] != null ? nodes[parent]! : rig;
            parentNode.AddChild(nodes[b]!);
        }

        return nodes;
    }

    /// <summary>Writes a bone's bind pose (translation/rotation/scale) onto its rig node.</summary>
    internal static void ApplyBoneBind(Node3D node, PmgBoneTable bones, int bone, bool flipZ) {
        Vec3 translation = bones.LocalPositions[bone];
        Vec3 scale = bones.LocalScales[bone];
        PmaQuat rotation = bones.LocalRotations[bone];

        if (flipZ) {
            translation = new Vec3(translation.x, translation.y, -translation.z);
            // Mirroring z conjugates the rotation: (w,x,y,z) -> (w,-x,-y,z).
            rotation = new PmaQuat(rotation.W, -rotation.X, -rotation.Y, rotation.Z);
        }

        node.Position = new Vector3(translation.x, translation.y, translation.z);
        node.Quaternion = new Quaternion(rotation.X, rotation.Y, rotation.Z, rotation.W).Normalized();
        node.Scale = new Vector3(scale.x, scale.y, scale.z);
    }

    /// <summary>
    /// Builds the mesh of one bound group in <b>bone-local</b> coordinates: the group's vertices are
    /// exactly the source vertices in the group's own order (so the count is conserved and duplicated
    /// only at the seams), transformed by the <b>full affine inverse</b> of the bone's model-space bind
    /// frame — the PMG record's <c>transformReversed</c> (see <see cref="PmgBoneTable.ToBoneLocal"/>).
    ///
    /// <para>Using the stored inverse rather than a reconstructed rotation+translation matters: the rig
    /// node carries the bone's <c>Scale</c> too, so a bone scaled 1.5 (<c>restaurant2.pmg</c>,
    /// <c>waterpump.pmg</c>) would otherwise have its geometry rendered 1.5× too large and offset.</para>
    /// </summary>
    static ArrayMesh BuildBoundArrayMesh(
        PmgFile.Mesh pmgMesh,
        int[] remap,
        int[] indices,
        int bone,
        PmgBoneTable bones,
        bool flipZ) {
        int vertCount = remap.Length;
        if (vertCount == 0) {
            throw new InvalidDataException("empty bone group");
        }

        var vertices = new Vector3[vertCount];
        var normals = new Vector3[vertCount];
        var uvs = new Vector2[vertCount];
        // 源顶点色按源网格下标取：remap 是"组内顶点 → 源顶点"的映射，颜色不随骨骼变换改变。
        Color[] sourceColors = BuildVertexColors(pmgMesh, pmgMesh.vertex.Length);
        var colors = new Color[vertCount];

        for (int i = 0; i < vertCount; i++) {
            int source = remap[i];
            Vec3 p = pmgMesh.vertex[source];
            Vec3 modelPoint = flipZ ? new Vec3(p.x, p.y, -p.z) : p;
            Vec3 local = bones.ToBoneLocal(bone, modelPoint);

            Vec3 n = pmgMesh.normal[source];
            Vec3 modelNormal = flipZ ? new Vec3(n.x, n.y, -n.z) : n;
            Vec3 localNormal = bones.ToBoneLocalNormal(bone, modelNormal);

            vertices[i] = new Vector3(local.x, local.y, local.z);
            normals[i] = new Vector3(localNormal.x, localNormal.y, localNormal.z);
            uvs[i] = new Vector2(pmgMesh.uv[source].x, -pmgMesh.uv[source].y);
            colors[i] = sourceColors[source];
        }

        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = vertices;
        arrays[(int)Mesh.ArrayType.Normal] = normals;
        arrays[(int)Mesh.ArrayType.TexUV] = uvs;
        arrays[(int)Mesh.ArrayType.Color] = colors;
        arrays[(int)Mesh.ArrayType.Index] = indices;

        var mesh = new ArrayMesh();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
        return mesh;
    }

    static ArrayMesh BuildArrayMesh(PmgFile.Mesh pmgMesh, bool flipZ) {
        int vertCount = (int)pmgMesh.vertsCount;
        if (vertCount <= 0) {
            throw new InvalidDataException("zero vertices");
        }

        var vertices = new Vector3[vertCount];
        var normals = new Vector3[vertCount];
        var uvs = new Vector2[vertCount];
        Color[] colors = BuildVertexColors(pmgMesh, vertCount);

        for (int i = 0; i < vertCount; i++) {
            float z = pmgMesh.vertex[i].z;
            vertices[i] = new Vector3(
                pmgMesh.vertex[i].x,
                pmgMesh.vertex[i].y,
                flipZ ? -z : z);
            var n = pmgMesh.normal[i];
            normals[i] = new Vector3(n.x, n.y, flipZ ? -n.z : n.z);
            uvs[i] = new Vector2(pmgMesh.uv[i].x, -pmgMesh.uv[i].y);
        }

        var indices = new int[pmgMesh.triangleCount];
        for (int index = 0; index < indices.Length; index++) {
            indices[index] = pmgMesh.triangle[index];
        }

        if (flipZ) {
            // Reflection: flip winding so regenerated normals face outward. The vertex colours are
            // mirror-invariant (only Z is negated), so they are copied unchanged.
            var st = new SurfaceTool();
            st.Begin(Mesh.PrimitiveType.Triangles);
            for (int i = 0; i < vertCount; i++) {
                st.SetUV(uvs[i]);
                st.SetColor(colors[i]);
                st.AddVertex(vertices[i]);
            }
            for (int i = 0; i < indices.Length; i += 3) {
                st.AddIndex(indices[i]);
                st.AddIndex(indices[i + 2]);
                st.AddIndex(indices[i + 1]);
            }
            st.GenerateNormals();
            return st.Commit();
        }

        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = vertices;
        arrays[(int)Mesh.ArrayType.Normal] = normals;
        arrays[(int)Mesh.ArrayType.TexUV] = uvs;
        arrays[(int)Mesh.ArrayType.Color] = colors;
        arrays[(int)Mesh.ArrayType.Index] = indices;

        var mesh = new ArrayMesh();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
        return mesh;
    }

    /// <summary>
    /// PMG 的每顶点颜色是 D3DCOLOR 语义（<c>0xAARRGGBB</c>）；Godot 顶点色是 RGBA 浮点。
    /// 逐字节 /255 保持数据原样，不做 sRGB↔线性转换 —— 色彩空间由材质/着色器决定。
    /// </summary>
    internal static Color ToVertexColor(uint d3dColor) => new(
        ((d3dColor >> 16) & 0xFF) / 255f,
        ((d3dColor >> 8) & 0xFF) / 255f,
        (d3dColor & 0xFF) / 255f,
        ((d3dColor >> 24) & 0xFF) / 255f);

    /// <summary>
    /// 每顶点颜色数组（长度 = <paramref name="vertCount"/>）。顶点色会被材质乘进反照率，
    /// 所以缺色时输出白色（不是黑色）—— 白色是唯一"不改变贴图"的缺省值。
    /// </summary>
    internal static Color[] BuildVertexColors(PmgFile.Mesh pmgMesh, int vertCount) {
        var colors = new Color[vertCount];
        if (pmgMesh.color == null || pmgMesh.color.Length < vertCount) {
            Array.Fill(colors, Colors.White);
            return colors;
        }

        for (int i = 0; i < vertCount; i++) {
            colors[i] = ToVertexColor(pmgMesh.color[i]);
        }
        return colors;
    }

    /// <summary>
    /// True when a mesh's material is a decal-over effect and every vertex colour is black RGB with
    /// meaningful alpha. In the shipped data these are road-marking decal meshes (crossing prefabs,
    /// <c>line_white_cross</c>/<c>line_white_wide</c>); their colour is supposed to come from the
    /// texture, so the black COLOR0 is an "unpainted" marker rather than a real black tint.
    /// </summary>
    static bool IsUnpaintedDecalMesh(MatFile matFile, PmgFile.Mesh mesh) {
        if (mesh.color == null || mesh.color.Length == 0) {
            return false;
        }
        string shader = matFile.shader ?? "";
        if (shader.IndexOf("decal.over", StringComparison.OrdinalIgnoreCase) < 0) {
            return false;
        }
        foreach (uint color in mesh.color) {
            if ((color & 0x00FFFFFFu) != 0 || ((color >> 24) & 0xFF) < 128) {
                return false;
            }
        }
        return true;
    }

    static string ResolveMatPath(PmdFile pmd, int lookIndex, int materialSlot, string pmdPath) {
        int index = lookIndex * (int)pmd.materialCount + materialSlot;
        string matPath = index >= 0 && index < pmd.matPath.Length ? pmd.matPath[index] : "";
        if (string.IsNullOrEmpty(matPath) && materialSlot >= 0 && materialSlot < pmd.matPath.Length) {
            matPath = pmd.matPath[materialSlot];
        }
        if (string.IsNullOrEmpty(matPath)) {
            return "";
        }
        if (matPath.IndexOf('/') < 0 && matPath.IndexOf('\\') < 0) {
            matPath = pmdPath.Substring(0, pmdPath.LastIndexOf('/') + 1) + matPath;
        }
        return GamePaths.NormalizeRelativePath(matPath);
    }

    static bool IsCollider(string groupName) => PmgColliderGroups.IsColliderGroup(groupName);
}
