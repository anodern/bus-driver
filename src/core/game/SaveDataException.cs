using System;

namespace BusDriver.Core.Game;

/// <summary>
/// Engine-independent save-data error (high-score/mission-result files). The message names the
/// file path and the concrete reason so loaders/tests never silently fall back to an empty table
/// when an existing save is unreadable or structurally wrong.
/// </summary>
public sealed class SaveDataException : Exception {
    /// <summary>File path involved in the failure (or the in-memory source name for text parses).</summary>
    public string Path { get; }

    public string Detail { get; }

    public SaveDataException(string path, string detail)
        : base($"任务存档错误 '{path}': {detail}") {
        Path = path;
        Detail = detail;
    }

    public SaveDataException(string path, string detail, Exception inner)
        : base($"任务存档错误 '{path}': {detail}", inner) {
        Path = path;
        Detail = detail;
    }
}
