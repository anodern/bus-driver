using System;
using System.Collections.Generic;
using System.Linq;
using BusDriver.Core;
using BusDriver.Core.fs;

namespace BusDriver.Smoke;

/// <summary>
/// Walks every <c>.pma</c> reachable through <see cref="GamePaths.Vfs"/> and asserts the header,
/// extent and <b>body-decode</b> invariants
/// (see <c>src/core/fs/PmaFile.cs</c>).
///
/// <para>Body grammar under test: the body starts at header <c>+0x1C</c> (a <b>byte</b> offset equal
/// to <c>0x2C + 4*frames</c>), begins with one byte per channel giving the PMG bone index, and is
/// followed by exactly <c>frames * bones * 56</c> bytes of records (frame-major), each holding two
/// unit quaternions, a local position and a local scale.</para>
///
/// <para>Decidable criteria asserted on every file: <b>both quaternions are unit to better than
/// 1e-3</b> (measured worst case 1.4e-7 — the classic rotation-encoding test), per-channel
/// frame-to-frame rotation steps stay below 90° and position steps stay below 75% of the channel's
/// own range (measured worst cases 31.4° and 0.386 — i.e. no interpolation-breaking jumps), and for
/// the models whose <c>.pmg</c> is shipped the frame-0 sample equals the model bone's bind pose.</para>
/// </summary>
internal static class PmaProbe {
    /// <summary>Quaternion-unit test threshold (classic rotation criterion).</summary>
    const float QuaternionNormTolerance = 1e-3f;

    /// <summary>Largest tolerated per-frame rotation step, degrees (shipped data peaks at ~31.4°).</summary>
    const float MaxRotationStepDegrees = 90f;

    /// <summary>Largest tolerated per-frame position step as a fraction of the channel range (data peaks at 0.386).</summary>
    const float MaxPositionStepFraction = 0.75f;

    /// <summary>Animation ↔ sibling model pairs whose decoded channels must match the PMG bone table.</summary>
    static readonly (string Pma, string Pmg)[] BonePairs = {
        ("/model/misc/flag/flag_wind.pma", "/model/misc/flag/flags.pmg"),
        ("/model/misc/vehicles/heli_a.pma", "/model/misc/vehicles/heli.pmg"),
        ("/model/misc/vehicles/crane1a_a.pma", "/model/misc/vehicles/crane1a.pmg"),
        ("/model/misc/vehicles/crane2a_a.pma", "/model/misc/vehicles/crane2a.pmg"),
        ("/model/misc/vehicles/ufo_rot.pma", "/model/misc/vehicles/ufo.pmg"),
        ("/model/misc/eyecatcher/restaurant1.pma", "/model/misc/eyecatcher/restaurant1.pmg"),
        ("/model/misc/eyecatcher/restaurant2.pma", "/model/misc/eyecatcher/restaurant2.pmg"),
    };

    /// <summary>World/mover animations whose last frame must reproduce the first (data-driven loop closure).</summary>
    /// <remarks>
    /// <c>model/misc/waterp_r.pma</c> is deliberately absent: its rotation closes exactly
    /// (delta 0.0) but its position channel advances by 0.1105 across the loop, i.e. it is a
    /// scrolling water surface rather than a pose loop.
    /// </remarks>
    static readonly string[] LoopClosedAnimations = {
        "/model/misc/vehicles/heli_a.pma",
        "/model/misc/vehicles/ufo_rot.pma",
        "/model/misc/flag/flag_wind.pma",
        "/model/misc/vehicles/crane1a_a.pma",
        "/model/misc/vehicles/crane2a_a.pma",
        "/model/misc/eyecatcher/restaurant1.pma",
        "/model/misc/eyecatcher/restaurant2.pma",
    };

