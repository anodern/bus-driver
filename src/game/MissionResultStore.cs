using System;
using System.IO;
using BusDriver.Core.Game;
using Godot;

namespace BusDriver.Game;

/// <summary>
/// Resolves where per-mission result saves are written while the original layout is still being
/// verified, and records the final route score through the engine-independent
/// <see cref="MissionSaveStore"/>.
///
/// <para><b>Temporary save location</b>: the project/program directory (<c>res://save</c>, excluded
/// from git), overridable with <c>BUSDRIVER_SAVE_DIR</c>. The original game's
/// <c>Documents/Bus Driver/save</c> directory is never touched until the written file has been
/// verified against the original format.</para>
///
/// <para><b>Player name</b>: the original game asks the player to type a name on the mission-result
/// screen; the high-score insertion routine falls back to <c>NoName</c> when the field is empty.
/// The name is therefore supplied by the caller (HUD input) and never taken from the OS account.</para>
/// </summary>
public static class MissionResultStore {
    /// <summary>Environment override for the temporary save directory (tests / verification).</summary>
    public const string SaveDirectoryEnv = "BUSDRIVER_SAVE_DIR";

    /// <summary>Name written when the player leaves the name field empty (original default string).</summary>
    public const string DefaultPlayerName = MissionSaveStore.DefaultPlayerName;

    /// <summary>Directory used for the result saves. Temporary: never the original Documents save dir.</summary>
    public static string ResolveSaveDirectory() {
        string overrideDirectory = OS.GetEnvironment(SaveDirectoryEnv);
        if (!string.IsNullOrWhiteSpace(overrideDirectory)) {
            return overrideDirectory;
        }

        string projectRoot = ProjectSettings.GlobalizePath("res://");
        if (!string.IsNullOrWhiteSpace(projectRoot)) {
            return Path.Combine(projectRoot, "save");
        }

        return Path.Combine(OS.GetUserDataDir(), "save");
    }

    /// <summary>Trims the player-typed name and substitutes the original <c>NoName</c> default.</summary>
    public static string NormalizePlayerName(string? playerName) => MissionSaveStore.NormalizePlayerName(playerName);

    /// <summary>
    /// Loads (or creates) the mission's high-score file, inserts the score with the original rules
    /// and writes the file back. Returns false and logs the concrete reason on failure.
    /// </summary>
    public static bool TryRecordRouteResult(string missionId, string playerName, int score,
        out string savePath, out int rank) {
        savePath = "";
        rank = -1;
        try {
            var store = new MissionSaveStore(ResolveSaveDirectory());
            savePath = store.GetSavePath(missionId);
            rank = store.RecordScore(missionId, NormalizePlayerName(playerName), "", score);
            return true;
        } catch (Exception exception) {
            GD.PushError($"MissionResultStore: failed to save mission '{missionId}': {exception.Message}");
            return false;
        }
    }
}
