using System.Text;
using System.Text.Json;
using BusDriver.Core;
using BusDriver.Core.fs;

namespace BusDriver.MaterialCheck;

/// <summary>
/// Offline P0 material coverage report. Reads the mounted game data through the VFS (never the raw
/// filesystem), parses every <c>.mat</c>, classifies it with <see cref="MaterialSpec"/>, checks texture
/// object / DDS presence, and reports the sun/sky tables. Used as a build-time acceptance tool.
///
/// <para>Usage: <c>dotnet run --project tools/BusDriver.MaterialCheck -- [basePath] [--report=path]</c></para>
/// </summary>
internal static class Program {
    static bool _dumpVerts;
    static int Main(string[] args) {
        string? baseOverride = null;
        string reportPath = Path.Combine(Path.GetTempPath(), "material-coverage.md");
        string? locatorsPath = null;
        string? pmgInfoPath = null;
        string? ddsRawArg = null;
        bool scanBlackColors = false;
        foreach (string arg in args) {
            if (arg.StartsWith("--report=", StringComparison.Ordinal)) {
                reportPath = arg["--report=".Length..];
            } else if (arg.StartsWith("--locators=", StringComparison.Ordinal)) {
                locatorsPath = arg["--locators=".Length..];
            } else if (arg.StartsWith("--pmg-info=", StringComparison.Ordinal)) {
                pmgInfoPath = arg["--pmg-info=".Length..];
            } else if (arg.StartsWith("--pmg-verts=", StringComparison.Ordinal)) {
                pmgInfoPath = arg["--pmg-verts=".Length..];
                _dumpVerts = true;
            } else if (arg.StartsWith("--dds-raw=", StringComparison.Ordinal)) {
                ddsRawArg = arg["--dds-raw=".Length..];
            } else if (arg == "--scan-black-colors") {
                scanBlackColors = true;
            } else if (!arg.StartsWith("--", StringComparison.Ordinal)) {
                baseOverride = arg;
            }
        }

        int warnings = 0;
        int errors = 0;
        CoreLog.InfoHandler = _ => { };
        CoreLog.WarnHandler = _ => warnings++;
        CoreLog.ErrorHandler = _ => errors++;

        GamePaths.MountGameData(baseOverride);
        if (!GamePaths.ValidateBase(out string mountMessage)) {
            Console.Error.WriteLine(mountMessage);
            return 2;
        }
        Console.WriteLine(mountMessage);

        // Debug dumps for specific model files (lamp locators, skybox mesh/UV/vertex-colour layout).
        CoreLog.InfoHandler = Console.WriteLine;
        CoreLog.WarnHandler = Console.WriteLine;
        CoreLog.ErrorHandler = Console.Error.WriteLine;
        if (locatorsPath != null) {
            return DumpPmdLocators(locatorsPath);
        }
        if (pmgInfoPath != null) {
            return DumpPmgInfo(pmgInfoPath);
        }
        if (ddsRawArg != null) {
            int sep = ddsRawArg.IndexOf(':');
            string inPath = sep > 0 ? ddsRawArg[..sep] : ddsRawArg;
            string outPath = sep > 0 ? ddsRawArg[(sep + 1)..] : Path.ChangeExtension(inPath, ".rgba");
            return DumpDdsRaw(inPath, outPath);
        }
        if (scanBlackColors) {
            return ScanUniformBlackVertexColors();
        }
        CoreLog.InfoHandler = _ => { };
        CoreLog.WarnHandler = _ => warnings++;
        CoreLog.ErrorHandler = _ => errors++;

        var matPaths = GamePaths.Vfs
            .EnumerateFiles("", "*.mat")
            .Where(path => path.EndsWith(".mat", StringComparison.OrdinalIgnoreCase))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var familyCounts = new Dictionary<MaterialFamily, int>();
        var blendCounts = new Dictionary<MaterialBlend, int>();
        var effectCounts = new Dictionary<string, (int Count, MaterialFamily Family)>(StringComparer.OrdinalIgnoreCase);
        var unknownEffects = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var textureStats = new TextureStats();
        var failures = new List<string>();
        int parsed = 0;
        int alphaTest = 0;
        int decals = 0;
        int planar = 0;
        int tg0 = 0;
        int tg1 = 0;
        int weight2Tg1 = 0;
        int paint = 0;
        int twoTexture = 0;
        int alphaSmooth = 0;
        int unlitLight = 0;
        var multiTextureCounts = new Dictionary<MultiTextureMode, int>();

        foreach (string path in matPaths) {
            MatFile mat;
            try {
                mat = new MatFile(path, loadTextures: false);
            } catch (Exception e) {
                failures.Add($"{path}: {e.GetType().Name}: {e.Message}");
                continue;
            }
            if (string.IsNullOrEmpty(mat.shader)) {
                failures.Add($"{path}: no material key");
                continue;
            }
            parsed++;
            MaterialSpec spec = MaterialSpec.FromMat(mat);
            familyCounts[spec.Family] = familyCounts.GetValueOrDefault(spec.Family) + 1;
            blendCounts[spec.Blend] = blendCounts.GetValueOrDefault(spec.Blend) + 1;
            if (spec.AlphaTest) alphaTest++;
            if (spec.Decal) decals++;
            if (spec.PlanarUv) planar++;
            if (spec.Tg0) tg0++;
            if (spec.Tg1) tg1++;
            if (spec.Paint) paint++;
            if (spec.TwoTexture) {
                twoTexture++;
                multiTextureCounts[spec.MultiTexture] = multiTextureCounts.GetValueOrDefault(spec.MultiTexture) + 1;
                // weight2 族里 over 层启用平面投影（原版 tg1）的数量。
                if (spec.Tg1) weight2Tg1++;
            }
            if (spec.AlphaSmooth) alphaSmooth++;
            if (spec.Family == MaterialFamily.UnlitLight) unlitLight++;

            string effect = spec.EffectName;
            if (effectCounts.TryGetValue(effect, out var entry)) {
                effectCounts[effect] = (entry.Count + 1, entry.Family);
            } else {
                effectCounts[effect] = (1, spec.Family);
            }
            if (spec.Family == MaterialFamily.Unknown) {
                unknownEffects[effect] = unknownEffects.GetValueOrDefault(effect) + 1;
            }

            CheckTextures(mat.texturePaths, textureStats);
            CheckTextures(mat.normalMapPaths, textureStats);
        }

        var suns = SunSkyDatabase.Suns;
        var skies = SunSkyDatabase.Skies;
        int sunsWithOverbright = suns.Count(s => s.Diffuse.Any(v => v > 255));
        int nightSuns = suns.Count(s => s.Night);

        var report = new StringBuilder();
        report.AppendLine("# Material coverage report (P0)");
        report.AppendLine();
        report.AppendLine($"> Generated by `tools/BusDriver.MaterialCheck` on {DateTime.Now:yyyy-MM-dd HH:mm:ss}.");
        report.AppendLine($"> Mount: {mountMessage}");
        report.AppendLine();
        report.AppendLine("## Summary");
        report.AppendLine();
        report.AppendLine($"| Metric | Value |");
        report.AppendLine($"|---|---|");
        report.AppendLine($"| `.mat` files found | {matPaths.Count} |");
        report.AppendLine($"| Parsed | {parsed} |");
        report.AppendLine($"| Parse failures | {failures.Count} |");
        report.AppendLine($"| Unknown family | {familyCounts.GetValueOrDefault(MaterialFamily.Unknown)} |");
        report.AppendLine($"| Alpha test | {alphaTest} |");
        report.AppendLine($"| Decals | {decals} |");
        report.AppendLine($"| Planar UV (tg0/tg1) | {planar} |");
        report.AppendLine($"| `tg0` (base 层平面投影, aux[0]) | {tg0} |");
        report.AppendLine($"| `tg1` (over 层平面投影, aux[1]) | {tg1} |");
        report.AppendLine($"| weight2 中 `tg1`（over_use_planar_uv） | {weight2Tg1} |");
        report.AppendLine($"| Two-texture (weight/over/mask) | {twoTexture} |");
        report.AppendLine($"| Alpha-smooth (two-pass) | {alphaSmooth} |");
        report.AppendLine($"| Unlit light cones | {unlitLight} |");
        report.AppendLine($"| Paint variants | {paint} |");
        report.AppendLine($"| Sun presets | {suns.Count} (night: {nightSuns}, over-bright diffuse: {sunsWithOverbright}) |");
        report.AppendLine($"| Sky presets | {skies.Count} |");
        report.AppendLine($"| CoreLog warnings / errors | {warnings} / {errors} |");
        report.AppendLine();

        report.AppendLine("## Families");
        report.AppendLine();
        report.AppendLine("| Family | Materials |");
        report.AppendLine("|---|---:|");
        foreach (var pair in familyCounts.OrderByDescending(p => p.Value)) {
            report.AppendLine($"| {pair.Key} | {pair.Value} |");
        }
        report.AppendLine();

        report.AppendLine("## Blend modes");
        report.AppendLine();
        report.AppendLine("| Blend | Materials |");
        report.AppendLine("|---|---:|");
        foreach (var pair in blendCounts.OrderByDescending(p => p.Value)) {
            report.AppendLine($"| {pair.Key} | {pair.Value} |");
        }
        report.AppendLine();

        report.AppendLine("## Multi-texture modes");
        report.AppendLine();
        report.AppendLine("| Mode | Materials |");
        report.AppendLine("|---|---:|");
        foreach (var pair in multiTextureCounts.OrderByDescending(p => p.Value)) {
            report.AppendLine($"| {pair.Key} | {pair.Value} |");
        }
        report.AppendLine();

        report.AppendLine("## Top effects (all)");
        report.AppendLine();
        report.AppendLine("| Effect | Materials | Family |");
        report.AppendLine("|---|---:|---|");
        foreach (var pair in effectCounts.OrderByDescending(p => p.Value.Count).Take(40)) {
            report.AppendLine($"| `{pair.Key}` | {pair.Value.Count} | {pair.Value.Family} |");
        }
        report.AppendLine();

        if (unknownEffects.Count > 0) {
            report.AppendLine("## Unknown effects");
            report.AppendLine();
            report.AppendLine("| Effect | Materials |");
            report.AppendLine("|---|---:|");
            foreach (var pair in unknownEffects.OrderByDescending(p => p.Value)) {
                report.AppendLine($"| `{pair.Key}` | {pair.Value} |");
            }
            report.AppendLine();
        }

        report.AppendLine("## Textures");
        report.AppendLine();
        report.AppendLine(textureStats.ToMarkdown());
        report.AppendLine();

        report.AppendLine("## Sun presets");
        report.AppendLine();
        report.AppendLine("| # | Name | ambient | diffuse | specular | environment | dir | lamps | night |");
        report.AppendLine("|---:|---|---|---|---|---|---|---|---|");
        foreach (SunDef sun in suns) {
            report.AppendLine($"| {sun.Index} | {sun.Name} | {string.Join(' ', sun.Ambient)} | {string.Join(' ', sun.Diffuse)} | {string.Join(' ', sun.Specular)} | {string.Join(' ', sun.Environment)} | {string.Join(' ', sun.Direction)} | {sun.Lamps} | {sun.Night} |");
        }
        report.AppendLine();

        report.AppendLine("## Sky presets");
        report.AppendLine();
        report.AppendLine("| # | Name | side | top | fog | density | rain | snow |");
        report.AppendLine("|---:|---|---|---|---|---|---|---|");
        foreach (SkyDef sky in skies) {
            report.AppendLine($"| {sky.Index} | {sky.Name} | {sky.SideTexture} | {sky.TopTexture} | {string.Join(' ', sky.FogColor)} | {sky.FogDensity} | {sky.Rain} | {sky.Snow} |");
        }
        if (failures.Count > 0) {
            report.AppendLine();
            report.AppendLine("## Failures");
            report.AppendLine();
            foreach (string failure in failures.Take(100)) {
                report.AppendLine($"- {failure}");
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(reportPath))!);
        File.WriteAllText(reportPath, report.ToString());
        Console.WriteLine($"report: {reportPath}");

        int unknown = familyCounts.GetValueOrDefault(MaterialFamily.Unknown);
        double knownRate = parsed == 0 ? 0 : (parsed - unknown) * 100.0 / parsed;
        Console.WriteLine($"parsed={parsed}/{matPaths.Count} unknown={unknown} knownRate={knownRate:F1}% failures={failures.Count} warnings={warnings} errors={errors}");
        Console.WriteLine($"tg0={tg0} tg1={tg1} weight2_tg1={weight2Tg1} two_texture={twoTexture}");
        foreach (var pair in familyCounts.OrderByDescending(p => p.Value)) {
            Console.WriteLine($"  {pair.Key,-16} {pair.Value}");
        }
        Console.WriteLine($"sun presets={suns.Count} sky presets={skies.Count}");
        return failures.Count == 0 ? 0 : 1;
    }

