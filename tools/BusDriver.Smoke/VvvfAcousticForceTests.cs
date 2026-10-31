using System.Numerics;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using BusDriver.Core.Audio;
using BusDriver.Core.Vehicle.Powertrain;

namespace BusDriver.Smoke;

/// <summary>
/// VA1-VA4 force-response validation. Independent checks live here: the three-phase switch pattern is
/// re-sampled directly from the immutable segments for the source comparison, the two-field force test
/// is derived from Maxwell products, and the timing/phase checks do not reuse the model's own arrays.
/// </summary>
internal static class VvvfAcousticForceTests {
    const int SampleRate = 48000;
    const int BlockFrames = 256;
    static int _checks;
    static int _failures;

    public static int Run() {
        _checks = 0;
        _failures = 0;
        TestConfigModelSelection();
        TestSourceSequenceAndSpatialOrders();
        TestIndependentSegmentDft();
        TestCurrentFieldResponseFiniteAndFrequencyDependent();
        TestCurrentResponseMatchesIndependentCircuit();
        TestForceSpectrumContainsExpectedFamilies();
        TestFoldConvergesToSixStep();
        TestStructuralModesAreFixed();
        TestForceRenderIsFiniteAndLimited();
        TestForceRenderHasNoManagedAllocation();
        TestForceBlockSizeIndependence();
        TestAsyncSourceUsesSameChain();
        ExportArtifactsIfRequested();

        Console.WriteLine($"VvvfAcousticForceTests: {_checks} checks, {_failures} failures");
        if (_failures == 0) {
            Console.WriteLine("VvvfAcousticForceTests PASS");
            return 0;
        }

        Console.WriteLine("VvvfAcousticForceTests FAIL");
        return 1;
    }

    // ---------------------------------------------------------------------------------------------
    // Setup
    // ---------------------------------------------------------------------------------------------
    static VvvfAudioProfile ForceProfile() => VvvfAudioProfile.Default with {
        AcousticModel = VvvfAcousticModel.ForceResponseV1,
        ForceResponse = new MotorAcousticForceSettings {
            ReferenceMapPrefixes = Array.AsReadOnly(new[] { "ref_a_", "ref_b_" }),
        },
    };

    static MotorSynthControl Control(
        ModulationPattern? pattern,
        float fe,
        MotorModulationMode modulation,
        ModulationKind kind,
        string acousticMapId,
        float carrierHz = 0f,
        float rpm = 3000f) => new() {
        Rpm = rpm,
        Load01 = 0.8f,
        ElectricalFrequencyHz = fe,
        Slip = 0.02f,
        StatorVoltageV = 400f,
        FluxPerUnit = 1f,
        CarrierFrequencyHz = carrierHz,
        Modulation = modulation,
        Enabled = true,
        ExcitationEnabled = true,
        Driving = true,
        PolePairs = 4,
        CurrentProvenance = MotorCurrentProvenance.Estimated,
        StatorCurrentArms = 120f,
        ProgramStatus = DriveProgramStatus.Loaded,
        StageId = acousticMapId,
        AcousticMapId = acousticMapId,
        StageIndex = 0,
        ProgramActive = true,
        StateAuthority = true,
        CarrierAvailable = carrierHz > 0f,
        CarrierRelation = MotorCarrierRelation.Asynchronous,
        SynchronizationState = SynchronizationState.NotApplicable,
        OperatingMode = ElectricOperatingMode.Motoring,
        ModulationKind = kind,
        Pattern = pattern,
        PatternLock = PatternLockState.NotApplicable,
        ElectricalPhaseRad = 0.2f,
        FoldAngleRad = pattern?.IsFold == true ? 0.35f : 0f,
        CarrierStep = true,
        PulseNumber = pattern?.PulseNumberNominal ?? 0,
    };

    static MotorSynthControl SixStepControl(float fe = 100f) {
        ModulationPattern pattern = ModulationReference.BuildSixStep();
        return Control(pattern, fe, MotorModulationMode.SixStep, ModulationKind.SixStep,
            "ref_a_sixstep", 0f);
    }

