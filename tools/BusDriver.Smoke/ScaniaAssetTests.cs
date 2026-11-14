using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BusDriver.Core;
using BusDriver.Core.fs;

namespace BusDriver.Smoke;

/// <summary>
/// Engine-free verification of the Scania Truck Driving Simulator (2012) material/texture chain:
/// PMD v4 material-path table → text <c>.mat</c> → <c>.tobj</c> → DDS → <see cref="DdsImageData"/>,
/// plus the <c>eut2.*</c> effect-family classification consumed by the Godot material converter.
///
/// <para>Mounts the Scania install (install root, <c>base.scs</c> or extracted <c>base/</c>): optional
/// command-line argument, else <c>BUS_DRIVER_SCANIA</c>, else the default Steam library path. Skips with
/// exit code 0 when the install is absent. Set <c>SCANIA_ASSET_CENSUS=1</c> to additionally walk every
/// <c>/automat/*.mat</c> in the mounted archive and print the <c>eut2.*</c> effect-name histogram.</para>
/// </summary>
internal static class ScaniaAssetTests {
    const string DefaultInstall = @"I:\SteamLibrary\steamapps\common\Scania Truck Driving Simulator";
    const string TruckPmd = "/vehicle/truck/scania_rcab_2009/truck.pmd";
    const string ColorTobj = "/vehicle/truck/scania_rcab_2009/color.tobj";
    const string FacebookTobj = "/material/link_thumbnail/facebook_scania.tobj";
    const string ReflectionTobj = "/material/environment/vehicle_reflection.tobj";

    static int _checks;
    static int _failures;

    public static int Run() => Run(null);

