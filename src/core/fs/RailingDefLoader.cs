using BusDriver.Core;

namespace BusDriver.Core.fs;

public sealed class RailingMeshTemplate {
    public Vec3[] Vertices = [];
    public Vec2[] Uvs = [];
    public int[] Triangles = [];
    public float MinZ;
    public float LengthZ;
    public string? MatPath;
}

public sealed class RailingTemplate {
    public RailingMeshTemplate? Center5;
    public RailingMeshTemplate? Center15;
}

public static class RailingDefLoader {
    static string[] _modelPaths = [];
    static RailingTemplate?[] _cache = [];
    static bool _pathsLoaded;

    public static void EnsureLoaded() {
        if (_pathsLoaded) {
            return;
        }
        _pathsLoaded = true;

        var def = new DefReader("/def/world/railing.def");
        if (!def.keys.TryGetValue("model_count", out var temp)) {
            return;
        }
        int modelCount = int.Parse(temp);
        _modelPaths = new string[modelCount];
        _cache = new RailingTemplate?[modelCount];
        for (int i = 0; i < modelCount; i++) {
            if (!def.keys.TryGetValue("model" + i, out temp) || temp == "\"\"") {
                continue;
            }
            _modelPaths[i] = temp.Trim('"').Trim();
        }
    }

    public static RailingTemplate? GetTemplate(ushort railNum) {
        EnsureLoaded();
        if (railNum == 0xFFFF || railNum >= _modelPaths.Length) {
            return null;
        }
        if (string.IsNullOrEmpty(_modelPaths[railNum])) {
            return null;
        }
        if (_cache[railNum] == null) {
            _cache[railNum] = LoadTemplate(_modelPaths[railNum]);
        }
        return _cache[railNum];
    }

    static RailingTemplate LoadTemplate(string pmdPath) {
        var template = new RailingTemplate {
            Center5 = TryLoadMeshTemplate(pmdPath, "center5m"),
            Center15 = TryLoadMeshTemplate(pmdPath, "center15m"),
        };
        return template;
    }

    static RailingMeshTemplate? TryLoadMeshTemplate(string pmdPath, string groupName) {
        if (!PmgGroupMeshExtractor.TryExtractGroupMesh(
                pmdPath, groupName, out var vertices, out var uvs, out var indices, out var matPath)) {
            return null;
        }

        float minZ = float.MaxValue;
        float maxZ = float.MinValue;
        for (int i = 0; i < vertices.Length; i++) {
            minZ = Math.Min(minZ, vertices[i].z);
            maxZ = Math.Max(maxZ, vertices[i].z);
        }
        float lengthZ = maxZ - minZ;
        if (lengthZ < 0.001f) {
            lengthZ = groupName.Contains("15") ? 15f : 5f;
        }

        return new RailingMeshTemplate {
            Vertices = vertices,
            Uvs = uvs,
            Triangles = indices,
            MinZ = minZ,
            LengthZ = lengthZ,
            MatPath = matPath,
        };
    }
}