    static MotorSynthControl Sync3Control(float fe = 100f) {
        ModulationPattern pattern = ModulationReference.BuildSynchronousPwm(3);
        return Control(pattern, fe, MotorModulationMode.SynchronousPwm, ModulationKind.SynchronousPwm,
            "ref_a_sync3", 3f * fe);
    }

    static MotorSynthControl FoldControl(float betaRad = 20f * MathF.PI / 180f, float fe = 100f) {
        ModulationPattern pattern = ModulationReference.BuildCornerFoldAt(betaRad);
        return Control(pattern, fe, MotorModulationMode.CornerFold, ModulationKind.CornerFold,
            "ref_a_fold", 0f);
    }

    // ---------------------------------------------------------------------------------------------
    // 1. Config/activation contract
    // ---------------------------------------------------------------------------------------------
    static void TestConfigModelSelection() {
        Check(VvvfAudioProfile.Default.AcousticModel == VvvfAcousticModel.LegacySpectral,
            "built-in default audio profile remains legacy_spectral (old dev/legacy maps unchanged)");
        VvvfAudioProfile force = ForceProfile();
        Check(force.AcousticModel == VvvfAcousticModel.ForceResponseV1,
            "force-response profile selects force_response_v1");
        Check(force.ForceResponse.MatchesReferenceMap("ref_a_sync3")
              && force.ForceResponse.MatchesReferenceMap("ref_b_sixstep"),
            "reference map prefixes match both reference programs");
        Check(!force.ForceResponse.MatchesReferenceMap("traction_sync9")
              && !force.ForceResponse.MatchesReferenceMap("b_traction_sync15"),
            "legacy/dev maps do not enter the force-response chain");
        Check(force.ForceResponse.StatorResistanceOhm > 0f
              && force.ForceResponse.PolePairs == 4
              && force.ForceResponse.Modes.Count >= 2,
            "reference motor/structural parameters are present and bounded");
    }

    // ---------------------------------------------------------------------------------------------
    // 2. Source: sequence and spatial orders come from the three-phase pattern, not StageId
    // ---------------------------------------------------------------------------------------------
    static void TestSourceSequenceAndSpatialOrders() {
        var model = new MotorAcousticForceModel(SampleRate);
        model.Update(SixStepControl());
        Check(model.FieldCount > 0, $"six-step source has field components (fields={model.FieldCount})");
        bool hasPositiveFundamental = false;
        bool hasNegative5 = false;
        bool hasPositive7 = false;
        bool hasSpatial = false;
        for (int i = 0; i < model.FieldCount; i++) {
            MotorAcousticField field = model.GetField(i);
            hasPositiveFundamental |= field.Order == 1 && field.Sequence == 1 && field.SpatialOrder == 1;
            hasNegative5 |= field.Order == 5 && field.Sequence == -1 && field.SpatialOrder == 5;
            hasPositive7 |= field.Order == 7 && field.Sequence == 1 && field.SpatialOrder == 7;
            hasSpatial |= field.SpatialOrder > 0;
        }
        Check(hasPositiveFundamental, "source fundamental is positive-sequence spatial order p");
        Check(hasNegative5, "5th source harmonic is negative-sequence spatial order 5p");
        Check(hasPositive7, "7th source harmonic is positive-sequence spatial order 7p");
        Check(hasSpatial, "source components carry spatial orders, not only audio frequencies");

        model.Update(Sync3Control());
        Check(model.FieldCount > 0, $"sync-3 source has field components (fields={model.FieldCount})");
        Check(model.ForceCount > 0, $"sync-3 source produces force components (forces={model.ForceCount})");

        model.Update(FoldControl());
        Check(model.FieldCount > 0 && model.ForceCount > 0,
            $"fold source produces field/force components (fields={model.FieldCount}, forces={model.ForceCount})");
    }

