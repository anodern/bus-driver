using System;
using System.Collections.Generic;

namespace BusDriver.Core.Terminal;

/// <summary>Origin of a console command line. Mirrors the original dispatcher's "ctx" parameter.</summary>
public enum ConsoleSource {
    /// <summary>Typed in the console input line.</summary>
    Console,

    /// <summary>Executed from a file via <c>exec</c>.</summary>
    ExecFile,

    /// <summary>Executed from <c>/autoexec.cfg</c> during startup.</summary>
    AutoExec,

    /// <summary>Executed by an input binding (privileged flag is checked).</summary>
    Binding,

    /// <summary>Executed programmatically by tests / other C# code.</summary>
    Programmatic,
}

/// <summary>Classification of a log line. The original has no per-type colours, only prefixes;
/// the value is kept so future/port UI features can distinguish echo and error lines.</summary>
public enum ConsoleLineType {
    Normal = 0,
    Echo = 1,
    Error = 2,
}

/// <summary>One line in the console log ring buffer.</summary>
public sealed class ConsoleLine {
    public ConsoleLine(string text, ConsoleLineType type = ConsoleLineType.Normal) {
        Text = text ?? "";
        Type = type;
    }

    public string Text { get; }
    public ConsoleLineType Type { get; }
    public override string ToString() => Text;
}

/// <summary>A command handler. Matches the original <c>int handler(cmd_ctx_t*)</c> contract:
/// <c>-2</c> = handled, <c>-3</c> = failure/unknown, other values are command specific.</summary>
public delegate int ConsoleCommandHandler(ConsoleCommandContext context);

/// <summary>Runtime view of a command invocation (equivalent to the original dispatcher's ctx struct).</summary>
public sealed class ConsoleCommandContext {
    internal ConsoleCommandContext(
        ConsoleSession session,
        ConsoleCommandDefinition command,
        string rawLine,
        IReadOnlyList<string> args,
        ConsoleSource source,
        bool privileged) {
        Session = session;
        Command = command;
        RawLine = rawLine ?? "";
        Args = args ?? Array.Empty<string>();
        Source = source;
        Privileged = privileged;
    }

    public ConsoleSession Session { get; }
    public ConsoleCommandDefinition Command { get; }
    public string RawLine { get; }
    /// <summary>Tokenised arguments; <c>Args[0]</c> is the command name (the original argc includes argv[0]).</summary>
    public IReadOnlyList<string> Args { get; }
    public ConsoleSource Source { get; }
    public bool Privileged { get; }
    public int Argc => Args.Count;

    public string Arg(int index) => index >= 0 && index < Args.Count ? Args[index] : "";

    public string[] ArgsFrom(int index) {
        if (index < 0 || index >= Args.Count) {
            return Array.Empty<string>();
        }
        var result = new string[Args.Count - index];
        for (int i = 0; i < result.Length; i++) {
            result[i] = Args[i + index];
        }
        return result;
    }

    public string RestFrom(int index) {
        var parts = ArgsFrom(index);
        return parts.Length == 0 ? "" : string.Join(' ', parts);
    }
}

/// <summary>Registration record for a console command (equivalent to the original 20-byte record,
/// extended with port help metadata).</summary>
public sealed class ConsoleCommandDefinition {
    public ConsoleCommandDefinition(string name, ConsoleCommandHandler handler) {
        Name = name ?? throw new ArgumentNullException(nameof(name));
        Handler = handler ?? throw new ArgumentNullException(nameof(handler));
    }

    /// <summary>Command name (case sensitive, like the original strcmp lookup).</summary>
    public string Name { get; }

    public ConsoleCommandHandler Handler { get; }

    /// <summary>Short description shown by the port-only <c>help</c> command.</summary>
    public string Help { get; set; } = "";

    /// <summary>Usage string (original commands use the exact original text where known).</summary>
    public string Usage { get; set; } = "";

    /// <summary>When true the command can only be executed by a privileged source (console or
    /// a binding declared with <c>privileged:1</c>).</summary>
    public bool Privileged { get; set; }

