using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.Vfs;

namespace BusDriver.Smoke;

/// <summary>
/// Headless acceptance tests for the ETS2 1.50+ animation (.pma, version 5) and collision
/// (.pmc, version word 6) containers:
///  - enumerates every <c>.pma</c> in <c>dlc_bus.scs</c>, <c>base_vehicle.scs</c> and <c>base.scs</c>
///    through <see cref="HashFsV2Archive"/> (PMA entries are never GDeflate) and parses all of them;
///  - asserts the exact v5 size/offset formula on every v5 file, frame times (1/24 s for the coach DLC),
///    the trailing unknown block (0 or 28 bytes per frame) and keyframe finiteness;
///  - checks that frame 0 of the cabin door/wiper clips reproduces the PMG bind pose (the transforms are
///    absolute local transforms including the bind) and that every channel maps onto an existing bone;
///  - resolves the <c>animations.sui</c> semantic map (wiper, entrance doors, windows, shade) and the
///    cabin <c>vehicle_animation_data</c> bindings;
///  - parses every <c>.pmc</c> of the coach DLC and checks header counts, type 8 piece locators,
///    box locators and the zero-box tolerance.
/// Real-data sections are skipped when no ETS2 install is found (set <c>BUS_DRIVER_ETS2</c>).
/// </summary>
internal static class Ets2AnimTests {
    static int _checks;
    static int _failures;
    static string _ets2Root = "";

    const string VehicleDef = "def/vehicle/bus_desktop/man_lions_24.sii";

    const string WiperPmd = "vehicle/bus/man_lions_24/cabin/wiper.pmd";
    const string WiperPma = "vehicle/bus/man_lions_24/cabin/wiper_anim.pma";
    const string DoorsPmd = "vehicle/bus/man_lions_24/cabin/doors_139h6.pmd";
    const string DoorsPma = "vehicle/bus/man_lions_24/cabin/entrance_anim_139h6.pma";
    const string InteriorAnimatedPmd = "vehicle/bus/man_lions_24/interior/model/anim.pmd";
    const string InteriorWiperPma = "vehicle/bus/man_lions_24/interior/model/wiper_anim.pma";
    const string InteriorDoorsPma = "vehicle/bus/man_lions_24/interior/model/entrance_doors_anim.pma";

    const string CabinPmc = "vehicle/bus/man_lions_24/cabin/cab_139h6.pmc";
    const string ChassisPmc = "vehicle/bus/man_lions_24/chassis/chs_139_6x24.pmc";
    const string InteriorPmc = "vehicle/bus/man_lions_24/interior/model/standard_139h6_int.pmc";

    static readonly string[] PmaArchiveNames = { "dlc_bus.scs", "base_vehicle.scs", "base.scs" };

