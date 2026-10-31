using System;
using System.Collections.Generic;

namespace BusDriver.Core.Vehicle.Transmission;

// ------------------------------------------------------------------------------------------------
// Lumped rotational dynamics: rigid bodies connected by bilateral gear/planetary constraints and
// bounded-capacity friction elements. The constraint system is small (<= 12 rows), so it is solved
// directly as a velocity-level complementarity problem instead of relying on many Gauss-Seidel
// iterations. This keeps the kinematic residual at machine precision and is still O(n^3) with tiny n.
//
// Conventions:
//   * Positive angular velocity is the forward direction of that shaft.
//   * A gear ratio r enforces  omega_a = r * omega_b.  Reverse ranges carry r < 0.
//   * A friction element with ratio r enforces the same relation while locked; while slipping it
//     applies +/- capacity torque with the reaction scaled by r, so power is always dissipated:
//     P = T_a * omega_a + T_b * omega_b = lambda * (omega_a - r * omega_b) <= 0.
// ------------------------------------------------------------------------------------------------

public struct RotationalRowTerm {
    public RotationalBody Body;
    public float Coefficient;
    public RotationalRowTerm(RotationalBody body, float coefficient) {
        Body = body;
        Coefficient = coefficient;
    }
}

public sealed class RotationalBody {
    public string Name = "shaft";
    public float InertiaKgM2 = 1f;
    public float Omega;
    public bool SpeedBoundary;
    public int SolverIndex = -1;

    /// <summary>External torque applied by the model this substep, N·m.</summary>
    public float ExternalTorque;
    /// <summary>Constraint impulse accumulated this substep, N·m·s.</summary>
    public float AppliedImpulse;
    /// <summary>Net external torque this substep (telemetry), N·m.</summary>
    public float NetTorque;
    public float Energy => SpeedBoundary ? 0f : 0.5f * InertiaKgM2 * Omega * Omega;
    public float InvInertia => SpeedBoundary ? 0f : 1f / MathF.Max(InertiaKgM2, 1e-6f);

    public void Reset(float omega) {
        Omega = omega;
        ExternalTorque = 0f;
        AppliedImpulse = 0f;
        NetTorque = 0f;
    }
}

public abstract class RotationalConstraint {
    public string Name = "constraint";
    /// <summary>Impulse [N·m·s] solved in the current substep.</summary>
    public float AccumulatedImpulse;
    public readonly List<RotationalRowTerm> Row = new(3);

    public abstract float Value();
    public virtual void ImpulseBounds(float dt, out float lower, out float upper) {
        lower = float.NegativeInfinity;
        upper = float.PositiveInfinity;
    }
    public virtual bool IsFriction => false;
    public virtual void OnSolved(float lambda, float valueBefore, float dt) { }
    public virtual void BeginSubstep() {
        AccumulatedImpulse = 0f;
    }
}

/// <summary>Bilateral gear-pair constraint: <c>omega_a = ratio * omega_b</c>.</summary>
public sealed class GearConstraint : RotationalConstraint {
    public readonly RotationalBody A;
    /// <summary>Null means "ground": the constraint becomes <c>omega_a = 0</c>.</summary>
    public readonly RotationalBody? B;
    public float Ratio;

    public GearConstraint(string name, RotationalBody a, RotationalBody? b, float ratio) {
        Name = name;
        A = a;
        B = b;
        Ratio = ratio;
        Row.Add(new RotationalRowTerm(a, 1f));
        if (b != null) {
            Row.Add(new RotationalRowTerm(b, -ratio));
        }
    }

    public override float Value() => B == null ? A.Omega : A.Omega - Ratio * B.Omega;
}

/// <summary>Planetary gearset constraint: <c>Ns*omega_s + Nr*omega_r = (Ns+Nr)*omega_c</c>.</summary>
public sealed class PlanetaryConstraint : RotationalConstraint {
    public readonly RotationalBody Sun;
    public readonly RotationalBody Ring;
    public readonly RotationalBody Carrier;
    public readonly int SunTeeth;
    public readonly int RingTeeth;

    public PlanetaryConstraint(string name, RotationalBody sun, RotationalBody ring, RotationalBody carrier,
        int sunTeeth, int ringTeeth) {
        Name = name;
        Sun = sun;
        Ring = ring;
        Carrier = carrier;
        SunTeeth = sunTeeth;
        RingTeeth = ringTeeth;
        Row.Add(new RotationalRowTerm(sun, sunTeeth));
        Row.Add(new RotationalRowTerm(ring, ringTeeth));
        Row.Add(new RotationalRowTerm(carrier, -(sunTeeth + ringTeeth)));
    }

