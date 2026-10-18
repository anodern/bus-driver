using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.Vfs;

namespace BusDriver.Smoke;

/// <summary>
/// Sign asset inventory probe. Owned by the sign-assets research task: walks every PMD referenced by
/// <c>sign.def</c> plus the overlay models and prints model/locator/material/collider facts.
///
/// <para>Usage: <c>--sign-assets [all|summary|models|overlay|decal|pmc|locators|shaders|csv:&lt;dir&gt;]</c></para>
///
/// <para>All facts are read through <see cref="GamePaths.Vfs"/> with the engine-free parsers in
/// <c>src/core/fs</c>, so this runs under the headless smoke project (no Godot).</para>
/// </summary>
internal static class SignAssetProbe {
    public static int Run(string[] args) {
        GamePaths.MountGameData();
        if (!GamePaths.ValidateBase(out string mountMessage)) {
            Console.Error.WriteLine("SignAssetProbe: " + mountMessage);
            return 1;
        }

        string mode = args.Length > 1 ? args[1].Trim().ToLowerInvariant() : "all";
        var probe = new Probe();
        try {
            switch (mode) {
                case "all":
                    probe.Collect();
                    probe.RunAll();
                    return 0;
                case "summary":
                    probe.Collect();
                    probe.PrintSummary();
                    return 0;
                case "models":
                    probe.Collect();
                    probe.PrintSummary();
                    probe.PrintModelDetails();
                    return 0;
                case "overlay":
                    probe.Collect();
                    probe.PrintOverlays();
                    return 0;
                case "decal":
                    probe.Collect();
                    probe.PrintDecals();
                    return 0;
                case "pmc":
                    probe.Collect();
                    probe.PrintPmc();
                    return 0;
                case "locators":
                    probe.Collect();
                    probe.PrintLocators();
                    return 0;
                case "shaders":
                    probe.Collect();
                    probe.PrintShaders();
                    return 0;
                case "csv": {
                    string outDir = args.Length > 2
            ? args[2]
            : System.IO.Path.Combine(System.IO.Path.GetTempPath(), "busdriver-sign-assets");
                    probe.Collect();
                    probe.WriteCsvs(Path.GetFullPath(outDir));
                    return 0;
                }
                default:
                    Console.WriteLine("usage: --sign-assets [all|summary|models|overlay|decal|pmc|locators|shaders|csv:<dir>]");
                    return 2;
            }
        } catch (Exception e) {
            Console.Error.WriteLine("SignAssetProbe failed: " + e);
            return 3;
        }
    }
}

// ---------------------------------------------------------------------------------------------
// Small value/result containers
// ---------------------------------------------------------------------------------------------

internal sealed class Aabb {
    public bool Has;
    public float MinX = float.PositiveInfinity;
    public float MinY = float.PositiveInfinity;
    public float MinZ = float.PositiveInfinity;
    public float MaxX = float.NegativeInfinity;
    public float MaxY = float.NegativeInfinity;
    public float MaxZ = float.NegativeInfinity;

    public void Add(Vec3 v) {
        Has = true;
        if (v.x < MinX) MinX = v.x;
        if (v.y < MinY) MinY = v.y;
        if (v.z < MinZ) MinZ = v.z;
        if (v.x > MaxX) MaxX = v.x;
        if (v.y > MaxY) MaxY = v.y;
        if (v.z > MaxZ) MaxZ = v.z;
    }

    public void Add(Aabb other) {
        if (!other.Has) return;
        Add(new Vec3(other.MinX, other.MinY, other.MinZ));
        Add(new Vec3(other.MaxX, other.MaxY, other.MaxZ));
    }

    public Vec3 Min => new(MinX, MinY, MinZ);
    public Vec3 Max => new(MaxX, MaxY, MaxZ);
    public float SizeX => MaxX - MinX;
    public float SizeY => MaxY - MinY;
    public float SizeZ => MaxZ - MinZ;
    public Vec3 Center => new((MinX + MaxX) * 0.5f, (MinY + MaxY) * 0.5f, (MinZ + MaxZ) * 0.5f);
    public float MaxSize => MathF.Max(SizeX, MathF.Max(SizeY, SizeZ));

    public int ThinAxisIndex {
        get {
            float sx = SizeX, sy = SizeY, sz = SizeZ;
            if (sx <= sy && sx <= sz) return 0;
            return sy <= sz ? 1 : 2;
        }
    }
}

internal sealed class TextureFacts {
    public int Index;
    public string DeclaredPath = "";
    public string TobjPath = "";
    public bool TobjExists;
    public long TobjBytes;
    public string DdsPath = "";
    public bool DdsExists;
    public long DdsBytes;
    public int Width;
    public int Height;
    public int MipCount;
    public string Format = "";
    public string Error = "";
}

internal sealed class MatResolved {
    public string MatPath = "";
    public bool Exists;
    public string Shader = "";
    public string Error = "";
    public readonly List<TextureFacts> Textures = new();
}

internal sealed class MaterialFacts {
    public int Look;
    public string LookName = "";
    public int Slot;
    public uint RawOffset;
    public int PathByteIndex = -1;
    public string MatPath = "";
    public MatResolved? Mat;
}

internal sealed class GroupFacts {
    public int Index;
    public string Name = "";
    public int MeshCount;
    public int MeshId;
    public int LocatorCount;
    public int LocatorId;
}

internal sealed class BoardPlane {
    public int MeshIndex;
    public int MaterialSlot;
    public string Axis = "Z";
    /// <summary>Sign of the component's <b>stored vertex normal</b> along <see cref="Axis"/> — the side the material is authored to be lit/seen from.</summary>
    public int NormalSign;
    /// <summary>Sign of the right-handed winding normal (opposite of the stored normal on every shipped board quad).</summary>
    public int WindingSign;
    public float PlaneCoord;
    public int Triangles;
    public int Vertices;
    public Vec3 Min;
    public Vec3 Max;
    public string UAxis = "X";
    public string VAxis = "Y";
    public float UExtent;
    public float VExtent;
    public float AxisExtent;
    /// <summary>Summed triangle area of the patch in model units squared.</summary>
    public float Area;
}

internal sealed class MeshFacts {
    public int Index;
    public int MaterialSlot;
    public int GroupIndex = -1;
    public string GroupName = "";
    public uint IndexCount;
    public uint VertexCount;
    public readonly Aabb Aabb = new();
    public Vec3 BoundCenter;
    public float BoundDiagonal;
    public Vec3 BoundCoord1;
    public Vec3 BoundCoord2;
    public readonly List<BoardPlane> Planes = new();
    public readonly List<BoardPlane> Faces = new();
    public string DominantNormal = "";
}

internal sealed class LocatorFacts {
    public int Index;
    public int GroupIndex = -1;
    public string Token = "";
    public string UnitName = "";
    public Vec3 Position;
    public float Scale;
    public float F0, F1, F2, F3;
    public bool IdentityFileOrder1;
    public bool IdentityFileOrder4;
    public float AngleDeg;
    public Vec3 Axis;
    public Vec3 BasisX, BasisY, BasisZ;
    public Vec3 OverlayNormalWxyz;
    public Vec3 OverlayNormalXyzw;
    public string OverlayHint = "";
}

internal sealed class PmcBlockFacts {
    public Vec3 Center;
    public Vec3 Size;
    public Vec4 Rotation;
}

internal sealed class ModelFacts {
    public string RequestedPath = "";
    public string PmdPath = "";
    public string PmgPath = "";
    public string PmcPath = "";
    public bool PmdExists;
    public bool PmgExists;
    public bool PmcExists;
    public string LoadError = "";
    public uint Version;
    public int MaterialCount;
    public int LookCount;
    public int MeshCount;
    public int VariantCount;
    public int GroupCount;
    public int AttribCount;
    public int LocatorCount;
    public int BoneCount;
    public uint MaterialPathLength;
    public uint AttribValueSize;
    public readonly List<string> Looks = new();
    public readonly List<string> Variants = new();
    public readonly List<GroupFacts> Groups = new();
    public readonly List<MaterialFacts> Materials = new();
    public readonly List<MeshFacts> Meshes = new();
    public readonly List<LocatorFacts> Locators = new();
    public readonly List<string> Anomalies = new();
    public readonly Aabb ModelAabb = new();
    public int TotalIndices;
    public int TotalVertices;
    public long PmcBytes;
    public int PmcFileVersion;
    public int PmcHeaderLookCount;
    public int PmcHeaderVariantCount;
    public int PmcHeaderMaterialCount;
    public int PmcHeaderPieceCount;
    public string PmcError = "";
    public readonly List<PmcBlockFacts> PmcBlocks = new();
    public bool IsOverlay;
    public string OverlayName = "";
}

internal sealed class SignModelRow {
    public SignDefEntry Def = null!;
    public ModelFacts Model = null!;
}

internal sealed class HookupUnit {
    public string UnitName = "";
    public string File = "";
    public int ModelType = -1;
    public int BoardIndex = -1;
}

internal sealed class DecalFacts {
    public uint SignNum;
    public string DecalName = "";
    public string ModelPath = "";
    public float[] Size = Array.Empty<float>();
    public float[] Offset = Array.Empty<float>();
    public string MatPath = "";
    public MatResolved? Mat;
}

// ---------------------------------------------------------------------------------------------
// Probe implementation
// ---------------------------------------------------------------------------------------------

internal sealed class Probe {
    static readonly CultureInfo IC = CultureInfo.InvariantCulture;

    readonly List<SignModelRow> _signs = new();
    readonly List<ModelFacts> _overlays = new();
    readonly List<HookupUnit> _hookups = new();
    readonly List<DecalFacts> _decals = new();
    readonly Dictionary<string, MatResolved> _matCache = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, TextureFacts> _tobjCache = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, List<string>> _shaderExamples = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, int> _shaderCounts = new(StringComparer.OrdinalIgnoreCase);
    readonly List<string> _overlayRefModels = new();
    int _pmgsScanned;
    int _locatorsScannedModels;
    int _locatorsScanned;
    int _locatorsIdentityFileOrder1;
    int _locatorsIdentityFileOrder4;
    bool _collected;

    // ---------------------------------------------------------------- collect

    public void Collect() {
        if (_collected) return;
        _collected = true;
        SignDefLoader.EnsureLoaded();
        for (int i = 0; i < SignDefLoader.Count; i++) {
            SignDefEntry? def = SignDefLoader.GetSign((uint)i);
            if (def == null || string.IsNullOrWhiteSpace(def.ModelPath)) continue;
            _signs.Add(new SignModelRow { Def = def, Model = CollectModel(def.ModelPath) });
        }
        CollectOverlays();
        CollectHookupUnits();
        CollectDecals();
        CollectShaderStats();
        ScanQuatOrderAndOverlayRefs();
    }

    void CollectOverlays() {
        if (_overlays.Count > 0) return;
        foreach (string name in new[] { "city", "road", "dir", "arrow" }) {
            ModelFacts model = CollectModel("/model/sign/overlay/" + name + ".pmd");
            model.IsOverlay = true;
            model.OverlayName = name;
            _overlays.Add(model);
        }
    }

    void CollectDecals() {
        if (_decals.Count > 0) return;
        SignDefLoader.EnsureLoaded();
        for (int i = 0; i < SignDefLoader.Count; i++) {
            SignDefEntry? def = SignDefLoader.GetSign((uint)i);
            if (def == null || string.IsNullOrWhiteSpace(def.DecalMaterial)) continue;
            var decal = new DecalFacts {
                SignNum = def.SignNum,
                DecalName = def.DecalMaterial,
                ModelPath = def.ModelPath,
                Size = def.DecalSize,
                Offset = def.DecalOffset,
                MatPath = "/material/decal/" + def.DecalMaterial + ".mat",
            };
            decal.Mat = ResolveMat(decal.MatPath);
            _decals.Add(decal);
        }
    }

    void CollectHookupUnits() {
        foreach (string file in GamePaths.Vfs.EnumerateFiles("unit/hookup", "sign_*.sii")) {
            string text;
            try {
                text = ReadText(file);
            } catch {
                continue;
            }
            var unit = new HookupUnit { File = file };
            foreach (string rawLine in text.Split('\n')) {
                string line = rawLine.Trim();
                if (line.StartsWith("sign_overlay", StringComparison.OrdinalIgnoreCase) && line.Contains(':')) {
                    unit.UnitName = line[(line.IndexOf(':') + 1)..].Trim();
                } else if (line.StartsWith("model_type", StringComparison.OrdinalIgnoreCase)) {
                    unit.ModelType = ParseIntAfterColon(line);
                } else if (line.StartsWith("board_index", StringComparison.OrdinalIgnoreCase)) {
                    unit.BoardIndex = ParseIntAfterColon(line);
                }
            }
            _hookups.Add(unit);
        }
        _hookups.Sort((a, b) => string.CompareOrdinal(a.UnitName, b.UnitName));
    }

    void CollectShaderStats() {
        _shaderCounts.Clear();
        _shaderExamples.Clear();
        foreach (var pair in _matCache) {
            if (!pair.Value.Exists || string.IsNullOrEmpty(pair.Value.Shader)) continue;
            AddShaderUse(pair.Value.Shader, pair.Key);
        }
    }

    void AddShaderUse(string shader, string matPath) {
        _shaderCounts[shader] = _shaderCounts.GetValueOrDefault(shader) + 1;
        if (!_shaderExamples.TryGetValue(shader, out var list)) {
            list = new List<string>();
            _shaderExamples[shader] = list;
        }
        if (list.Count < 3) list.Add(matPath);
    }