    public static int Run() {
        _checks = 0;
        _failures = 0;

        _ets2Root = FindEts2Install();
        if (_ets2Root.Length == 0) {
            Console.WriteLine("Ets2AnimTest SKIP (no ETS2 install found; set BUS_DRIVER_ETS2 to run).");
            return 0;
        }

        Console.WriteLine($"ETS2 install: {_ets2Root}");
        MountResult mount = GameDataMount.Resolve(_ets2Root);
        IVirtualFileSystem vfs = mount.Vfs;
        Check(vfs != null, "ETS2 mount produced a VFS");

        var archives = new Dictionary<string, PmaArchiveStats>(StringComparer.OrdinalIgnoreCase);
        foreach (string archiveName in PmaArchiveNames) {
            PmaArchiveStats stats = ScanPmaArchive(archiveName);
            archives[archiveName] = stats;
            foreach (string issue in stats.Issues) {
                Fail(issue);
            }
        }

        // The coach DLC is the fully verified corpus: 184 files, all version 5.
        PmaArchiveStats dlc = archives["dlc_bus.scs"];
        Check(dlc.Files == 184, $"dlc_bus.scs: enumerated {dlc.Files} .pma (expected 184)");
        Check(dlc.Version5 == dlc.Files, $"dlc_bus.scs: all {dlc.Files} files are PMA version 5");
        Check(dlc.Invalid == 0, $"dlc_bus.scs: all {dlc.Files} files pass v5 structural validation ({dlc.Invalid} invalid)");
        Check(dlc.Frames > 0 && dlc.Channels > 0, $"dlc_bus.scs: {dlc.Frames} frames / {dlc.Channels} channels decoded");
        Check(dlc.TailFiles > 0, $"dlc_bus.scs: {dlc.TailFiles} files carry the trailing 28 B/frame block");
        Check(dlc.FlagsSet.SetEquals(new[] { 0, 6 }), $"dlc_bus.scs: flags observed {FormatFlags(dlc.FlagsSet)}");
        Check(dlc.MinFrameTime >= 1f / 30f - 1e-4f && dlc.MaxFrameTime <= 1f / 24f + 1e-4f,
              $"dlc_bus.scs: frame times are 24 or 30 fps (dt=[{dlc.MinFrameTime:0.#####},{dlc.MaxFrameTime:0.#####}])");
        Check(dlc.TailFlagMismatch == 0,
              $"dlc_bus.scs: trailing 28 B/frame block present iff flags=0x0006 ({dlc.TailFlagMismatch} mismatches)");
        Check(dlc.MaxRotationNormError <= 1e-2f,
              $"dlc_bus.scs: rotation quaternions are unit length (max error {dlc.MaxRotationNormError:0.######e+0})");
        Check(dlc.NonFiniteTransforms == 0, $"dlc_bus.scs: no non-finite keyframe transforms ({dlc.NonFiniteTransforms})");

        // The other archives are enumerated and parsed as well; every v5 file must satisfy the size
        // formula. They also contain legacy-version PMAs that this v5 parser intentionally rejects.
        foreach (string archiveName in PmaArchiveNames.Skip(1)) {
            PmaArchiveStats stats = archives[archiveName];
            Check(stats.Files > 0, $"{archiveName}: enumerated {stats.Files} .pma");
            Check(stats.Invalid == 0, $"{archiveName}: every v5 .pma is structurally valid ({stats.Invalid} invalid)");
            Check(stats.Version5 == 0 || stats.MaxRotationNormError <= 1e-2f,
                  $"{archiveName}: v5 rotations are unit length (max error {stats.MaxRotationNormError:0.######e+0})");
        }

        try {
            SemanticMap(vfs);
        } catch (Exception exception) {
            Fail($"semantic map: {exception}");
        }

        try {
            ChannelBounds(vfs);
        } catch (Exception exception) {
            Fail($"channel bounds: {exception}");
        }

        try {
            Collisions();
        } catch (Exception exception) {
            Fail($"collisions: {exception}");
        }

        Console.WriteLine($"Ets2AnimTest {(_failures == 0 ? "PASS" : "FAIL")} ({_checks} checks, {_failures} failed)");
        return _failures;
    }

    // --- PMA ------------------------------------------------------------------------------------

    sealed class PmaArchiveStats {
        public int Files;
        public int Version5;
        public int Invalid;
        public long Frames;
        public long Channels;
        public int TailFiles;
        public int TailFlagMismatch;
        public float FrameTimeDeviation;
        public float MinFrameTime = float.MaxValue;
        public float MaxFrameTime = float.MinValue;
        public float MaxRotationNormError;
        public int NonFiniteTransforms;
        public readonly SortedSet<uint> Versions = new();
        public readonly SortedSet<int> FlagsSet = new();
        public readonly List<string> Issues = new();

        public void AddIssue(string issue) {
            Invalid++;
            if (Issues.Count < 12) {
                Issues.Add(issue);
            }
        }
    }