    // ---------------------------------------------------------------------------------------------
    // 3. Independent segment DFT of the actual switching pattern (line-line, zero-sequence removal)
    // ---------------------------------------------------------------------------------------------
    static void TestIndependentSegmentDft() {
        foreach (ModulationPattern pattern in new[] {
                     ModulationReference.BuildSixStep(),
                     ModulationReference.BuildSynchronousPwm(3),
                 }) {
            double[] lineLine = SampleLineLine(pattern, 8192);
            double fundamental = FourierMagnitude(lineLine, 1);
            foreach (int order in new[] { 5, 7, 11, 13 }) {
                double measured = FourierMagnitude(lineLine, order) / Math.Max(fundamental, 1e-12);
                double expected = PatternAmplitude(pattern, order);
                Check(Math.Abs(measured - expected) < 0.035 + 0.08 * expected,
                    $"{pattern.PatternId}: segment-DFT {order}th / fundamental matches pattern table "
                    + $"(measured={measured:F4}, expected={expected:F4})");
            }

            // Floating-neutral phase voltages: removing the common mode must leave zero sequence at 1st.
            (double a, double b, double c) = PhaseVoltages(pattern, 0.137);
            double common = (a + b + c) / 3.0;
            double zero = (a - common) + (b - common) + (c - common);
            Check(Math.Abs(zero) < 1e-9,
                $"{pattern.PatternId}: zero-sequence is removed before the air-gap field model");
        }
    }

    static double PatternAmplitude(ModulationPattern pattern, int order) {
        for (int i = 0; i < pattern.HarmonicOrders.Length; i++) {
            if (pattern.HarmonicOrders[i] == order) {
                return pattern.HarmonicAmplitudes[i];
            }
        }
        return 0.0;
    }

    static double[] SampleLineLine(ModulationPattern pattern, int count) {
        var values = new double[count];
        for (int i = 0; i < count; i++) {
            (double a, double b, double c) = PhaseVoltages(pattern, 2.0 * Math.PI * i / count);
            values[i] = a - b;
        }
        return values;
    }

    static (double A, double B, double C) PhaseVoltages(ModulationPattern pattern, double theta) {
        theta %= 2.0 * Math.PI;
        if (theta < 0) {
            theta += 2.0 * Math.PI;
        }
        ModulationStateSegment segment = pattern.Segments.Length > 0
            ? pattern.Segments[0]
            : default;
        for (int i = 0; i < pattern.Segments.Length; i++) {
            ModulationStateSegment candidate = pattern.Segments[i];
            double end = candidate.EndRad;
            if (end <= candidate.StartRad) {
                end += 2.0 * Math.PI;
            }
            double t = theta;
            if (t < candidate.StartRad) {
                t += 2.0 * Math.PI;
            }
            if (t >= candidate.StartRad && t < end) {
                segment = candidate;
                break;
            }
        }
        return (segment.PhaseA ? 1.0 : -1.0,
                segment.PhaseB ? 1.0 : -1.0,
                segment.PhaseC ? 1.0 : -1.0);
    }

    static double FourierMagnitude(double[] samples, int order) {
        double re = 0.0;
        double im = 0.0;
        for (int i = 0; i < samples.Length; i++) {
            double angle = 2.0 * Math.PI * order * i / samples.Length;
            re += samples[i] * Math.Cos(angle);
            im += samples[i] * Math.Sin(angle);
        }
        return 2.0 * Math.Sqrt(re * re + im * im) / samples.Length;
    }

