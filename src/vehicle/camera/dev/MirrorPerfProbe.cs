using System;
using System.Threading.Tasks;
using BusDriver.Core.Vehicle.Input;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Dev-only A/B frame-time probe for <see cref="VehicleMirrorRig"/> (M2-23 acceptance: the mirror PIP
/// must cost less than ~1 ms/frame at 1080p, otherwise it degrades to half resolution, then
/// alternating per-side updates, then off).
///
/// <para>Enable with <c>BUSDRIVER_MIRROR_PERF=1</c> in <c>MapDriveTest</c>. The probe disables vsync
/// and the project's <c>application/run/max_fps=60</c> cap, warms up, then measures one mirrors-off
/// baseline and one block per <see cref="VehicleMirrorRig.MirrorQuality"/> (Full / HalfRes /
/// Alternate) while the bus stands at the spawn point and while it is driving. Each block prints
/// mean / p50 / p95 frame time and the average draw calls; the final lines print the on-minus-off
/// delta per quality.</para>
/// </summary>
public partial class MirrorPerfProbe : Node {
    public VehicleMirrorRig? Rig;
    public VehicleController? Vehicle;

    const int WarmupFrames = 120;
    const int SettleFrames = 30;
    const int BlockFrames = 180;

    static readonly VehicleMirrorRig.MirrorQuality[] Qualities = {
        VehicleMirrorRig.MirrorQuality.Full,
        VehicleMirrorRig.MirrorQuality.HalfRes,
        VehicleMirrorRig.MirrorQuality.Alternate,
    };

    readonly ScriptedInputSource _drive = new() { AnalogSteering = true };
    bool _finished;
    bool _failed;

    public override void _Ready() {
        if (System.Environment.GetEnvironmentVariable("BUSDRIVER_MIRROR_PERF") != "1") {
            QueueFree();
            return;
        }

        ProcessMode = ProcessModeEnum.Always;
        _ = RunAsync();
    }

    async Task RunAsync() {
        try {
            if (Rig == null || Vehicle == null) {
                GD.PrintErr("[MIRROR-PERF] missing rig/vehicle; probe skipped");
                _failed = true;
                Finish();
                return;
            }

            DisplayServer.WindowSetVsyncMode(DisplayServer.VSyncMode.Disabled);
            // project.godot sets application/run/max_fps=60; without lifting it every block measures
            // exactly 16.67 ms and the A/B delta is meaningless.
            Engine.MaxFps = 0;
            GD.Print($"[MIRROR-PERF] window={GetViewport().GetVisibleRect().Size} vsync=off maxFps=0 " +
                     $"pane={Rig.LeftPane.Size} quality={Rig.Quality} legacyEnv={Rig.LegacyEnvironment}");

            await Frames(WarmupFrames);
            await MeasurePhaseAsync("still", drive: false);

            await StartDrivingAsync();
            await MeasurePhaseAsync("moving", drive: true);

            Rig.Quality = VehicleMirrorRig.MirrorQuality.Alternate;
            Rig.SetVisibleWanted(false);
            Engine.MaxFps = 60;
        } catch (Exception e) {
            GD.PrintErr($"[MIRROR-PERF] failed: {e}");
            _failed = true;
        }

        Finish();
    }

    async Task StartDrivingAsync() {
        VehicleController vehicle = Vehicle!;
        vehicle.InputSource = _drive;
        vehicle.ReadPlayerInput = true;
        _drive.QueueShift(1);
        _drive.Brake = 0f;
        _drive.Handbrake = 0f;
        _drive.Steer = 0f;

        for (int i = 0; i < 600; i++) {
            _drive.Throttle = vehicle.SpeedKmh > 24f ? 0.05f : 0.35f;
            await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
            if (vehicle.SpeedKmh > 18f) {
                break;
            }
        }

        GD.Print($"[MIRROR-PERF] driving at {vehicle.SpeedKmh:F1} km/h");
    }

    async Task MeasurePhaseAsync(string phase, bool drive) {
        Rig!.SetVisibleWanted(false);
        await Frames(SettleFrames);
        Block off = await BlockAsync(phase, "off", drive);
        Report(phase, "off", off, 0, 0);

        foreach (VehicleMirrorRig.MirrorQuality quality in Qualities) {
            Rig.Quality = quality;
            Rig.SetVisibleWanted(true);
            await Frames(SettleFrames);
            Block on = await BlockAsync(phase, quality.ToString(), drive);
            Report(phase, quality.ToString(), on, off.Mean, off.P95);
            GD.Print($"[MIRROR-PERF] {phase} quality={quality} Δmean={on.Mean - off.Mean:F2} ms " +
                     $"Δp95={on.P95 - off.P95:F2} Δdraws={on.DrawCalls - off.DrawCalls:F0} " +
                     $"viewport={Rig.LeftViewport.Size}");
        }

        Rig.SetVisibleWanted(false);
        await Frames(SettleFrames);
    }

    async Task<Block> BlockAsync(string phase, string label, bool drive) {
        var frames = new double[BlockFrames];
        double drawCalls = 0;
        long previous = (long)Time.GetTicksUsec();
        for (int i = 0; i < BlockFrames; i++) {
            if (drive) {
                _drive.Throttle = Vehicle!.SpeedKmh > 24f ? 0.05f : 0.25f;
            }
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            long now = (long)Time.GetTicksUsec();
            frames[i] = (now - previous) / 1000.0;
            previous = now;
            drawCalls += Performance.GetMonitor(Performance.Monitor.RenderTotalDrawCallsInFrame);
        }

        Array.Sort(frames);
        double mean = 0;
        foreach (double value in frames) {
            mean += value;
        }
        mean /= frames.Length;

        Block block = new() {
            Mean = mean,
            P50 = frames[frames.Length / 2],
            P95 = frames[(int)(frames.Length * 0.95)],
            DrawCalls = drawCalls / frames.Length,
        };
        GD.Print($"[MIRROR-PERF] {phase} mirrors={label} mean={block.Mean:F2}ms p50={block.P50:F2} " +
                 $"p95={block.P95:F2} fps={(block.Mean > 0 ? 1000.0 / block.Mean : 0):F1} " +
                 $"draws={block.DrawCalls:F0}");
        return block;
    }

    static void Report(string phase, string label, Block block, double offMean, double offP95) {
        string delta = offMean > 0
            ? $" | Δmean={block.Mean - offMean:F2} Δp95={block.P95 - offP95:F2}"
            : "";
        GD.Print($"[MIRROR-PERF] {phase} RESULT mirrors={label} mean={block.Mean:F2} " +
                 $"p95={block.P95:F2} draws={block.DrawCalls:F0}{delta}");
    }

    void Finish() {
        if (_finished) {
            return;
        }
        _finished = true;
        if (System.Environment.GetEnvironmentVariable("BUSDRIVER_MIRROR_PERF_QUIT") != "0") {
            GetTree().Quit(_failed ? 1 : 0);
        }
    }

    async Task Frames(int count) {
        for (int i = 0; i < count; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
    }

    sealed class Block {
        public double Mean;
        public double P50;
        public double P95;
        public double DrawCalls;
    }
}