    static PmaArchiveStats ScanPmaArchive(string archiveName) {
        var stats = new PmaArchiveStats();
        string archivePath = Path.Combine(_ets2Root, archiveName);
        if (!Check(File.Exists(archivePath), $"{archiveName}: archive exists")) {
            return stats;
        }

        using var archive = new HashFsV2Archive(archivePath);
        List<string> paths = archive.EnumerateFiles("", "*.pma").OrderBy(p => p, StringComparer.Ordinal).ToList();
        stats.Files = paths.Count;
        int gdeflate = 0;
        int unreadable = 0;

        foreach (string path in paths) {
            if (!archive.TryResolve(path, out HashFsV2Archive.Entry entry)) {
                unreadable++;
                continue;
            }
            if (entry.Compression == HashFsV2Archive.CompressionGDeflate) {
                gdeflate++;
                continue;
            }

            byte[] data;
            try {
                data = archive.ReadEntry(entry.Hash);
            } catch (Exception exception) {
                stats.AddIssue($"{archiveName}: {path}: ReadEntry failed: {exception.Message}");
                continue;
            }

            if (data.Length < Ets2Pma.HeaderSize) {
                stats.AddIssue($"{archiveName}: {path}: {data.Length} bytes (shorter than the 0x54 header)");
                continue;
            }

            uint version = BitConverter.ToUInt32(data, 0);
            stats.Versions.Add(version);
            if (version != Ets2Pma.ExpectedVersion) {
                continue; // legacy PMA revision, out of scope for the v5 parser
            }

            stats.Version5++;
            Ets2Pma pma;
            try {
                pma = Ets2Pma.Parse(data, $"{archiveName}:{path}");
            } catch (Exception exception) {
                stats.AddIssue($"{archiveName}: {path}: parse failed: {exception.Message}");
                continue;
            }

            string? issue = DescribeIssue(pma, data);
            if (issue != null) {
                stats.AddIssue($"{archiveName}: {path}: {issue}");
                continue;
            }

            stats.Frames += pma.Frames;
            stats.Channels += pma.ChannelCount;
            if (pma.HasTail) {
                stats.TailFiles++;
            }
            if (pma.HasTail != (pma.Flags == 6)) {
                stats.TailFlagMismatch++;
            }
            stats.FlagsSet.Add(pma.Flags);
            stats.MaxRotationNormError = MathF.Max(stats.MaxRotationNormError, pma.MaxRotationNormError);
            stats.NonFiniteTransforms += pma.NonFiniteTransformCount;
            foreach (float time in pma.FrameTimes) {
                stats.FrameTimeDeviation = MathF.Max(stats.FrameTimeDeviation, MathF.Abs(time - 1f / 24f));
                stats.MinFrameTime = MathF.Min(stats.MinFrameTime, time);
                stats.MaxFrameTime = MathF.Max(stats.MaxFrameTime, time);
            }
        }

        Console.WriteLine($"[ets2] {archiveName}: {stats.Files} .pma versions={FormatVersions(stats.Versions)} " +
                          $"v5={stats.Version5} tail={stats.TailFiles} frames={stats.Frames} channels={stats.Channels} " +
                          $"flags={FormatFlags(stats.FlagsSet)} dt=[{stats.MinFrameTime:0.#####},{stats.MaxFrameTime:0.#####}] " +
                          $"invalid={stats.Invalid} gdeflate={gdeflate} unreadable={unreadable}");
        Check(gdeflate == 0, $"{archiveName}: no .pma entry is GDeflate ({gdeflate})");
        Check(unreadable == 0, $"{archiveName}: every .pma entry resolves ({unreadable} unreadable)");
        return stats;
    }

    /// <summary>Returns a human readable description of the first structural problem, or null.</summary>
    static string? DescribeIssue(Ets2Pma pma, byte[] data) {
        if (pma.Version != Ets2Pma.ExpectedVersion) {
            return $"version {pma.Version}";
        }
        if (pma.Frames <= 0) {
            return $"frame count {pma.Frames}";
        }
        if (pma.ChannelCount <= 0) {
            return $"channel count {pma.ChannelCount}";
        }
        if (data.Length != pma.ExpectedFileSize) {
            return $"size {data.Length} != expected {pma.ExpectedFileSize} " +
                   $"(0x54 + 4*{pma.Frames} + {pma.ChannelCount} + {pma.Frames}*{pma.ChannelCount}*56" +
                   $"{(pma.HasTail ? $" + 28*{pma.Frames}" : "")})";
        }
        // The frame grid is contiguous; the trailing block sits past declaredSize.
        uint expectedGrid = pma.ChannelMapOffset + (uint)pma.ChannelCount;
        uint expectedDeclared = expectedGrid + (uint)pma.Frames * (uint)pma.ChannelCount * (uint)Ets2Pma.RecordSize;
        if (pma.GridOffset != expectedGrid) {
            return $"grid offset 0x{pma.GridOffset:X} != 0x{expectedGrid:X}";
        }
        if (pma.DeclaredFileSize != expectedDeclared) {
            return $"declared size {pma.DeclaredFileSize} != {expectedDeclared}";
        }
        int tail = (int)(data.Length - pma.DeclaredFileSize);
        if (tail != 0 && tail != Ets2Pma.TailRecordSize * pma.Frames) {
            return $"trailing block {tail} bytes (expected 0 or 28*{pma.Frames})";
        }
        if (pma.TailBytesPerFrame != 0 && pma.TailBytesPerFrame != Ets2Pma.TailRecordSize) {
            return $"trailing block stride {pma.TailBytesPerFrame} (expected 28)";
        }
        if (pma.Samples.Length != pma.Frames * pma.ChannelCount) {
            return $"decoded {pma.Samples.Length} samples (expected {pma.Frames * pma.ChannelCount})";
        }
        if (pma.ChannelBoneIndices.Length != pma.ChannelCount) {
            return $"channel map length {pma.ChannelBoneIndices.Length}";
        }
        List<string> issues = pma.Validate();
        if (issues.Count > 0) {
            return $"validate: {issues[0]}";
        }
        return null;
    }

