using System;
using System.Collections.Generic;

namespace BusDriver.Core.Vehicle.Transmission;

/// <summary>
/// Solves the pure kinematics of a planetary definition for one engaged-element set. Used both for
/// catalog validation (every range must reproduce its declared ratio without over-constraint) and
/// by the physical AT model to derive its gear ratios from the topology rather than from a table.
/// </summary>
public static class PlanetaryKinematics {
    public sealed class Result {
        public bool Success;
        public string Error = "";
        /// <summary>input/output speed ratio (negative for reverse), 0 for neutral/grounded output.</summary>
        public float Ratio;
        public float MaxConstraintResidual;
    }

    public static Result Compute(PlanetaryDefinition definition, IReadOnlyList<string> engagedElements) {
        var result = new Result();
        if (definition.Gearsets.Count == 0) {
            result.Error = "no planetary gearsets";
            return result;
        }

        // Union-find over all named nodes; fixed connections become one rigid body.
        var parent = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (PlanetaryGearsetDefinition gearset in definition.Gearsets) {
            AddNode(parent, gearset.SunNode);
            AddNode(parent, gearset.RingNode);
            AddNode(parent, gearset.CarrierNode);
        }
        AddNode(parent, definition.InputNode);
        AddNode(parent, definition.OutputNode);
        foreach (PlanetaryConnection connection in definition.FixedConnections) {
            if (parent.ContainsKey(connection.NodeA) && parent.ContainsKey(connection.NodeB)) {
                Union(parent, connection.NodeA, connection.NodeB);
            }
        }

        var bodyByRoot = new Dictionary<string, RotationalBody>(StringComparer.Ordinal);
        var system = new RotationalSystem();
        RotationalBody GetBody(string node) {
            string root = Find(parent, node);
            if (!bodyByRoot.TryGetValue(root, out RotationalBody? body)) {
                body = system.AddBody(node, 1f);
                bodyByRoot[root] = body;
            }
            return body;
        }

        foreach (PlanetaryGearsetDefinition gearset in definition.Gearsets) {
            system.AddPlanetary(GetBody(gearset.SunNode), GetBody(gearset.RingNode),
                GetBody(gearset.CarrierNode), gearset.SunTeeth, gearset.RingTeeth, gearset.Id);
        }

        var elementById = new Dictionary<string, PlanetaryElementDefinition>(StringComparer.Ordinal);
        foreach (PlanetaryElementDefinition element in definition.Elements) {
            elementById[element.Id] = element;
        }
        foreach (string id in engagedElements) {
            if (!elementById.TryGetValue(id, out PlanetaryElementDefinition? element)) {
                result.Error = $"unknown engaged element '{id}'";
                return result;
            }
            RotationalBody a = GetBody(element.NodeA);
            RotationalBody? b = element.Type == PlanetaryElementType.Clutch ? GetBody(element.NodeB) : null;
            system.AddGear(a, b, 1f, $"engage:{id}");
        }

        RotationalBody input = GetBody(definition.InputNode);
        RotationalBody output = GetBody(definition.OutputNode);
        input.SpeedBoundary = true;
        input.Omega = 1f;
        system.SolverIterations = 400;
        for (int i = 0; i < 8; i++) {
            system.Step(1f / 60f, 400);
        }

        // Convention: ratio = input speed / output speed (negative in reverse).
        result.Ratio = MathF.Abs(output.Omega) > 1e-6f ? input.Omega / output.Omega : 0f;
        result.Success = true;

        // Consistency: each bilateral constraint must be satisfied; a conflicting (tie-up) range
        // leaves a residual and is rejected at load time.
        float maxResidual = 0f;
        foreach (PlanetaryConstraint constraint in FindPlanetary(system)) {
            float ns = constraint.SunTeeth;
            float nr = constraint.RingTeeth;
            float nc = ns + nr;
            float c = ns * constraint.Sun.Omega + nr * constraint.Ring.Omega - nc * constraint.Carrier.Omega;
            maxResidual = MathF.Max(maxResidual, MathF.Abs(c));
        }
        foreach (GearConstraint constraint in FindGears(system)) {
            float c = constraint.B == null
                ? constraint.A.Omega
                : constraint.A.Omega - constraint.Ratio * constraint.B.Omega;
            maxResidual = MathF.Max(maxResidual, MathF.Abs(c));
        }
        result.MaxConstraintResidual = maxResidual;
        if (maxResidual > 1e-3f) {
            result.Success = false;
            result.Error = $"engaged set over-constrains the topology (residual {maxResidual:0.######})";
        }
        return result;
    }