    // ---------------------------------------------------------------- PMD/PMG model

    ModelFacts CollectModel(string pmdPath) {
        var facts = new ModelFacts { RequestedPath = pmdPath };
        string normalized = GamePaths.NormalizeRelativePath(pmdPath);
        facts.PmdPath = normalized;
        facts.PmgPath = normalized.Replace(".pmd", ".pmg", StringComparison.OrdinalIgnoreCase);
        facts.PmcPath = normalized.Replace(".pmd", ".pmc", StringComparison.OrdinalIgnoreCase);
        facts.PmdExists = SafeExists(normalized);
        facts.PmgExists = SafeExists(facts.PmgPath);
        facts.PmcExists = SafeExists(facts.PmcPath);
        if (!facts.PmdExists) return facts;

        PmdFile pmd;
        try {
            pmd = Cache.LoadPmd(normalized);
        } catch (Exception e) {
            facts.LoadError = e.GetType().Name + ": " + e.Message;
            return facts;
        }

        facts.Version = pmd.version;
        facts.MaterialCount = (int)pmd.materialCount;
        facts.LookCount = (int)pmd.lookCount;
        facts.MeshCount = (int)pmd.meshCount;
        facts.VariantCount = (int)pmd.variantCount;
        facts.GroupCount = (int)pmd.groupCount;
        facts.AttribCount = (int)pmd.attribCount;
        facts.MaterialPathLength = pmd.materialPathLength;
        facts.AttribValueSize = pmd.attribValueSize;

        foreach (var look in pmd.looks) facts.Looks.Add(TokenText(look.Value));
        foreach (var variant in pmd.variants) facts.Variants.Add(TokenText(variant.Value));

        CheckPmdLayout(facts, pmd);

        PmgFile? pmg = pmd.pmgFile;
        if (pmg != null) {
            facts.LocatorCount = pmg.locatorCount;
            facts.BoneCount = pmg.boneCount;
            foreach (var group in pmg.groups) {
                facts.Groups.Add(new GroupFacts {
                    Index = facts.Groups.Count,
                    Name = TokenText(group.name.Value),
                    MeshCount = group.meshCount,
                    MeshId = group.meshID,
                    LocatorCount = group.locatorCount,
                    LocatorId = group.locatorID,
                });
            }
            if (pmg.meshes != null) {
                for (int m = 0; m < pmg.meshes.Length; m++) {
                    MeshFacts mesh = BuildMeshFacts(m, pmg.meshes[m], facts.Groups, facts);
                    facts.Meshes.Add(mesh);
                    facts.ModelAabb.Add(mesh.Aabb);
                    facts.TotalIndices += (int)mesh.IndexCount;
                    facts.TotalVertices += (int)mesh.VertexCount;
                }
            }
            if (pmg.locators is { Length: > 0 }) BuildLocators(facts, pmg);
        }

        BuildMaterialFacts(facts, pmd);
        CollectPmc(facts);
        return facts;
    }

    void CheckPmdLayout(ModelFacts facts, PmdFile pmd) {
        uint expected = 64;
        if (pmd.lookOffset != expected) facts.Anomalies.Add($"lookOffset {pmd.lookOffset}!={expected}");
        expected += 8u * pmd.lookCount;
        if (pmd.variantOffset != expected) facts.Anomalies.Add($"variantOffset {pmd.variantOffset}!={expected}");
        expected += 8u * pmd.variantCount;
        if (pmd.partAttribOffset != expected) facts.Anomalies.Add($"partAttribOffset {pmd.partAttribOffset}!={expected}");
        expected += 8u * pmd.groupCount;
        if (pmd.attribOffset != expected) facts.Anomalies.Add($"attribOffset {pmd.attribOffset}!={expected}");
        expected += 16u * pmd.attribCount;
        if (pmd.attribValueOffset != expected) facts.Anomalies.Add($"attribValueOffset {pmd.attribValueOffset}!={expected}");
        expected += pmd.variantCount * pmd.attribValueSize;
        if (pmd.matrialOffset != expected) facts.Anomalies.Add($"matrialOffset {pmd.matrialOffset}!={expected}");
        expected += 4u * pmd.lookCount * pmd.materialCount;
        if (pmd.matrialPathOffset != expected) facts.Anomalies.Add($"matrialPathOffset {pmd.matrialPathOffset}!={expected}");
        expected += pmd.materialPathLength;
        try {
            using Stream stream = GamePaths.Vfs.OpenRead(facts.PmdPath);
            if (stream.Length != expected) facts.Anomalies.Add($"pmd file size {stream.Length}!={expected}");
        } catch {
            // ignore
        }
    }

    void BuildMaterialFacts(ModelFacts facts, PmdFile pmd) {
        int lookCount = (int)pmd.lookCount;
        int materialCount = (int)pmd.materialCount;
        if (lookCount <= 0 || materialCount <= 0) return;
        for (int look = 0; look < lookCount; look++) {
            string lookName = look < facts.Looks.Count ? facts.Looks[look] : "";
            for (int slot = 0; slot < materialCount; slot++) {
                int flat = look * materialCount + slot;
                if (flat >= pmd.matrialOffsets.Length) {
                    facts.Anomalies.Add($"matrialOffsets missing flat index {flat}");
                    continue;
                }
                uint offset = pmd.matrialOffsets[flat];
                int byteIndex = (int)offset - (int)pmd.matrialPathOffset;
                string matPath;
                if (byteIndex >= 0 && byteIndex < pmd.materialPaths.Length) {
                    matPath = DecodeAsciiZ(pmd.materialPaths, byteIndex);
                } else if (offset < pmd.materialPaths.Length) {
                    byteIndex = (int)offset;
                    matPath = DecodeAsciiZ(pmd.materialPaths, byteIndex);
                    facts.Anomalies.Add($"material offset {offset} looks block-relative (look {look} slot {slot})");
                } else {
                    facts.Anomalies.Add($"material offset {offset} outside materialPaths block (look {look} slot {slot})");
                    matPath = "";
                }
                facts.Materials.Add(new MaterialFacts {
                    Look = look,
                    LookName = lookName,
                    Slot = slot,
                    RawOffset = offset,
                    PathByteIndex = byteIndex,
                    MatPath = matPath,
                    Mat = ResolveMat(matPath),
                });
            }
        }
    }

    MeshFacts BuildMeshFacts(int index, PmgFile.Mesh mesh, List<GroupFacts> groups, ModelFacts facts) {
        var mf = new MeshFacts {
            Index = index,
            MaterialSlot = mesh.material,
            IndexCount = mesh.triangleCount,
            VertexCount = mesh.vertsCount,
            BoundCenter = mesh.boundInfo.center,
            BoundDiagonal = mesh.boundInfo.diagonalSize,
            BoundCoord1 = mesh.boundInfo.coord1,
            BoundCoord2 = mesh.boundInfo.coord2,
        };
        for (int g = 0; g < groups.Count; g++) {
            if (index >= groups[g].MeshId && index < groups[g].MeshId + groups[g].MeshCount) {
                mf.GroupIndex = g;
                mf.GroupName = groups[g].Name;
                break;
            }
        }
        if (mesh.vertex == null || mesh.vertex.Length == 0) {
            facts.Anomalies.Add($"mesh {index}: no vertices");
            return mf;
        }
        foreach (Vec3 v in mesh.vertex) mf.Aabb.Add(v);
        mf.DominantNormal = DescribeDominantNormal(mesh);
        mf.Planes.AddRange(ExtractBoardPlanes(mf, mesh));
        mf.Faces.AddRange(ExtractFacePatches(mf, mesh));
        return mf;
    }

    static string DescribeDominantNormal(PmgFile.Mesh mesh) {
        if (mesh.normal == null) return "";
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (Vec3 n in mesh.normal) {
            string key = AxisLabel(n);
            if (key.Length == 0) continue;
            counts[key] = counts.GetValueOrDefault(key) + 1;
        }
        if (counts.Count == 0) return "non-axis";
        return string.Join(" ", counts.OrderByDescending(kv => kv.Value).Take(3).Select(kv => kv.Key + "x" + kv.Value));
    }

    static string AxisLabel(Vec3 n) {
        float ax = MathF.Abs(n.x), ay = MathF.Abs(n.y), az = MathF.Abs(n.z);
        if (ax >= 0.98f && ax >= ay && ax >= az) return n.x > 0 ? "+X" : "-X";
        if (ay >= 0.98f && ay >= az) return n.y > 0 ? "+Y" : "-Y";
        if (az >= 0.98f) return n.z > 0 ? "+Z" : "-Z";
        return "";
    }

    /// <summary>
    /// Extracts flat, plane-like patches from a mesh: triangles whose geometric normal is axis-aligned
    /// along the mesh's thinnest AABB axis, grouped by plane offset and then split into connected
    /// components (shared vertex indices). On the shipped sign models this yields one entry per board
    /// plate quad (e.g. three 4.5x3.0 quads for big_road9).
    /// </summary>
    static List<BoardPlane> ExtractBoardPlanes(MeshFacts mf, PmgFile.Mesh mesh) {
        var planes = new List<BoardPlane>();
        if (mesh.vertex == null || mesh.vertex.Length < 3 || mesh.triangle == null || mesh.triangle.Length < 3) {
            return planes;
        }
        Aabb aabb = mf.Aabb;
        float max = aabb.MaxSize;
        if (max <= 0f) return planes;
        int thinAxis = aabb.ThinAxisIndex;
        float thinSize = thinAxis == 0 ? aabb.SizeX : thinAxis == 1 ? aabb.SizeY : aabb.SizeZ;
        if (thinSize > 0.02f * max) return planes;

        var triangleGroups = new Dictionary<long, (int WindingSign, float Plane, List<int> Triangles)>();
        for (int t = 0; t + 2 < mesh.triangle.Length; t += 3) {
            int i0 = mesh.triangle[t], i1 = mesh.triangle[t + 1], i2 = mesh.triangle[t + 2];
            if (i0 >= mesh.vertex.Length || i1 >= mesh.vertex.Length || i2 >= mesh.vertex.Length) continue;
            Vec3 a = mesh.vertex[i0], b = mesh.vertex[i1], c = mesh.vertex[i2];
            Vec3 n = Normalize(Cross(Sub(b, a), Sub(c, a)));
            float comp = thinAxis == 0 ? n.x : thinAxis == 1 ? n.y : n.z;
            if (MathF.Abs(comp) < 0.98f) continue;
            int windingSign = comp > 0 ? 1 : -1;
            float plane = thinAxis == 0 ? a.x : thinAxis == 1 ? a.y : a.z;
            long key = ((long)windingSign << 32) ^ (long)MathF.Round(plane * 100f);
            if (!triangleGroups.TryGetValue(key, out var group)) {
                group = (windingSign, plane, new List<int>());
                triangleGroups[key] = group;
            }
            group.Triangles.Add(t);
        }

        foreach (var pair in triangleGroups) {
            (int windingSign, float planeCoord, List<int> triangles) = pair.Value;
            var vertexToNode = new Dictionary<int, int>();
            var parent = new List<int>();
            int Find(int x) {
                while (parent[x] != x) {
                    parent[x] = parent[parent[x]];
                    x = parent[x];
                }
                return x;
            }
            void Union(int x, int y) {
                int rx = Find(x), ry = Find(y);
                if (rx != ry) parent[ry] = rx;
            }
            int Node(int vertex) {
                if (vertexToNode.TryGetValue(vertex, out int node)) return node;
                node = parent.Count;
                vertexToNode[vertex] = node;
                parent.Add(node);
                return node;
            }
            foreach (int t in triangles) {
                int n0 = Node(mesh.triangle[t]), n1 = Node(mesh.triangle[t + 1]), n2 = Node(mesh.triangle[t + 2]);
                Union(n0, n1);
                Union(n0, n2);
            }
            var triangleCountByRoot = new Dictionary<int, int>();
            foreach (int t in triangles) {
                int root = Find(vertexToNode[mesh.triangle[t]]);
                triangleCountByRoot[root] = triangleCountByRoot.GetValueOrDefault(root) + 1;
            }
            var verticesByRoot = new Dictionary<int, List<int>>();
            foreach (var use in vertexToNode) {
                int root = Find(use.Value);
                if (!verticesByRoot.TryGetValue(root, out var verts)) {
                    verts = new List<int>();
                    verticesByRoot[root] = verts;
                }
                verts.Add(use.Key);
            }
            foreach (var root in triangleCountByRoot) {
                List<int> vertices = verticesByRoot[root.Key];
                var plane = new BoardPlane {
                    MeshIndex = mf.Index,
                    MaterialSlot = mf.MaterialSlot,
                    Axis = thinAxis == 0 ? "X" : thinAxis == 1 ? "Y" : "Z",
                    WindingSign = windingSign,
                    PlaneCoord = planeCoord,
                    Triangles = root.Value,
                    Vertices = vertices.Count,
                };
                // The side the asset is authored to be seen from is the STORED vertex normal side.
                // (Right-handed triangle winding points the other way in this format; see overlay quads.)
                float storedSum = 0f;
                bool first = true;
                foreach (int vi in vertices) {
                    Vec3 v = mesh.vertex[vi];
                    if (mesh.normal != null && vi < mesh.normal.Length) {
                        Vec3 n = mesh.normal[vi];
                        storedSum += thinAxis == 0 ? n.x : thinAxis == 1 ? n.y : n.z;
                    }
                    if (first) {
                        plane.Min = v;
                        plane.Max = v;
                        first = false;
                    } else {
                        plane.Min = new Vec3(MathF.Min(plane.Min.x, v.x), MathF.Min(plane.Min.y, v.y), MathF.Min(plane.Min.z, v.z));
                        plane.Max = new Vec3(MathF.Max(plane.Max.x, v.x), MathF.Max(plane.Max.y, v.y), MathF.Max(plane.Max.z, v.z));
                    }
                }
                plane.NormalSign = MathF.Abs(storedSum) > 1e-3f ? (storedSum > 0 ? 1 : -1) : -windingSign;
                var sizes = new (string Axis, float Size)[] {
                    ("X", plane.Max.x - plane.Min.x),
                    ("Y", plane.Max.y - plane.Min.y),
                    ("Z", plane.Max.z - plane.Min.z),
                };
                var sorted = sizes.Where(s => s.Axis != plane.Axis).OrderByDescending(s => s.Size).ToArray();
                plane.UAxis = sorted[0].Axis;
                plane.VAxis = sorted[1].Axis;
                plane.UExtent = sorted[0].Size;
                plane.VExtent = sorted[1].Size;
                plane.AxisExtent = sizes.First(s => s.Axis == plane.Axis).Size;
                planes.Add(plane);
            }
        }
        planes.Sort((a, b) => {
            int c = a.PlaneCoord.CompareTo(b.PlaneCoord);
            if (c != 0) return c;
            c = a.Min.y.CompareTo(b.Min.y);
            return c != 0 ? c : a.Min.x.CompareTo(b.Min.x);
        });
        return planes;
    }