    // --- semantic map ---------------------------------------------------------------------------

    static void SemanticMap(IVirtualFileSystem vfs) {
        if (!Check(vfs.Exists(VehicleDef), $"vehicle def {VehicleDef} exists")) {
            return;
        }
        var library = new Ets2DefLibrary(vfs);
        Ets2VehicleChain chain = Ets2VehicleChainResolver.Resolve(library, VehicleDef);
        Check(chain.Errors.Count == 0, $"vehicle chain resolves ({chain.Errors.Count} errors)");

        Ets2VehicleAnimations animations = Ets2Animations.Load(library, chain);
        Check(animations.Cabin != null, "cabin animation set loaded");
        Check(animations.Interior != null, "interior animation set loaded (animations.sui fragment)");

        if (animations.Interior != null) {
            Ets2AnimationSet interior = animations.Interior;
            Console.WriteLine($"[ets2] animations.sui: {interior.Clips.Count} clips, {interior.Defaults.Count} defaults, " +
                              $"wiperModes={string.Join(" ", interior.WiperModes)}, blinkerDelay={interior.BlinkerDelay:0.###}");
            Check(interior.Contains(Ets2Animations.WiperKey), $"animations.sui has {Ets2Animations.WiperKey}");
            Check(interior.Contains(Ets2Animations.EntranceDoorsKey), $"animations.sui has {Ets2Animations.EntranceDoorsKey}");
            Check(interior.Contains(Ets2Animations.LeftWindowKey), $"animations.sui has {Ets2Animations.LeftWindowKey}");
            Check(interior.Contains(Ets2Animations.WindscreenShadeKey), $"animations.sui has {Ets2Animations.WindscreenShadeKey}");
            Check(interior.WiperModes.Count == 3, $"animations.sui: 3 wiper modes parsed ({interior.WiperModes.Count})");
            if (interior.WiperModes.Count == 3) {
                Check(Nearly(interior.WiperModes[0].Duration, 1.8f), $"wiper mode 0 duration 1.8 s ({interior.WiperModes[0].Duration:0.###})");
                Check(Nearly(interior.WiperModes[0].Delay, 2.0f), $"wiper mode 0 delay 2.0 s ({interior.WiperModes[0].Delay:0.###})");
                Check(Nearly(interior.WiperModes[1].Duration, 1.8f), $"wiper mode 1 duration 1.8 s ({interior.WiperModes[1].Duration:0.###})");
                Check(Nearly(interior.WiperModes[1].Delay, 0.0f), $"wiper mode 1 delay 0.0 s ({interior.WiperModes[1].Delay:0.###})");
                Check(Nearly(interior.WiperModes[2].Duration, 1.0f), $"wiper mode 2 duration 1.0 s ({interior.WiperModes[2].Duration:0.###})");
            }
            Check(Nearly(interior.BlinkerDelay, 0.333f, 1e-2f), $"animations.sui: blinker_delay 0.333 ({interior.BlinkerDelay:0.###})");
            Check(interior.Defaults.Count >= 2, $"animations.sui: {interior.Defaults.Count} default values parsed");

            int missing = 0;
            foreach ((string key, string path) in interior.Clips) {
                if (!vfs.Exists(path)) {
                    Fail($"animations.sui key {key} -> missing {path}");
                    missing++;
                }
            }
            Check(missing == 0, $"animations.sui: all {interior.Clips.Count} clip paths resolve in the VFS");
        }

        if (animations.Cabin != null) {
            Ets2AnimationSet cabin = animations.Cabin;
            Console.WriteLine($"[ets2] cabin def: {cabin.Clips.Count} clips, {cabin.Bindings.Count} bindings");
            Check(cabin.Contains(Ets2Animations.WiperKey), "cabin def has wiper_anim");
            Check(cabin.Contains(Ets2Animations.LeftWindowKey), "cabin def has left_window_anim");
            Check(cabin.Bindings.Count >= 2, $"cabin def: {cabin.Bindings.Count} vehicle_animation_data bindings");

            Ets2AnimationBinding? shade = cabin.FindBinding("windscreen_left_shade");
            Check(shade != null, "cabin def: windscreen_left_shade binding");
            if (shade != null) {
                Check(vfs.Exists(shade.AnimPath), $"shade anim exists: {shade.AnimPath}");
                Check(vfs.Exists(shade.ModelPath), $"shade model exists: {shade.ModelPath}");
            }

            Ets2AnimationBinding? entrance = cabin.FindBinding("entrance_doors");
            Check(entrance != null, "cabin def: entrance_doors binding");
            if (entrance != null) {
                Check(entrance.AnimPath.EndsWith("entrance_anim_139h6.pma", StringComparison.OrdinalIgnoreCase),
                      $"entrance doors anim path: {entrance.AnimPath}");
                Check(vfs.Exists(entrance.AnimPath), $"entrance anim exists: {entrance.AnimPath}");
                Check(vfs.Exists(entrance.ModelPath), $"entrance model exists: {entrance.ModelPath}");
                Check(entrance.ExtendRetractDuration.Count == 2,
                      $"entrance extend_retract_duration parsed ({entrance.ExtendRetractDuration.Count} values)");
            }

            string? wiperClip = cabin.GetClip(Ets2Animations.WiperKey);
            Check(!string.IsNullOrEmpty(wiperClip) && vfs.Exists(wiperClip!), $"cabin wiper clip resolves: {wiperClip}");
        }
    }