    /// <summary>Scans every .pmg for meshes whose vertex colour is uniformly 0xFF000000 (opaque black).</summary>
    static int ScanUniformBlackVertexColors() {
        int pmgCount = 0, blackMeshes = 0, totalMeshes = 0;
        var samples = new List<string>();
        foreach (string pmgPath in GamePaths.Vfs.EnumerateFiles("", "*.pmg")) {
            pmgCount++;
            PmgFile pmg;
            try {
                pmg = new PmgFile(pmgPath);
            } catch {
                continue;
            }
            for (int m = 0; m < pmg.meshes.Length; m++) {
                var mesh = pmg.meshes[m];
                totalMeshes++;
                if (mesh.color.Length == 0) {
                    continue;
                }
                bool allBlack = true;
                foreach (uint c in mesh.color) {
                    if (c != 0xFF000000u) {
                        allBlack = false;
                        break;
                    }
                }
                if (allBlack) {
                    blackMeshes++;
                    if (samples.Count < 80) {
                        samples.Add($"{pmgPath} mesh={m} verts={mesh.vertsCount} material={mesh.material}");
                    }
                }
            }
        }
        Console.WriteLine($"SCAN pmg={pmgCount} meshes={totalMeshes} uniformBlack={blackMeshes}");
        foreach (string s in samples) {
            Console.WriteLine("  " + s);
        }
        return 0;
    }