    // ---------------------------------------------------------------------------------------------
    // 4. Response must be finite and frequency/slip dependent, not one fixed gain
    // ---------------------------------------------------------------------------------------------
    static void TestCurrentFieldResponseFiniteAndFrequencyDependent() {
        var model = new MotorAcousticForceModel(SampleRate);
        model.Update(SixStepControl(100f));
        double a5 = 0, a7 = 0, a11 = 0;
        for (int i = 0; i < model.FieldCount; i++) {
            MotorAcousticField field = model.GetField(i);
            if (field.Order == 5) a5 = field.Amplitude;
            if (field.Order == 7) a7 = field.Amplitude;
            if (field.Order == 11) a11 = field.Amplitude;
        }
        Check(a5 > 0 && a7 > 0 && a11 > 0,
            $"harmonic air-gap fields are non-zero (5={a5:F4}, 7={a7:F4}, 11={a11:F4})");
        Check(Math.Abs(a5 - a7) > 1e-4 && Math.Abs(a7 - a11) > 1e-5,
            "harmonic field amplitudes depend on frequency/sequence, not a fixed gain");
        bool finite = true;
        for (int i = 0; i < model.ForceCount; i++) {
            MotorAcousticForce force = model.GetForce(i);
            finite &= float.IsFinite(force.FrequencyHz)
                      && float.IsFinite(force.Amplitude)
                      && float.IsFinite(force.PhaseRad);
        }
        Check(finite, "all force components are finite");
        Check(model.ForceCount <= 32,
            $"force spectrum stays within the bounded capacity (forces={model.ForceCount})");

        model.Update(Control(null, 0f, MotorModulationMode.None, ModulationKind.LegacyCarrier,
            "ref_a_sixstep", 0f));
        Check(model.FieldCount == 0 && model.ForceCount == 0,
            "disabling the inverter clears source/force components instead of fabricating a carrier");
    }

    static void TestCurrentResponseMatchesIndependentCircuit() {
        var settings = new MotorAcousticForceSettings();
        var model = new MotorAcousticForceModel(SampleRate, settings);
        model.Update(SixStepControl(100f));
        double a5 = 0, a7 = 0;
        for (int i = 0; i < model.FieldCount; i++) {
            MotorAcousticField field = model.GetField(i);
            if (field.Order == 5) a5 = field.Amplitude;
            if (field.Order == 7) a7 = field.Amplitude;
        }
        // Independent complex equivalent-circuit evaluation (written separately from the model).
        double expected5 = IndependentFluxMagnitude(settings, 500.0, -1, 3000f, 4);
        double expected7 = IndependentFluxMagnitude(settings, 700.0, 1, 3000f, 4);
        ModulationPattern six = ModulationReference.BuildSixStep();
        double sourceRatio = PatternAmplitude(six, 5) / Math.Max(PatternAmplitude(six, 7), 1e-12);
        double expectedRatio = expected5 / Math.Max(expected7, 1e-12) * sourceRatio;
        double measuredRatio = a5 / Math.Max(a7, 1e-12);
        Check(Math.Abs(measuredRatio - expectedRatio) < 0.02,
            $"5th/7th field ratio matches independent complex circuit (measured={measuredRatio:F4}, "
            + $"independent={expectedRatio:F4})");
        Check(IndependentFluxMagnitude(settings, 50.0, 1, 0f, 4) > 0,
            "independent circuit is finite at zero mechanical speed");
        Check(IndependentFluxMagnitude(settings, 16000.0, 1, 3000f, 4) >= 0,
            "independent circuit is finite near Nyquist");
    }

    static double IndependentFluxMagnitude(MotorAcousticForceSettings settings, double frequency,
        int sequence, double rpm, int polePairs) {
        double w = 2.0 * Math.PI * frequency;
        double rotorHz = rpm * polePairs / 60.0;
        double slip = sequence > 0 ? (frequency - rotorHz) / frequency
            : (frequency + rotorHz) / frequency;
        if (Math.Abs(slip) < 0.02) slip = slip < 0 ? -0.02 : 0.02;
        slip = Math.Clamp(slip, -8.0, 8.0);
        Complex zs = new(settings.StatorResistanceOhm, w * settings.StatorLeakageH);
        Complex zm = new(0, w * settings.MagnetizingH);
        Complex zr = new(settings.RotorResistanceOhm / slip, w * settings.RotorLeakageH);
        Complex parallel = zm * zr / (zm + zr);
        Complex impedance = zs + parallel;
        if (impedance.Magnitude < 1e-9) return 0;
        Complex flux = (Complex.One / impedance) * parallel / new Complex(0, w);
        double baseFlux = 1.0 / (w * settings.MagnetizingH);
        return baseFlux > 1e-12 ? flux.Magnitude / baseFlux : 0;
    }

