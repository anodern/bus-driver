using System;
using BusDriver.Core;

namespace BusDriver.Core.fs;

public static class PmgGroupMeshExtractor {
    public static bool TryExtractGroupMesh(
        string pmdPath,
        string groupName,
        out Vec3[] vertices,
        out Vec2[] uvs,
        out int[] indices,
        out string? matPath,
        int lookIndex = 0) {
        vertices = [];
        uvs = [];
        indices = [];
        matPath = null;

        var pmd = Cache.LoadPmd(pmdPath);
        var pmg = pmd.pmgFile;
        for (int groupIndex = 0; groupIndex < pmg.groupCount; groupIndex++) {
            var group = pmg.groups[groupIndex];
            if (!string.Equals(group.name.Text, groupName, StringComparison.OrdinalIgnoreCase)) {
                continue;
            }
            if (group.meshCount <= 0) {
                return false;
            }

            var pmgMesh = pmg.meshes[group.meshID];
            int vertCount = (int)pmgMesh.vertsCount;
            vertices = new Vec3[vertCount];
            uvs = new Vec2[vertCount];
            for (int i = 0; i < vertCount; i++) {
                vertices[i] = pmgMesh.vertex[i];
                uvs[i] = pmgMesh.uv[i];
            }

            indices = new int[pmgMesh.triangleCount];
            Array.Copy(pmgMesh.triangle, indices, indices.Length);

            matPath = ResolveMatPath(pmd, lookIndex, pmgMesh.material, pmdPath);
            return true;
        }

        return false;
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