    public override float Value() =>
        SunTeeth * Sun.Omega + RingTeeth * Ring.Omega - (SunTeeth + RingTeeth) * Carrier.Omega;
}

/// <summary>
/// Friction element with bounded torque capacity, optional ratio (synchroniser, gear clutch) and
/// optional one-way action. Also models a ground brake when <see cref="B"/> is null.
/// </summary>
public sealed class FrictionClutch : RotationalConstraint {
    public readonly RotationalBody A;
    public readonly RotationalBody? B;
    public float Ratio = 1f;

    /// <summary>Commanded normal-force capacity, N·m (set by the actuator model before each substep).</summary>
    public float CapacityNm;
    /// <summary>Capacity actually reached (after thermal/saturation limiting), N·m.</summary>
    public float EffectiveCapacityNm;
    /// <summary>+1 accepts only positive impulse, -1 only negative, 0 both.</summary>
    public int OneWaySign;

    public float TemperatureC = 80f;
    public float AmbientTemperatureC = 25f;
    public float ThermalMassJPerK = 12000f;
    public float CoolingWPerK = 25f;
    public float MaxTemperatureC = 150f;

    public float HeatJ;
    public float TorqueNm;
    public float SlipRadPerSec;
    public bool Locked;
    public bool Slipping;

    public FrictionClutch(string name, RotationalBody a, RotationalBody? b, float ratio = 1f) {
        Name = name;
        A = a;
        B = b;
        Ratio = ratio;
        Row.Add(new RotationalRowTerm(a, 1f));
        if (b != null) {
            Row.Add(new RotationalRowTerm(b, -ratio));
        }
    }

    public override bool IsFriction => true;
    public bool IsGround => B == null;

    public float Slip() => B == null ? A.Omega : A.Omega - Ratio * B.Omega;

    public override float Value() => Slip();

    public override void ImpulseBounds(float dt, out float lower, out float upper) {
        float max = MathF.Max(EffectiveCapacityNm, 0f) * dt;
        lower = OneWaySign > 0 ? 0f : -max;
        upper = OneWaySign < 0 ? 0f : max;
    }

    public override void BeginSubstep() {
        base.BeginSubstep();
        SlipRadPerSec = Slip();
        Locked = false;
        Slipping = false;
    }

    public override void OnSolved(float lambda, float valueBefore, float dt) {
        float slipAfter = Slip();
        SlipRadPerSec = slipAfter;
        TorqueNm += lambda / dt;
        bool clamped = MathF.Abs(MathF.Abs(lambda) - MathF.Max(EffectiveCapacityNm, 0f) * dt) < 1e-3f;
        Slipping = clamped && MathF.Abs(slipAfter) > 1e-4f;
        Locked = MathF.Abs(slipAfter) < 0.2f && MathF.Abs(EffectiveCapacityNm) > 0f;
    }

    public void UpdateThermal(float dt) {
        float tau = MathF.Max(ThermalMassJPerK / MathF.Max(CoolingWPerK, 1e-3f), 1e-3f);
        TemperatureC += (AmbientTemperatureC - TemperatureC) * (1f - MathF.Exp(-dt / tau));
        if (TemperatureC < AmbientTemperatureC) {
            TemperatureC = AmbientTemperatureC;
        }
    }

    public void ResetThermal() {
        TemperatureC = AmbientTemperatureC;
        HeatJ = 0f;
        TorqueNm = 0f;
        SlipRadPerSec = 0f;
        Locked = false;
        Slipping = false;
        AccumulatedImpulse = 0f;
    }
}

/// <summary>Holds all bodies and constraints of one model and advances them one substep at a time.</summary>
public sealed class RotationalSystem {
    public readonly List<RotationalBody> Bodies = new();
    public readonly List<RotationalConstraint> Constraints = new();

    /// <summary>Kept for compatibility with callers; the direct solver does not need iteration counts.</summary>
    public int SolverIterations = 10;