    /// <summary>
    /// General axis-aligned face patch detector (no thin-AABB requirement): groups triangles by
    /// (axis, winding side, plane offset) and reports the ones with meaningful area. Used for board
    /// signs whose plate shares one mesh with their post (oneway_left/right, speedlimit, …).
    /// </summary>
    static List<BoardPlane> ExtractFacePatches(MeshFacts mf, PmgFile.Mesh mesh, float minArea = 0.2f, int maxPatches = 16) {
        var patches = new List<BoardPlane>();
        if (mesh.vertex == null || mesh.vertex.Length < 3 || mesh.triangle == null || mesh.triangle.Length < 3) {
            return patches;
        }
        for (int axis = 0; axis < 3; axis++) {
            var groups = new Dictionary<long, (int WindingSign, float Plane, List<int> Triangles, float Area)>();
            for (int t = 0; t + 2 < mesh.triangle.Length; t += 3) {
                int i0 = mesh.triangle[t], i1 = mesh.triangle[t + 1], i2 = mesh.triangle[t + 2];
                if (i0 >= mesh.vertex.Length || i1 >= mesh.vertex.Length || i2 >= mesh.vertex.Length) continue;
                Vec3 a = mesh.vertex[i0], b = mesh.vertex[i1], c = mesh.vertex[i2];
                Vec3 cross = Cross(Sub(b, a), Sub(c, a));
                float doubleArea = MathF.Sqrt(Dot(cross, cross));
                if (doubleArea < 1e-6f) continue;
                Vec3 n = Mul(cross, 1f / doubleArea);
                float comp = axis == 0 ? n.x : axis == 1 ? n.y : n.z;
                if (MathF.Abs(comp) < 0.98f) continue;
                int windingSign = comp > 0 ? 1 : -1;
                float plane = axis == 0 ? a.x : axis == 1 ? a.y : a.z;
                long key = ((long)windingSign << 40) ^ ((long)MathF.Round(plane * 100f) << 8) ^ (uint)axis;
                if (!groups.TryGetValue(key, out var group)) {
                    group = (windingSign, plane, new List<int>(), 0f);
                }
                group.Triangles.Add(t);
                groups[key] = (group.WindingSign, group.Plane, group.Triangles, group.Area + doubleArea * 0.5f);
            }
            foreach (var pair in groups) {
                (int windingSign, float planeCoord, List<int> triangles, float area) = pair.Value;
                if (area < minArea) continue;
                var plane = new BoardPlane {
                    MeshIndex = mf.Index,
                    MaterialSlot = mf.MaterialSlot,
                    Axis = axis == 0 ? "X" : axis == 1 ? "Y" : "Z",
                    WindingSign = windingSign,
                    PlaneCoord = planeCoord,
                    Triangles = triangles.Count,
                    Area = area,
                };
                var usedVertices = new HashSet<int>();
                foreach (int t in triangles) {
                    usedVertices.Add(mesh.triangle[t]);
                    usedVertices.Add(mesh.triangle[t + 1]);
                    usedVertices.Add(mesh.triangle[t + 2]);
                }
                float storedSum = 0f;
                bool first = true;
                foreach (int vi in usedVertices) {
                    Vec3 v = mesh.vertex[vi];
                    if (mesh.normal != null && vi < mesh.normal.Length) {
                        Vec3 n = mesh.normal[vi];
                        storedSum += axis == 0 ? n.x : axis == 1 ? n.y : n.z;
                    }
                    if (first) {
                        plane.Min = v;
                        plane.Max = v;
                        first = false;
                    } else {
                        plane.Min = new Vec3(MathF.Min(plane.Min.x, v.x), MathF.Min(plane.Min.y, v.y), MathF.Min(plane.Min.z, v.z));
                        plane.Max = new Vec3(MathF.Max(plane.Max.x, v.x), MathF.Max(plane.Max.y, v.y), MathF.Max(plane.Max.z, v.z));
                    }
                }
                plane.Vertices = usedVertices.Count;
                plane.NormalSign = MathF.Abs(storedSum) > 1e-3f ? (storedSum > 0 ? 1 : -1) : -windingSign;
                var sizes = new (string Axis, float Size)[] {
                    ("X", plane.Max.x - plane.Min.x),
                    ("Y", plane.Max.y - plane.Min.y),
                    ("Z", plane.Max.z - plane.Min.z),
                };
                var sorted = sizes.Where(s => s.Axis != plane.Axis).OrderByDescending(s => s.Size).ToArray();
                plane.UAxis = sorted[0].Axis;
                plane.VAxis = sorted[1].Axis;
                plane.UExtent = sorted[0].Size;
                plane.VExtent = sorted[1].Size;
                plane.AxisExtent = sizes.First(s => s.Axis == plane.Axis).Size;
                patches.Add(plane);
            }
        }
        patches.Sort((a, b) => b.Area.CompareTo(a.Area));
        if (patches.Count > maxPatches) patches = patches.GetRange(0, maxPatches);
        return patches;
    }

    void BuildLocators(ModelFacts facts, PmgFile pmg) {
        byte[]? pmgBytes = null;
        try {
            pmgBytes = ReadAllBytes(facts.PmgPath);
        } catch {
            // locator unit names unavailable; positions/rotations still printed
        }
        for (int l = 0; l < pmg.locators.Length; l++) {
            PmgFile.Locator locator = pmg.locators[l];
            var lf = new LocatorFacts {
                Index = l,
                Token = TokenText(locator.name.Value),
                Position = locator.position,
                Scale = locator.scale,
                F0 = locator.rotation.x,
                F1 = locator.rotation.y,
                F2 = locator.rotation.z,
                F3 = locator.rotation.w,
            };
            for (int g = 0; g < facts.Groups.Count; g++) {
                if (l >= facts.Groups[g].LocatorId && l < facts.Groups[g].LocatorId + facts.Groups[g].LocatorCount) {
                    lf.GroupIndex = g;
                    break;
                }
            }
            if (pmgBytes != null && pmg.locaterNameOffset >= 0 && locator.nameOffset >= 0 &&
                pmg.locaterNameOffset + locator.nameOffset < pmgBytes.Length) {
                lf.UnitName = DecodeAsciiZ(pmgBytes, pmg.locaterNameOffset + locator.nameOffset, 64);
            }
            // pmg_locator_t rotation = 4 floats f0..f3. Prism3D quat_t order is (w,x,y,z) — the schema
            // PmgBoneTable byte-verified for the 4x4/rotation fields of the same format family.
            var q1 = new Quat(lf.F0, lf.F1, lf.F2, lf.F3);
            var q4 = new Quat(lf.F3, lf.F0, lf.F1, lf.F2);
            lf.IdentityFileOrder1 = MathF.Abs(lf.F0 - 1f) < 1e-4f &&
                                    MathF.Abs(lf.F1) + MathF.Abs(lf.F2) + MathF.Abs(lf.F3) < 1e-4f;
            lf.IdentityFileOrder4 = MathF.Abs(lf.F3 - 1f) < 1e-4f &&
                                    MathF.Abs(lf.F0) + MathF.Abs(lf.F1) + MathF.Abs(lf.F2) < 1e-4f;
            Quat.ToAxisAngle(q1, out lf.AngleDeg, out lf.Axis);
            lf.BasisX = Quat.Rotate(q1, new Vec3(1, 0, 0));
            lf.BasisY = Quat.Rotate(q1, new Vec3(0, 1, 0));
            lf.BasisZ = Quat.Rotate(q1, new Vec3(0, 0, 1));
            // The overlay quad's stored normal is -Z; a placed overlay faces along R * (-Z).
            lf.OverlayNormalWxyz = Quat.Rotate(q1, new Vec3(0, 0, -1));
            lf.OverlayNormalXyzw = Quat.Rotate(q4, new Vec3(0, 0, -1));
            lf.OverlayHint = GuessOverlayHint(lf.UnitName);
            facts.Locators.Add(lf);
        }
    }

    void CollectPmc(ModelFacts facts) {
        if (!facts.PmcExists) return;
        byte[]? bytes;
        try {
            bytes = ReadAllBytes(facts.PmcPath);
        } catch (Exception e) {
            facts.PmcError = "read: " + e.Message;
            return;
        }
        facts.PmcBytes = bytes.Length;
        if (bytes.Length >= 40) {
            facts.PmcFileVersion = BitConverter.ToInt32(bytes, 0);
            facts.PmcHeaderLookCount = BitConverter.ToInt32(bytes, 4);
            facts.PmcHeaderVariantCount = BitConverter.ToInt32(bytes, 8);
            facts.PmcHeaderMaterialCount = BitConverter.ToInt32(bytes, 12);
            facts.PmcHeaderPieceCount = BitConverter.ToInt32(bytes, 16);
        }
        try {
            var pmc = new PmcFile(facts.PmcPath);
            foreach (PmcFile.PmcBlock block in pmc.Collisions) {
                facts.PmcBlocks.Add(new PmcBlockFacts {
                    Center = block.Center,
                    Size = block.Size,
                    Rotation = block.Rotation,
                });
            }
        } catch (Exception e) {
            facts.PmcError = e.GetType().Name + ": " + e.Message;
        }
    }

    // ---------------------------------------------------------------- materials / textures

    MatResolved ResolveMat(string matPath) {
        string normalized = GamePaths.NormalizeRelativePath(matPath);
        if (normalized.Length == 0) return new MatResolved { MatPath = "", Exists = false, Error = "empty path" };
        if (_matCache.TryGetValue(normalized, out MatResolved? cached)) return cached;
        var resolved = new MatResolved { MatPath = normalized };
        _matCache[normalized] = resolved;
        if (!SafeExists(normalized)) {
            resolved.Exists = false;
            resolved.Error = "missing .mat";
            return resolved;
        }
        resolved.Exists = true;
        DefReader reader;
        try {
            reader = new DefReader(normalized);
        } catch (Exception e) {
            resolved.Error = e.Message;
            return resolved;
        }
        if (reader.keys.TryGetValue("material", out string? shaderValue)) {
            resolved.Shader = StripQuotes(shaderValue);
        } else {
            resolved.Error = "no material key";
            return resolved;
        }
        string matDir = normalized.Contains('/') ? normalized[..(normalized.LastIndexOf('/') + 1)] : "";
        var textureRefs = new List<string>();
        for (int i = 0; reader.keys.ContainsKey("texture[" + i + "]"); i++) {
            if (reader.keys.TryGetValue("texture[" + i + "]", out string? tex)) textureRefs.Add(StripQuotes(tex));
        }
        if (textureRefs.Count == 0 && reader.keys.TryGetValue("texture", out string? single)) {
            textureRefs.Add(StripQuotes(single));
        }
        for (int i = 0; i < textureRefs.Count; i++) {
            resolved.Textures.Add(ResolveTexture(i, textureRefs[i], matDir));
        }
        return resolved;
    }

    TextureFacts ResolveTexture(int index, string declared, string matDir) {
        string tobjPath = declared.Contains('/') ? declared : matDir + declared;
        tobjPath = GamePaths.NormalizeRelativePath(tobjPath);
        if (_tobjCache.TryGetValue(tobjPath, out TextureFacts? cached)) {
            return new TextureFacts {
                Index = index,
                DeclaredPath = declared,
                TobjPath = cached.TobjPath,
                TobjExists = cached.TobjExists,
                TobjBytes = cached.TobjBytes,
                DdsPath = cached.DdsPath,
                DdsExists = cached.DdsExists,
                DdsBytes = cached.DdsBytes,
                Width = cached.Width,
                Height = cached.Height,
                MipCount = cached.MipCount,
                Format = cached.Format,
                Error = cached.Error,
            };
        }
        var tf = new TextureFacts { Index = index, DeclaredPath = declared, TobjPath = tobjPath };
        _tobjCache[tobjPath] = tf;
        tf.TobjExists = SafeExists(tobjPath);
        if (!tf.TobjExists) {
            tf.Error = "missing .tobj";
            return tf;
        }
        try {
            byte[] tobjBytes = ReadAllBytes(tobjPath);
            tf.TobjBytes = tobjBytes.Length;
            string texturePath = ExtractTrailingAscii(tobjBytes);
            if (string.IsNullOrEmpty(texturePath)) {
                tf.Error = "no texture path inside .tobj";
                return tf;
            }
            string ddsPath = texturePath.Contains('/')
                ? texturePath
                : (tobjPath.Contains('/') ? tobjPath[..(tobjPath.LastIndexOf('/') + 1)] : "") + texturePath;
            tf.DdsPath = GamePaths.NormalizeRelativePath(ddsPath);
            tf.DdsExists = SafeExists(tf.DdsPath);
            if (!tf.DdsExists) {
                tf.Error = "missing .dds";
                return tf;
            }
            FillDdsHeader(tf);
        } catch (Exception e) {
            tf.Error = e.Message;
        }
        return tf;
    }