    /// <summary>True for commands that are port extensions rather than original commands.</summary>
    public bool PortExtension { get; set; }

    public override string ToString() => Name;
}

/// <summary>Extensibility point: a module registers a group of commands into a session.
/// Future features (teleport, vehicle switching variants, mission jump, ...) implement this and
/// register with <see cref="DebugConsole.RegisterModule"/> / <see cref="ConsoleSession.Register"/>.</summary>
public interface IConsoleCommandModule {
    void Register(ConsoleSession session);
}

/// <summary>Input binding backend used by <c>bind_cmd</c>/<c>bind_imp</c>/<c>unbind_*</c>/<c>imp_alias</c>.
/// Implemented by the Godot layer; the core only describes the operations and original error text.</summary>
public interface IConsoleInputBindings {
    bool TryBindCommand(string trigger, string command, bool privileged, out string message);
    bool TryUnbindCommand(string trigger, out string message);
    bool TryBindImpulse(string trigger, string impulse, out string message);
    bool TryUnbindImpulse(string trigger, out string message);
    bool TryAliasImpulse(string number, string name, out string message);
}

/// <summary>Process/resource counters printed by the port's <c>mm_*</c> commands.</summary>
public readonly struct ConsoleMemoryStats {
    public ConsoleMemoryStats(long staticMemoryBytes, long managedMemoryBytes, int objectCount, int resourceCount,
        int nodeCount, string details) {
        StaticMemoryBytes = staticMemoryBytes;
        ManagedMemoryBytes = managedMemoryBytes;
        ObjectCount = objectCount;
        ResourceCount = resourceCount;
        NodeCount = nodeCount;
        Details = details ?? "";
    }

    public long StaticMemoryBytes { get; }
    public long ManagedMemoryBytes { get; }
    public int ObjectCount { get; }
    public int ResourceCount { get; }
    public int NodeCount { get; }
    public string Details { get; }
}

/// <summary>Engine services needed by original console commands. The core provides safe no-op
/// defaults so the command set is fully testable headlessly; the Godot adapter overrides them.</summary>
public interface IConsoleHost {
    /// <summary>Displayed by the console version row: <c>ver. &lt;VersionString&gt;</c>.</summary>
    string VersionString { get; }

    /// <summary>Directory used for config.cfg / .history.sii / autoexec.cfg lookups (/home).</summary>
    string DataDirectory { get; }

    bool Headless => false;

    void Quit() { }

    bool Paused => false;

    bool TogglePause(out bool paused) {
        paused = Paused;
        return false;
    }

    bool TryScreenshot(out string message) {
        message = "screenshot: not available";
        return false;
    }

    bool TryGetMemoryStats(out ConsoleMemoryStats stats) {
        stats = default;
        return false;
    }

    bool TryFlushMemory(out string message) {
        message = "mm_flush: not available";
        return false;
    }

    bool TryDefragmentMemory(out string message) {
        message = "mm_defrag: not available";
        return false;
    }

    bool TryCheckMemory(out string message) {
        message = "mm_check: not available";
        return false;
    }

    void RestartAudio() { }

    bool TryGetPhysicsInfo(out string message) {
        message = "phys_info: not available";
        return false;
    }

    bool TryGetWorldStats(out string message) {
        message = "g_info: no world provider";
        return false;
    }

    bool TryApplySun(string argument, out string message) {
        message = "g_set_sun: no environment provider";
        return false;
    }

    bool TryApplySky(string argument, out string message) {
        message = "g_set_sky: no environment provider";
        return false;
    }

    bool TryDumpBusStops(out string message) {
        message = "g_bus_stop_dump: no route/world provider";
        return false;
    }

    bool TryFindStop(string argument, out string message) {
        message = "g_find_stop: no route/world provider";
        return false;
    }

    bool TrySetWindowMode(out string message) {
        message = "g_mode: not available";
        return false;
    }

    bool TrySetMsaa(string argument, out string message) {
        message = "g_msaa: not available";
        return false;
    }

    void RebuildConsoleUi() { }
}