    private double[] _matrix = Array.Empty<double>();
    private double[] _rhs = Array.Empty<double>();
    private double[] _lambda = Array.Empty<double>();
    private double[] _solution = Array.Empty<double>();
    private bool[] _active = Array.Empty<bool>();
    private float[] _valueBefore = Array.Empty<float>();
    private float[] _fixedLambda = Array.Empty<float>();
    private bool[] _fixed = Array.Empty<bool>();
    private int[] _activeIndices = Array.Empty<int>();
    private double[] _reducedMatrix = Array.Empty<double>();
    private double[] _reducedRhs = Array.Empty<double>();

    public RotationalBody AddBody(string name, float inertiaKgM2, bool speedBoundary = false, float omega = 0f) {
        var body = new RotationalBody {
            Name = name,
            InertiaKgM2 = MathF.Max(inertiaKgM2, 1e-6f),
            SpeedBoundary = speedBoundary,
            Omega = omega,
            SolverIndex = Bodies.Count,
        };
        Bodies.Add(body);
        return body;
    }

    public GearConstraint AddGear(RotationalBody a, RotationalBody? b, float ratio, string name = "gear") {
        var constraint = new GearConstraint(name, a, b, ratio);
        Constraints.Add(constraint);
        EnsureCapacity();
        return constraint;
    }

    public PlanetaryConstraint AddPlanetary(RotationalBody sun, RotationalBody ring, RotationalBody carrier,
        int sunTeeth, int ringTeeth, string name = "planetary") {
        var constraint = new PlanetaryConstraint(name, sun, ring, carrier, sunTeeth, ringTeeth);
        Constraints.Add(constraint);
        EnsureCapacity();
        return constraint;
    }

    public FrictionClutch AddClutch(RotationalBody a, RotationalBody? b, float ratio, string name) {
        var clutch = new FrictionClutch(name, a, b, ratio);
        Constraints.Add(clutch);
        EnsureCapacity();
        return clutch;
    }

    private void EnsureCapacity() {
        int n = Constraints.Count;
        if (_matrix.Length >= n * n) {
            return;
        }
        _matrix = new double[n * n];
        _rhs = new double[n];
        _lambda = new double[n];
        _solution = new double[n];
        _active = new bool[n];
        _valueBefore = new float[n];
        _fixedLambda = new float[n];
        _fixed = new bool[n];
        _activeIndices = new int[n];
        _reducedMatrix = new double[n * n];
        _reducedRhs = new double[n];
    }

    /// <summary>Advances one substep: external torque integration followed by the direct constraint solve.</summary>
    public void Step(float dt, int iterations = 0) {
        foreach (RotationalBody body in Bodies) {
            body.AppliedImpulse = 0f;
            if (!body.SpeedBoundary) {
                body.Omega += body.ExternalTorque * body.InvInertia * dt;
            }
            body.ExternalTorque = 0f;
        }
        foreach (RotationalConstraint constraint in Constraints) {
            constraint.BeginSubstep();
            constraint.AccumulatedImpulse = 0f;
        }
        SolveDirect(dt);
        foreach (RotationalBody body in Bodies) {
            body.NetTorque = body.ExternalTorque;
        }
    }

    private bool _singular;