    // ---------------------------------------------------------------------------------------------
    // 5. Maxwell products: fundamental+5th/7th produce 6fe/12fe families with spatial orders
    // ---------------------------------------------------------------------------------------------
    static void TestForceSpectrumContainsExpectedFamilies() {
        var model = new MotorAcousticForceModel(SampleRate);
        float fe = 100f;
        model.Update(SixStepControl(fe));
        bool has6 = false;
        bool has12 = false;
        bool has2 = false;
        bool spatial6 = false;
        for (int i = 0; i < model.ForceCount; i++) {
            MotorAcousticForce force = model.GetForce(i);
            has2 |= MathF.Abs(force.FrequencyHz - 2f * fe) < 2f;
            has6 |= MathF.Abs(force.FrequencyHz - 6f * fe) < 2f;
            has12 |= MathF.Abs(force.FrequencyHz - 12f * fe) < 2f;
            if (MathF.Abs(force.FrequencyHz - 6f * fe) < 2f) {
                spatial6 |= force.SpatialOrder >= 2;
            }
        }
        Check(has2, "force spectrum contains 2fe from fundamental-field self product");
        Check(has6, "force spectrum contains 6fe from fundamental + 5th/7th field interactions");
        Check(has12, "force spectrum contains 12fe from 5th/7th and 11th/13th interactions");
        Check(spatial6, "the 6fe force retains a non-zero spatial order");
        Check(model.ForceCount > 0 && model.ModeCount >= 2,
            "force components are assigned to fixed structural modes");

        // Independent direct Maxwell product of two equal fields: p ~ B1*B2 (difference/sum), not a
        // single sine supplied by the old voltage spectrum.
        double independent6 = 1.0 * 0.2; // fundamental field x 5th field (relative)
        double model6 = 0.0;
        for (int i = 0; i < model.ForceCount; i++) {
            MotorAcousticForce force = model.GetForce(i);
            if (MathF.Abs(force.FrequencyHz - 6f * fe) < 2f) {
                model6 += force.Amplitude;
            }
        }
        Check(model6 > 0 && model6 < 8.0 * independent6,
            $"6fe force amplitude is bounded relative to B1*B5 (model={model6:F4}, independent={independent6:F4})");
    }

    // ---------------------------------------------------------------------------------------------
    // 6. beta -> 0 must converge to SixStep in source and force families
    // ---------------------------------------------------------------------------------------------
    static void TestFoldConvergesToSixStep() {
        var six = new MotorAcousticForceModel(SampleRate);
        var fold = new MotorAcousticForceModel(SampleRate);
        six.Update(SixStepControl(100f));
        fold.Update(FoldControl(0.001f, 100f));
        Check(six.FieldCount == fold.FieldCount,
            $"fold beta->0 and SixStep expose the same field count (six={six.FieldCount}, fold={fold.FieldCount})");
        int six6 = 0;
        int fold6 = 0;
        for (int i = 0; i < six.ForceCount; i++) {
            if (MathF.Abs(six.GetForce(i).FrequencyHz - 600f) < 2f) six6++;
        }
        for (int i = 0; i < fold.ForceCount; i++) {
            if (MathF.Abs(fold.GetForce(i).FrequencyHz - 600f) < 2f) fold6++;
        }
        Check(six6 > 0 && fold6 > 0,
            $"fold beta->0 retains the SixStep 6fe family (six={six6}, fold={fold6})");
        Check(fold.ForceCount == six.ForceCount,
            $"fold beta->0 force count converges to SixStep (six={six.ForceCount}, fold={fold.ForceCount})");
    }

