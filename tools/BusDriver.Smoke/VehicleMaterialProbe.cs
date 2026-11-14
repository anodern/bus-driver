using System;
using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.fs;

/// <summary>
/// Offline probe for a Bus Driver vehicle: lists the PMD/PMG mesh → material table and the per-mesh
/// vertex-colour statistics. The lit shaders multiply albedo by <c>clamp(2 * COLOR.rgb)</c>, so a mesh
/// whose COLOR0 is black (or only partially painted) shows up as dark smears on the body. This prints
/// exactly which meshes/materials those are.
/// </summary>
internal static class VehicleMaterialProbe {
    public static int Run(string[] args) {
        string? root = args.Length > 1 ? args[1] : null;
        string pmdPath = args.Length > 2 ? args[2] : "/vehicle/driveable/XMQ6127/XMQ6127.pmd";

        GamePaths.MountGameData(root);
        Console.WriteLine($"VehicleMaterialProbe: base={GamePaths.BasePath}");

        PmdFile pmd;
        try {
            pmd = new PmdFile(pmdPath);
        } catch (Exception exception) {
            Console.WriteLine($"VehicleMaterialProbe: FAIL read {pmdPath}: {exception.GetType().Name}: {exception.Message}");
            return 2;
        }

        PmgFile pmg = pmd.pmgFile;
        Console.WriteLine($"VehicleMaterialProbe: pmd v{pmd.version} materials={pmd.materialCount} looks={pmd.lookCount} " +
                          $"meshes={pmd.meshCount} groups={pmd.groupCount}");
        Console.WriteLine($"VehicleMaterialProbe: pmg v0x{pmg.version:x2} meshes={pmg.meshCount} " +
                          $"groups={pmg.groupCount} bones={pmg.boneCount}");

        var perMaterial = new Dictionary<string, MaterialStats>(StringComparer.Ordinal);
        string modelDir = pmdPath.Contains('/') ? pmdPath[..pmdPath.LastIndexOf('/')] : "";
        for (int i = 0; i < pmg.meshCount; i++) {
            PmgFile.Mesh mesh = pmg.meshes[i];
            string matPath = pmd.GetMatPath(0, mesh.material) ?? "(no path)";
            if (matPath.Length > 0 && matPath[0] != '/' && modelDir.Length > 0) {
                matPath = modelDir + "/" + matPath;
            }
            string effect = "";
            try {
                effect = new MatFile(matPath, loadTextures: false).shader;
            } catch {
                effect = "(unreadable)";
            }

            int vertCount = (int)mesh.vertsCount;
            int black = 0;
            int dark = 0;
            int missing = 0;
            double sumLum = 0;
            double minLum = double.MaxValue;
            double maxLum = double.MinValue;
            int alphaMin = 255;
            int alphaMax = 0;
            if (mesh.color == null || mesh.color.Length < vertCount) {
                missing = vertCount;
            } else {
                for (int v = 0; v < vertCount; v++) {
                    uint c = mesh.color[v];
                    int r = (int)((c >> 16) & 0xFF);
                    int g = (int)((c >> 8) & 0xFF);
                    int b = (int)(c & 0xFF);
                    int a = (int)((c >> 24) & 0xFF);
                    double lum = (r + g + b) / 3.0;
                    if (r < 8 && g < 8 && b < 8) {
                        black++;
                    }
                    if (lum < 32) {
                        dark++;
                    }
                    sumLum += lum;
                    if (lum < minLum) {
                        minLum = lum;
                    }
                    if (lum > maxLum) {
                        maxLum = lum;
                    }
                    alphaMin = Math.Min(alphaMin, a);
                    alphaMax = Math.Max(alphaMax, a);
                }
            }

            double mean = vertCount > 0 ? sumLum / vertCount : 0;
            Console.WriteLine($"  mesh[{i,3}] mat={mesh.material,2} v={vertCount,6} tri={mesh.triangleCount,6} " +
                              $"black={black,6} dark={dark,6} vcolMean={mean,6:F1} vcolMin={(minLum == double.MaxValue ? -1 : minLum),5:F0} " +
                              $"vcolMax={(maxLum == double.MinValue ? -1 : maxLum),5:F0} a=[{(alphaMin == 255 ? 255 : alphaMin)}..{alphaMax}] " +
                              $"{Trim(matPath)} fx={effect}");

            string key = $"{matPath}|{effect}";
            if (!perMaterial.TryGetValue(key, out MaterialStats? stats)) {
                stats = new MaterialStats { MatPath = matPath, Effect = effect };
                perMaterial[key] = stats;
            }
            stats.Meshes++;
            stats.Verts += vertCount;
            stats.Black += black;
            stats.Dark += dark;
            stats.SumLum += sumLum;
        }

        Console.WriteLine("VehicleMaterialProbe: per-material totals");
        foreach (MaterialStats stats in perMaterial.Values) {
            double mean = stats.Verts > 0 ? stats.SumLum / stats.Verts : 0;
            Console.WriteLine($"  {Trim(stats.MatPath),-46} fx={stats.Effect,-34} meshes={stats.Meshes,3} " +
                              $"verts={stats.Verts,7} black={stats.Black,7} dark={stats.Dark,7} mean={mean,6:F1}");
        }

        return 0;
    }

    private static string Trim(string path) {
        const string prefix = "/vehicle/driveable/";
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? path[prefix.Length..] : path;
    }

    private sealed class MaterialStats {
        public string MatPath = "";
        public string Effect = "";
        public int Meshes;
        public int Verts;
        public int Black;
        public int Dark;
        public double SumLum;
    }
}