    private void SolveDirect(float dt) {
        int n = Constraints.Count;
        if (n == 0) {
            return;
        }
        EnsureCapacity();
        for (int i = 0; i < n; i++) {
            _active[i] = true;
            _fixed[i] = false;
            _fixedLambda[i] = 0f;
            _valueBefore[i] = Constraints[i].Value();
            // An element with no capacity cannot carry torque: it is not part of the constraint
            // system (adding it as an equality would make the system singular).
            if (Constraints[i] is FrictionClutch openClutch
                && openClutch.EffectiveCapacityNm <= 1e-3f) {
                _active[i] = false;
                _fixed[i] = true;
                _fixedLambda[i] = 0f;
            }
        }

        for (int pass = 0; pass <= n + 2; pass++) {
            _singular = false;
            BuildAndSolve(n);
            if (_singular) {
                // Over-constrained set (tie-up): release the friction element with the largest
                // relative speed and re-solve. This is the physical "one element must slip" branch.
                int release = -1;
                float worst = 0f;
                for (int i = 0; i < n; i++) {
                    if (!_active[i] || Constraints[i] is not FrictionClutch clutch) {
                        continue;
                    }
                    float slip = MathF.Abs(clutch.Value());
                    if (slip > worst) {
                        worst = slip;
                        release = i;
                    }
                }
                if (release < 0) {
                    break;
                }
                _active[release] = false;
                _fixed[release] = true;
                _fixedLambda[release] = 0f;
                continue;
            }
            int violating = -1;
            for (int i = 0; i < n; i++) {
                if (!_active[i] || Constraints[i] is not FrictionClutch friction) {
                    continue;
                }
                friction.ImpulseBounds(dt, out float lower, out float upper);
                float lambda = (float)_solution[i];
                if (lambda < lower || lambda > upper) {
                    violating = i;
                    _fixed[i] = true;
                    _active[i] = false;
                    _fixedLambda[i] = Math.Clamp(lambda, lower, upper);
                    break;
                }
            }
            if (violating < 0) {
                break;
            }
        }

        // Apply the active solution plus the clamped friction impulses, then report element state.
        for (int i = 0; i < n; i++) {
            float lambda = _active[i] ? (float)_solution[i] : _fixedLambda[i];
            Constraints[i].AccumulatedImpulse = lambda;
            ApplyImpulse(Constraints[i], lambda);
        }

        // Exact discrete work of every constraint impulse: W = lambda * (C_before + C_after) / 2.
        // Physical friction heat uses the persistent slip after the solve (tau * slip * dt); the
        // remaining discrete work is reported as numerical (velocity-level projection) work. A
        // locked element therefore does not book a fictitious heat spike from its per-substep kick.
        float totalWork = 0f;
        float physicalHeat = 0f;
        for (int i = 0; i < n; i++) {
            float lambda = _active[i] ? (float)_solution[i] : _fixedLambda[i];
            float after = Constraints[i].Value();
            totalWork += lambda * (_valueBefore[i] + after) * 0.5f;
            if (Constraints[i] is FrictionClutch clutch) {
                float torque = lambda / MathF.Max(dt, 1e-6f);
                float heat = MathF.Abs(torque * after) * dt;
                if (heat > 0f && clutch.EffectiveCapacityNm > 1e-3f) {
                    clutch.HeatJ += heat;
                    clutch.TemperatureC += heat / MathF.Max(clutch.ThermalMassJPerK, 1f);
                    physicalHeat += heat;
                }
            }
            Constraints[i].OnSolved(lambda, _valueBefore[i], dt);
        }
        LastFrictionHeatJ = physicalHeat;
        LastNumericalJ = -totalWork - physicalHeat;
    }

    /// <summary>Friction heat produced in the last substep, J.</summary>
    public float LastFrictionHeatJ { get; private set; }

    /// <summary>Numerical work removed by the velocity-level bilateral projection, J.</summary>
    public float LastNumericalJ { get; private set; }

    private void BuildAndSolve(int n) {
        Array.Clear(_matrix);
        Array.Clear(_rhs);
        Array.Clear(_lambda);
        for (int k = 0; k < n; k++) {
            if (!_active[k]) {
                continue;
            }
            _rhs[k] = -_valueBefore[k];
            IReadOnlyList<RotationalRowTerm> rowK = Constraints[k].Row;
            for (int l = 0; l < n; l++) {
                if (!_active[l]) {
                    continue;
                }
                double sum = 0d;
                IReadOnlyList<RotationalRowTerm> rowL = Constraints[l].Row;
                for (int a = 0; a < rowK.Count; a++) {
                    RotationalRowTerm termK = rowK[a];
                    float invK = termK.Body.InvInertia;
                    if (invK <= 0f) {
                        continue;
                    }
                    for (int b = 0; b < rowL.Count; b++) {
                        RotationalRowTerm termL = rowL[b];
                        if (ReferenceEquals(termK.Body, termL.Body)) {
                            sum += (double)termK.Coefficient * termL.Coefficient * invK;
                            break;
                        }
                    }
                }
                _matrix[k * n + l] = sum;
            }
            // Fixed (clamped) friction impulses contribute a known velocity change.
            for (int f = 0; f < n; f++) {
                if (!_fixed[f]) {
                    continue;
                }
                double contribution = 0d;
                for (int a = 0; a < rowK.Count; a++) {
                    RotationalRowTerm termK = rowK[a];
                    float invK = termK.Body.InvInertia;
                    if (invK <= 0f) {
                        continue;
                    }
                    IReadOnlyList<RotationalRowTerm> rowF = Constraints[f].Row;
                    for (int b = 0; b < rowF.Count; b++) {
                        if (ReferenceEquals(termK.Body, rowF[b].Body)) {
                            contribution += (double)termK.Coefficient * rowF[b].Coefficient * invK
                                            * _fixedLambda[f];
                            break;
                        }
                    }
                }
                _rhs[k] -= contribution;
            }
        }
        SolveLinearSystem(n);
    }

