namespace BusDriver.Smoke;

/// <summary>Headless entry points for the P2/P3 traffic simulation.</summary>
internal static class TrafficSimulationCommands {
    /// <summary>Runs the P2 simulation regression suite. Exit code 0 = PASS, 1 = FAIL.</summary>
    public static int RunTrafficSimTests() => TrafficSimulationTests.Run();

    /// <summary>Runs the wreck recovery-manoeuvre planner regression. Exit code 0 = PASS, 1 = FAIL.</summary>
    public static int RunTrafficRecoveryTests() => TrafficRecoveryPlannerTests.Run();
}
