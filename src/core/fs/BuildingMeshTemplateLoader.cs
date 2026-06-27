using System;
using System.Collections.Generic;
using BusDriver.Core;

namespace BusDriver.Core.fs;

public sealed class BuildingMeshTemplate {
    public Vec3[] Vertices = [];
    public Vec2[] Uvs = [];
    public int[] Triangles = [];
    public float MinZ;
    public float LengthZ;
    public string? MatPath;
}

public sealed class BuildingSegmentTemplates {
    public BuildingMeshTemplate? Visual;
    public BuildingMeshTemplate? Collider;
}

public sealed class BuildingModelTemplates {
    public BuildingSegmentTemplates? Start;
    public BuildingSegmentTemplates? Center;
    public BuildingSegmentTemplates? End;
    public BuildingMeshTemplate? LegacyVisual;
    public BuildingMeshTemplate? LegacyCollider;

    public bool HasSegmentedLayout =>
        Start?.Visual != null && Center?.Visual != null && End?.Visual != null;

    public bool HasCenterOnlyLayout =>
        Center?.Visual != null && Start?.Visual == null && End?.Visual == null;

    public string? MatPath =>
        Start?.Visual?.MatPath ?? Center?.Visual?.MatPath ?? End?.Visual?.MatPath ?? LegacyVisual?.MatPath;
}

public static class BuildingMeshTemplateLoader {
    public static bool TryLoadComposite(
        string pmdPath,
        int lookIndex,
        int baseIndex,
        int topIndex,
        int accIndex,
        bool includeAcc,
        out BuildingModelTemplates templates) {
        templates = new BuildingModelTemplates();
        if (!GamePaths.Vfs.Exists(GamePaths.NormalizeRelativePath(pmdPath))) {
            return false;
        }

        var groupNames = new List<string> {
            "base" + baseIndex,
            "top" + topIndex,
        };
        if (includeAcc) {
            groupNames.Add("acc" + accIndex);
        }

        if (!TryExtractNamedGroups(pmdPath, lookIndex, groupNames, out var compositeVisual)) {
            return false;
        }

        templates.LegacyVisual = compositeVisual;
        if (TryExtractLegacy(pmdPath, lookIndex, colliderOnly: true, out var legacyCollider)) {
            templates.LegacyCollider = legacyCollider;
        }
        return true;
    }

    public static bool TryLoad(string pmdPath, int lookIndex, out BuildingModelTemplates templates) {
        templates = new BuildingModelTemplates();
        if (!GamePaths.Vfs.Exists(GamePaths.NormalizeRelativePath(pmdPath))) {
            return false;
        }

        if (TryExtractGroup(pmdPath, lookIndex, "start", colliderOnly: false, out var startVisual)) {
            templates.Start ??= new BuildingSegmentTemplates();
            templates.Start.Visual = startVisual;
        }
        if (TryExtractGroup(pmdPath, lookIndex, "center", colliderOnly: false, out var centerVisual)) {
            templates.Center ??= new BuildingSegmentTemplates();
            templates.Center.Visual = centerVisual;
        }
        if (TryExtractGroup(pmdPath, lookIndex, "end", colliderOnly: false, out var endVisual)) {
            templates.End ??= new BuildingSegmentTemplates();
            templates.End.Visual = endVisual;
        }

        if (TryExtractGroup(pmdPath, lookIndex, "startcol", colliderOnly: true, out var startCol)) {
            templates.Start ??= new BuildingSegmentTemplates();
            templates.Start.Collider = startCol;
        }
        if (TryExtractGroup(pmdPath, lookIndex, "centercol", colliderOnly: true, out var centerCol)) {
            templates.Center ??= new BuildingSegmentTemplates();
            templates.Center.Collider = centerCol;
        }
        if (TryExtractGroup(pmdPath, lookIndex, "endcol", colliderOnly: true, out var endCol)) {
            templates.End ??= new BuildingSegmentTemplates();
            templates.End.Collider = endCol;
        }

        if (templates.HasSegmentedLayout || templates.HasCenterOnlyLayout) {
            return true;
        }

        if (!TryExtractLegacy(pmdPath, lookIndex, colliderOnly: false, out var legacyVisual)) {
            return false;
        }

        templates.LegacyVisual = legacyVisual;
        if (TryExtractLegacy(pmdPath, lookIndex, colliderOnly: true, out var legacyCollider)) {
            templates.LegacyCollider = legacyCollider;
        }
        return true;
    }