    private void SolveLinearSystem(int n) {
        Array.Clear(_solution, 0, n);
        // Compact the active rows/columns so Gaussian elimination sees a dense system.
        int m = 0;
        for (int i = 0; i < n; i++) {
            if (_active[i]) {
                _activeIndices[m++] = i;
            }
        }
        if (m == 0) {
            return;
        }
        for (int r = 0; r < m; r++) {
            int row = _activeIndices[r];
            for (int c = 0; c < m; c++) {
                int col = _activeIndices[c];
                _reducedMatrix[r * m + c] = _matrix[row * n + col];
            }
            _reducedRhs[r] = _rhs[row];
        }
        // In-place Gaussian elimination with partial pivoting (m <= 12).
        for (int col = 0; col < m; col++) {
            int pivot = col;
            double best = Math.Abs(_reducedMatrix[col * m + col]);
            for (int row = col + 1; row < m; row++) {
                double value = Math.Abs(_reducedMatrix[row * m + col]);
                if (value > best) {
                    best = value;
                    pivot = row;
                }
            }
            if (best < 1e-12 || pivot != col) {
                if (pivot != col) {
                    for (int k = 0; k < m; k++) {
                        (_reducedMatrix[col * m + k], _reducedMatrix[pivot * m + k]) =
                            (_reducedMatrix[pivot * m + k], _reducedMatrix[col * m + k]);
                    }
                    (_reducedRhs[col], _reducedRhs[pivot]) = (_reducedRhs[pivot], _reducedRhs[col]);
                }
            }
            double diagonal = _reducedMatrix[col * m + col];
            if (Math.Abs(diagonal) < 1e-12) {
                _singular = true;
                continue;
            }
            for (int row = col + 1; row < m; row++) {
                double factor = _reducedMatrix[row * m + col] / diagonal;
                if (factor == 0d) {
                    continue;
                }
                for (int k = col; k < m; k++) {
                    _reducedMatrix[row * m + k] -= factor * _reducedMatrix[col * m + k];
                }
                _reducedRhs[row] -= factor * _reducedRhs[col];
            }
        }
        for (int row = m - 1; row >= 0; row--) {
            double diagonal = _reducedMatrix[row * m + row];
            if (Math.Abs(diagonal) < 1e-12) {
                _reducedRhs[row] = 0d;
                continue;
            }
            double sum = _reducedRhs[row];
            for (int col = row + 1; col < m; col++) {
                sum -= _reducedMatrix[row * m + col] * _reducedRhs[col];
            }
            _reducedRhs[row] = sum / diagonal;
        }
        for (int r = 0; r < m; r++) {
            _solution[_activeIndices[r]] = _reducedRhs[r];
        }
    }

    private static void ApplyImpulse(RotationalConstraint constraint, float lambda) {
        IReadOnlyList<RotationalRowTerm> row = constraint.Row;
        for (int i = 0; i < row.Count; i++) {
            RotationalRowTerm term = row[i];
            if (term.Body.InvInertia > 0f) {
                term.Body.Omega += term.Coefficient * lambda * term.Body.InvInertia;
            }
            term.Body.AppliedImpulse += term.Coefficient * lambda;
        }
    }

    public float RotationalEnergy() {
        float sum = 0f;
        foreach (RotationalBody body in Bodies) {
            if (!body.SpeedBoundary) {
                sum += 0.5f * body.InertiaKgM2 * body.Omega * body.Omega;
            }
        }
        return sum;
    }

    public void ResetBodies(float omega = 0f) {
        foreach (RotationalBody body in Bodies) {
            body.Reset(body.SpeedBoundary ? body.Omega : omega);
        }
        foreach (RotationalConstraint constraint in Constraints) {
            constraint.AccumulatedImpulse = 0f;
            if (constraint is FrictionClutch clutch) {
                clutch.ResetThermal();
            }
        }
    }
}

/// <summary>
/// Linear actuator: first-order approach to a commanded position with rate limiting. Used for
/// clutch capacity commands (fill/ramp) so the mechanical state is driven by capacity, never by a
/// timer-based torque cut.
/// </summary>
public sealed class ClutchActuator {
    public float Command;
    public float Current;
    public float RatePerSecond = 10f;
    public float FirstOrderTauSeconds = 0.03f;

