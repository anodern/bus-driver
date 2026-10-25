using System;
using System.Collections.Generic;

namespace BusDriver.Core.Terminal;

/// <summary>
/// Fixed-capacity log ring. The original engine keeps a 256-entry log ring (0x704CD0) that both the
/// full console logview and the minicon render from; newest line is the last one in <see cref="Lines"/>.
/// </summary>
public sealed class ConsoleLog {
    readonly Queue<ConsoleLine> _lines = new();

    public ConsoleLog(int capacity = 256) {
        Capacity = Math.Max(1, capacity);
    }

    public int Capacity { get; }

    /// <summary>Monotonically increasing revision; UI uses it to decide when to rebuild.</summary>
    public int Revision { get; private set; }

    public int Count => _lines.Count;

    public void Add(string text, ConsoleLineType type = ConsoleLineType.Normal) {
        _lines.Enqueue(new ConsoleLine(text, type));
        while (_lines.Count > Capacity) {
            _lines.Dequeue();
        }
        Revision++;
    }

    public void Clear() {
        _lines.Clear();
        Revision++;
    }

    /// <summary>Snapshot in chronological order (oldest first).</summary>
    public List<ConsoleLine> Snapshot() => new(_lines);

    public ConsoleLine? Newest => _lines.Count == 0 ? null : _lines.Last();

    public IEnumerable<ConsoleLine> Tail(int count) {
        if (count <= 0) {
            yield break;
        }
        var all = _lines.ToArray();
        int start = Math.Max(0, all.Length - count);
        for (int i = start; i < all.Length; i++) {
            yield return all[i];
        }
    }
}

internal static class ConsoleQueueExtensions {
    public static ConsoleLine? Last(this Queue<ConsoleLine> queue) {
        if (queue.Count == 0) {
            return null;
        }
        ConsoleLine? last = null;
        foreach (ConsoleLine line in queue) {
            last = line;
        }
        return last;
    }
}
