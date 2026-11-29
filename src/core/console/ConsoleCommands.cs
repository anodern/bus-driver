using System;
using System.Collections.Generic;
using System.Linq;

namespace BusDriver.Core.Terminal;

/// <summary>Command registry equivalent to the original singly linked list (head 0x704BFC):
/// case-sensitive name lookup with first-registration-wins semantics.</summary>
public sealed class ConsoleCommandRegistry {
    readonly Dictionary<string, ConsoleCommandDefinition> _byName = new(StringComparer.Ordinal);
    readonly List<ConsoleCommandDefinition> _ordered = new();

    public IReadOnlyList<ConsoleCommandDefinition> All => _ordered;

    /// <summary>Registers a command. Duplicate names are ignored (the original registration routine
    /// silently returns when the name is already present); returns false and reports the existing
    /// definition in that case.</summary>
    public bool TryRegister(ConsoleCommandDefinition definition, out ConsoleCommandDefinition? existing) {
        existing = null;
        if (_byName.TryGetValue(definition.Name, out existing)) {
            return false;
        }
        _ordered.Add(definition);
        _byName[definition.Name] = definition;
        return true;
    }

    public ConsoleCommandDefinition Register(ConsoleCommandDefinition definition) {
        if (_byName.TryGetValue(definition.Name, out ConsoleCommandDefinition? existing)) {
            return existing;
        }
        _ordered.Add(definition);
        _byName[definition.Name] = definition;
        return definition;
    }

    /// <summary>Explicit replacement for port extensions / tests (the original has no such path).</summary>
    public ConsoleCommandDefinition RegisterOrReplace(ConsoleCommandDefinition definition) {
        if (_byName.TryGetValue(definition.Name, out ConsoleCommandDefinition? existing)) {
            int index = _ordered.IndexOf(existing);
            if (index >= 0) {
                _ordered[index] = definition;
            }
            _byName[definition.Name] = definition;
            return definition;
        }
        return Register(definition);
    }

    public bool Unregister(string name) {
        if (!_byName.Remove(name, out ConsoleCommandDefinition? existing)) {
            return false;
        }
        _ordered.Remove(existing);
        return true;
    }

    public ConsoleCommandDefinition? Find(string name) =>
        !string.IsNullOrEmpty(name) && _byName.TryGetValue(name, out ConsoleCommandDefinition? definition)
            ? definition
            : null;

    public IEnumerable<string> Names() => _ordered.Select(d => d.Name);

    public void Clear() {
        _byName.Clear();
        _ordered.Clear();
    }
}

/// <summary>Single-line executor: echo → tokenise → lookup → dispatch / cvar fallback / unknown.
/// Mirrors the original dispatcher <c>FUN_00580280</c> and line executor <c>FUN_005804B0</c>.</summary>
public sealed class ConsoleExecutor {
    readonly ConsoleSession _session;

    internal ConsoleExecutor(ConsoleSession session) {
        _session = session;
    }

    /// <summary>Maximum nested <c>exec</c> depth (the original recurses through the same line reader).</summary>
    public int MaxExecDepth { get; set; } = 8;

    /// <summary>Files bigger than this are rejected (original only rejects &gt;= 4 GiB via a 64-bit size
    /// check; the port uses a pragmatic limit).</summary>
    public long MaxExecFileBytes { get; set; } = 16L * 1024 * 1024;

    /// <summary>Exec file line length limit (original line reader uses a 1024-byte buffer).</summary>
    public int MaxExecLineLength { get; set; } = 1023;