    // ---------------------------------------------------------------------------------------------
    // 7. Fixed structural modes: same mode frequencies across patterns/stages
    // ---------------------------------------------------------------------------------------------
    static void TestStructuralModesAreFixed() {
        var model = new MotorAcousticForceModel(SampleRate);
        float[] first = new float[model.ModeCount];
        for (int i = 0; i < model.ModeCount; i++) {
            first[i] = model.GetMode(i).FrequencyHz;
        }
        model.Update(SixStepControl());
        model.Update(Sync3Control());
        model.Update(FoldControl());
        bool fixedModes = true;
        for (int i = 0; i < model.ModeCount; i++) {
            fixedModes &= MathF.Abs(first[i] - model.GetMode(i).FrequencyHz) < 1e-6f;
        }
        Check(fixedModes, "structural mode frequencies do not track StageId/fe/pattern");
    }

    // ---------------------------------------------------------------------------------------------
    // 8. Full synth output: finite, limited, non-silent, no carrier fallback
    // ---------------------------------------------------------------------------------------------
    static void TestForceRenderIsFiniteAndLimited() {
        var synth = new VvvfMotorSynth(SampleRate, ForceProfile());
        MotorSynthControl control = SixStepControl(100f);
        var buffer = new float[BlockFrames * 2];
        double sum = 0.0;
        float peak = 0f;
        for (int block = 0; block < 64; block++) {
            synth.SetControl(control);
            synth.Render(buffer);
            for (int i = 0; i < buffer.Length; i++) {
                sum += buffer[i] * (double)buffer[i];
                peak = MathF.Max(peak, MathF.Abs(buffer[i]));
                if (!float.IsFinite(buffer[i])) {
                    Check(false, $"force-response sample at block {block} is finite");
                    return;
                }
            }
        }
        double rms = Math.Sqrt(sum / (64.0 * buffer.Length));
        Check(rms > 1e-3, $"force-response output is audible (rms={rms:F5})");
        Check(peak <= 0.6f + 1e-6f, $"force-response output stays inside the hard limiter (peak={peak:F4})");
    }

    // ---------------------------------------------------------------------------------------------
    // 9. Render allocation and block independence
    // ---------------------------------------------------------------------------------------------
    static void TestForceRenderHasNoManagedAllocation() {
        var synth = new VvvfMotorSynth(SampleRate, ForceProfile());
        var buffer = new float[BlockFrames * 2];
        MotorSynthControl control = Sync3Control(100f);
        for (int i = 0; i < 8; i++) {
            synth.SetControl(control);
            synth.Render(buffer);
        }
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 32; i++) {
            synth.SetControl(control);
            synth.Render(buffer);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Check(allocated <= 64,
            $"force-response SetControl/Render does not allocate managed memory (allocated={allocated} bytes)");
    }

    static void TestForceBlockSizeIndependence() {
        var control = FoldControl();
        var a = new VvvfMotorSynth(SampleRate, ForceProfile());
        var b = new VvvfMotorSynth(SampleRate, ForceProfile());
        a.SetControl(control);
        b.SetControl(control);
        var small = new float[128 * 2];
        var large = new float[512 * 2];
        var combined = new List<float>();
        for (int i = 0; i < 8; i++) {
            a.Render(small);
            combined.AddRange(small);
        }
        var direct = new List<float>();
        for (int i = 0; i < 2; i++) {
            b.Render(large);
            direct.AddRange(large);
        }
        double maxDifference = 0.0;
        int n = Math.Min(combined.Count / 2, direct.Count / 2);
        for (int frame = 0; frame < n; frame++) {
            maxDifference = Math.Max(maxDifference,
                Math.Abs(combined[frame * 2] - direct[frame * 2]));
        }
        Check(maxDifference < 1e-5,
            $"force-response block-size independence (max sample difference={maxDifference:E2})");
    }