    /// <summary>Dumps an uncompressed DDS as raw RGBA rows (+ a .json sidecar with width/height) for analysis.</summary>
    static int DumpDdsRaw(string gamePath, string outPath) {
        try {
            var dds = new DdsFile(GamePaths.NormalizeRelativePath(gamePath));
            if (dds.Image is not { } image) {
                Console.Error.WriteLine($"DumpDdsRaw: no image for {gamePath}");
                return 1;
            }
            Console.WriteLine($"DDS {gamePath}: {image.Width}x{image.Height} {image.Format} mips={image.MipMapCount} bytes={image.Data.Length}");
            if (image.Format != DdsPixelFormat.Rgba8) {
                Console.Error.WriteLine("DumpDdsRaw: only uncompressed RGBA8 is supported by this debug path.");
                return 2;
            }
            int baseBytes = image.Width * image.Height * 4;
            File.WriteAllBytes(outPath, image.Data.AsSpan(0, Math.Min(baseBytes, image.Data.Length)).ToArray());
            File.WriteAllText(outPath + ".json", $"{{\"width\":{image.Width},\"height\":{image.Height},\"mips\":{image.MipMapCount}}}");
            Console.WriteLine($"raw: {Path.GetFullPath(outPath)}");
            return 0;
        } catch (Exception e) {
            Console.Error.WriteLine($"DumpDdsRaw failed for {gamePath}: {e}");
            return 1;
        }
    }

