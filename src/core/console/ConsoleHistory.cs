using System;
using System.Collections.Generic;

namespace BusDriver.Core.Terminal;

/// <summary>Command history: 25 entries, drop-oldest when full, no de-duplication (original
/// historyline behaviour: <c>if (0x18 &lt; count)</c> remove index 0, append, recall cursor = count).</summary>
public sealed class ConsoleHistory {
    readonly List<string> _items = new();

    public ConsoleHistory(int capacity = 25) {
        Capacity = Math.Max(1, capacity);
    }

    public int Capacity { get; }
    public int Count => _items.Count;
    public int Cursor { get; private set; }
    public IReadOnlyList<string> Items => _items;

    public void Add(string line) {
        if (string.IsNullOrEmpty(line)) {
            return;
        }
        if (_items.Count >= Capacity) {
            _items.RemoveAt(0);
        }
        _items.Add(line);
        Cursor = _items.Count;
    }

    /// <summary>Recalls the previous (older) entry. Returns false at the oldest entry.</summary>
    public bool TryPrevious(out string line) {
        line = "";
        if (_items.Count == 0) {
            return false;
        }
        if (Cursor > 0) {
            Cursor--;
        }
        line = _items[Math.Clamp(Cursor, 0, _items.Count - 1)];
        return true;
    }

    /// <summary>Recalls the next (newer) entry. Returns false when the cursor is already past the
    /// newest entry (the original clamps and does not clear the line).</summary>
    public bool TryNext(out string line) {
        line = "";
        if (_items.Count == 0) {
            return false;
        }
        if (Cursor < _items.Count - 1) {
            Cursor++;
        } else {
            Cursor = _items.Count;
            return false;
        }
        line = _items[Cursor];
        return true;
    }

    public void ResetCursor() => Cursor = _items.Count;

    public void Load(IEnumerable<string> items) {
        _items.Clear();
        foreach (string item in items) {
            if (_items.Count >= Capacity) {
                _items.RemoveAt(0);
            }
            _items.Add(item ?? "");
        }
        Cursor = _items.Count;
    }

    public void Clear() {
        _items.Clear();
        Cursor = 0;
    }
}

public sealed class ConsoleCompletionResult {
    public string Replacement { get; init; } = "";
    public IReadOnlyList<string> Candidates { get; init; } = Array.Empty<string>();
    public bool HasSingleCandidate => Candidates.Count == 1;
}

/// <summary>Tab completion for command names (original historyline completion is commands-only).</summary>
public static class ConsoleCompletion {
    public static ConsoleCompletionResult Complete(string input, IEnumerable<string> candidates) {
        string prefix = input ?? "";
        var matches = new List<string>();
        foreach (string candidate in candidates) {
            if (candidate.StartsWith(prefix, StringComparison.Ordinal)) {
                matches.Add(candidate);
            }
        }
        matches.Sort(StringComparer.Ordinal);

        if (matches.Count == 0) {
            return new ConsoleCompletionResult { Replacement = prefix };
        }

        string common = matches[0];
        for (int i = 1; i < matches.Count; i++) {
            int length = 0;
            while (length < common.Length && length < matches[i].Length &&
                   common[length] == matches[i][length]) {
                length++;
            }
            common = common[..length];
        }

        return new ConsoleCompletionResult {
            Replacement = matches.Count == 1 ? matches[0] : common,
            Candidates = matches,
        };
    }
}