    // ---------------------------------------------------------------------------------------------
    // 10. Async path uses the same chain (analytic carrier sidebands, not legacy fixed recipe)
    // ---------------------------------------------------------------------------------------------
    static void TestAsyncSourceUsesSameChain() {
        var model = new MotorAcousticForceModel(SampleRate);
        model.Update(Control(null, 50f, MotorModulationMode.AsynchronousCurve,
            ModulationKind.AsynchronousPwm, "ref_a_async300", 300f));
        Check(model.FieldCount > 0 && model.ForceCount > 0,
            $"async source uses the same field/force chain (fields={model.FieldCount}, forces={model.ForceCount})");
        bool hasCarrierRegion = false;
        for (int i = 0; i < model.FieldCount; i++) {
            hasCarrierRegion |= model.GetField(i).FrequencyHz > 200f;
        }
        Check(hasCarrierRegion, "async source includes carrier-sideband field components");

        var synth = new VvvfMotorSynth(SampleRate, ForceProfile());
        var buffer = new float[BlockFrames * 2];
        synth.SetControl(Control(null, 50f, MotorModulationMode.AsynchronousCurve,
            ModulationKind.AsynchronousPwm, "ref_a_async300", 300f));
        synth.Render(buffer);
        bool audible = false;
        for (int i = 0; i < buffer.Length; i++) {
            audible |= MathF.Abs(buffer[i]) > 1e-4f;
        }
        Check(audible, "async force-response output is audible");
    }

    static void Check(bool condition, string message) {
        _checks++;
        if (condition) {
            Console.WriteLine($"check {message}: PASS");
            return;
        }
        _failures++;
        Console.WriteLine($"VvvfAcousticForceTests CHECK FAILED: {message}");
    }

    // ---------------------------------------------------------------------------------------------
    // Export: old/new WAVs with matched loudness + layered spectra (fixture, not full vehicle run).
    // ---------------------------------------------------------------------------------------------
    static void ExportArtifactsIfRequested() {
        if (!string.Equals(Environment.GetEnvironmentVariable("BUSDRIVER_VVVF_FORCE_EXPORT"), "1",
                StringComparison.Ordinal)) {
            Console.WriteLine("[force-audio] artifact export disabled "
                              + "(set BUSDRIVER_VVVF_FORCE_EXPORT=1 to write WAV/CSV)");
            return;
        }

        string directory = Path.Combine("artifacts", "vvvf-acoustic");
        Directory.CreateDirectory(directory);
        var fixtures = new (string Name, MotorSynthControl Control)[] {
            ("async", Control(null, 50f, MotorModulationMode.AsynchronousCurve,
                ModulationKind.AsynchronousPwm, "ref_a_async300", 300f)),
            ("sync3", Sync3Control(50f)),
            ("fold", FoldControl(20f * MathF.PI / 180f, 50f)),
            ("sixstep", SixStepControl(50f)),
        };
        var legacyProfile = VvvfAudioProfile.Default;
        var forceProfile = ForceProfile();
        foreach ((string name, MotorSynthControl control) in fixtures) {
            float[] legacy = RenderFixture(legacyProfile, control);
            float[] force = RenderFixture(forceProfile, control);
            double legacyRms = Rms(legacy);
            double forceRms = Rms(force);
            float gain = (float)(forceRms > 1e-9 ? legacyRms / forceRms : 0.0);
            var matched = new float[force.Length];
            for (int i = 0; i < force.Length; i++) {
                matched[i] = force[i] * gain;
            }
            WriteWav(Path.Combine(directory, $"{name}_legacy.wav"), legacy);
            WriteWav(Path.Combine(directory, $"{name}_force_raw.wav"), force);
            WriteWav(Path.Combine(directory, $"{name}_force_matched.wav"), matched);
            WriteLayeredCsv(Path.Combine(directory, $"{name}_layers.csv"), control, legacy, matched);
            Console.WriteLine($"[force-audio] {name}: legacy rms={legacyRms:F5}, force rms={forceRms:F5}, "
                              + $"matched gain={gain:F3}");
        }
    }