    // --- channel → bone bounds ------------------------------------------------------------------

    static void ChannelBounds(IVirtualFileSystem vfs) {
        CheckChannelBounds(vfs, "cabin wiper", WiperPmd, WiperPma, 7, 17, 6, expectTail: false);
        CheckChannelBounds(vfs, "cabin entrance doors", DoorsPmd, DoorsPma, 11, 33, 10, expectTail: false);
        CheckChannelBounds(vfs, "interior wiper", InteriorAnimatedPmd, InteriorWiperPma, 72, 17, 6, expectTail: true);
        CheckChannelBounds(vfs, "interior entrance doors", InteriorAnimatedPmd, InteriorDoorsPma, 72, -1, -1, expectTail: true);
    }

    static void CheckChannelBounds(IVirtualFileSystem vfs, string label, string pmdPath, string animPath,
        int expectedBones, int expectedFrames, int expectedChannels, bool expectTail) {
        if (!Check(vfs.Exists(pmdPath), $"{label}: model {pmdPath} exists")) {
            return;
        }
        string pmgPath = PmdToPmg(pmdPath);
        if (!Check(vfs.Exists(pmgPath), $"{label}: geometry {pmgPath} exists")) {
            return;
        }
        if (!Check(vfs.Exists(animPath), $"{label}: clip {animPath} exists")) {
            return;
        }

        Ets2Pmg pmg = Ets2Pmg.Load(vfs, pmgPath);
        Check(pmg.BoneCount == expectedBones, $"{label}: {pmgPath} bone count {pmg.BoneCount} (expected {expectedBones})");

        Ets2Pma pma = Ets2Pma.Load(vfs, animPath);
        if (expectedFrames > 0) {
            Check(pma.Frames == expectedFrames, $"{label}: {pma.Frames} frames (expected {expectedFrames})");
        }
        if (expectedChannels > 0) {
            Check(pma.ChannelCount == expectedChannels, $"{label}: {pma.ChannelCount} channels (expected {expectedChannels})");
        }
        Check(pma.HasTail == expectTail, $"{label}: trailing block present={pma.HasTail} (expected {expectTail})");

        int outOfRange = 0;
        int highest = -1;
        foreach (byte bone in pma.ChannelBoneIndices) {
            highest = Math.Max(highest, bone);
            if (bone >= pmg.BoneCount) {
                outOfRange++;
            }
        }
        Check(outOfRange == 0, $"{label}: all {pma.ChannelCount} channel bones < rig bone count {pmg.BoneCount} (highest {highest})");

        // Frame 0 must reproduce the PMG bind pose (absolute local transforms, bind included).
        int compared = 0;
        float maxRotationDelta = 0.0f;
        float maxTranslationDelta = 0.0f;
        for (int channel = 0; channel < pma.ChannelCount; channel++) {
            int bone = pma.ChannelBoneIndices[channel];
            if (bone >= pmg.BoneCount) {
                continue;
            }
            Ets2PmgBone bind = pmg.Bones[bone];
            Ets2PmaSample sample = pma.SampleAt(0, channel);
            float dot = MathF.Abs(sample.Rotation.x * bind.Rotation.x + sample.Rotation.y * bind.Rotation.y +
                                  sample.Rotation.z * bind.Rotation.z + sample.Rotation.w * bind.Rotation.w);
            maxRotationDelta = MathF.Max(maxRotationDelta, 2.0f * MathF.Acos(MathF.Min(1.0f, dot)));
            maxTranslationDelta = MathF.Max(maxTranslationDelta,
                MathF.Sqrt(MathF.Pow(sample.Position.x - bind.Translation.x, 2) +
                           MathF.Pow(sample.Position.y - bind.Translation.y, 2) +
                           MathF.Pow(sample.Position.z - bind.Translation.z, 2)));
            compared++;
        }
        Check(compared == pma.ChannelCount, $"{label}: frame 0 compared for all channels");
        Check(maxRotationDelta < 0.01f, $"{label}: frame 0 rotation == PMG bind (max {maxRotationDelta:0.######} rad)");
        Check(maxTranslationDelta < 1e-3f, $"{label}: frame 0 translation == PMG bind (max {maxTranslationDelta:0.######} m)");
    }