    internal static int Run(string? installOverride) {
        _checks = 0;
        _failures = 0;

        string install = installOverride
            ?? Environment.GetEnvironmentVariable("BUS_DRIVER_SCANIA")
            ?? DefaultInstall;
        if (!Directory.Exists(install) && !File.Exists(install)) {
            Console.WriteLine($"ScaniaAssetTests: skip (Scania install not found: {install})");
            return 0;
        }

        try {
            GamePaths.MountGameData(install);
        } catch (Exception exception) {
            Console.WriteLine($"ScaniaAssetTests: FAIL mount {install}: {exception.GetType().Name}: {exception.Message}");
            return 2;
        }

        if (!GamePaths.Vfs.Exists(GamePaths.NormalizeRelativePath(TruckPmd))) {
            Console.WriteLine($"ScaniaAssetTests: FAIL {TruckPmd} not found in mounted VFS ({install})");
            return 2;
        }

        // ---- PMD v4: 12 material paths, 2 looks ----
        PmdFile pmd;
        try {
            pmd = new PmdFile(TruckPmd);
        } catch (Exception exception) {
            Console.WriteLine($"ScaniaAssetTests: FAIL read {TruckPmd}: {exception.GetType().Name}: {exception.Message}");
            return 2;
        }

        int materialCount = (int)pmd.materialCount;
        int lookCount = (int)pmd.lookCount;
        Console.WriteLine($"ScaniaAssetTests: pmd v{pmd.version} materials={materialCount} looks={lookCount} " +
                          $"matPaths={pmd.matPath?.Length ?? 0}");

        Check(pmd.version == 4, $"PMD version {pmd.version}, expected 4");
        Check(materialCount == 12, $"PMD material count {materialCount}, expected 12");
        Check(lookCount >= 1, "PMD has no material look");
        int expectedPaths = materialCount * lookCount;
        Check(pmd.matPath is { Length: >= 12 }, $"PMD material path table has {pmd.matPath?.Length ?? 0} entries, expected {expectedPaths}");
        string[] paths = (pmd.matPath ?? []).Where(p => !string.IsNullOrWhiteSpace(p)).ToArray();
        Check(paths.Length >= expectedPaths, $"{paths.Length} material paths for {expectedPaths} (look, material) slots");
        Check(paths.All(p => p.StartsWith("/automat/", StringComparison.Ordinal)
                             && p.EndsWith(".mat", StringComparison.OrdinalIgnoreCase)),
            "every PMD material path is an /automat/*.mat");

        // ---- one pass over every distinct material instance ----
        string[] uniquePaths = paths.Distinct(StringComparer.Ordinal).ToArray();
        var shaderFamilies = new SortedDictionary<string, MaterialFamily>(StringComparer.Ordinal);
        int textured = 0;
        int untextured = 0;
        int cubeTobjs = 0;
        int matParseFailures = 0;

        foreach (string path in uniquePaths) {
            MatFile mat;
            try {
                mat = new MatFile(path, loadTextures: false);
            } catch (Exception exception) {
                matParseFailures++;
                Check(false, $"mat {path} parse threw {exception.GetType().Name}: {exception.Message}");
                continue;
            }

            Check(!string.IsNullOrWhiteSpace(mat.shader), $"mat {path} has no material effect name");
            Check(mat.shader.StartsWith("eut2.", StringComparison.Ordinal),
                $"mat {path} shader '{mat.shader}' does not start with eut2.");

            var spec = MaterialSpec.FromMat(mat);
            if (!shaderFamilies.ContainsKey(mat.shader)) {
                shaderFamilies[mat.shader] = spec.Family;
            }
            Check(spec.Family != MaterialFamily.Unknown, $"mat {path} ({mat.shader}) classified Unknown");
            if (IsShadowPassEffect(mat.shader)) {
                Check(spec.Family == MaterialFamily.ShadowPass,
                    $"shadow-pass mat {path} ({mat.shader}) classified {spec.Family}, expected ShadowPass");
            }

            if (mat.texturePaths.Length == 0) {
                untextured++;
                Check(IsShadowPassEffect(mat.shader),
                    $"untextured mat {path} ({mat.shader}) is not a shadow-pass effect");
                continue;
            }

            textured++;
            Check(mat.texturePaths[0].EndsWith(".tobj", StringComparison.OrdinalIgnoreCase),
                $"mat {path} texture[0] '{mat.texturePaths[0]}' is not a .tobj");
            Check(GamePaths.Vfs.Exists(mat.texturePaths[0]),
                $"mat {path} texture[0] {mat.texturePaths[0]} missing from VFS");

            TobjFile tobj;
            try {
                tobj = new TobjFile(mat.texturePaths[0], loadImages: false);
            } catch (Exception exception) {
                Check(false, $"tobj {mat.texturePaths[0]} parse threw {exception.GetType().Name}: {exception.Message}");
                continue;
            }

            Check(tobj.Paths.Length >= 1, $"tobj {tobj.tobjPath} has no texture path record");
            Check(tobj.IsCube || tobj.Paths.Length == 1,
                $"2D tobj {tobj.tobjPath} has {tobj.Paths.Length} path records");
            if (tobj.IsCube) {
                cubeTobjs++;
                Check(tobj.Paths.Length == 6, $"cube tobj {tobj.tobjPath} has {tobj.Paths.Length} faces, expected 6");
            }
            foreach (string ddsPath in tobj.Paths) {
                Check(ddsPath.EndsWith(".dds", StringComparison.OrdinalIgnoreCase),
                    $"tobj {tobj.tobjPath} path '{ddsPath}' is not a .dds");
                Check(GamePaths.Vfs.Exists(ddsPath),
                    $"tobj {tobj.tobjPath} references missing DDS {ddsPath}");
            }
        }

        Console.WriteLine($"ScaniaAssetTests: distinct mats={uniquePaths.Length} parseFailures={matParseFailures} " +
                          $"textured={textured} untextured={untextured} cubeTobjs={cubeTobjs}");
        Console.WriteLine("ScaniaAssetTests: effect families: " + string.Join(", ",
            shaderFamilies.Select(pair => $"{pair.Key}={pair.Value}")));

        // ---- expected family for the effect names that actually occur on the truck ----
        CheckFamily(shaderFamilies, "eut2.glass", MaterialFamily.Glass);
        CheckFamily(shaderFamilies, "eut2.dif.spec", MaterialFamily.Surface);
        CheckFamily(shaderFamilies, "eut2.dif.spec.add.env", MaterialFamily.SurfaceEnv);
        CheckFamily(shaderFamilies, "eut2.dif.spec.add.env.paint", MaterialFamily.SurfaceEnv);
        CheckFamily(shaderFamilies, "eut2.dif.spec.add.env.nofresnel", MaterialFamily.SurfaceEnv);
        CheckFamily(shaderFamilies, "eut2.dif.spec.decal.over", MaterialFamily.DecalOver);
        CheckFamily(shaderFamilies, "eut2.shadowonly", MaterialFamily.ShadowPass);
        CheckFamily(shaderFamilies, "eut2.fakeshadow", MaterialFamily.ShadowPass);

        // ---- name-level classifier contract (including the newer SCS effect variants) ----
        var glass = MaterialClassifier.Classify("eut2.glass");
        Check(glass.Family == MaterialFamily.Glass, $"eut2.glass classified {glass.Family}, expected Glass");
        Check(glass.Blend == MaterialBlend.Over, $"eut2.glass blend {glass.Blend}, expected Over (transparent)");
        Check(!glass.AlphaTest, "eut2.glass must be alpha-blended, not alpha-tested");

        var difSpec = MaterialClassifier.Classify("eut2.dif.spec");
        Check(difSpec.Family == MaterialFamily.Surface, $"eut2.dif.spec classified {difSpec.Family}, expected Surface");
        Check(difSpec.UsesSpecular, "eut2.dif.spec must use the material specular parameters");

        var dif = MaterialClassifier.Classify("eut2.dif");
        Check(dif.Family == MaterialFamily.SurfaceDiffuse, $"eut2.dif classified {dif.Family}, expected SurfaceDiffuse");

        var lum = MaterialClassifier.Classify("eut2.dif.lum");
        Check(lum.Family == MaterialFamily.Emissive, $"eut2.dif.lum classified {lum.Family}, expected Emissive");
        Check(lum.UsesLuminanceMask, "eut2.dif.lum must set the luminance-mask flag");

        var env = MaterialClassifier.Classify("eut2.dif.spec.add.env");
        Check(env.Family == MaterialFamily.SurfaceEnv, $"eut2.dif.spec.add.env classified {env.Family}, expected SurfaceEnv");
        Check(env.UsesEnv, "eut2.dif.spec.add.env must set the environment flag");

        var paint = MaterialClassifier.Classify("eut2.dif.spec.add.env.paint");
        Check(paint.Paint, "eut2.dif.spec.add.env.paint must set the paint flag");

        var decalOver = MaterialClassifier.Classify("eut2.dif.spec.decal.over");
        Check(decalOver.Family == MaterialFamily.DecalOver,
            $"eut2.dif.spec.decal.over classified {decalOver.Family}, expected DecalOver");

        var unknownEut2 = MaterialClassifier.Classify("eut2.dif.spec.something.new");
        Check(unknownEut2.Family == MaterialFamily.Surface,
            $"unknown eut2 dif.spec variant classified {unknownEut2.Family}, expected a lit surface fallback");

        var shadow = MaterialClassifier.Classify("eut2.shadowonly");
        Check(shadow.Family == MaterialFamily.ShadowPass,
            $"eut2.shadowonly classified {shadow.Family}, expected ShadowPass (invisible projector)");
        Check(MaterialClassifier.Classify("eut2.fakeshadow").Family == MaterialFamily.ShadowPass,
            "eut2.fakeshadow must classify as ShadowPass, not a lit/fallback surface");

        // Bus Driver (2007) effect names must keep their existing classifications.
        Check(MaterialClassifier.Classify("bus.dif_spec.add.env.fx").Family == MaterialFamily.SurfaceEnv,
            "bus.dif_spec.add.env.fx regressed");
        Check(MaterialClassifier.Classify("bus.dif_spec").Family == MaterialFamily.Surface,
            "bus.dif_spec regressed");
        Check(MaterialClassifier.Classify("dry.vcol.tex.fog").Family == MaterialFamily.UnlitSign,
            "dry.vcol.tex.fog regressed");
        Check(MaterialClassifier.Classify("none_spec.tintadd").Family == MaterialFamily.Glass,
            "none_spec.tintadd (Bus Driver glass) regressed");

        // ---- .tobj → DDS → DdsImageData ----
        VerifyDds(ColorTobj, expectedWidth: 2048, expectedHeight: 2048, DdsPixelFormat.Dxt5,
            expectedMips: 12, expectedBytes: 5_592_432);
        VerifyDds(FacebookTobj, expectedWidth: 512, expectedHeight: 256, DdsPixelFormat.Dxt5,
            expectedMips: 1, expectedBytes: 131_072);

        var reflection = new TobjFile(ReflectionTobj);
        Check(reflection.IsCube, $"{ReflectionTobj} type {reflection.type}, expected 5 (cube)");
        Check(reflection.Paths.Length == 6, $"{ReflectionTobj} has {reflection.Paths.Length} faces, expected 6");
        Check(reflection.FaceImages.Length == 6, $"{ReflectionTobj} decoded {reflection.FaceImages.Length} faces, expected 6");
        Check(reflection.FaceImages.All(image => image is { Width: > 0, Height: > 0 }),
            $"{ReflectionTobj} has faces that did not decode to a valid DDS image");
        Check(reflection.FaceImages.All(image => image?.Format == DdsPixelFormat.Dxt1),
            $"{ReflectionTobj} faces are not DXT1");

        // Full chain for the glass material: .mat → 2 tobjs (2D glass + reflection cube).
        MatFile glassMat = new(uniquePaths.First(p => p.Contains("/20/bd8997a4", StringComparison.Ordinal)));
        Check(glassMat.shader == "eut2.glass", $"glass material shader '{glassMat.shader}'");
        Check(glassMat.texturePaths.Length == 2, $"glass material has {glassMat.texturePaths.Length} textures, expected 2");
        Check(glassMat.tobjs.Length == 2, $"glass material loaded {glassMat.tobjs.Length} tobjs, expected 2");
        Check(glassMat.tobjs.Length > 0 && glassMat.tobjs[0].ImageData is { Width: > 0, Height: > 0 },
            "glass base texture did not decode");
        Check(glassMat.tobjs.Length > 0 && glassMat.tobjs[0].ImageData?.Format == DdsPixelFormat.Dxt5,
            "glass base texture is not DXT5");
        Check(glassMat.tobjs.Length > 1 && glassMat.tobjs[1].IsCube,
            "glass texture[1] is not the reflection cube");

        var glassSpec = MaterialSpec.FromMat(glassMat);
        Check(glassSpec.Family == MaterialFamily.Glass, $"glass spec family {glassSpec.Family}, expected Glass");
        Check(glassSpec.Tint is { Length: >= 3 }, "glass material tint was not parsed");
        Check(Math.Abs(glassSpec.TintOpacity + 0.01f) < 1e-4f, $"glass tint_opacity {glassSpec.TintOpacity}, expected -0.01");
        Check(glassSpec.ReflectionTobj != null, "glass material reflection cube slot was not resolved");

        // ---- optional census over every /automat material in the archive ----
        if (Environment.GetEnvironmentVariable("SCANIA_ASSET_CENSUS") == "1") {
            Census();
        }

        Console.WriteLine($"ScaniaAssetTests: {_checks} checks, {_failures} failed");
        return _failures;
    }