    static void FillDdsHeader(TextureFacts tf) {
        using Stream stream = GamePaths.Vfs.OpenRead(tf.DdsPath);
        long length = stream.Length;
        tf.DdsBytes = length;
        var buffer = new byte[(int)Math.Min(148, length)];
        int read = 0;
        while (read < buffer.Length) {
            int n = stream.Read(buffer, read, buffer.Length - read);
            if (n <= 0) break;
            read += n;
        }
        if (read < 128 || BitConverter.ToUInt32(buffer, 0) != 0x20534444) {
            tf.Error = "invalid DDS header";
            return;
        }
        tf.Height = (int)BitConverter.ToUInt32(buffer, 12);
        tf.Width = (int)BitConverter.ToUInt32(buffer, 16);
        tf.MipCount = (int)BitConverter.ToUInt32(buffer, 28);
        uint fourCc = BitConverter.ToUInt32(buffer, 84);
        if (fourCc == 0) {
            tf.Format = "RGBA" + BitConverter.ToUInt32(buffer, 88);
        } else {
            var chars = new char[4];
            for (int i = 0; i < 4; i++) chars[i] = (char)((fourCc >> (8 * i)) & 0xFF);
            tf.Format = new string(chars).TrimEnd('\0');
        }
    }

    static string ExtractTrailingAscii(byte[] bytes) {
        int end = bytes.Length - 1;
        while (end >= 0 && (bytes[end] == 0 || bytes[end] == ' ')) end--;
        if (end < 0) return "";
        int start = end;
        while (start > 0 && bytes[start - 1] >= 32 && bytes[start - 1] < 127) start--;
        return Encoding.ASCII.GetString(bytes, start, end - start + 1);
    }

    // ---------------------------------------------------------------- project-wide scans

    void ScanQuatOrderAndOverlayRefs() {
        try {
            foreach (string pmgPath in GamePaths.Vfs.EnumerateFiles("", "*.pmg")) {
                try {
                    _pmgsScanned++;
                    using Stream stream = GamePaths.Vfs.OpenRead(pmgPath);
                    var header = new byte[116];
                    int read = 0;
                    while (read < header.Length) {
                        int n = stream.Read(header, read, header.Length - read);
                        if (n <= 0) break;
                        read += n;
                    }
                    if (read < 116) continue;
                    int locatorCount = BitConverter.ToInt32(header, 16);
                    if (locatorCount <= 0) continue;
                    int locatorOffset = BitConverter.ToInt32(header, 68);
                    int nameBlockOffset = BitConverter.ToInt32(header, 76);
                    int nameBlockSize = BitConverter.ToInt32(header, 80);
                    var locatorBytes = new byte[locatorCount * 44];
                    stream.Position = locatorOffset;
                    int locRead = 0;
                    while (locRead < locatorBytes.Length) {
                        int n = stream.Read(locatorBytes, locRead, locatorBytes.Length - locRead);
                        if (n <= 0) break;
                        locRead += n;
                    }
                    byte[] nameBytes = Array.Empty<byte>();
                    if (nameBlockSize > 0 && nameBlockOffset > 0) {
                        nameBytes = new byte[nameBlockSize];
                        stream.Position = nameBlockOffset;
                        int nameRead = 0;
                        while (nameRead < nameBytes.Length) {
                            int n = stream.Read(nameBytes, nameRead, nameBytes.Length - nameRead);
                            if (n <= 0) break;
                            nameRead += n;
                        }
                    }
                    _locatorsScannedModels++;
                    bool referencesOverlay = false;
                    var unitNames = new List<string>();
                    for (int i = 0; i < locatorCount; i++) {
                        int o = i * 44;
                        if (o + 44 > locRead) break;
                        float f0 = BitConverter.ToSingle(locatorBytes, o + 24);
                        float f1 = BitConverter.ToSingle(locatorBytes, o + 28);
                        float f2 = BitConverter.ToSingle(locatorBytes, o + 32);
                        float f3 = BitConverter.ToSingle(locatorBytes, o + 36);
                        _locatorsScanned++;
                        if (MathF.Abs(f0 - 1f) < 1e-4f && MathF.Abs(f1) + MathF.Abs(f2) + MathF.Abs(f3) < 1e-4f) {
                            _locatorsIdentityFileOrder1++;
                        }
                        if (MathF.Abs(f3 - 1f) < 1e-4f && MathF.Abs(f0) + MathF.Abs(f1) + MathF.Abs(f2) < 1e-4f) {
                            _locatorsIdentityFileOrder4++;
                        }
                        int nameOffset = BitConverter.ToInt32(locatorBytes, o + 40);
                        if (nameOffset >= 0 && nameOffset < nameBytes.Length) {
                            string name = DecodeAsciiZ(nameBytes, nameOffset, 64);
                            if (name.StartsWith("sign.", StringComparison.Ordinal)) {
                                referencesOverlay = true;
                                unitNames.Add(name);
                            }
                        }
                    }
                    if (referencesOverlay) {
                        _overlayRefModels.Add(pmgPath + " -> " + string.Join(", ", unitNames.Distinct()));
                    }
                } catch {
                    // unreadable model: skip
                }
            }
        } catch (Exception e) {
            Console.WriteLine("[scan] model pmg enumeration failed: " + e.Message);
        }
    }

    // ---------------------------------------------------------------- reporting

    public void RunAll() {
        Console.WriteLine("=== Sign asset inventory (Bus Driver sign.def + overlay + decals) ===");
        Console.WriteLine($"base: {GamePaths.BasePath}");
        Console.WriteLine($"mount: {string.Join(" -> ", GameDataMount.Describe().LayerDescriptions)}");
        Console.WriteLine($"sign.def entries: {_signs.Count}; random_signs tokens: {SignDefLoader.RandomSigns.Count}");
        Console.WriteLine();
        PrintSummary();
        PrintModelDetails();
        PrintOverlays();
        PrintDecals();
        PrintLocators();
        PrintPmc();
        PrintHookup();
        PrintShaders();
        PrintOverlayReferences();
        PrintAnomaliesAndMissing();
        PrintConclusions();
    }

    public void PrintSummary() {
        Console.WriteLine("=== 1. sign.def model inventory ===");
        Console.WriteLine("signNum | boardKind fall short nocollide | decal(size/off) | model | files | ver mat look mesh grp loc bone | AABB size | AABB min..max");
        foreach (SignModelRow row in _signs) {
            ModelFacts m = row.Model;
            string decal = string.IsNullOrEmpty(row.Def.DecalMaterial)
                ? "-"
                : row.Def.DecalMaterial + "(" + string.Join("-", row.Def.DecalSize.Select(F)) + "/" +
                  string.Join("-", row.Def.DecalOffset.Select(F)) + ")";
            string aabb = m.ModelAabb.Has ? V(new Vec3(m.ModelAabb.SizeX, m.ModelAabb.SizeY, m.ModelAabb.SizeZ)) : "-";
            string bounds = m.ModelAabb.Has ? V(m.ModelAabb.Min) + ".." + V(m.ModelAabb.Max) : "-";
            string files = m.PmdExists ? (m.PmgExists ? "pmd+pmg" : "pmd only") : "MISSING";
            if (m.PmcExists) files += "+pmc";
            Console.WriteLine(
                $"sign{row.Def.SignNum,-2} | {row.Def.BoardKind,2} {Bool(row.Def.Fall),5} {Bool(row.Def.Short),5} {Bool(row.Def.NoCollide),9} | " +
                $"{decal,-28} | {row.Def.ModelPath,-52} | {files,-12} | " +
                $"{m.Version} {m.MaterialCount} {m.LookCount} {m.MeshCount} {m.GroupCount} {m.LocatorCount} {m.BoneCount} | {aabb,-20} | {bounds}");
            if (!m.PmdExists) Console.WriteLine($"        MISSING PMD: {row.Def.ModelPath}");
            else if (m.LoadError.Length > 0) Console.WriteLine($"        LOAD ERROR: {m.LoadError}");
        }
        Console.WriteLine();

        Console.WriteLine("=== 1b. histograms over the 59 rows ===");
        Console.WriteLine("  materials: " + string.Join(" ", _signs.GroupBy(s => s.Model.MaterialCount).OrderBy(g => g.Key).Select(g => $"{g.Key}:{g.Count()}")));
        Console.WriteLine("  looks:     " + string.Join(" ", _signs.GroupBy(s => s.Model.LookCount).OrderBy(g => g.Key).Select(g => $"{g.Key}:{g.Count()}")));
        Console.WriteLine("  meshes:    " + string.Join(" ", _signs.GroupBy(s => s.Model.MeshCount).OrderBy(g => g.Key).Select(g => $"{g.Key}:{g.Count()}")));
        Console.WriteLine("  locators:  " + string.Join(" ", _signs.GroupBy(s => s.Model.LocatorCount).OrderBy(g => g.Key).Select(g => $"{g.Key}:{g.Count()}")));
        Console.WriteLine();
    }

    public void PrintModelDetails() {
        Console.WriteLine("=== 2. per-model details (groups, meshes, board planes, materials->tobj->dds, locators) ===");
        foreach (SignModelRow row in _signs) PrintModel(row.Model, row.Def);
    }

    void PrintModel(ModelFacts m, SignDefEntry? def) {
        Console.WriteLine($"--- {(def != null ? "sign" + def.SignNum + " " : "")}{m.RequestedPath} ---");
        if (!m.PmdExists || m.LoadError.Length > 0) {
            Console.WriteLine($"  pmdExists={m.PmdExists} loadError='{m.LoadError}'");
            return;
        }
        Console.WriteLine($"  pmd v{m.Version} materials={m.MaterialCount} looks={m.LookCount} meshes={m.MeshCount} " +
                          $"variants={m.VariantCount} groups={m.GroupCount} locators={m.LocatorCount} bones={m.BoneCount} " +
                          $"attribs={m.AttribCount} matPathLen={m.MaterialPathLength}");
        Console.WriteLine("  looks: " + (m.Looks.Count == 0 ? "-" : string.Join(", ", m.Looks.Select(s => "'" + s + "'"))));
        Console.WriteLine("  variants: " + (m.Variants.Count == 0 ? "-" : string.Join(", ", m.Variants.Select(s => "'" + s + "'"))));
        foreach (string a in m.Anomalies) Console.WriteLine("  [anomaly] " + a);
        if (m.ModelAabb.Has) {
            Console.WriteLine($"  model AABB min={V(m.ModelAabb.Min)} max={V(m.ModelAabb.Max)} size={V(new Vec3(m.ModelAabb.SizeX, m.ModelAabb.SizeY, m.ModelAabb.SizeZ))} center={V(m.ModelAabb.Center)}");
            Console.WriteLine($"  model AABB minY={F(m.ModelAabb.MinY)} maxY={F(m.ModelAabb.MaxY)} minZ={F(m.ModelAabb.MinZ)} maxZ={F(m.ModelAabb.MaxZ)}");
        }
        foreach (GroupFacts g in m.Groups) {
            Console.WriteLine($"  group[{g.Index}] '{g.Name}' meshCount={g.MeshCount} meshID={g.MeshId} locatorCount={g.LocatorCount} locatorID={g.LocatorId}");
        }
        foreach (MeshFacts mesh in m.Meshes) {
            Console.WriteLine($"  mesh[{mesh.Index}] group='{mesh.GroupName}' idx={mesh.IndexCount} verts={mesh.VertexCount} " +
                              $"materialSlot={mesh.MaterialSlot} AABB size={V(new Vec3(mesh.Aabb.SizeX, mesh.Aabb.SizeY, mesh.Aabb.SizeZ))} " +
                              $"min={V(mesh.Aabb.Min)} max={V(mesh.Aabb.Max)} normals=[{mesh.DominantNormal}]");
            foreach (BoardPlane p in mesh.Planes) {
                Console.WriteLine($"      plate storedNormal={(p.NormalSign > 0 ? "+" : "-")}{p.Axis} " +
                                  $"windingNormal={(p.WindingSign > 0 ? "+" : "-")}{p.Axis} coord={F(p.PlaneCoord)} " +
                                  $"tri={p.Triangles} verts={p.Vertices} {p.UAxis}ext={F(p.UExtent)} {p.VAxis}ext={F(p.VExtent)} " +
                                  $"normalExt={F(p.AxisExtent)} min={V(p.Min)} max={V(p.Max)}");
            }
        }
        if ((def?.BoardKind ?? 0) > 0) {
            Console.WriteLine("  face patches (axis-aligned, area>=0.2, top 6 by area; plate may share a mesh with the post):");
            foreach (MeshFacts mesh in m.Meshes) {
                foreach (BoardPlane p in mesh.Faces.Take(6)) {
                    Console.WriteLine($"      face mesh[{mesh.Index}] storedNormal={(p.NormalSign > 0 ? "+" : "-")}{p.Axis} " +
                                      $"windingNormal={(p.WindingSign > 0 ? "+" : "-")}{p.Axis} coord={F(p.PlaneCoord)} area={F(p.Area)} " +
                                      $"tri={p.Triangles} {p.UAxis}ext={F(p.UExtent)} {p.VAxis}ext={F(p.VExtent)} min={V(p.Min)} max={V(p.Max)}");
                }
            }
        }
        foreach (var lookGroup in m.Materials.GroupBy(x => x.Look).OrderBy(g => g.Key)) {
            Console.WriteLine($"  look[{lookGroup.Key}] '{lookGroup.First().LookName}':");
            foreach (MaterialFacts mat in lookGroup.OrderBy(x => x.Slot)) {
                Console.WriteLine($"    mat[{mat.Slot}] rawOffset={mat.RawOffset} byteIndex={mat.PathByteIndex} path='{mat.MatPath}' " +
                                  $"exists={mat.Mat!.Exists} effect='{mat.Mat.Shader}'" + (mat.Mat.Error.Length > 0 ? $" error='{mat.Mat.Error}'" : ""));
                foreach (TextureFacts tex in mat.Mat.Textures) {
                    Console.WriteLine($"      tex[{tex.Index}] declared='{tex.DeclaredPath}' tobj='{tex.TobjPath}' tobjExists={tex.TobjExists} " +
                                      $"dds='{tex.DdsPath}' ddsExists={tex.DdsExists} " +
                                      (tex.DdsExists ? $"{tex.Width}x{tex.Height} {tex.Format} mips={tex.MipCount} bytes={tex.DdsBytes}" : "") +
                                      (tex.Error.Length > 0 ? $" error='{tex.Error}'" : ""));
                }
            }
        }
        foreach (LocatorFacts loc in m.Locators) {
            Console.WriteLine($"  locator[{loc.Index}] token='{loc.Token}' unit='{loc.UnitName}' pos={V(loc.Position)} scale={F(loc.Scale)} " +
                              $"rawQuat=({F3(loc.F0)},{F3(loc.F1)},{F3(loc.F2)},{F3(loc.F3)}) " +
                              $"wxyz=(w={F3(loc.F0)},x={F3(loc.F1)},y={F3(loc.F2)},z={F3(loc.F3)}) " +
                              $"axisAngle={F(loc.AngleDeg)}deg/{V(loc.Axis)} basisY={V(loc.BasisY)} " +
                              $"overlayNormal(wxyz)={V(loc.OverlayNormalWxyz)} overlayNormal(xyzw)={V(loc.OverlayNormalXyzw)}" +
                              (loc.OverlayHint.Length > 0 ? $" hint='{loc.OverlayHint}'" : ""));
        }
        Console.WriteLine();
    }

