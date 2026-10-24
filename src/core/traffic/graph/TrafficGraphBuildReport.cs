using System;
using System.Collections.Generic;

namespace BusDriver.Core.traffic.graph;

/// <summary>Diagnostics produced by <see cref="TrafficGraphBuilder"/> (impl-plan §4 audit evidence).</summary>
public sealed class TrafficGraphBuildReport {
    public int MapNodes;
    public int Roads;
    public int RoadsWithProfile;
    public int RoadsWithoutProfile;
    public int DegenerateRoads;
    public int RoadLanes;
    public int ConnectorLanes;
    public int TotalLanes;
    public int TotalSamples;
    public int ZeroLengthLanes;
    public int Prefabs;
    public int PrefabPlacements;
    public int MissingPdd;
    public int InvalidMapping;
    public int ConnectorCurves;
    public int DuplicateConnectors;
    public int UnmatchedPorts;
    public int AmbiguousPorts;
    public int ContinuationLinks;
    public int AmbiguousContinuations;
    public int ForbiddenRoadLanes;
    public int ForbiddenConnectorLanes;
    public int OneWayForward;
    public int OneWayBackward;
    public int OneWayUnverified;
    public int SpatialCells;

    // Forbidden reason breakdown (impl-plan §4: every disabled lane must have a counted reason).
    public int ForbiddenByTerrain;
    public int ForbiddenByNoTraffic;
    public int ForbiddenByOneWayUnverified;
    public int ForbiddenByOther;
    public int ConnectorForbiddenNoPort;
    public int ConnectorForbiddenContinuationAmbiguous;
    public int ConnectorForbiddenPropagated;
    public int ConnectorForbiddenDuplicate;
    public int ConnectorForbiddenOther;

    /// <summary>AI-enabled road lanes per road look id (index = look id).</summary>
    public readonly int[] LanesPerLook = new int[TrafficRoadProfiles.All.Length];

    /// <summary>AI-forbidden road lanes per road look id (index = look id).</summary>
    public readonly int[] ForbiddenLanesPerLook = new int[TrafficRoadProfiles.All.Length];

    /// <summary>Roads seen per road look id (index = look id).</summary>
    public readonly int[] RoadsPerLook = new int[TrafficRoadProfiles.All.Length];

    /// <summary>Human-readable examples for the audit command (bounded).</summary>
    public readonly List<string> Examples = new();

    public void AddExample(string text) {
        if (Examples.Count < 24) {
            Examples.Add(text);
        }
    }

    public void Print() {
        Console.WriteLine($"nodes={MapNodes} roads={Roads} roadsWithProfile={RoadsWithProfile} roadsWithoutProfile={RoadsWithoutProfile} degenerateRoads={DegenerateRoads}");
        Console.WriteLine($"prefabs={Prefabs} placements={PrefabPlacements} missingPdd={MissingPdd} invalidMapping={InvalidMapping} connectorCurves={ConnectorCurves}");
        Console.WriteLine($"lanes road={RoadLanes} connector={ConnectorLanes} total={TotalLanes} samples={TotalSamples} zeroLength={ZeroLengthLanes} spatialCells={SpatialCells}");
        Console.WriteLine($"forbidden road={ForbiddenRoadLanes} connector={ForbiddenConnectorLanes}");
        Console.WriteLine($"  forbiddenReason road: terrain={ForbiddenByTerrain} noTraffic={ForbiddenByNoTraffic} " +
                          $"oneWayUnverified={ForbiddenByOneWayUnverified} other={ForbiddenByOther}");
        Console.WriteLine($"  forbiddenReason connector: noPort={ConnectorForbiddenNoPort} " +
                          $"continuationAmbiguous={ConnectorForbiddenContinuationAmbiguous} propagated={ConnectorForbiddenPropagated} " +
                          $"duplicate={ConnectorForbiddenDuplicate} other={ConnectorForbiddenOther}");
        Console.WriteLine($"ports unmatched={UnmatchedPorts} ambiguous={AmbiguousPorts} duplicateConnectors={DuplicateConnectors} continuations={ContinuationLinks} ambiguousContinuations={AmbiguousContinuations}");
        Console.WriteLine($"oneWay forward={OneWayForward} backward={OneWayBackward} unverified={OneWayUnverified}");
        for (int i = 0; i < LanesPerLook.Length; i++) {
            if (RoadsPerLook[i] > 0 || LanesPerLook[i] > 0 || ForbiddenLanesPerLook[i] > 0) {
                TrafficRoadProfiles.TryGet((uint)i, out var profile);
                int expected = profile.LanesPerSide == 0
                    ? 0
                    : RoadsPerLook[i] * profile.LanesPerSide * 2;
                Console.WriteLine($"  look {i,2} {profile.Notes,-20} roads={RoadsPerLook[i],4} " +
                                  $"expected={expected,5} enabled={LanesPerLook[i],5} forbidden={ForbiddenLanesPerLook[i],4} verified={profile.Verified}");
            }
        }

        for (int i = 0; i < Examples.Count; i++) {
            Console.WriteLine("  ! " + Examples[i]);
        }
    }
}

/// <summary>Bake result: the immutable graph plus its build report.</summary>
public sealed class TrafficGraphBuildResult {
    public TrafficGraphBuildResult(TrafficLaneGraph graph, TrafficGraphBuildReport report) {
        Graph = graph;
        Report = report;
    }

    public TrafficLaneGraph Graph { get; }
    public TrafficGraphBuildReport Report { get; }
}