    public void Reset(float value = 0f) {
        Command = value;
        Current = value;
    }

    public float Step(float dt) {
        float target = MathF.Max(Command, 0f);
        if (target > Current) {
            Current = MathF.Min(target, Current + RatePerSecond * dt);
        } else {
            Current = MathF.Max(target, Current - RatePerSecond * dt);
        }
        if (FirstOrderTauSeconds > 1e-4f) {
            float alpha = 1f - MathF.Exp(-dt / FirstOrderTauSeconds);
            Current += (target - Current) * alpha;
        }
        return Current;
    }
}

/// <summary>
/// PI(D) slip controller with feed-forward, filtered derivative and back-calculation anti-windup
/// against the actuator's *actual* achieved capacity (docs/transmission-development-plan.md §5.2).
/// </summary>
public sealed class SlipPidController {
    public float Kp = 1.2f;
    public float Ki = 3f;
    public float Kd = 0.02f;
    public float DerivativeFilterSeconds = 0.03f;
    public float IntegralLimit = 1500f;

    private float _integral;
    private float _filteredDerivative;
    private float _lastError;
    private bool _hasLastError;

    public float Error { get; private set; }
    public float PTerm { get; private set; }
    public float ITerm { get; private set; }
    public float DTerm { get; private set; }
    public float FeedForward { get; private set; }

    public void Configure(PidDefinition definition, float integralLimit) {
        Kp = definition.Kp;
        Ki = definition.Ki;
        Kd = definition.Kd;
        DerivativeFilterSeconds = MathF.Max(definition.DerivativeFilterSeconds, 1e-4f);
        IntegralLimit = MathF.Max(integralLimit, 1f);
    }

    public void Reset() {
        _integral = 0f;
        _filteredDerivative = 0f;
        _lastError = 0f;
        _hasLastError = false;
        Error = PTerm = ITerm = DTerm = FeedForward = 0f;
    }

    public void Pause() {
        _hasLastError = false;
    }

    public float Update(float error, float feedForward, float achievedCapacity, float dt) {
        Error = error;
        FeedForward = MathF.Max(feedForward, 0f);
        PTerm = Kp * error;

        float derivativeRaw = 0f;
        if (_hasLastError && dt > 1e-6f) {
            derivativeRaw = (error - _lastError) / dt;
        }
        _lastError = error;
        _hasLastError = true;
        float alpha = 1f - MathF.Exp(-dt / MathF.Max(DerivativeFilterSeconds, 1e-4f));
        _filteredDerivative += (derivativeRaw - _filteredDerivative) * alpha;
        DTerm = Kd * _filteredDerivative;

        float command = FeedForward + PTerm + _integral + DTerm;
        float limit = MathF.Max(IntegralLimit, 1f);
        bool saturatedHigh = command >= limit;
        bool saturatedLow = command <= 0f;
        // Conditional integration: do not wind further into the active saturation.
        if (!(saturatedHigh && error > 0f) && !(saturatedLow && error < 0f)) {
            _integral += Ki * error * dt;
        }
        // Back-calculation against the actuator's achieved capacity (bounded correction).
        _integral += (achievedCapacity - Math.Clamp(command, 0f, limit)) * dt / 0.05f;
        _integral = Math.Clamp(_integral, -limit, limit);
        ITerm = _integral;
        return Math.Clamp(command, 0f, limit);
    }
}

/// <summary>Tracks the frequency response / step response of a scalar signal for bench assertions.</summary>
public sealed class SignalProbe {
    public float Value;
    public float Min = float.PositiveInfinity;
    public float Max = float.NegativeInfinity;
    public float MaxAbsRate;
    private float _prev;
    private bool _hasPrev;

    public void Add(float value, float dt) {
        Value = value;
        Min = MathF.Min(Min, value);
        Max = MathF.Max(Max, value);
        if (_hasPrev && dt > 1e-6f) {
            MaxAbsRate = MathF.Max(MaxAbsRate, MathF.Abs(value - _prev) / dt);
        }
        _prev = value;
        _hasPrev = true;
    }

    public void Reset() {
        Value = 0f;
        Min = float.PositiveInfinity;
        Max = float.NegativeInfinity;
        MaxAbsRate = 0f;
        _prev = 0f;
        _hasPrev = false;
    }
}