    /// <summary>Dumps a PMD/PMG locator table (name/position/rotation) — used for lamp light placement.</summary>
    static int DumpPmdLocators(string path) {
        string normalized = GamePaths.NormalizeRelativePath(path);
        try {
            var pmd = new PmdFile(normalized);
            var pmg = pmd.pmgFile;
            Console.WriteLine($"MODEL {normalized}");
            Console.WriteLine($"  materials={pmd.matPath.Length} groups={pmg.groups.Length} meshes={pmg.meshes.Length} locators={pmg.locators.Length}");
            for (int i = 0; i < pmd.matPath.Length; i++) {
                Console.WriteLine($"  mat[{i}]={pmd.matPath[i]}");
            }
            for (int g = 0; g < pmg.groups.Length; g++) {
                var group = pmg.groups[g];
                Console.WriteLine($"  group[{g}] name={group.name.Text} meshes={group.meshCount}@{group.meshID} locators={group.locatorCount}@{group.locatorID}");
            }
            for (int i = 0; i < pmg.locators.Length; i++) {
                var loc = pmg.locators[i];
                Console.WriteLine($"  locator[{i}] name='{loc.Name}' pos=({loc.position.x:F3},{loc.position.y:F3},{loc.position.z:F3}) " +
                                  $"rot=({loc.rotation.x:F3},{loc.rotation.y:F3},{loc.rotation.z:F3},{loc.rotation.w:F3}) scale={loc.scale:F3}");
            }
            return 0;
        } catch (Exception e) {
            Console.Error.WriteLine($"DumpPmdLocators failed for {normalized}: {e}");
            return 1;
        }
    }