    public void PrintOverlays() {
        PrintOverlayGeometry();
        PrintOverlayLooks();
    }

    void PrintOverlayGeometry() {
        Console.WriteLine("=== 3. overlay model geometry (single quad per overlay PMD) ===");
        foreach (ModelFacts overlay in _overlays) {
            Console.WriteLine($"--- /model/sign/overlay/{overlay.OverlayName}.pmd ---");
            if (!overlay.PmdExists || overlay.LoadError.Length > 0) {
                Console.WriteLine($"  pmdExists={overlay.PmdExists} loadError='{overlay.LoadError}'");
                continue;
            }
            Console.WriteLine($"  v{overlay.Version} materials={overlay.MaterialCount} looks={overlay.LookCount} meshes={overlay.MeshCount} " +
                              $"groups={overlay.GroupCount} locators={overlay.LocatorCount} bones={overlay.BoneCount}");
            Console.WriteLine("  looks: " + string.Join(", ", overlay.Looks.Select(s => "'" + s + "'")));
            foreach (MeshFacts mesh in overlay.Meshes) {
                Console.WriteLine($"  mesh[{mesh.Index}] indices={mesh.IndexCount} verts={mesh.VertexCount} materialSlot={mesh.MaterialSlot} " +
                                  $"AABB min={V(mesh.Aabb.Min)} max={V(mesh.Aabb.Max)} size={V(new Vec3(mesh.Aabb.SizeX, mesh.Aabb.SizeY, mesh.Aabb.SizeZ))}");
                Console.WriteLine($"  boundInfo center={V(mesh.BoundCenter)} diagonal={F(mesh.BoundDiagonal)} coord1={V(mesh.BoundCoord1)} coord2={V(mesh.BoundCoord2)}");
            }
            try {
                PmgFile? pmg = Cache.LoadPmd(overlay.PmdPath).pmgFile;
                PmgFile.Mesh? mesh = pmg?.meshes is { Length: > 0 } meshes ? meshes[0] : null;
                if (mesh?.vertex != null && mesh.normal != null && mesh.uv != null && mesh.triangle != null) {
                    for (int i = 0; i < mesh.vertex.Length; i++) {
                        Console.WriteLine($"    v[{i}] pos={V(mesh.vertex[i])} normal={V(mesh.normal[i])} uv=({F3(mesh.uv[i].x)},{F3(mesh.uv[i].y)})");
                    }
                    Console.WriteLine("    indices: " + string.Join(",", mesh.triangle));
                    if (mesh.triangle.Length >= 3) {
                        Vec3 a = mesh.vertex[mesh.triangle[0]], b = mesh.vertex[mesh.triangle[1]], c = mesh.vertex[mesh.triangle[2]];
                        Vec3 rh = Normalize(Cross(Sub(b, a), Sub(c, a)));
                        Vec3 stored = mesh.normal[0];
                        Vec3 visible = Mul(rh, -1f); // Godot renders clockwise triangles as front faces
                        Console.WriteLine($"    RH winding normal={V(rh)} storedNormal={V(stored)} godotVisibleSide={V(visible)} " +
                                          $"storedNormalMatchesVisibleSide={MathF.Abs(Dot(stored, visible)) > 0.99f}");
                    }
                }
            } catch (Exception e) {
                Console.WriteLine("    quad dump failed: " + e.Message);
            }
        }
        Console.WriteLine();
    }

    void PrintOverlayLooks() {
        Console.WriteLine("=== 3b. overlay look -> .mat -> effect -> tobj -> dds ===");
        foreach (ModelFacts overlay in _overlays) {
            Console.WriteLine($"--- {overlay.OverlayName}.pmd ({overlay.LookCount} looks) ---");
            foreach (MaterialFacts mat in overlay.Materials.OrderBy(x => x.Look)) {
                TextureFacts? tex = mat.Mat?.Textures.FirstOrDefault();
                Console.WriteLine($"  look[{mat.Look}] '{mat.LookName}' mat='{mat.MatPath}' effect='{mat.Mat?.Shader}' " +
                                  $"tobj='{tex?.TobjPath}' tobjExists={tex?.TobjExists} dds='{tex?.DdsPath}' ddsExists={tex?.DdsExists} " +
                                  (tex is { DdsExists: true } ? $"{tex.Width}x{tex.Height} {tex.Format} mips={tex.MipCount}" : ""));
            }
        }
        Console.WriteLine();
    }

    public void PrintDecals() {
        Console.WriteLine("=== 4. sign.def lamp decals (/material/decal/lampN.mat) ===");
        foreach (SignModelRow row in _signs) {
            DecalFacts? decal = _decals.FirstOrDefault(d => d.SignNum == row.Def.SignNum);
            if (decal == null) continue;
            TextureFacts? tex = decal.Mat?.Textures.FirstOrDefault();
            float ratio = decal.Size.Length >= 3 && decal.Size[2] != 0f ? decal.Size[0] / decal.Size[2] : 0f;
            float ddsAspect = tex is { DdsExists: true, Height: > 0 } ? (float)tex.Width / tex.Height : 0f;
            Console.WriteLine($"sign{decal.SignNum,-2} decal='{decal.DecalName}' model='{decal.ModelPath}' effect='{decal.Mat?.Shader}'");
            Console.WriteLine($"    mat='{decal.MatPath}' exists={decal.Mat?.Exists} tobj='{tex?.TobjPath}' tobjExists={tex?.TobjExists} " +
                              $"dds='{tex?.DdsPath}' ddsExists={tex?.DdsExists}" +
                              (tex is { DdsExists: true } ? $" {tex.Width}x{tex.Height} {tex.Format} mips={tex.MipCount} bytes={tex.DdsBytes}" : ""));
            Console.WriteLine($"    sign.def size=({string.Join("-", decal.Size.Select(F))}) offset=({string.Join("-", decal.Offset.Select(F))}) " +
                              $"sizeX/sizeZ={F3(ratio)} ddsAspect(w/h)={F3(ddsAspect)}");
        }
        Console.WriteLine();
        Console.WriteLine("  pairing table (sign.def row -> decal material -> decal texture):");
        foreach (DecalFacts decal in _decals) {
            TextureFacts? tex = decal.Mat?.Textures.FirstOrDefault();
            Console.WriteLine($"    sign{decal.SignNum,-2} '{decal.DecalName}' -> '{tex?.DdsPath}' size=({string.Join("-", decal.Size.Select(F))}) off=({string.Join("-", decal.Offset.Select(F))})");
        }
        Console.WriteLine();
    }

    public void PrintLocators() {
        Console.WriteLine("=== 5. locator table for all sign models ===");
        Console.WriteLine("model | loc | token | unit | pos | scale | rawQuat(f0,f1,f2,f3) | wxyz interp | basisY | overlayNormal(wxyz) | overlayNormal(xyzw)");
        foreach (SignModelRow row in _signs) {
            foreach (LocatorFacts loc in row.Model.Locators) {
                Console.WriteLine($"'{row.Model.RequestedPath}' | [{loc.Index}] '{loc.Token}' | '{loc.UnitName}' | {V(loc.Position)} | {F(loc.Scale)} | " +
                                  $"({F3(loc.F0)},{F3(loc.F1)},{F3(loc.F2)},{F3(loc.F3)}) | {F(loc.AngleDeg)}deg/{V(loc.Axis)} | " +
                                  $"basisY={V(loc.BasisY)} | {V(loc.OverlayNormalWxyz)} | {V(loc.OverlayNormalXyzw)}" +
                                  (loc.OverlayHint.Length > 0 ? $" | hint='{loc.OverlayHint}'" : ""));
            }
        }
        Console.WriteLine();
    }

    public void PrintPmc() {
        Console.WriteLine("=== 6. .pmc collision files ===");
        foreach (SignModelRow row in _signs) {
            ModelFacts m = row.Model;
            string header = m.PmcExists
                ? $"v{m.PmcFileVersion} looks={m.PmcHeaderLookCount} variants={m.PmcHeaderVariantCount} " +
                  $"materials={m.PmcHeaderMaterialCount} pieces={m.PmcHeaderPieceCount}"
                : "-";
            Console.WriteLine($"'{m.RequestedPath}' | exists={m.PmcExists} bytes={m.PmcBytes} header=[{header}] " +
                              $"parsedBoxes={m.PmcBlocks.Count}" + (m.PmcError.Length > 0 ? $" parseError='{m.PmcError}'" : ""));
            foreach (PmcBlockFacts block in m.PmcBlocks) {
                Console.WriteLine($"    box center={V(block.Center)} size={V(block.Size)} rot=({F3(block.Rotation.x)},{F3(block.Rotation.y)},{F3(block.Rotation.z)},{F3(block.Rotation.w)})");
            }
        }
        Console.WriteLine();
    }

    public void PrintHookup() {
        Console.WriteLine("=== 7. /unit/hookup sign_overlay units ===");
        foreach (HookupUnit unit in _hookups) {
            Console.WriteLine($"'{unit.UnitName}' | '{unit.File}' | model_type={unit.ModelType} board_index={unit.BoardIndex}");
        }
        Console.WriteLine();
        Console.WriteLine("  model_type -> overlay PMD / look source:");
        Console.WriteLine("    0 -> city.pmd (look from the board record's city token, indexed by board_index)");
        Console.WriteLine("    1 -> city.pmd (look from the board record's direction token, indexed by board_index)");
        Console.WriteLine("    2 -> road.pmd (look from the board record's route-shield token, indexed by board_index)");
        Console.WriteLine("    3 -> dir.pmd  (look from flag bits 8..19, 4 bits per board)");
        Console.WriteLine("    4 -> arrow.pmd(look from flag bits 0..5, 2 bits per board)");
        Console.WriteLine();
    }

    public void PrintShaders() {
        Console.WriteLine("=== 8. distinct .mat effects used by sign/overlay/decal assets ===");
        foreach (var pair in _shaderCounts.OrderByDescending(kv => kv.Value)) {
            Console.WriteLine($"{pair.Key,-42} x{pair.Value,-3} class={ClassifyShader(pair.Key),-12} route={MaterialRoute(pair.Key)}");
            Console.WriteLine("    examples: " + string.Join(", ", _shaderExamples.GetValueOrDefault(pair.Key) ?? new List<string>()));
        }
        Console.WriteLine();
    }

    void PrintOverlayReferences() {
        Console.WriteLine("=== 9. base models that reference sign_overlay units (PMG locator name block) ===");
        Console.WriteLine($"scanned {_pmgsScanned} PMGs under the whole base; {_locatorsScannedModels} of them have locators " +
                          $"({_locatorsScanned} locators total); identity quats by order: " +
                          $"(w,x,y,z)-first={_locatorsIdentityFileOrder1}  (x,y,z,w)-last={_locatorsIdentityFileOrder4}");
        foreach (string line in _overlayRefModels) Console.WriteLine("  " + line);
        Console.WriteLine();
    }

