using System;
using System.Collections.Generic;
using System.Linq;
using BusDriver.Core;
using BusDriver.Core.fs;

namespace BusDriver.Smoke;

/// <summary>
/// Probe for the <b>Mover</b> route — the world object that actually consumes <c>.pma</c>
/// animations (the shipped <c>bus1.mbd</c> contains zero <c>0x0F</c> AnimatedModel origins).
///
/// <para>Asserted:</para>
/// <list type="number">
/// <item><c>def/world/mover.def</c> parses with the declared <c>mover_count</c> and the number of used
/// / animated slots the shipped file contains;</item>
/// <item>every used slot's PMD, animation and sound exist through the VFS (nothing is silently
/// unresolvable);</item>
/// <item>every animated slot's <c>.pmg</c> ships a bone table and its <c>.pma</c> channels address
/// existing bones — i.e. the mover can actually be assembled and animated;</item>
/// <item>every <c>moverNum</c> referenced by the shipped MBD's Mover origins resolves to a table slot
/// that names a model (the MBD index space and the def index space agree).</item>
/// </list>
/// </summary>
internal static class MoverDefProbe {
    public static int Run() {
        GamePaths.MountGameData();
        if (!GamePaths.ValidateBase(out string mountMessage)) {
            Console.WriteLine($"Mover probe: game data not available ({mountMessage})");
            return 1;
        }

        Console.WriteLine($"Mover probe: {mountMessage}");

        MoverDefLoader table;
        try {
            table = MoverDefLoader.Load();
        } catch (Exception e) {
            Console.WriteLine($"Mover probe: FAIL mover.def unreadable: {e.Message}");
            return 2;
        }

        int failures = 0;
        Console.WriteLine(
            $"Mover probe: mover.def slots={table.Movers.Length} declared={table.DeclaredCount} " +
            $"used={table.UsedCount} animated={table.AnimatedCount} warnings={table.Warnings.Count}");
        foreach (string warning in table.Warnings) {
            Console.WriteLine($"  warn {warning}");
        }

        if (table.DeclaredCount != table.Movers.Length) {
            failures++;
            Console.WriteLine($"  FAIL mover_count {table.DeclaredCount} != addressable slots {table.Movers.Length}");
        }
        if (table.UsedCount == 0) {
            failures++;
            Console.WriteLine("  FAIL no used mover slots");
        }
        if (table.AnimatedCount == 0) {
            failures++;
            Console.WriteLine("  FAIL no animated mover slots");
        }

        int pmdOk = 0, pmaOk = 0, soundOk = 0, bonesOk = 0, channelsOk = 0;
        foreach (MoverDefLoader.MoverDef mover in table.Movers) {
            if (!mover.IsUsed) {
                continue;
            }

            var problems = new List<string>();
            bool pmdExists = GamePaths.Vfs.Exists(mover.PmdPath);
            if (pmdExists) {
                pmdOk++;
            } else {
                problems.Add($"pmd missing: {mover.PmdPath}");
            }

            string pmgPath = mover.PmdPath.EndsWith(".pmd", StringComparison.OrdinalIgnoreCase)
                ? mover.PmdPath[..^4] + ".pmg"
                : mover.PmdPath + ".pmg";
            int boneCount = 0;
            if (pmdExists && GamePaths.Vfs.Exists(pmgPath)) {
                try {
                    boneCount = PmgBoneTable.Load(pmgPath).Count;
                } catch (Exception e) {
                    problems.Add($"bone table: {e.Message}");
                }
            }
            if (mover.HasAnimation) {
                if (GamePaths.Vfs.Exists(mover.PmaPath)) {
                    pmaOk++;
                } else {
                    problems.Add($"pma missing: {mover.PmaPath}");
                }

                if (boneCount > 0) {
                    bonesOk++;
                } else {
                    problems.Add("animated mover without a PMG bone table");
                }

                if (GamePaths.Vfs.Exists(mover.PmaPath) && boneCount > 0) {
                    try {
                        PmaFile pma = PmaFile.Load(mover.PmaPath);
                        bool channelsInRange = pma.HasDecodedChannels;
                        for (int c = 0; c < pma.Bones && channelsInRange; c++) {
                            int bone = pma.ChannelBoneIndices[c];
                            if (bone < 0 || bone >= boneCount) {
                                channelsInRange = false;
                                problems.Add($"channel {c} -> bone {bone} outside 0..{boneCount - 1}");
                            }
                        }
                        if (channelsInRange) {
                            channelsOk++;
                        }
                    } catch (Exception e) {
                        problems.Add($"pma parse: {e.Message}");
                    }
                }
            }

            if (mover.SoundPath.Length > 0 && !mover.SoundPath.Equals("-", StringComparison.Ordinal)) {
                if (GamePaths.Vfs.Exists(mover.SoundPath)) {
                    soundOk++;
                } else {
                    problems.Add($"sound missing: {mover.SoundPath}");
                }
            }

            if (problems.Count > 0) {
                failures++;
            }

            Console.WriteLine(
                $"  {(problems.Count == 0 ? "ok  " : "FAIL")} mover{mover.Index,-3} {mover.PmdPath,-46} " +
                $"pma={(mover.PmaPath.Length == 0 ? "-" : mover.PmaPath),-40} bones={boneCount,-3} " +
                (problems.Count == 0 ? "" : "<<< " + string.Join("; ", problems)));
        }

        // The shipped map: every MoverOrigin moverNum must resolve to a used slot, and the record must
        // drive a real motion (engine-free MoverPath — the same code the Godot handler uses).
        int mbdMovers = 0, mbdResolved = 0, motionOk = 0;
        try {
            var mbd = new MbdFile("/map/bus1.mbd");
            foreach (Origin origin in mbd.origins) {
                if (origin is not MbdFile.Mover mover) {
                    continue;
                }
                mbdMovers++;
                MoverDefLoader.MoverDef? def = table.Get(mover.moverNum);
                if (def != null && def.IsUsed) {
                    mbdResolved++;
                    string flags = DescribeFlags(mover.flag);
                    var points = new List<Vec3>();
                    for (uint i = 0; i < mover.nodeCount; i++) {
                        uint nodeIndex = mover.nodeIndexs[i];
                        if (nodeIndex < mbd.nodes.Length) {
                            points.Add(mbd.nodes[nodeIndex].position);
                        }
                    }

                    var path = MoverPath.FromMoverRecord(
                        mover.moverNum, points.ToArray(), mover.tangents, mover.speed, mover.delay,
                        (mover.flag & (uint)MbdFile.Mover.Flag.UseCurve) != 0,
                        (mover.flag & (uint)MbdFile.Mover.Flag.BounceAtEnd) != 0);

                    var problems = new List<string>();
                    Vec3 start = path.Position;
                    if (!IsFinite(start) || !IsFinite(path.Sample(path.PathLength))) {
                        problems.Add("non-finite path sample");
                    }
                    if (points.Count >= 2 && path.PathLength <= 0f) {
                        problems.Add("zero path length");
                    }

                    // Placement: every mover starts at the FIRST stored node (a parked one stands there too).
                    if (points.Count >= 2) {
                        Vec3 expected = points[0];
                        if (Delta(start, expected) > 1e-4f) {
                            problems.Add($"start ({start.x:F1},{start.y:F1},{start.z:F1}) is not the first stored node");
                        }
                    }

                    // Regression guard: scaling the whole chord vector by the stored tangent length instead of
                    // scaling a unit direction made a plane route measure 1 312 740 units instead of ~2 700.
                    if (points.Count >= 2) {
                        float polyline = 0f;
                        for (int i = 1; i < points.Count; i++) {
                            polyline += Delta(points[i - 1], points[i]);
                        }

                        if (polyline > 0f && path.PathLength > 4f * polyline) {
                            problems.Add($"path length {path.PathLength:F1} exceeds 4x the polyline {polyline:F1}");
                        }
                    }

                    // One second of motion must move a moving mover, and must NOT move a speed = 0 one.
                    float moved = 0f;
                    if (path.PathLength > 0f) {
                        for (int step = 0; step < 60; step++) {
                            Vec3 before = path.Position;
                            path.Advance(1f / 60f);
                            moved += Delta(before, path.Position);
                        }

                        if (path.IsParked && moved > 0f) {
                            problems.Add($"speed = 0 mover drifted {moved:F3} units in one second");
                        }

                        if (!path.IsParked && moved <= 0f) {
                            problems.Add("mover does not move in one second");
                        }
                    }

                    if (problems.Count == 0) {
                        motionOk++;
                    } else {
                        failures++;
                    }

                    Console.WriteLine(
                        $"  {(problems.Count == 0 ? "ok  " : "FAIL")} MBD mover {mover.moverNum,-3} " +
                        $"nodes={mover.nodeCount} pathLen={path.PathLength,8:F2} speed={mover.speed,7:F2} " +
                        $"delay={mover.delay:F2} tangents={mover.tangentCount} flags={flags,-44} " +
                        $"moved1s={moved,7:F2} -> {def.PmdPath}" +
                        (problems.Count == 0 ? "" : "  <<< " + string.Join("; ", problems)));
                } else {
                    failures++;
                    Console.WriteLine(
                        $"  FAIL MBD mover {mover.moverNum} does not resolve to a used mover.def slot");
                }
            }
        } catch (Exception e) {
            failures++;
            Console.WriteLine($"  FAIL MBD read: {e.Message}");
        }

        Console.WriteLine();
        Console.WriteLine("Mover probe summary");
        Console.WriteLine($"  mover.def slots (declared/addressable) : {table.DeclaredCount}/{table.Movers.Length}");
        Console.WriteLine($"  used / animated slots                  : {table.UsedCount}/{table.AnimatedCount}");
        Console.WriteLine($"  used slots with a PMD on disk          : {pmdOk}/{table.UsedCount}");
        Console.WriteLine($"  animations present (pma)               : {pmaOk}/{table.AnimatedCount}");
        Console.WriteLine($"  animated slots with a PMG bone table   : {bonesOk}/{table.AnimatedCount}");
        Console.WriteLine($"  animated slots with in-range channels  : {channelsOk}/{table.AnimatedCount}");
        Console.WriteLine($"  sounds present                         : {soundOk}");
        Console.WriteLine($"  MBD Mover origins resolving to a slot  : {mbdResolved}/{mbdMovers}");
        Console.WriteLine($"  MBD movers with working motion        : {motionOk}/{mbdMovers}");
        Console.WriteLine($"MoverDefProbe: {(failures == 0 ? "PASS" : $"FAIL ({failures} problem(s))")}");
        return failures == 0 ? 0 : 3;
    }

    static bool IsFinite(Vec3 v) => float.IsFinite(v.x) && float.IsFinite(v.y) && float.IsFinite(v.z);

    static float Delta(Vec3 a, Vec3 b) {
        float dx = a.x - b.x, dy = a.y - b.y, dz = a.z - b.z;
        return MathF.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    /// <summary>Names the <see cref="MbdFile.Mover.Flag"/> bits of a mover record.</summary>
    public static string DescribeFlags(uint flag) {
        if (flag == 0) {
            return "none";
        }

        var names = new List<string>();
        if ((flag & (uint)MbdFile.Mover.Flag.UseCurve) != 0) {
            names.Add("UseCurve");
        }
        if ((flag & (uint)MbdFile.Mover.Flag.ActiveDay) != 0) {
            names.Add("ActiveDay");
        }
        if ((flag & (uint)MbdFile.Mover.Flag.ActiveNight) != 0) {
            names.Add("ActiveNight");
        }
        if ((flag & (uint)MbdFile.Mover.Flag.BounceAtEnd) != 0) {
            names.Add("BounceAtEnd");
        }
        if ((flag & (uint)MbdFile.Mover.Flag.FollowDir) != 0) {
            names.Add("FollowDir");
        }
        return string.Join("|", names);
    }
}