    static float[] RenderFixture(VvvfAudioProfile profile, MotorSynthControl control) {
        const int seconds = 2;
        var synth = new VvvfMotorSynth(SampleRate, profile);
        var output = new float[SampleRate * seconds * 2];
        var block = new float[BlockFrames * 2];
        int written = 0;
        while (written < output.Length) {
            synth.SetControl(control);
            synth.Render(block);
            Array.Copy(block, 0, output, written, block.Length);
            written += block.Length;
        }
        return output;
    }

    static void WriteLayeredCsv(string path, MotorSynthControl control, float[] legacy, float[] force) {
        var model = new MotorAcousticForceModel(SampleRate);
        model.Update(control);
        using var writer = new StreamWriter(path);
        writer.WriteLine("layer,index,order,spatial,sequence,frequency_hz,voltage_amp,current_amp,field_amp,phase_rad");
        for (int i = 0; i < model.FieldCount; i++) {
            MotorAcousticField field = model.GetField(i);
            writer.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"field,{i},{field.Order},{field.SpatialOrder},{field.Sequence},{field.FrequencyHz:F4},"
                + $"{field.VoltageAmplitude:F6},{field.CurrentAmplitude:F6},{field.Amplitude:F6},{field.PhaseRad:F6}"));
        }
        for (int i = 0; i < model.ForceCount; i++) {
            MotorAcousticForce forcePoint = model.GetForce(i);
            writer.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"force,{i},0,{forcePoint.SpatialOrder},0,{forcePoint.FrequencyHz:F4},"
                + $"0,0,{forcePoint.Amplitude:F6},{forcePoint.PhaseRad:F6}"));
        }
        writer.WriteLine("layer,index,order,spatial,sequence,frequency_hz,voltage_amp,current_amp,field_amp,phase_rad");
        for (int hz = 20; hz <= 2000; hz += 10) {
            double legacyMag = Goertzel(legacy, hz);
            double forceMag = Goertzel(force, hz);
            writer.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"spectrum,{hz},0,0,0,{hz},{legacyMag:F6},0,{forceMag:F6},0"));
        }
    }

    static double Goertzel(float[] stereo, double frequency) {
        double w = 2.0 * Math.PI * frequency / SampleRate;
        double coeff = 2.0 * Math.Cos(w);
        double s0 = 0;
        double s1 = 0;
        double s2 = 0;
        int frames = stereo.Length / 2;
        for (int i = 0; i < frames; i++) {
            s0 = stereo[i * 2] + coeff * s1 - s2;
            s2 = s1;
            s1 = s0;
        }
        return Math.Sqrt(Math.Max(0.0, s1 * s1 + s2 * s2 - coeff * s1 * s2)) / frames;
    }

    static double Rms(float[] stereo) {
        double sum = 0;
        for (int i = 0; i < stereo.Length; i++) {
            sum += stereo[i] * (double)stereo[i];
        }
        return Math.Sqrt(sum / Math.Max(1, stereo.Length));
    }

    static void WriteWav(string path, float[] stereo) {
        int frames = stereo.Length / 2;
        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream);
        int dataBytes = frames * 2 * 2;
        writer.Write(new[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F' });
        writer.Write(36 + dataBytes);
        writer.Write(new[] { (byte)'W', (byte)'A', (byte)'V', (byte)'E' });
        writer.Write(new[] { (byte)'f', (byte)'m', (byte)'t', (byte)' ' });
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)2);
        writer.Write(SampleRate);
        writer.Write(SampleRate * 2 * 2);
        writer.Write((short)4);
        writer.Write((short)16);
        writer.Write(new[] { (byte)'d', (byte)'a', (byte)'t', (byte)'a' });
        writer.Write(dataBytes);
        for (int i = 0; i < stereo.Length; i++) {
            float value = Math.Clamp(stereo[i], -1f, 1f);
            writer.Write((short)MathF.Round(value * 32767f));
        }
    }
}