    void PrintAnomaliesAndMissing() {
        Console.WriteLine("=== 10. anomalies / missing assets ===");
        var lines = new List<string>();
        foreach (SignModelRow row in _signs) {
            ModelFacts m = row.Model;
            if (!m.PmdExists) {
                lines.Add($"sign{row.Def.SignNum}: PMD missing '{row.Def.ModelPath}'");
                continue;
            }
            if (!m.PmgExists) lines.Add($"sign{row.Def.SignNum}: PMG missing '{m.PmgPath}'");
            foreach (MaterialFacts mat in m.Materials) {
                if (mat.Mat == null || !mat.Mat.Exists) {
                    lines.Add($"sign{row.Def.SignNum}: .mat missing '{mat.MatPath}'");
                    continue;
                }
                foreach (TextureFacts tex in mat.Mat.Textures) {
                    if (!tex.TobjExists) lines.Add($"sign{row.Def.SignNum}: .tobj missing '{tex.TobjPath}' (effect '{mat.Mat.Shader}')");
                    else if (!tex.DdsExists) lines.Add($"sign{row.Def.SignNum}: .dds missing '{tex.DdsPath}'");
                }
            }
            foreach (string a in m.Anomalies) lines.Add($"sign{row.Def.SignNum}: anomaly: {a}");
        }
        foreach (ModelFacts overlay in _overlays) {
            foreach (MaterialFacts mat in overlay.Materials) {
                if (mat.Mat == null || !mat.Mat.Exists) {
                    lines.Add($"{overlay.OverlayName}.pmd: .mat missing '{mat.MatPath}'");
                    continue;
                }
                foreach (TextureFacts tex in mat.Mat.Textures) {
                    if (!tex.TobjExists) {
                        lines.Add($"{overlay.OverlayName}.pmd look[{mat.Look}] '{mat.LookName}': .tobj missing '{tex.TobjPath}' (effect '{mat.Mat.Shader}')");
                    } else if (!tex.DdsExists) {
                        lines.Add($"{overlay.OverlayName}.pmd look[{mat.Look}] '{mat.LookName}': .dds missing '{tex.DdsPath}'");
                    }
                }
            }
        }
        foreach (DecalFacts decal in _decals) {
            if (decal.Mat == null || !decal.Mat.Exists) {
                lines.Add($"sign{decal.SignNum}: decal .mat missing '{decal.MatPath}'");
                continue;
            }
            foreach (TextureFacts tex in decal.Mat.Textures) {
                if (!tex.TobjExists) lines.Add($"sign{decal.SignNum}: decal .tobj missing '{tex.TobjPath}'");
                else if (!tex.DdsExists) lines.Add($"sign{decal.SignNum}: decal .dds missing '{tex.DdsPath}'");
            }
        }
        foreach (string line in lines) Console.WriteLine("  " + line);
        if (lines.Count == 0) Console.WriteLine("  (none)");
        Console.WriteLine();
    }

    void PrintConclusions() {
        Console.WriteLine("=== 11. derived conclusions (computed from the tables above) ===");
        Console.WriteLine($"models: {_signs.Count}; pmc exists: {_signs.Count(s => s.Model.PmcExists)}, " +
                          $"pmc parsed with box blocks: {_signs.Count(s => s.Model.PmcBlocks.Count > 0)}, " +
                          $"pmc parse errors: {_signs.Count(s => s.Model.PmcExists && s.Model.PmcError.Length > 0)}");
        int missingTextures = 0;
        foreach (SignModelRow row in _signs) {
            foreach (MaterialFacts mat in row.Model.Materials) {
                if (mat.Mat == null || !mat.Mat.Exists) continue;
                foreach (TextureFacts tex in mat.Mat.Textures) {
                    if (!tex.TobjExists || !tex.DdsExists) missingTextures++;
                }
            }
        }
        Console.WriteLine($"sign-model texture chain misses (tobj or dds): {missingTextures}");
        Console.WriteLine();

        Console.WriteLine("board-plate facing per model (thin plate patches only; stored vertex normal side):");
        foreach (SignModelRow row in _signs) {
            var planes = new List<BoardPlane>();
            foreach (MeshFacts mesh in row.Model.Meshes) planes.AddRange(mesh.Planes);
            if (planes.Count == 0) {
                // sign18/19 (oneway) and speedlimit boards share one mesh with their post — fall back to
                // the general face-patch detector (largest axis-aligned front/back faces).
                var faces = new List<BoardPlane>();
                foreach (MeshFacts mesh in row.Model.Meshes) faces.AddRange(mesh.Faces);
                faces = faces.Where(f => f.Area >= 0.4f).OrderByDescending(f => f.Area).Take(4).ToList();
                if (faces.Count == 0) {
                    Console.WriteLine($"  sign{row.Def.SignNum,-2} '{row.Model.RequestedPath}': -(no flat board patches detected)");
                } else {
                    var tally = faces.Select(f => $"{(f.NormalSign > 0 ? "+" : "-")}{f.Axis}@{(f.Axis == "X" ? f.Min.x : f.Axis == "Y" ? f.Min.y : f.Min.z):0.###}(area {F(f.Area)})");
                    Console.WriteLine($"  sign{row.Def.SignNum,-2} '{row.Model.RequestedPath}': face patches: {string.Join("; ", tally)}");
                }
                continue;
            }
            var planesTally = planes.GroupBy(p => (p.NormalSign > 0 ? "+" : "-") + p.Axis)
                .OrderByDescending(g => g.Sum(p => p.UExtent * p.VExtent))
                .Select(g => $"{g.Key} x{g.Count()} (planeArea {F(g.Sum(p => p.UExtent * p.VExtent))})");
            Console.WriteLine($"  sign{row.Def.SignNum,-2} '{row.Model.RequestedPath}': {string.Join("; ", planesTally)}");
        }
        Console.WriteLine();

        Console.WriteLine("quat-order cross validation for overlay attach locators (quad stored normal = -Z):");
        int overlayLocCount = 0, wxyzMatch = 0, xyzwMatch = 0;
        foreach (SignModelRow row in _signs) {
            Vec3? boardNormal = DominantBoardNormal(row.Model);
            if (boardNormal == null) continue;
            foreach (LocatorFacts loc in row.Model.Locators) {
                if (!loc.UnitName.StartsWith("sign.", StringComparison.Ordinal)) continue;
                overlayLocCount++;
                if (Dot(loc.OverlayNormalWxyz, boardNormal.Value) > 0.9f) wxyzMatch++;
                if (Dot(loc.OverlayNormalXyzw, boardNormal.Value) > 0.9f) xyzwMatch++;
            }
        }
        Console.WriteLine($"  overlay locators: {overlayLocCount}; face matches board plate under (w,x,y,z): {wxyzMatch}; under (x,y,z,w): {xyzwMatch}");
        Console.WriteLine("  => shipped data is only self-consistent with the Prism3D (w,x,y,z) quaternion order.");
        Console.WriteLine("     Godot quaternion must be built as (x,y,z,w) = (rawF1, rawF2, rawF3, rawF0).");
        Console.WriteLine();

        Console.WriteLine("overlay quads are authored at final world size (locator scale is 1.0 in all six base models):");
        foreach (ModelFacts overlay in _overlays) {
            if (overlay.Meshes.Count == 0) continue;
            Aabb quad = overlay.Meshes[0].Aabb;
            Console.WriteLine($"  {overlay.OverlayName,-5} quad {F(quad.SizeX)} x {F(quad.SizeY)} (z-extent {F(quad.SizeZ)}), normal -Z, +Y up");
        }
        Console.WriteLine("  base plate slots: 4.5 x 3.0 quad plates; overlay locator z = plate z + 0.055; city overlays sit on the");
        Console.WriteLine("  upper half of a plate (locator y), arrow overlays on the lower half. No extra scale beyond the locator");
        Console.WriteLine("  transform is needed: the quads are already sized like the artwork they carry.");
        Console.WriteLine();

        Console.WriteLine("sign.def board kind histogram (first column):");
        var kinds = new SortedDictionary<int, List<string>>();
        for (int i = 0; i < SignDefLoader.Count; i++) {
            SignDefEntry? def = SignDefLoader.GetSign((uint)i);
            if (def == null) continue;
            if (!kinds.TryGetValue(def.BoardKind, out var names)) {
                names = new List<string>();
                kinds[def.BoardKind] = names;
            }
            names.Add("sign" + def.SignNum);
        }
        foreach (var pair in kinds) {
            Console.WriteLine($"  boardKind={pair.Key,-2}: {pair.Value.Count,2} rows: {string.Join(", ", pair.Value.Take(24))}" +
                              (pair.Value.Count > 24 ? ", ..." : ""));
        }
        Console.WriteLine();
    }

    static Vec3? DominantBoardNormal(ModelFacts m) {
        var planes = new List<BoardPlane>();
        foreach (MeshFacts mesh in m.Meshes) planes.AddRange(mesh.Planes);
        if (planes.Count == 0) return null;
        float best = -1f;
        Vec3 bestNormal = default;
        foreach (var g in planes.GroupBy(p => (p.NormalSign > 0 ? "+" : "-") + p.Axis)) {
            float area = g.Sum(p => p.UExtent * p.VExtent);
            if (area <= best) continue;
            best = area;
            char axis = g.Key[1];
            int sign = g.Key[0] == '+' ? 1 : -1;
            bestNormal = axis == 'X' ? new Vec3(sign, 0, 0) : axis == 'Y' ? new Vec3(0, sign, 0) : new Vec3(0, 0, sign);
        }
        return bestNormal;
    }

    // ---------------------------------------------------------------- CSV output

    public void WriteCsvs(string outDir) {
        Directory.CreateDirectory(outDir);
        WriteSignModelsCsv(Path.Combine(outDir, "sign-models.csv"));
        WriteMaterialsCsv(Path.Combine(outDir, "sign-materials.csv"));
        WriteLocatorsCsv(Path.Combine(outDir, "sign-locators.csv"));
        WriteOverlayLooksCsv(Path.Combine(outDir, "overlay-looks.csv"));
        WriteOverlayQuadsCsv(Path.Combine(outDir, "overlay-quads.csv"), Path.Combine(outDir, "overlay-summary.csv"));
        WriteBoardPlanesCsv(Path.Combine(outDir, "board-planes.csv"));
        WriteFacePatchesCsv(Path.Combine(outDir, "face-patches.csv"));
        WritePmcCsv(Path.Combine(outDir, "sign-pmc.csv"), Path.Combine(outDir, "sign-pmc-blocks.csv"));
        WriteHookupCsv(Path.Combine(outDir, "hookup-units.csv"));
        WriteDecalsCsv(Path.Combine(outDir, "sign-decals.csv"));
        WriteShadersCsv(Path.Combine(outDir, "shader-effects.csv"));
        WriteMissingCsv(Path.Combine(outDir, "missing-assets.csv"));
        WriteOverlayRefsCsv(Path.Combine(outDir, "overlay-reference-models.csv"));
        WriteManifest(Path.Combine(outDir, "README.txt"));
        Console.WriteLine($"SignAssetProbe: wrote CSV evidence into {outDir}");
    }