    static bool TryExtractNamedGroups(
        string pmdPath,
        int lookIndex,
        IReadOnlyList<string> groupNames,
        out BuildingMeshTemplate template) {
        template = new BuildingMeshTemplate();
        if (!GamePaths.Vfs.Exists(GamePaths.NormalizeRelativePath(pmdPath))) {
            return false;
        }

        var pmd = Cache.LoadPmd(pmdPath);
        var pmg = pmd.pmgFile;
        var vertices = new List<Vec3>();
        var uvs = new List<Vec2>();
        var triangles = new List<int>();
        string? matPath = null;

        for (int groupIndex = 0; groupIndex < pmg.groupCount; groupIndex++) {
            var group = pmg.groups[groupIndex];
            if (PmgColliderGroups.IsColliderGroup(group.name.Text)) {
                continue;
            }
            if (!ContainsGroupName(groupNames, group.name.Text)) {
                continue;
            }
            if (group.meshCount <= 0) {
                continue;
            }

            AppendGroupMeshes(pmd, pmdPath, lookIndex, pmg, group, colliderOnly: false, vertices, uvs, triangles, ref matPath);
        }

        if (vertices.Count == 0 || triangles.Count == 0) {
            return false;
        }

        template = BuildTemplate(vertices, uvs, triangles, matPath);
        return true;
    }

    static bool ContainsGroupName(IReadOnlyList<string> groupNames, string groupName) {
        for (int i = 0; i < groupNames.Count; i++) {
            if (string.Equals(groupNames[i], groupName, StringComparison.OrdinalIgnoreCase)) {
                return true;
            }
        }
        return false;
    }

    static bool TryExtractGroup(
        string pmdPath,
        int lookIndex,
        string groupName,
        bool colliderOnly,
        out BuildingMeshTemplate template) {
        template = new BuildingMeshTemplate();
        if (!GamePaths.Vfs.Exists(GamePaths.NormalizeRelativePath(pmdPath))) {
            return false;
        }

        var pmd = Cache.LoadPmd(pmdPath);
        var pmg = pmd.pmgFile;
        var vertices = new List<Vec3>();
        var uvs = new List<Vec2>();
        var triangles = new List<int>();
        string? matPath = null;
        bool found = false;

        for (int groupIndex = 0; groupIndex < pmg.groupCount; groupIndex++) {
            var group = pmg.groups[groupIndex];
            if (!string.Equals(group.name.Text, groupName, StringComparison.OrdinalIgnoreCase)) {
                continue;
            }
            if (group.meshCount <= 0) {
                return false;
            }
            if (PmgColliderGroups.IsColliderGroup(group.name.Text) != colliderOnly) {
                return false;
            }

            found = true;
            AppendGroupMeshes(pmd, pmdPath, lookIndex, pmg, group, colliderOnly, vertices, uvs, triangles, ref matPath);
            break;
        }

        if (!found || vertices.Count == 0 || triangles.Count == 0) {
            return false;
        }

        template = BuildTemplate(vertices, uvs, triangles, matPath);
        return true;
    }