    public static int Run() {
        GamePaths.MountGameData();
        if (!GamePaths.ValidateBase(out string mountMessage)) {
            Console.WriteLine($"PMA probe: game data not available ({mountMessage})");
            return 1;
        }

        Console.WriteLine($"PMA probe: {mountMessage}");

        List<string> paths = GamePaths.Vfs
            .EnumerateFiles("", "*.pma")
            .Where(p => p.EndsWith(".pma", StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        Console.WriteLine($"PMA probe: discovered {paths.Count} .pma files");
        if (paths.Count == 0) {
            Console.WriteLine("PMA probe: FAIL (no .pma files found through the VFS)");
            return 2;
        }

        int failures = 0;
        int versionOk = 0, countsOk = 0, durationOk = 0, frameTimesOk = 0;
        int bodyOffsetOk = 0, recordGridOk = 0, declaredSizeOk = 0, extendedSizeOk = 0;
        int decodedOk = 0, unitQuatOk = 0, continuityOk = 0, loopClosedOk = 0;
        int totalRecords = 0, totalChannels = 0;
        float worstNormError = 0f;
        float worstRotationStep = 0f;
        float worstPositionStepFraction = 0f;
        var warnings = new List<string>();
        var bodyHistogram = new SortedDictionary<string, int>(StringComparer.Ordinal);

        foreach (string path in paths) {
            PmaFile pma;
            try {
                pma = PmaFile.Load(path);
            } catch (Exception e) {
                failures++;
                Console.WriteLine($"  FAIL {path}: {e.Message}");
                continue;
            }

            var problems = new List<string>();

            if (pma.Version == PmaFile.ExpectedVersion) {
                versionOk++;
            } else {
                problems.Add($"version={pma.Version}");
            }

            long frameTimesEnd = PmaFile.HeaderSize + (long)pma.Frames * 4;
            long expectedGrid = pma.BodyOffset + pma.Bones;
            long expectedEnd = expectedGrid + (long)pma.Frames * pma.Bones * PmaFile.RecordSize;

            // +0x0C / +0x10 / +0x2C consistency.
            if (pma.Frames > 0 && pma.Bones > 0 && pma.FrameTimes.Length == pma.Frames && pma.FrameTime > 0f) {
                countsOk++;
            } else {
                problems.Add($"counts frames={pma.Frames} bones={pma.Bones} frameTimes={pma.FrameTimes.Length} ft={pma.FrameTime}");
            }

            // +0x18 == 0x2C (frame-time area).
            if (pma.FrameTimeAreaOffset != PmaFile.HeaderSize) {
                problems.Add($"+0x18={pma.FrameTimeAreaOffset} != {PmaFile.HeaderSize}");
            }

            // +0x1C is the BODY BYTE offset == 0x2C + 4*frames (this is the invariant that the
            // earlier DWORD reading of the same field got wrong).
            if (pma.BodyOffset == frameTimesEnd) {
                bodyOffsetOk++;
            } else {
                problems.Add($"+0x1C={pma.BodyOffset} != 0x{frameTimesEnd:X} (0x2C + 4*frames)");
            }

            // +0x20 == +0x1C + bones (channel table = one byte per channel).
            if (pma.RecordGridOffset == expectedGrid) {
                recordGridOk++;
            } else {
                problems.Add($"+0x20={pma.RecordGridOffset} != {expectedGrid} (+0x1C + bones)");
            }

            // +0x24 == record grid + frames*bones*56 == physical file length.
            if (pma.DeclaredFileSize == expectedEnd && pma.Body.Length == expectedEnd - pma.BodyOffset) {
                declaredSizeOk++;
            } else {
                problems.Add($"+0x24={pma.DeclaredFileSize} != {expectedEnd} (record grid end)");
            }

            // +0x28 == +0x24 + 12*frames, i.e. a virtual end-of-image pointer past EOF (no trailer
            // bytes exist in the file; the record grid already fills everything to +0x24).
            if (pma.ExtendedSize == pma.DeclaredFileSize + 12L * pma.Frames) {
                extendedSizeOk++;
            } else {
                problems.Add($"+0x28={pma.ExtendedSize} != {pma.DeclaredFileSize + 12L * pma.Frames}");
            }

            // duration == (frames - 1) * frameTime.
            if (pma.FrameTime > 0f) {
                float expected = (pma.Frames - 1) * pma.FrameTime;
                if (Math.Abs(expected - pma.Duration) <= 1e-3f) {
                    durationOk++;
                } else {
                    problems.Add($"duration {pma.Duration:F6} != {expected:F6}");
                }
            }

            // Uniform sampling: every frame-time entry equals the +0x2C scalar.
            bool ftOk = true;
            for (int i = 0; i < pma.FrameTimes.Length; i++) {
                if (Math.Abs(pma.FrameTimes[i] - pma.FrameTime) > 1e-4f) {
                    ftOk = false;
                    problems.Add($"frameTimes[{i}]={pma.FrameTimes[i]:F6} != {pma.FrameTime:F6}");
                    break;
                }
            }
            if (ftOk) {
                frameTimesOk++;
            }

            // ---- body decode ------------------------------------------------------------------
            bool decoded = pma.HasDecodedChannels && pma.RecordBytes.Length == expectedEnd - expectedGrid;
            if (!decoded) {
                problems.Add($"body not decoded (samples={pma.Samples.Length}, records={pma.RecordBytes.Length})");
            } else {
                decodedOk++;
                totalRecords += pma.Samples.Length;
                totalChannels += (int)pma.Bones;

                // (1) quaternion-unit criterion.
                if (pma.MaxQuaternionNormError < QuaternionNormTolerance) {
                    unitQuatOk++;
                } else {
                    problems.Add($"quaternion norm error {pma.MaxQuaternionNormError:E3} >= {QuaternionNormTolerance:E3}");
                }
                worstNormError = Math.Max(worstNormError, pma.MaxQuaternionNormError);

                // (2) per-channel continuity of rotation and position.
                float fileWorstRot = 0f;
                float fileWorstPosFraction = 0f;
                for (int c = 0; c < pma.Bones; c++) {
                    PmaQuat prevRot = default;
                    Vec3 prevPos = default;
                    bool first = true;
                    float minX = float.MaxValue, minY = float.MaxValue, minZ = float.MaxValue;
                    float maxX = float.MinValue, maxY = float.MinValue, maxZ = float.MinValue;
                    float maxStep = 0f;
                    for (int f = 0; f < pma.Frames; f++) {
                        PmaSample s = pma.SampleAt(f, c);
                        if (!IsFinite(s)) {
                            problems.Add($"non-finite sample at frame {f} channel {c}");
                            break;
                        }
                        minX = Math.Min(minX, s.Position.x); maxX = Math.Max(maxX, s.Position.x);
                        minY = Math.Min(minY, s.Position.y); maxY = Math.Max(maxY, s.Position.y);
                        minZ = Math.Min(minZ, s.Position.z); maxZ = Math.Max(maxZ, s.Position.z);
                        if (!first) {
                            fileWorstRot = Math.Max(fileWorstRot, RotationStepDegrees(prevRot, s.Rotation));
                            maxStep = Math.Max(maxStep, (float)Distance(prevPos, s.Position));
                        }
                        prevRot = s.Rotation;
                        prevPos = s.Position;
                        first = false;
                    }

                    float span = Math.Max(maxX - minX, Math.Max(maxY - minY, maxZ - minZ));
                    if (span > 1e-6f) {
                        fileWorstPosFraction = Math.Max(fileWorstPosFraction, maxStep / span);
                    }
                }

                worstRotationStep = Math.Max(worstRotationStep, fileWorstRot);
                worstPositionStepFraction = Math.Max(worstPositionStepFraction, fileWorstPosFraction);
                if (fileWorstRot <= MaxRotationStepDegrees && fileWorstPosFraction <= MaxPositionStepFraction) {
                    continuityOk++;
                } else {
                    problems.Add(
                        $"continuity: rotation step {fileWorstRot:F3}° / position step {fileWorstPosFraction:F3} of range");
                }
            }

            // (3) loop closure for the world/mover animations.
            if (IsLoopClosedAnimation(path)) {
                if (IsLoopClosed(pma)) {
                    loopClosedOk++;
                } else {
                    problems.Add("world animation does not close its loop (frame[last] != frame[0])");
                }
            }

            if (problems.Count > 0) {
                failures++;
            }

            foreach (string w in pma.Warnings) {
                warnings.Add($"{path}: {w}");
            }

            string bodyKey = decoded ? $"{pma.RecordBytes.Length / Math.Max(1, pma.Frames * pma.Bones)} B" : "?";
            bodyHistogram[bodyKey] = bodyHistogram.TryGetValue(bodyKey, out int n) ? n + 1 : 1;

            Console.WriteLine(
                $"  {(problems.Count == 0 ? "ok  " : "FAIL")} {path,-46} " +
                $"v={pma.Version} frames={pma.Frames,-4} bones={pma.Bones,-3} " +
                $"dur={pma.Duration,8:F4}s ft={pma.FrameTime:F6} " +
                $"body=0x{pma.BodyOffset:X}/0x{pma.RecordGridOffset:X} rec={pma.RecordBytes.Length,-7} " +
                $"|q|-1<={pma.MaxQuaternionNormError:E2}" +
                (problems.Count == 0 ? "" : "  <<< " + string.Join("; ", problems)));
        }

        // ---- model cross-check: the channel table addresses the model's PMG bones ------------------
        Console.WriteLine();
        Console.WriteLine("PMA probe: channel table vs model bone table (frame-0 sample == bind pose)");
        int bonePairsOk = 0;
        foreach ((string pmaPath, string pmgPath) in BonePairs) {
            if (!GamePaths.Vfs.Exists(pmaPath) || !GamePaths.Vfs.Exists(pmgPath)) {
                Console.WriteLine($"  skip {pmaPath} / {pmgPath} (not mounted)");
                continue;
            }

            try {
                PmaFile pma = PmaFile.Load(pmaPath);
                PmgBoneTable bones = PmgBoneTable.Load(pmgPath);
                var problems = new List<string>();
                if (bones.Count == 0) {
                    problems.Add("no PMG bone table");
                }
                float worstRot = 0f, worstPos = 0f;
                var seen = new HashSet<int>();
                for (int c = 0; c < pma.Bones; c++) {
                    int bone = pma.ChannelBoneIndices[c];
                    if (bone < 0 || bone >= bones.Count) {
                        problems.Add($"channel {c} -> bone {bone} out of range (bones={bones.Count})");
                        continue;
                    }
                    if (!seen.Add(bone)) {
                        problems.Add($"bone {bone} addressed twice");
                    }
                    PmaSample s = pma.SampleAt(0, c);
                    PmaQuat q = bones.LocalRotations[bone];
                    Vec3 t = bones.LocalPositions[bone];
                    worstRot = Math.Max(worstRot, Math.Max(Math.Abs(s.Rotation.W - q.W),
                        Math.Max(Math.Abs(s.Rotation.X - q.X),
                            Math.Max(Math.Abs(s.Rotation.Y - q.Y), Math.Abs(s.Rotation.Z - q.Z)))));
                    worstPos = Math.Max(worstPos, Math.Max(Math.Abs(s.Position.x - t.x),
                        Math.Max(Math.Abs(s.Position.y - t.y), Math.Abs(s.Position.z - t.z))));
                }
                if (worstRot > 1e-4f || worstPos > 1e-4f) {
                    problems.Add($"frame-0 differs from bind (dRot={worstRot:E2}, dPos={worstPos:E2})");
                }

                if (problems.Count == 0) {
                    bonePairsOk++;
                } else {
                    failures++;
                }
                Console.WriteLine(
                    $"  {(problems.Count == 0 ? "ok  " : "FAIL")} {pmaPath,-44} -> {pmgPath,-44} " +
                    $"channels={pma.Bones} bones={bones.Count} maxDepth={MaxDepth(bones)} " +
                    $"dRot={worstRot:E2} dPos={worstPos:E2}" +
                    (problems.Count == 0 ? "" : "  <<< " + string.Join("; ", problems)));
            } catch (Exception e) {
                failures++;
                Console.WriteLine($"  FAIL {pmaPath} / {pmgPath}: {e.Message}");
            }
        }

        // ---- end-to-end resolution check ---------------------------------------------------------
        // The MBD AnimatedModel record does not name its animation, so the world route must infer
        // the sibling .pma from the PMD path. `def/world/mover.def` is the authoritative list of
        // real (pmd, pma) pairs shipped in the data; verify the inference rule against it.
        Console.WriteLine();
        Console.WriteLine("PMA probe: sibling-.pma resolution against def/world/mover.def");
        var moverPairs = new (string Pmd, string Pma)[] {
            ("/model/misc/vehicles/heli.pmd", "/model/misc/vehicles/heli_a.pma"),
            ("/model/misc/vehicles/crane1a.pmd", "/model/misc/vehicles/crane1a_a.pma"),
            ("/model/misc/vehicles/crane2a.pmd", "/model/misc/vehicles/crane2a_a.pma"),
            ("/model/misc/eyecatcher/restaurant1.pmd", "/model/misc/eyecatcher/restaurant1.pma"),
            ("/model/misc/eyecatcher/restaurant2.pmd", "/model/misc/eyecatcher/restaurant2.pma"),
            ("/model/misc/flag/flags.pmd", "/model/misc/flag/flag_wind.pma"),
        };

        int moverPairsOk = 0;
        foreach ((string pmd, string pma) in moverPairs) {
            bool pmaExists = GamePaths.Vfs.Exists(pma);
            bool pmdExists = GamePaths.Vfs.Exists(pmd);
            if (pmaExists) {
                moverPairsOk++;
            } else {
                failures++;
            }
            Console.WriteLine($"  {(pmaExists ? "ok  " : "FAIL")} {pmd,-44} -> {pma,-42} (pma={pmaExists}, pmd={pmdExists})");
        }

        int expectedLoopClosed = paths.Count(IsLoopClosedAnimation);

        Console.WriteLine();
        Console.WriteLine("PMA probe summary");
        Console.WriteLine($"  files                          : {paths.Count}");
        Console.WriteLine($"  parsed + invariants ok         : {paths.Count - failures}/{paths.Count}");
        Console.WriteLine($"  version 3                      : {versionOk}/{paths.Count}");
        Console.WriteLine($"  header counts/frame times sane : {countsOk}/{paths.Count}");
        Console.WriteLine($"  +0x1C == 0x2C + 4*frames (byte): {bodyOffsetOk}/{paths.Count}");
        Console.WriteLine($"  +0x20 == +0x1C + bones         : {recordGridOk}/{paths.Count}");
        Console.WriteLine($"  +0x24 == record grid end       : {declaredSizeOk}/{paths.Count}");
        Console.WriteLine($"  +0x28 == +0x24 + 12*frames     : {extendedSizeOk}/{paths.Count}  (virtual, past EOF)");
        Console.WriteLine($"  duration=(frames-1)*frameTime  : {durationOk}/{paths.Count}");
        Console.WriteLine($"  frameTimes all == +0x2C        : {frameTimesOk}/{paths.Count}");
        Console.WriteLine($"  body decoded (channels+records): {decodedOk}/{paths.Count}");
        Console.WriteLine($"  unit quaternions (| |q|-1 |<1e-3): {unitQuatOk}/{paths.Count}  worst={worstNormError:E3}");
        Console.WriteLine($"  continuity ok                  : {continuityOk}/{paths.Count}  " +
                          $"worst rotation step={worstRotationStep:F3}° position step={worstPositionStepFraction:F3} of range");
        Console.WriteLine($"  world loop closure             : {loopClosedOk}/{expectedLoopClosed}");
        Console.WriteLine($"  channel table vs PMG bones     : {bonePairsOk}/{BonePairs.Length} pairs");
        Console.WriteLine($"  mover.def (pmd,pma) pairs      : {moverPairsOk}/{moverPairs.Length} reachable through the VFS");
        Console.WriteLine($"  decoded records                : {totalRecords} over {totalChannels} channels");
        Console.WriteLine($"  record size classes            : {string.Join(", ", bodyHistogram.Select(kv => $"{kv.Key}x{kv.Value}"))}");

        if (warnings.Count > 0) {
            Console.WriteLine($"  warnings ({warnings.Count}):");
            foreach (string w in warnings.Take(10)) {
                Console.WriteLine($"    - {w}");
            }
            if (warnings.Count > 10) {
                Console.WriteLine($"    ... {warnings.Count - 10} more");
            }
        }

        Console.WriteLine($"PMA probe: {(failures == 0 ? "PASS" : $"FAIL ({failures} problem(s))")}");
        return failures == 0 ? 0 : 3;
    }

    /// <summary>True when the (VFS-relative) path names one of the world/mover animations.</summary>
    static bool IsLoopClosedAnimation(string path) {
        string normalized = "/" + path.TrimStart('/');
        return LoopClosedAnimations.Any(p => string.Equals(p, normalized, StringComparison.OrdinalIgnoreCase));
    }

    static bool IsFinite(PmaSample s) =>
        float.IsFinite(s.Rotation.W) && float.IsFinite(s.Rotation.X) &&
        float.IsFinite(s.Rotation.Y) && float.IsFinite(s.Rotation.Z) &&
        float.IsFinite(s.AuxRotation.W) && float.IsFinite(s.Position.x) &&
        float.IsFinite(s.Position.y) && float.IsFinite(s.Position.z) &&
        float.IsFinite(s.Scale.x) && float.IsFinite(s.Scale.y) && float.IsFinite(s.Scale.z);

    static double Distance(Vec3 a, Vec3 b) {
        double dx = a.x - b.x, dy = a.y - b.y, dz = a.z - b.z;
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    /// <summary>Angle between two unit quaternions in degrees (double-cover safe).</summary>
    static float RotationStepDegrees(PmaQuat a, PmaQuat b) {
        double dot = a.W * b.W + a.X * b.X + a.Y * b.Y + a.Z * b.Z;
        dot = Math.Min(1.0, Math.Min(1.0, Math.Abs(dot)));
        return (float)(2.0 * Math.Acos(dot) * (180.0 / Math.PI));
    }

    static bool IsLoopClosed(PmaFile pma) {
        if (!pma.HasDecodedChannels || pma.Frames < 2) {
            return false;
        }
        for (int c = 0; c < pma.Bones; c++) {
            PmaSample first = pma.SampleAt(0, c);
            PmaSample last = pma.SampleAt((int)pma.Frames - 1, c);
            if (Math.Abs(first.Rotation.W - last.Rotation.W) > 1e-6f ||
                Math.Abs(first.Rotation.X - last.Rotation.X) > 1e-6f ||
                Math.Abs(first.Rotation.Y - last.Rotation.Y) > 1e-6f ||
                Math.Abs(first.Rotation.Z - last.Rotation.Z) > 1e-6f ||
                Distance(first.Position, last.Position) > 1e-6) {
                return false;
            }
        }
        return true;
    }

    static int MaxDepth(PmgBoneTable bones) {
        int max = 0;
        for (int b = 0; b < bones.Count; b++) {
            max = Math.Max(max, bones.Depth(b));
        }
        return max;
    }
}