    public int ExecuteLine(string line, ConsoleSource source = ConsoleSource.Console, bool privileged = true) {
        if (string.IsNullOrWhiteSpace(line)) {
            return -3;
        }

        line = line.TrimEnd('\r', '\n');
        if (line.Length == 0) {
            return -3;
        }

        bool echo = source is ConsoleSource.Console or ConsoleSource.ExecFile or ConsoleSource.AutoExec;
        if (echo) {
            _session.Log.Add(line, ConsoleLineType.Echo);
        }

        ConsoleTokenizer tokenizer = _session.Tokenizer;
        tokenizer.ExpandCvar = name => _session.Cvars.Find(name)?.Value;
        ConsoleTokenizeResult tokens = tokenizer.Tokenize(line, expandVariables: true);
        if (tokens.Tokens.Count == 0) {
            return -3;
        }

        ConsoleCommandDefinition? command = _session.Commands.Find(tokens.Tokens[0]);
        if (command == null) {
            return ExecuteCvarFallback(tokens.Tokens, source);
        }

        if (command.Privileged && !privileged) {
            _session.Log.Add($"[cmd] '{command.Name}' - privileged command", ConsoleLineType.Error);
            return -3;
        }

        var context = new ConsoleCommandContext(_session, command, line, tokens.Tokens, source, privileged);
        try {
            return command.Handler(context);
        } catch (Exception e) {
            _session.Log.Add($"[cmd] '{command.Name}' - exception: {e.Message}", ConsoleLineType.Error);
            CoreLog.Error($"[console] command '{command.Name}' threw: {e}");
            return -3;
        }
    }

    int ExecuteCvarFallback(IReadOnlyList<string> tokens, ConsoleSource source) {
        string name = tokens[0];
        ConsoleCvar? cvar = _session.Cvars.Find(name);
        if (cvar == null) {
            _session.Log.Add($"[cmd] '{name}' - unknown command", ConsoleLineType.Error);
            return -3;
        }

        if (tokens.Count == 1) {
            _session.Log.Add($"\"{cvar.Name}\" is:\"{cvar.Value}\"");
            return -2;
        }

        // Same config-replay gate as `uset`: a stale session-only line must not win on boot.
        if (!cvar.Saved && source == ConsoleSource.ExecFile) {
            return -2;
        }

        // The original fallback only looks at argv[1] and ignores the rest of the line.
        if (!_session.Cvars.SetString(name, tokens[1], out string error)) {
            _session.Log.Add($"[cvar] {error}", ConsoleLineType.Error);
            return -3;
        }
        // Session-only cvars (g_show_mirrors) apply in memory but never dirty config.cfg.
        if (cvar.Saved) {
            _session.MarkDirty();
        }
        return -2;
    }

    /// <summary>Executes a command file: one console command per line, <c>#</c> starts a comment,
    /// CRLF/LF both accepted, nested <c>exec</c> allowed up to <see cref="MaxExecDepth"/>.</summary>
    public bool ExecuteFile(string path, int depth = 0, ConsoleSource source = ConsoleSource.ExecFile) {
        if (depth > MaxExecDepth) {
            _session.Log.Add($"[sys] Nested exec depth exceeded ({MaxExecDepth}): {path}", ConsoleLineType.Error);
            return false;
        }

        string resolved = _session.Files.Resolve(path);
        if (!_session.Files.Exists(path)) {
            _session.Log.Add($"[sys] Failed to execute ({path}), the file does not exist.", ConsoleLineType.Error);
            return false;
        }

        string text;
        try {
            long size = _session.Files.GetLength(path);
            if (size > MaxExecFileBytes) {
                _session.Log.Add(
                    $"[sys] The command file '{path}' is bigger than we can handle: size {size}.",
                    ConsoleLineType.Error);
                return false;
            }
            text = _session.Files.ReadAllText(path);
        } catch (Exception e) {
            _session.Log.Add($"[sys] Failed to read {path}: {e.Message}", ConsoleLineType.Error);
            return false;
        }

        _session.Log.Add($"[sys] Executing {path} ...");
        foreach (string rawLine in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n')) {
            string commandLine = rawLine;
            int comment = commandLine.IndexOf('#');
            if (comment >= 0) {
                commandLine = commandLine[..comment];
            }
            commandLine = commandLine.Trim();
            if (commandLine.Length == 0) {
                continue;
            }
            if (commandLine.Length > MaxExecLineLength) {
                commandLine = commandLine[..MaxExecLineLength];
            }
            ExecuteLine(commandLine, source, privileged: true);
        }
        _ = resolved;
        return true;
    }
}