    static void WriteCsv(string path, string[] header, IEnumerable<string[]> rows) {
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(",", header.Select(Csv)));
        foreach (string[] row in rows) sb.AppendLine(string.Join(",", row.Select(Csv)));
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }

    static string Csv(string value) {
        if (value.IndexOfAny(new[] { ',', '"', '\r', '\n' }) < 0) return value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    void WriteSignModelsCsv(string path) {
        var rows = new List<string[]>();
        foreach (SignModelRow row in _signs) {
            ModelFacts m = row.Model;
            rows.Add(new[] {
                row.Def.SignNum.ToString(IC), row.Def.BoardKind.ToString(IC), Bool01(row.Def.Fall), Bool01(row.Def.Short),
                Bool01(row.Def.NoCollide), row.Def.DecalMaterial, string.Join("-", row.Def.DecalSize.Select(F)),
                string.Join("-", row.Def.DecalOffset.Select(F)), row.Def.ModelPath, Bool01(m.PmdExists), Bool01(m.PmgExists),
                Bool01(m.PmcExists), m.PmcBlocks.Count.ToString(IC), m.Version.ToString(IC), m.MaterialCount.ToString(IC),
                m.LookCount.ToString(IC), m.MeshCount.ToString(IC), m.VariantCount.ToString(IC), m.GroupCount.ToString(IC),
                m.LocatorCount.ToString(IC), m.BoneCount.ToString(IC), string.Join("|", m.Looks), string.Join("|", m.Variants),
                m.TotalIndices.ToString(IC), m.TotalVertices.ToString(IC),
                F(m.ModelAabb.MinX), F(m.ModelAabb.MinY), F(m.ModelAabb.MinZ),
                F(m.ModelAabb.MaxX), F(m.ModelAabb.MaxY), F(m.ModelAabb.MaxZ),
                F(m.ModelAabb.SizeX), F(m.ModelAabb.SizeY), F(m.ModelAabb.SizeZ),
                m.LoadError, string.Join(" | ", m.Anomalies),
            });
        }
        WriteCsv(path, new[] {
            "signNum","boardKind","fall","short","nocollide","decal","decalSize","decalOffset","modelPath",
            "pmdExists","pmgExists","pmcExists","pmcBoxes","pmdVersion","materialCount","lookCount","meshCount","variantCount",
            "groupCount","locatorCount","boneCount","looks","variants","indexCount","vertexCount",
            "aabbMinX","aabbMinY","aabbMinZ","aabbMaxX","aabbMaxY","aabbMaxZ","aabbSizeX","aabbSizeY","aabbSizeZ",
            "loadError","anomalies",
        }, rows);
    }

    void WriteMaterialsCsv(string path) {
        var rows = new List<string[]>();
        foreach (SignModelRow row in _signs) {
            foreach (MaterialFacts mat in row.Model.Materials.OrderBy(x => x.Look).ThenBy(x => x.Slot)) {
                if (mat.Mat == null) continue;
                if (mat.Mat.Textures.Count == 0) rows.Add(MaterialRow(row.Def.SignNum, row.Model, mat, null));
                foreach (TextureFacts tex in mat.Mat.Textures) rows.Add(MaterialRow(row.Def.SignNum, row.Model, mat, tex));
            }
        }
        WriteCsv(path, new[] {
            "signNum","modelPath","look","lookName","materialSlot","rawOffset","pathByteIndex","matPath","matExists","effect",
            "textureIndex","declaredPath","tobjPath","tobjExists","ddsPath","ddsExists","ddsWidth","ddsHeight","ddsFormat","ddsMips","textureError",
        }, rows);
    }

    static string[] MaterialRow(uint signNum, ModelFacts model, MaterialFacts mat, TextureFacts? tex) => new[] {
        signNum.ToString(IC), model.RequestedPath, mat.Look.ToString(IC), mat.LookName, mat.Slot.ToString(IC),
        mat.RawOffset.ToString(IC), mat.PathByteIndex.ToString(IC), mat.MatPath, Bool01(mat.Mat!.Exists), mat.Mat.Shader,
        tex?.Index.ToString(IC) ?? "", tex?.DeclaredPath ?? "", tex?.TobjPath ?? "", tex == null ? "" : Bool01(tex.TobjExists),
        tex?.DdsPath ?? "", tex == null ? "" : Bool01(tex.DdsExists),
        tex is { DdsExists: true } ? tex.Width.ToString(IC) : "", tex is { DdsExists: true } ? tex.Height.ToString(IC) : "",
        tex is { DdsExists: true } ? tex.Format : "", tex is { DdsExists: true } ? tex.MipCount.ToString(IC) : "",
        tex?.Error ?? "",
    };

    void WriteLocatorsCsv(string path) {
        var rows = new List<string[]>();
        foreach (SignModelRow row in _signs) {
            foreach (LocatorFacts loc in row.Model.Locators) {
                rows.Add(new[] {
                    row.Def.SignNum.ToString(IC), row.Model.RequestedPath, loc.Index.ToString(IC), loc.Token, loc.UnitName,
                    loc.GroupIndex.ToString(IC), F(loc.Position.x), F(loc.Position.y), F(loc.Position.z), F(loc.Scale),
                    F3(loc.F0), F3(loc.F1), F3(loc.F2), F3(loc.F3),
                    F(loc.AngleDeg), F(loc.Axis.x), F(loc.Axis.y), F(loc.Axis.z),
                    F(loc.BasisX.x), F(loc.BasisX.y), F(loc.BasisX.z),
                    F(loc.BasisY.x), F(loc.BasisY.y), F(loc.BasisY.z),
                    F(loc.BasisZ.x), F(loc.BasisZ.y), F(loc.BasisZ.z),
                    F(loc.OverlayNormalWxyz.x), F(loc.OverlayNormalWxyz.y), F(loc.OverlayNormalWxyz.z),
                    F(loc.OverlayNormalXyzw.x), F(loc.OverlayNormalXyzw.y), F(loc.OverlayNormalXyzw.z),
                    Bool01(loc.IdentityFileOrder1), Bool01(loc.IdentityFileOrder4), loc.OverlayHint,
                });
            }
        }
        WriteCsv(path, new[] {
            "signNum","modelPath","locatorIndex","token","overlayUnitName","groupIndex",
            "posX","posY","posZ","scale","rawF0","rawF1","rawF2","rawF3",
            "axisAngleDeg","axisX","axisY","axisZ",
            "basisXx","basisXy","basisXz","basisYx","basisYy","basisYz","basisZx","basisZy","basisZz",
            "overlayNormalWxyzX","overlayNormalWxyzY","overlayNormalWxyzZ",
            "overlayNormalXyzwX","overlayNormalXyzwY","overlayNormalXyzwZ",
            "identityInWxyzOrder","identityInXyzwOrder","overlayHint",
        }, rows);
    }

    void WriteOverlayLooksCsv(string path) {
        var rows = new List<string[]>();
        foreach (ModelFacts overlay in _overlays) {
            foreach (MaterialFacts mat in overlay.Materials.OrderBy(x => x.Look).ThenBy(x => x.Slot)) {
                if (mat.Mat == null) continue;
                if (mat.Mat.Textures.Count == 0) {
                    rows.Add(new[] { overlay.OverlayName, mat.Look.ToString(IC), mat.LookName, mat.Slot.ToString(IC), mat.MatPath, Bool01(mat.Mat.Exists), mat.Mat.Shader, "", "", "", "", "", "", "" });
                }
                foreach (TextureFacts tex in mat.Mat.Textures) {
                    rows.Add(new[] {
                        overlay.OverlayName, mat.Look.ToString(IC), mat.LookName, mat.Slot.ToString(IC), mat.MatPath,
                        Bool01(mat.Mat.Exists), mat.Mat.Shader, tex.DeclaredPath, tex.TobjPath, Bool01(tex.TobjExists),
                        tex.DdsPath, Bool01(tex.DdsExists),
                        tex is { DdsExists: true } ? $"{tex.Width}x{tex.Height}" : "", tex is { DdsExists: true } ? tex.Format : "",
                    });
                }
            }
        }
        WriteCsv(path, new[] {
            "overlay","look","lookName","materialSlot","matPath","matExists","effect","declaredTexture","tobjPath","tobjExists",
            "ddsPath","ddsExists","ddsSize","ddsFormat",
        }, rows);
    }

    void WriteOverlayQuadsCsv(string vertexPath, string summaryPath) {
        var vertexRows = new List<string[]>();
        var summaryRows = new List<string[]>();
        foreach (ModelFacts overlay in _overlays) {
            try {
                PmgFile? pmg = Cache.LoadPmd(overlay.PmdPath).pmgFile;
                if (pmg?.meshes == null) continue;
                for (int mi = 0; mi < pmg.meshes.Length; mi++) {
                    PmgFile.Mesh mesh = pmg.meshes[mi];
                    if (mesh.vertex == null) continue;
                    for (int i = 0; i < mesh.vertex.Length; i++) {
                        vertexRows.Add(new[] {
                            overlay.OverlayName, mi.ToString(IC), i.ToString(IC),
                            F6(mesh.vertex[i].x), F6(mesh.vertex[i].y), F6(mesh.vertex[i].z),
                            F6(mesh.normal[i].x), F6(mesh.normal[i].y), F6(mesh.normal[i].z),
                            F6(mesh.uv[i].x), F6(mesh.uv[i].y),
                        });
                    }
                    Aabb box = overlay.Meshes.Count > mi ? overlay.Meshes[mi].Aabb : new Aabb();
                    Vec3 rh = default;
                    if (mesh.triangle != null && mesh.triangle.Length >= 3) {
                        Vec3 a = mesh.vertex[mesh.triangle[0]], b = mesh.vertex[mesh.triangle[1]], c = mesh.vertex[mesh.triangle[2]];
                        rh = Normalize(Cross(Sub(b, a), Sub(c, a)));
                    }
                    summaryRows.Add(new[] {
                        overlay.OverlayName, mi.ToString(IC), mesh.triangleCount.ToString(IC), mesh.vertsCount.ToString(IC),
                        F(box.MinX), F(box.MinY), F(box.MinZ), F(box.MaxX), F(box.MaxY), F(box.MaxZ),
                        F(box.SizeX), F(box.SizeY), F(box.SizeZ),
                        F6(mesh.normal != null ? mesh.normal[0].x : 0f), F6(mesh.normal != null ? mesh.normal[0].y : 0f), F6(mesh.normal != null ? mesh.normal[0].z : 0f),
                        F6(rh.x), F6(rh.y), F6(rh.z),
                        string.Join("|", mesh.triangle ?? Array.Empty<ushort>()),
                    });
                }
            } catch {
                // skip
            }
        }
        WriteCsv(vertexPath, new[] { "overlay", "mesh", "vertex", "x", "y", "z", "nx", "ny", "nz", "u", "v" }, vertexRows);
        WriteCsv(summaryPath, new[] {
            "overlay","mesh","indexCount","vertexCount","minX","minY","minZ","maxX","maxY","maxZ","sizeX","sizeY","sizeZ",
            "storedNormalX","storedNormalY","storedNormalZ","rhWindingNormalX","rhWindingNormalY","rhWindingNormalZ","indices",
        }, summaryRows);
    }

    void WriteBoardPlanesCsv(string path) {
        var rows = new List<string[]>();
        foreach (SignModelRow row in _signs) {
            foreach (MeshFacts mesh in row.Model.Meshes) {
                foreach (BoardPlane plane in mesh.Planes) {
                    rows.Add(new[] {
                        row.Def.SignNum.ToString(IC), row.Model.RequestedPath, mesh.Index.ToString(IC), mesh.MaterialSlot.ToString(IC),
                        (plane.NormalSign > 0 ? "+" : "-") + plane.Axis, (plane.WindingSign > 0 ? "+" : "-") + plane.Axis,
                        F(plane.PlaneCoord), plane.Triangles.ToString(IC),
                        plane.Vertices.ToString(IC), plane.UAxis, F(plane.UExtent), plane.VAxis, F(plane.VExtent), F(plane.AxisExtent),
                        F(plane.Min.x), F(plane.Min.y), F(plane.Min.z), F(plane.Max.x), F(plane.Max.y), F(plane.Max.z),
                    });
                }
            }
        }
        WriteCsv(path, new[] {
            "signNum","modelPath","mesh","materialSlot","storedNormalAxis","windingNormalAxis","planeCoord","triangles","vertices",
            "uAxis","uExtent","vAxis","vExtent","normalExtent","minX","minY","minZ","maxX","maxY","maxZ",
        }, rows);
    }

    void WriteFacePatchesCsv(string path) {
        var rows = new List<string[]>();
        foreach (SignModelRow row in _signs) {
            foreach (MeshFacts mesh in row.Model.Meshes) {
                foreach (BoardPlane face in mesh.Faces) {
                    rows.Add(new[] {
                        row.Def.SignNum.ToString(IC), row.Model.RequestedPath, mesh.Index.ToString(IC), mesh.MaterialSlot.ToString(IC),
                        (face.NormalSign > 0 ? "+" : "-") + face.Axis, (face.WindingSign > 0 ? "+" : "-") + face.Axis,
                        F(face.PlaneCoord), face.Triangles.ToString(IC), face.Vertices.ToString(IC), F(face.Area),
                        face.UAxis, F(face.UExtent), face.VAxis, F(face.VExtent), F(face.AxisExtent),
                        F(face.Min.x), F(face.Min.y), F(face.Min.z), F(face.Max.x), F(face.Max.y), F(face.Max.z),
                    });
                }
            }
        }
        WriteCsv(path, new[] {
            "signNum","modelPath","mesh","materialSlot","storedNormalAxis","windingNormalAxis","planeCoord","triangles","vertices","area",
            "uAxis","uExtent","vAxis","vExtent","normalExtent","minX","minY","minZ","maxX","maxY","maxZ",
        }, rows);
    }

    void WritePmcCsv(string path, string blocksPath) {
        var rows = new List<string[]>();
        var blockRows = new List<string[]>();
        foreach (SignModelRow row in _signs) {
            ModelFacts m = row.Model;
            rows.Add(new[] {
                row.Def.SignNum.ToString(IC), m.RequestedPath, Bool01(m.PmcExists), m.PmcBytes.ToString(IC),
                m.PmcFileVersion.ToString(IC), m.PmcHeaderLookCount.ToString(IC), m.PmcHeaderVariantCount.ToString(IC),
                m.PmcHeaderMaterialCount.ToString(IC), m.PmcHeaderPieceCount.ToString(IC), m.PmcBlocks.Count.ToString(IC), m.PmcError,
            });
            foreach (PmcBlockFacts block in m.PmcBlocks) {
                blockRows.Add(new[] {
                    row.Def.SignNum.ToString(IC), m.RequestedPath,
                    F(block.Center.x), F(block.Center.y), F(block.Center.z),
                    F(block.Size.x), F(block.Size.y), F(block.Size.z),
                    F3(block.Rotation.x), F3(block.Rotation.y), F3(block.Rotation.z), F3(block.Rotation.w),
                });
            }
        }
        WriteCsv(path, new[] {
            "signNum","modelPath","pmcExists","pmcBytes","headerVersion","headerLooks","headerVariants","headerMaterials","headerPieces",
            "parsedBoxes","parseError",
        }, rows);
        WriteCsv(blocksPath, new[] {
            "signNum","modelPath","centerX","centerY","centerZ","sizeX","sizeY","sizeZ","rotX","rotY","rotZ","rotW",
        }, blockRows);
    }

    void WriteHookupCsv(string path) {
        var rows = _hookups.Select(u => new[] { u.UnitName, u.File, u.ModelType.ToString(IC), u.BoardIndex.ToString(IC) });
        WriteCsv(path, new[] { "unitName", "file", "modelType", "boardIndex" }, rows);
    }

    void WriteDecalsCsv(string path) {
        var rows = new List<string[]>();
        foreach (DecalFacts decal in _decals.OrderBy(d => d.SignNum)) {
            TextureFacts? tex = decal.Mat?.Textures.FirstOrDefault();
            float ratio = decal.Size.Length >= 3 && decal.Size[2] != 0f ? decal.Size[0] / decal.Size[2] : 0f;
            float ddsAspect = tex is { DdsExists: true, Height: > 0 } ? (float)tex.Width / tex.Height : 0f;
            rows.Add(new[] {
                decal.SignNum.ToString(IC), decal.DecalName, decal.ModelPath, decal.MatPath,
                decal.Mat == null ? "" : Bool01(decal.Mat.Exists), decal.Mat?.Shader ?? "",
                tex?.TobjPath ?? "", tex == null ? "" : Bool01(tex.TobjExists), tex?.DdsPath ?? "",
                tex == null ? "" : Bool01(tex.DdsExists),
                tex is { DdsExists: true } ? tex.Width.ToString(IC) : "", tex is { DdsExists: true } ? tex.Height.ToString(IC) : "",
                tex is { DdsExists: true } ? tex.Format : "", tex is { DdsExists: true } ? tex.MipCount.ToString(IC) : "",
                string.Join("-", decal.Size.Select(F)), string.Join("-", decal.Offset.Select(F)), F3(ratio), F3(ddsAspect),
            });
        }
        WriteCsv(path, new[] {
            "signNum","decal","modelPath","matPath","matExists","effect","tobjPath","tobjExists","ddsPath","ddsExists",
            "ddsWidth","ddsHeight","ddsFormat","ddsMips","decalSizeXYZ","decalOffsetXZ","sizeXoverZ","ddsAspect",
        }, rows);
    }

    void WriteShadersCsv(string path) {
        var rows = _shaderCounts.OrderByDescending(kv => kv.Value).Select(pair => new[] {
            pair.Key, pair.Value.ToString(IC), ClassifyShader(pair.Key), MaterialRoute(pair.Key),
            string.Join("|", _shaderExamples.GetValueOrDefault(pair.Key) ?? new List<string>()),
        });
        WriteCsv(path, new[] { "effect", "materialCount", "shaderClass", "materialRoute", "examples" }, rows);
    }

    void WriteOverlayRefsCsv(string path) {
        var rows = _overlayRefModels.Select(line => new[] { line }).ToList();
        WriteCsv(path, new[] { "pmgReferencesSignOverlayUnits" }, rows);
    }

    void WriteMissingCsv(string path) {
        var rows = new List<string[]>();
        foreach (SignModelRow row in _signs) {
            ModelFacts m = row.Model;
            if (!m.PmdExists) rows.Add(new[] { "pmd", "sign" + row.Def.SignNum, row.Def.ModelPath });
            if (m.PmdExists && !m.PmgExists) rows.Add(new[] { "pmg", "sign" + row.Def.SignNum, m.PmgPath });
            foreach (MaterialFacts mat in m.Materials) {
                if (mat.Mat == null || !mat.Mat.Exists) {
                    rows.Add(new[] { "mat", "sign" + row.Def.SignNum, mat.MatPath });
                    continue;
                }
                foreach (TextureFacts tex in mat.Mat.Textures) {
                    if (!tex.TobjExists) rows.Add(new[] { "tobj", "sign" + row.Def.SignNum, tex.TobjPath });
                    else if (!tex.DdsExists) rows.Add(new[] { "dds", "sign" + row.Def.SignNum, tex.DdsPath });
                }
            }
        }
        foreach (ModelFacts overlay in _overlays) {
            foreach (MaterialFacts mat in overlay.Materials) {
                if (mat.Mat == null || !mat.Mat.Exists) {
                    rows.Add(new[] { "mat", overlay.OverlayName + " look" + mat.Look, mat.MatPath });
                    continue;
                }
                foreach (TextureFacts tex in mat.Mat.Textures) {
                    if (!tex.TobjExists) rows.Add(new[] { "tobj", overlay.OverlayName + " look" + mat.Look + " '" + mat.LookName + "'", tex.TobjPath });
                    else if (!tex.DdsExists) rows.Add(new[] { "dds", overlay.OverlayName + " look" + mat.Look + " '" + mat.LookName + "'", tex.DdsPath });
                }
            }
        }
        foreach (DecalFacts decal in _decals) {
            if (decal.Mat == null || !decal.Mat.Exists) {
                rows.Add(new[] { "mat", "sign" + decal.SignNum + " decal", decal.MatPath });
                continue;
            }
            foreach (TextureFacts tex in decal.Mat.Textures) {
                if (!tex.TobjExists) rows.Add(new[] { "tobj", "sign" + decal.SignNum + " decal", tex.TobjPath });
                else if (!tex.DdsExists) rows.Add(new[] { "dds", "sign" + decal.SignNum + " decal", tex.DdsPath });
            }
        }
        WriteCsv(path, new[] { "kind", "owner", "reference" }, rows);
    }

    void WriteManifest(string path) {
        var sb = new StringBuilder();
        sb.AppendLine("# Bus Driver sign asset inventory - machine-readable evidence");
        sb.AppendLine($"# base: {GamePaths.BasePath}");
        sb.AppendLine($"# mount: {string.Join(" -> ", GameDataMount.Describe().LayerDescriptions)}");
        sb.AppendLine($"# sign.def rows: {_signs.Count}; overlay PMDs: {_overlays.Count}; hookup units: {_hookups.Count}; decals: {_decals.Count}");
        sb.AppendLine("#");
        sb.AppendLine("# sign-models.csv        one row per sign.def entry (model, counts, AABB, pmc, anomalies)");
        sb.AppendLine("# sign-materials.csv     every look x material slot -> .mat -> effect -> tobj -> dds (existence + dims)");
        sb.AppendLine("# sign-locators.csv      every PMG locator of every sign model (pos/scale/raw quat/basis/overlay-normal under both quat orders)");
        sb.AppendLine("# overlay-looks.csv      city/road/dir/arrow overlay look -> material -> texture chain");
        sb.AppendLine("# overlay-quads.csv + overlay-summary.csv   overlay quad vertices/normals/uvs and per-quad bounds/winding");
        sb.AppendLine("# board-planes.csv       flat axis-aligned board plate patches detected in the sign models (thin meshes only)");
        sb.AppendLine("# face-patches.csv       general axis-aligned face patches (for boards whose plate shares a mesh with the post)");
        sb.AppendLine("# sign-pmc.csv + sign-pmc-blocks.csv   .pmc existence/header and parsed box blocks");
        sb.AppendLine("# hookup-units.csv       /unit/hookup/sign_*.sii sign_overlay units (model_type/board_index)");
        sb.AppendLine("# sign-decals.csv        lamp1..9 decal materials/textures/dds dims + sign.def decal size/offset");
        sb.AppendLine("# shader-effects.csv     distinct .mat effects used by sign/overlay/decal assets + port classification");
        sb.AppendLine("# missing-assets.csv     missing pmd/pmg/mat/tobj/dds references");
        sb.AppendLine("# overlay-reference-models.csv   base PMGs whose locator name block references sign_overlay units");
        sb.AppendLine("#");
        sb.AppendLine("# PMD material paths: each material entry stores an ABSOLUTE file offset into the materialPaths block");
        sb.AppendLine("# that starts at matrialPathOffset; byte index inside the block = offset - matrialPathOffset.");
        sb.AppendLine("# PMG locator quaternion: 4 floats stored in Prism3D (w,x,y,z) order.");
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }

    // ---------------------------------------------------------------- helpers

    static string Bool(bool value) => value ? "true" : "false";
    static string Bool01(bool value) => value ? "1" : "0";
    static string F(float value) => value.ToString("0.###", IC);
    static string F3(float value) => value.ToString("0.######", IC);
    static string F6(float value) => value.ToString("0.######", IC);
    static string V(Vec3 v) => $"({F(v.x)},{F(v.y)},{F(v.z)})";

    static string TokenText(ulong value) {
        if (value == 0) return "";
        try {
            return Token.GetString(value);
        } catch {
            return "0x" + value.ToString("X", IC);
        }
    }

    static string DecodeAsciiZ(byte[] bytes, int start, int maxLength = int.MaxValue) {
        if (start < 0 || start >= bytes.Length) return "";
        long limit = (long)start + maxLength;
        if (limit > bytes.Length) limit = bytes.Length;
        int end = start;
        while (end < limit && bytes[end] != 0) end++;
        return Encoding.ASCII.GetString(bytes, start, end - start);
    }

    static byte[] ReadAllBytes(string vfsPath) {
        using Stream stream = GamePaths.Vfs.OpenRead(vfsPath);
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    static string ReadText(string vfsPath) {
        using Stream stream = GamePaths.Vfs.OpenRead(vfsPath);
        using var reader = new StreamReader(stream, Encoding.UTF8, true);
        return reader.ReadToEnd();
    }

    static bool SafeExists(string vfsPath) {
        try {
            return GamePaths.Vfs.Exists(vfsPath);
        } catch {
            return false;
        }
    }

    static int ParseIntAfterColon(string line) {
        int colon = line.IndexOf(':');
        if (colon < 0) return -1;
        string value = line[(colon + 1)..].Trim().TrimEnd(',').Trim();
        return int.TryParse(value, NumberStyles.Integer, IC, out int parsed) ? parsed : -1;
    }

    static string StripQuotes(string value) {
        value = value.Trim();
        int first = value.IndexOf('"');
        int last = value.LastIndexOf('"');
        // .mat values may carry a trailing " {" (e.g. `material : "bus.sign.fx" {`).
        if (first >= 0 && last > first) return value[(first + 1)..last];
        return value;
    }

    static Vec3 Sub(Vec3 a, Vec3 b) => new(a.x - b.x, a.y - b.y, a.z - b.z);
    static Vec3 Mul(Vec3 a, float s) => new(a.x * s, a.y * s, a.z * s);

    static Vec3 Cross(Vec3 a, Vec3 b) =>
        new(a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x);

    static float Dot(Vec3 a, Vec3 b) => a.x * b.x + a.y * b.y + a.z * b.z;

    static Vec3 Normalize(Vec3 v) {
        float length = MathF.Sqrt(Dot(v, v));
        return length < 1e-9f ? default : Mul(v, 1f / length);
    }

    /// <summary>Mirror of <c>src/materials/MatShaderClass.cs</c> (that file is compiled only into the
    /// Godot project, so the headless probe cannot call it directly). Keep the two in sync.</summary>
    static string ClassifyShader(string shaderName) {
        if (string.IsNullOrWhiteSpace(shaderName)) return "Standard";
        if (shaderName.Contains("flat.") || shaderName.Contains("sign") ||
            shaderName.Contains("flare") || shaderName.Contains("sky")) return "Unlit";
        if (shaderName.Contains("dif_lum")) return "Emissive";
        if (shaderName.Contains(".a.") || shaderName.Contains("none_spec")) return "AlphaCutout";
        if (shaderName.Contains("water")) return "Water";
        if (shaderName.Contains("add.env")) return "Env";
        return "Standard";
    }

    /// <summary>Mirror of <c>MatMaterialFactory.Create</c> routing.</summary>
    static string MaterialRoute(string shaderName) {
        string cls = ClassifyShader(shaderName);
        if (shaderName.Contains("decal")) return "CreateModern(depthBias/decal)";
        if (shaderName.Contains("dif_lum")) return "CreateModern(emissive shader)";
        return "Modern->" + cls + " | Classic->" + cls;
    }

    static string GuessOverlayHint(string unitName) {
        if (unitName.StartsWith("sign.city1_", StringComparison.Ordinal)) return "city1 (model_type 0)";
        if (unitName.StartsWith("sign.city2_", StringComparison.Ordinal)) return "city2 (model_type 1)";
        if (unitName.StartsWith("sign.road_", StringComparison.Ordinal)) return "road shield (model_type 2)";
        if (unitName.StartsWith("sign.dir_", StringComparison.Ordinal)) return "direction (model_type 3)";
        if (unitName.StartsWith("sign.arrow_", StringComparison.Ordinal)) return "arrow (model_type 4)";
        return "";
    }

    // ---------------------------------------------------------------- quaternion helpers

    readonly struct Quat {
        public readonly float W, X, Y, Z;
        public Quat(float w, float x, float y, float z) {
            W = w; X = x; Y = y; Z = z;
        }

        public static void ToAxisAngle(Quat q, out float angleDeg, out Vec3 axis) {
            float length = MathF.Sqrt(q.W * q.W + q.X * q.X + q.Y * q.Y + q.Z * q.Z);
            if (length < 1e-9f) {
                angleDeg = 0f;
                axis = Vec3.Zero;
                return;
            }
            float w = MathF.Max(-1f, MathF.Min(1f, q.W / length));
            float s = MathF.Sqrt(MathF.Max(0f, 1f - w * w));
            angleDeg = 2f * MathF.Acos(w) * (180f / MathF.PI);
            axis = s < 1e-6f ? Vec3.Zero : new Vec3(q.X / length / s, q.Y / length / s, q.Z / length / s);
        }

        public static Vec3 Rotate(Quat q, Vec3 v) {
            // v' = v + 2w(qv x v) + 2 qv x (qv x v), qv = (x,y,z)
            float x = q.X, y = q.Y, z = q.Z, w = q.W;
            var t = new Vec3(
                2f * (y * v.z - z * v.y),
                2f * (z * v.x - x * v.z),
                2f * (x * v.y - y * v.x));
            return new Vec3(
                v.x + w * t.x + (y * t.z - z * t.y),
                v.y + w * t.y + (z * t.x - x * t.z),
                v.z + w * t.z + (x * t.y - y * t.x));
        }
    }
}