    static void VerifyDds(string tobjPath, int expectedWidth, int expectedHeight, DdsPixelFormat format,
        int expectedMips, int expectedBytes) {
        var tobj = new TobjFile(tobjPath);
        Check(tobj.Paths.Length >= 1, $"tobj {tobjPath} has no texture path");
        if (tobj.Paths.Length == 0) {
            return;
        }
        string ddsPath = tobj.Paths[0];
        Check(ddsPath.EndsWith(".dds", StringComparison.OrdinalIgnoreCase), $"{tobjPath} → '{ddsPath}' is not a .dds");
        Check(GamePaths.Vfs.Exists(ddsPath), $"{tobjPath} → {ddsPath} missing from VFS");

        DdsImageData? image = new DdsFile(ddsPath).Image;
        Check(image != null, $"{ddsPath} failed to decode (null image)");
        if (image == null) {
            return;
        }
        Check(image.Width == expectedWidth && image.Height == expectedHeight,
            $"{ddsPath} is {image.Width}x{image.Height}, expected {expectedWidth}x{expectedHeight}");
        Check(image.Format == format, $"{ddsPath} format {image.Format}, expected {format}");
        Check(image.MipMapCount == expectedMips, $"{ddsPath} mips {image.MipMapCount}, expected {expectedMips}");
        Check(image.Data.Length == expectedBytes, $"{ddsPath} data {image.Data.Length} bytes, expected {expectedBytes}");
        Check(image.Data.Length >= image.Width * image.Height, $"{ddsPath} payload smaller than the top mip level");
        Console.WriteLine($"ScaniaAssetTests: dds {ddsPath} {image.Width}x{image.Height} {image.Format} " +
                          $"mips={image.MipMapCount} bytes={image.Data.Length}");
    }