    static string PmdToPmg(string pmdPath) =>
        pmdPath.EndsWith(".pmd", StringComparison.OrdinalIgnoreCase) ? pmdPath[..^1] + "g" : pmdPath + ".pmg";

    // --- PMC v6 ---------------------------------------------------------------------------------

    static void Collisions() {
        string archivePath = Path.Combine(_ets2Root, "dlc_bus.scs");
        if (!Check(File.Exists(archivePath), "dlc_bus.scs: archive exists")) {
            return;
        }

        using var archive = new HashFsV2Archive(archivePath);
        List<string> paths = archive.EnumerateFiles("", "*.pmc").OrderBy(p => p, StringComparer.Ordinal).ToList();
        Console.WriteLine($"[ets2] dlc_bus.scs: {paths.Count} .pmc");
        Check(paths.Count >= 20, $"PMC: enumerated {paths.Count} files in dlc_bus.scs");

        int invalid = 0;
        int boxes = 0;
        int pieces = 0;
        int pieceOnly = 0;
        int withBoxes = 0;
        foreach (string path in paths) {
            if (!Check(archive.TryResolve(path, out HashFsV2Archive.Entry entry), $"PMC: resolve {path}")) {
                continue;
            }
            byte[] data = archive.ReadEntry(entry.Hash);
            PmcFile pmc;
            try {
                pmc = PmcFile.Parse(data, path, allowEmpty: true);
            } catch (Exception exception) {
                Fail($"PMC {path}: parse failed: {exception.Message}");
                invalid++;
                continue;
            }

            if (pmc.Version != 6) {
                Fail($"PMC {path}: version {pmc.Version} (expected 6)");
                invalid++;
                continue;
            }
            boxes += pmc.BoxCount;
            pieces += pmc.PieceLocatorCount;
            if (pmc.BoxCount > 0) {
                withBoxes++;
            } else {
                pieceOnly++;
            }
            if (pmc.PieceCount > 0 && pmc.PieceLocatorCount == 0) {
                Fail($"PMC {path}: pieceCount {pmc.PieceCount} but zero type 8 locators");
                invalid++;
            }
            foreach (PmcFile.PmcBlock block in pmc.Collisions) {
                if (!block.IsValid) {
                    Fail($"PMC {path}: invalid box extents ({block.Size.x}, {block.Size.y}, {block.Size.z})");
                    invalid++;
                    break;
                }
                float norm = block.Rotation.x * block.Rotation.x + block.Rotation.y * block.Rotation.y +
                             block.Rotation.z * block.Rotation.z + block.Rotation.w * block.Rotation.w;
                if (MathF.Abs(norm - 1.0f) > 1e-2f) {
                    Fail($"PMC {path}: non-unit box rotation (norm² {norm:0.####})");
                    invalid++;
                    break;
                }
            }
        }

        Console.WriteLine($"[ets2] pmc totals: boxes={boxes} pieces={pieces} withBoxes={withBoxes} pieceOnly={pieceOnly}");
        Check(invalid == 0, $"PMC: all {paths.Count} files parse as v6 with valid locators ({invalid} invalid)");
        Check(boxes > 0, $"PMC: {boxes} collision boxes across dlc_bus.scs");
        Check(pieces > 0, $"PMC: {pieces} type 8 piece locators across dlc_bus.scs");
        Check(pieceOnly > 0, $"PMC: {pieceOnly} files are piece-only / zero-box (tolerance exercised)");

        // Specific layouts verified against the retail coach DLC.
        CheckPmc(archive, CabinPmc, expectedPieces: 2, expectedBoxes: 2, "cabin cab_139h6.pmc");
        CheckPmc(archive, ChassisPmc, expectedPieces: 1, expectedBoxes: 0, "chassis chs_139_6x24.pmc");
        CheckPmc(archive, InteriorPmc, expectedPieces: 9, expectedBoxes: 2, "interior standard_139h6_int.pmc");
    }

