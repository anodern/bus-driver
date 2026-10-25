using System;
using System.IO;

namespace BusDriver.Core.Terminal;

/// <summary>
/// Aggregate console state: log, cvars, command registry, history, windows, file resolver and host
/// services. The Godot autoload owns one session; headless tests construct their own with a fake host.
/// </summary>
public sealed class ConsoleSession {
    public ConsoleSession(IConsoleHost host) {
        Host = host ?? throw new ArgumentNullException(nameof(host));
        Cvars.RegisterDefaults();
        Executor = new ConsoleExecutor(this);
        ConsoleBuiltins.Register(this);
        Files = new ConsoleFileResolver(host.DataDirectory, "");
    }

    public IConsoleHost Host { get; }
    public ConsoleLog Log { get; } = new(256);
    public ConsoleCvarStore Cvars { get; } = new();
    public ConsoleCommandRegistry Commands { get; } = new();
    public ConsoleHistory History { get; } = new(25);
    public ConsoleWindows Windows { get; } = new();
    public ConsoleTokenizer Tokenizer { get; } = new();
    public ConsoleExecutor Executor { get; }
    public ConsoleBindings Bindings { get; } = new();

    /// <summary>Input binding backend (bind_cmd/bind_imp/unbind_*/imp_alias). Null in headless tests
    /// unless a fake is supplied.</summary>
    public IConsoleInputBindings? InputBindings { get; set; }

    public ConsoleFileResolver Files { get; private set; }
    public bool Dirty { get; private set; }

    public string ConfigPath => Files.Resolve("home/config.cfg");
    public string HistoryPath => Files.Resolve("home/.history.sii");
    public string BindingsPath => Files.Resolve("home/controls.def");
    public string AutoExecPath => Files.Resolve("home/autoexec.cfg");
    public string AutoExecGamePath => Files.Resolve("autoexec.cfg");

    public void MarkDirty() => Dirty = true;

    /// <summary>Sets up paths and loads config/history/bindings (no autoexec execution).</summary>
    public void Load(string dataDirectory, string baseDirectory) {
        Files = new ConsoleFileResolver(dataDirectory, baseDirectory);
        ConsoleConfigFile.Load(ConfigPath, Files, Cvars, Host);
        History.Load(ConsoleHistoryFile.Load(HistoryPath, Files));
        Bindings.Load(BindingsPath, Files);
        Dirty = false;
    }

    public int Execute(string line, ConsoleSource source = ConsoleSource.Programmatic, bool privileged = true) =>
        Executor.ExecuteLine(line, source, privileged);

    /// <summary>Runs /autoexec.cfg (user data directory first, then the game root), like the original
    /// module initialisation.</summary>
    public bool ExecuteAutoExec() {
        if (Files.Exists(AutoExecPath)) {
            return Executor.ExecuteFile(AutoExecPath, 0, ConsoleSource.AutoExec);
        }
        if (Files.Exists(AutoExecGamePath)) {
            return Executor.ExecuteFile(AutoExecGamePath, 0, ConsoleSource.AutoExec);
        }
        return false;
    }

    public void Register(IConsoleCommandModule module) {
        module?.Register(this);
    }

    public bool SaveConfigIfDirty() {
        if (!Dirty) {
            return false;
        }
        bool ok = ConsoleConfigFile.Save(ConfigPath, Files, Cvars);
        if (ok) {
            Dirty = false;
        }
        return ok;
    }

    public bool SaveConfig() {
        bool ok = ConsoleConfigFile.Save(ConfigPath, Files, Cvars);
        if (ok) {
            Dirty = false;
        }
        return ok;
    }

    public bool SaveHistory() => ConsoleHistoryFile.Save(HistoryPath, Files, History);

    public bool SaveBindings() => Bindings.Save(BindingsPath);

    /// <summary>True when the in-memory history changed since the last load/save (avoids rewriting
    /// the user's <c>.history.sii</c> on runs where the console was never used).</summary>
    public bool HistoryDirty { get; private set; }

    /// <summary>True when user bindings changed since the last load/save.</summary>
    public bool BindingsDirty { get; private set; }

    /// <summary>Adds a line to the history and marks it for persistence.</summary>
    public void RecordHistory(string line) {
        History.Add(line);
        HistoryDirty = true;
    }

    public void MarkHistoryDirty() => HistoryDirty = true;

    public void MarkBindingsDirty() => BindingsDirty = true;

    public void SaveAll() {
        SaveConfigIfDirty();
        if (HistoryDirty) {
            HistoryDirty = !SaveHistory() ? HistoryDirty : false;
        }
        if (BindingsDirty) {
            BindingsDirty = !SaveBindings() ? BindingsDirty : false;
        }
    }

    /// <summary>Convenience used by UI/tests: resolve the current cvars' simple display text.</summary>
    public string DescribeCvar(string name) {
        ConsoleCvar? cvar = Cvars.Find(name);
        return cvar == null ? "" : $"\"{cvar.Name}\" is:\"{cvar.Value}\"";
    }

    public string DataDirectory => Files.DataDirectory;

    internal static string QuoteForConfig(string value) => "\"" + value.Replace("\"", "\\\"") + "\"";
}