    private static IEnumerable<PlanetaryConstraint> FindPlanetary(RotationalSystem system) {
        foreach (RotationalConstraint constraint in system.Constraints) {
            if (constraint is PlanetaryConstraint planetary) {
                yield return planetary;
            }
        }
    }

    private static IEnumerable<GearConstraint> FindGears(RotationalSystem system) {
        foreach (RotationalConstraint constraint in system.Constraints) {
            if (constraint is GearConstraint gear) {
                yield return gear;
            }
        }
    }

    /// <summary>Validates every declared range ratio against the derived kinematics.</summary>
    public static void ValidateRanges(TransmissionDefinition definition, List<string> errors) {
        PlanetaryDefinition? planetary = definition.Planetary;
        if (planetary == null) {
            return;
        }
        var seen = new HashSet<int>();
        foreach (PlanetaryGearDefinition gear in planetary.Gears) {
            if (!seen.Add(gear.Index)) {
                continue;
            }
            Result result = Compute(planetary, gear.Elements);
            string path = $"{definition.Id}.planetary.gears[{gear.Index}]";
            if (!result.Success) {
                errors.Add($"{path}: {result.Error}");
                continue;
            }
            if (gear.ExpectedRatio != 0f && !float.IsNaN(gear.ExpectedRatio)) {
                float tolerance = MathF.Max(0.01f, MathF.Abs(gear.ExpectedRatio) * 0.01f);
                if (MathF.Abs(result.Ratio - gear.ExpectedRatio) > tolerance) {
                    errors.Add($"{path}: derived ratio {result.Ratio:0.####} does not match declared " +
                               $"{gear.ExpectedRatio:0.####} (tolerance {tolerance:0.####})");
                }
            }
            gear.ExpectedRatio = result.Ratio;
        }
        if (planetary.Reverse != null) {
            Result result = Compute(planetary, planetary.Reverse.Elements);
            if (!result.Success) {
                errors.Add($"{definition.Id}.planetary.reverse: {result.Error}");
            } else {
                if (result.Ratio >= 0f) {
                    errors.Add($"{definition.Id}.planetary.reverse: derived ratio {result.Ratio:0.####} " +
                               "is not negative");
                }
                if (planetary.Reverse.ExpectedRatio != 0f) {
                    float tolerance = MathF.Max(0.01f, MathF.Abs(planetary.Reverse.ExpectedRatio) * 0.01f);
                    if (MathF.Abs(result.Ratio - planetary.Reverse.ExpectedRatio) > tolerance) {
                        errors.Add($"{definition.Id}.planetary.reverse: derived ratio {result.Ratio:0.####} " +
                                   $"does not match declared {planetary.Reverse.ExpectedRatio:0.####}");
                    }
                }
                planetary.Reverse.ExpectedRatio = result.Ratio;
            }
        }
    }

    private static void AddNode(Dictionary<string, string> parent, string node) {
        if (!string.IsNullOrWhiteSpace(node) && !parent.ContainsKey(node)) {
            parent[node] = node;
        }
    }

    private static string Find(Dictionary<string, string> parent, string node) {
        string root = node;
        while (parent[root] != root) {
            root = parent[root];
        }
        while (parent[node] != root) {
            string next = parent[node];
            parent[node] = root;
            node = next;
        }
        return root;
    }

    private static void Union(Dictionary<string, string> parent, string a, string b) {
        string ra = Find(parent, a);
        string rb = Find(parent, b);
        if (ra != rb) {
            parent[rb] = ra;
        }
    }
}