    static void CheckPmc(HashFsV2Archive archive, string path, int expectedPieces, int expectedBoxes, string label) {
        if (!Check(archive.Exists(path), $"{label}: exists")) {
            return;
        }
        if (!archive.TryResolve(path, out HashFsV2Archive.Entry entry)) {
            Fail($"{label}: resolve failed");
            return;
        }
        byte[] data = archive.ReadEntry(entry.Hash);
        PmcFile pmc = PmcFile.Parse(data, path, allowEmpty: true);
        Check(pmc.Version == 6, $"{label}: version 6");
        Check(pmc.PieceLocatorCount == expectedPieces, $"{label}: {pmc.PieceLocatorCount} piece locators (expected {expectedPieces})");
        Check(pmc.BoxCount == expectedBoxes, $"{label}: {pmc.BoxCount} boxes (expected {expectedBoxes})");
        Check(pmc.VariantCount == 1, $"{label}: 1 variant");
        Check(pmc.LookCount == 1, $"{label}: 1 look");
    }

    // --- helpers --------------------------------------------------------------------------------

    static string FindEts2Install() {
        string? env = Environment.GetEnvironmentVariable(GameDataMount.Ets2InstallVariable);
        if (!string.IsNullOrWhiteSpace(env)) {
            string? resolved = GameDataMount.ResolveEts2InstallRoot(env);
            if (resolved != null) {
                return resolved;
            }
        }

        const string Default = @"D:\Users\SteamLibrary\steamapps\common\Euro Truck Simulator 2";
        return GameDataMount.ResolveEts2InstallRoot(Default) ?? "";
    }

    static bool Nearly(float actual, float expected, float tolerance = 1e-3f) =>
        MathF.Abs(actual - expected) <= tolerance;

    static string FormatFlags(IEnumerable<int> flags) =>
        "[" + string.Join(", ", flags.Select(f => "0x" + f.ToString("X4", CultureInfo.InvariantCulture))) + "]";

    static string FormatVersions(IEnumerable<uint> versions) =>
        "[" + string.Join(", ", versions.Select(v => v.ToString(CultureInfo.InvariantCulture))) + "]";

    static bool Check(bool condition, string label) {
        _checks++;
        if (!condition) {
            _failures++;
            Console.WriteLine($"FAIL {label}");
        }
        return condition;
    }

    static void Fail(string label) {
        _checks++;
        _failures++;
        Console.WriteLine($"FAIL {label}");
    }
}