    /// <summary>Dumps a PMG's group/mesh layout: UV ranges and vertex-colour values per mesh.</summary>
    static int DumpPmgInfo(string path) {
        string normalized = GamePaths.NormalizeRelativePath(path);
        try {
            var pmg = new PmgFile(normalized);
            Console.WriteLine($"PMG {normalized}");
            Console.WriteLine($"  groups={pmg.groups.Length} meshes={pmg.meshes.Length} locators={pmg.locators.Length}");
            for (int g = 0; g < pmg.groups.Length; g++) {
                var group = pmg.groups[g];
                Console.WriteLine($"  group[{g}] name={group.name.Text} meshes={group.meshCount}@{group.meshID} locators={group.locatorCount}@{group.locatorID}");
            }
            for (int i = 0; i < pmg.locators.Length; i++) {
                var loc = pmg.locators[i];
                Console.WriteLine($"  locator[{i}] name='{loc.Name}' pos=({loc.position.x:F3},{loc.position.y:F3},{loc.position.z:F3})");
            }
            for (int m = 0; m < pmg.meshes.Length; m++) {
                var mesh = pmg.meshes[m];
                float u0 = float.MaxValue, u1 = float.MinValue, v0 = float.MaxValue, v1 = float.MinValue;
                foreach (var uv in mesh.uv) {
                    u0 = Math.Min(u0, uv.x); u1 = Math.Max(u1, uv.x);
                    v0 = Math.Min(v0, uv.y); v1 = Math.Max(v1, uv.y);
                }
                var colors = new Dictionary<uint, int>();
                foreach (uint c in mesh.color) {
                    colors[c] = colors.GetValueOrDefault(c) + 1;
                }
                string colorSummary = string.Join(", ", colors.OrderByDescending(kv => kv.Value).Take(8)
                    .Select(kv => $"0x{kv.Key:X8}x{kv.Value}"));
                Console.WriteLine($"  mesh[{m}] verts={mesh.vertsCount} tris={mesh.triangleCount} material={mesh.material} " +
                                  $"uv=[{u0:F3},{u1:F3}]x[{v0:F3},{v1:F3}] colors={colors.Count} ({colorSummary}) " +
                                  $"offsets[pos={mesh.vertPositionOffset} normal={mesh.vertNormalOffset} uv={mesh.vertUVOffset} " +
                                  $"color={mesh.vertColorOffset} color2={mesh.vertColor2Offset} tri={mesh.triangleOffset} bind={mesh.bindOffset}]");
                if (_dumpVerts) {
                    int limit = Math.Min((int)Math.Min(mesh.vertsCount, 200), 200);
                    for (int v = 0; v < limit; v++) {
                        var p = mesh.vertex[v];
                        var t = mesh.uv[v];
                        Console.WriteLine($"    v[{v}] pos=({p.x:F3},{p.y:F3},{p.z:F3}) uv=({t.x:F4},{t.y:F4}) color=0x{mesh.color[v]:X8}");
                    }
                }
            }
            return 0;
        } catch (Exception e) {
            Console.Error.WriteLine($"DumpPmgInfo failed for {normalized}: {e}");
            return 1;
        }
    }

    static void CheckTextures(IReadOnlyList<string> tobjPaths, TextureStats stats) {
        foreach (string tobjPath in tobjPaths) {
            if (string.IsNullOrWhiteSpace(tobjPath)) {
                continue;
            }
            stats.Materials++;
            if (!GamePaths.Vfs.Exists(tobjPath)) {
                stats.MissingTobj++;
                continue;
            }
            TobjFile tobj = new(tobjPath, loadImages: false);
            if (tobj.Paths.Length == 0) {
                stats.MissingTobj++;
                continue;
            }
            if (tobj.IsCube) {
                stats.CubeTobj++;
            }
            foreach (string facePath in tobj.Paths) {
                string ddsPath = ResolveDdsPath(tobjPath, facePath);
                if (!GamePaths.Vfs.Exists(ddsPath)) {
                    stats.MissingDds++;
                } else {
                    stats.ExistingDds++;
                }
            }
        }
    }

    /// <summary>Same resolution rule as TobjFile.LoadImageData: absolute game path, or relative to the tobj folder.</summary>
    static string ResolveDdsPath(string tobjPath, string rawPath) {
        if (rawPath.IndexOf('/') < 0) {
            string tobjDir = tobjPath.Contains('/') ? tobjPath[..(tobjPath.LastIndexOf('/') + 1)] : "";
            return GamePaths.NormalizeRelativePath(tobjDir + rawPath);
        }
        return GamePaths.NormalizeRelativePath(rawPath);
    }

    sealed class TextureStats {
        public int Materials;
        public int MissingTobj;
        public int MissingDds;
        public int ExistingDds;
        public int CubeTobj;

        public string ToMarkdown() {
            return $"| Metric | Value |\n|---|---:|\n" +
                $"| Texture references | {Materials} |\n" +
                $"| Missing .tobj | {MissingTobj} |\n" +
                $"| Cube tobjs | {CubeTobj} |\n" +
                $"| DDS references present | {ExistingDds} |\n" +
                $"| DDS references missing | {MissingDds} |";
        }
    }
}