    static void CheckFamily(SortedDictionary<string, MaterialFamily> families, string effect, MaterialFamily expected) {
        if (!families.TryGetValue(effect, out MaterialFamily actual)) {
            Check(false, $"truck has no material with effect '{effect}' (expected {expected})");
            return;
        }
        Check(actual == expected, $"{effect} classified {actual}, expected {expected}");
    }

    static bool IsShadowPassEffect(string shaderName) {
        string effect = MaterialClassifier.NormalizeEffectName(shaderName);
        return effect.Contains("shadowonly", StringComparison.Ordinal)
            || effect.Contains("fakeshadow", StringComparison.Ordinal);
    }

    /// <summary>
    /// Walks every <c>/automat/*.mat</c> in the mounted archive and prints the effect-name histogram. Used to
    /// confirm which <c>eut2.*</c> families the shipped Scania data actually references (diagnostic only:
    /// parse failures are reported, not counted as test failures).
    /// </summary>
    static void Census() {
        var histogram = new SortedDictionary<string, int>(StringComparer.Ordinal);
        int files = 0;
        int failures = 0;
        try {
            foreach (string path in GamePaths.Vfs.EnumerateFiles("automat", "*")) {
                if (!path.EndsWith(".mat", StringComparison.OrdinalIgnoreCase)) {
                    continue;
                }
                files++;
                try {
                    var mat = new MatFile(path, loadTextures: false);
                    histogram.TryGetValue(mat.shader, out int count);
                    histogram[mat.shader] = count + 1;
                } catch {
                    failures++;
                }
            }
        } catch (Exception exception) {
            Console.WriteLine($"ScaniaAssetTests census: enumerate failed: {exception.GetType().Name}: {exception.Message}");
            return;
        }

        Console.WriteLine($"ScaniaAssetTests census: files={files} failed={failures} effects={histogram.Count}");
        foreach (var pair in histogram) {
            Console.WriteLine($"  {pair.Key} = {pair.Value}");
        }
    }

    static void Check(bool condition, string message) {
        _checks++;
        if (condition) {
            return;
        }
        _failures++;
        Console.WriteLine($"  FAIL {message}");
    }
}