    static bool TryExtractLegacy(string pmdPath, int lookIndex, bool colliderOnly, out BuildingMeshTemplate template) {
        template = new BuildingMeshTemplate();
        if (!GamePaths.Vfs.Exists(GamePaths.NormalizeRelativePath(pmdPath))) {
            return false;
        }

        var pmd = Cache.LoadPmd(pmdPath);
        var pmg = pmd.pmgFile;
        var vertices = new List<Vec3>();
        var uvs = new List<Vec2>();
        var triangles = new List<int>();
        string? matPath = null;

        for (int groupIndex = 0; groupIndex < pmg.groupCount; groupIndex++) {
            var group = pmg.groups[groupIndex];
            bool isCollider = PmgColliderGroups.IsColliderGroup(group.name.Text);
            if (group.meshCount <= 0 || isCollider != colliderOnly) {
                continue;
            }
            if (IsSegmentGroupName(group.name.Text)) {
                continue;
            }

            AppendGroupMeshes(pmd, pmdPath, lookIndex, pmg, group, colliderOnly, vertices, uvs, triangles, ref matPath);
        }

        if (vertices.Count == 0 || triangles.Count == 0) {
            return false;
        }

        template = BuildTemplate(vertices, uvs, triangles, matPath);
        return true;
    }

    static bool IsSegmentGroupName(string groupName) {
        return string.Equals(groupName, "start", StringComparison.OrdinalIgnoreCase)
            || string.Equals(groupName, "center", StringComparison.OrdinalIgnoreCase)
            || string.Equals(groupName, "end", StringComparison.OrdinalIgnoreCase)
            || string.Equals(groupName, "startcol", StringComparison.OrdinalIgnoreCase)
            || string.Equals(groupName, "centercol", StringComparison.OrdinalIgnoreCase)
            || string.Equals(groupName, "endcol", StringComparison.OrdinalIgnoreCase);
    }

    static void AppendGroupMeshes(
        PmdFile pmd,
        string pmdPath,
        int lookIndex,
        PmgFile pmg,
        PmgFile.Group group,
        bool colliderOnly,
        List<Vec3> vertices,
        List<Vec2> uvs,
        List<int> triangles,
        ref string? matPath) {
        for (int meshIndex = 0; meshIndex < group.meshCount; meshIndex++) {
            int meshId = group.meshID + meshIndex;
            var pmgMesh = pmg.meshes[meshId];
            int vertBase = vertices.Count;
            int vertCount = (int)pmgMesh.vertsCount;
            for (int i = 0; i < vertCount; i++) {
                vertices.Add(pmgMesh.vertex[i]);
                uvs.Add(pmgMesh.uv[i]);
            }

            for (int i = 0; i < pmgMesh.triangleCount; i++) {
                triangles.Add(pmgMesh.triangle[i] + vertBase);
            }

            if (!colliderOnly) {
                matPath ??= ResolveMatPath(pmd, lookIndex, pmgMesh.material, pmdPath);
            }
        }
    }

    static BuildingMeshTemplate BuildTemplate(
        List<Vec3> vertices,
        List<Vec2> uvs,
        List<int> triangles,
        string? matPath) {
        float minZ = float.MaxValue;
        float maxZ = float.MinValue;
        for (int i = 0; i < vertices.Count; i++) {
            minZ = Math.Min(minZ, vertices[i].z);
            maxZ = Math.Max(maxZ, vertices[i].z);
        }

        float lengthZ = maxZ - minZ;
        if (lengthZ < 0.001f) {
            lengthZ = 1f;
        }

        return new BuildingMeshTemplate {
            Vertices = vertices.ToArray(),
            Uvs = uvs.ToArray(),
            Triangles = triangles.ToArray(),
            MinZ = minZ,
            LengthZ = lengthZ,
            MatPath = matPath,
        };
    }

    static string ResolveMatPath(PmdFile pmd, int lookIndex, int materialSlot, string pmdPath) {
        int index = lookIndex * (int)pmd.materialCount + materialSlot;
        string path = index >= 0 && index < pmd.matPath.Length ? pmd.matPath[index] : "";
        if (string.IsNullOrEmpty(path) && materialSlot >= 0 && materialSlot < pmd.matPath.Length) {
            path = pmd.matPath[materialSlot];
        }
        if (string.IsNullOrEmpty(path)) {
            return "";
        }
        if (path.IndexOf('/') < 0 && path.IndexOf('\\') < 0) {
            path = pmdPath.Substring(0, pmdPath.LastIndexOf('/') + 1) + path;
        }
        return GamePaths.NormalizeRelativePath(path);
    }
}
