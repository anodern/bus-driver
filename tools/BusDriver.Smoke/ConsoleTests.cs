using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BusDriver.Core;
using BusDriver.Core.Terminal;

namespace BusDriver.Smoke;

/// <summary>
/// Headless tests for the ported debug-console core (tokenizer, command registry/dispatch, cvar
/// persistence, exec files, history, completion, UI window state machine, privileged commands and the
/// extension module API). No Godot types are referenced.
/// </summary>
internal static class ConsoleTests {
    static int _checks;
    static int _failures;
    static string _root = "";

    sealed class FakeHost : IConsoleHost {
        public string VersionString => "0.1 (test)";
        public string DataDirectory { get; set; } = "";
        public bool Headless => true;
        public bool QuitCalled { get; private set; }
        public bool PausedState { get; private set; }
        public bool ScreenshotCalled { get; private set; }
        public int Sun { get; private set; } = -1;
        public int Sky { get; private set; } = -1;

        public void Quit() => QuitCalled = true;

        public bool Paused => PausedState;

        public bool TogglePause(out bool paused) {
            PausedState = !PausedState;
            paused = PausedState;
            return true;
        }

        public bool TryScreenshot(out string message) {
            ScreenshotCalled = true;
            message = "Screenshot written: 'test.png'.";
            return true;
        }

        public bool TryGetMemoryStats(out ConsoleMemoryStats stats) {
            stats = new ConsoleMemoryStats(1000, 2000, 3, 4, 5, "details");
            return true;
        }

        public bool TryGetWorldStats(out string message) {
            message = "Item count : 7\n Node count : 9";
            return true;
        }

        public bool TryApplySun(string argument, out string message) {
            Sun = int.TryParse(argument, out int v) ? v : -1;
            message = $"sun set to {Sun}";
            return true;
        }

        public bool TryApplySky(string argument, out string message) {
            Sky = int.TryParse(argument, out int v) ? v : -1;
            message = $"sky set to {Sky}";
            return true;
        }
    }

    sealed class FakeBindings : IConsoleInputBindings {
        public Dictionary<string, string> Commands { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> Impulses { get; } = new(StringComparer.OrdinalIgnoreCase);

        public bool TryBindCommand(string trigger, string command, bool privileged, out string message) {
            Commands[trigger] = command;
            message = "";
            return true;
        }

        public bool TryUnbindCommand(string trigger, out string message) {
            message = Commands.Remove(trigger) ? "" : $"unbind_cmd: Unknown trigger '{trigger}'";
            return message.Length == 0;
        }

        public bool TryBindImpulse(string trigger, string impulse, out string message) {
            Impulses[trigger] = impulse;
            message = "";
            return true;
        }

        public bool TryUnbindImpulse(string trigger, out string message) {
            message = Impulses.Remove(trigger) ? "" : $"unbind_imp: Unknown trigger '{trigger}'";
            return message.Length == 0;
        }

        public bool TryAliasImpulse(string number, string name, out string message) {
            message = "";
            return true;
        }
    }

    public static int RunStandalone() {
        _root = Path.Combine(Path.GetTempPath(), "busdriver-console-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);

        _checks = 0;
        _failures = 0;
        Console.WriteLine("=== ConsoleTests ===");
        Checked("tokenizer basics", TokenizerBasics);
        Checked("tokenizer quotes/escapes/vars", TokenizerQuotesAndVars);
        Checked("tokenizer limits", TokenizerLimits);
        Checked("command registry first-wins", RegistryFirstWins);
        Checked("echo/unknown command", EchoAndUnknown);
        Checked("cvar fallback", CvarFallback);
        Checked("uset creates dynamic cvar", UseSetCreatesCvar);
        Checked("readonly cvar rejected", ReadonlyRejected);
        Checked("privileged command", PrivilegedCommand);
        Checked("config roundtrip", ConfigRoundtrip);
        Checked("history 25 entries", HistoryCapacity);
        Checked("history recall", HistoryRecall);
        Checked("history file roundtrip", HistoryFileRoundtrip);
        Checked("exec file with comments + nesting", ExecFile);
        Checked("completion", Completion);
        Checked("ui window state machine", UiWindows);
        Checked("ui missing window message", UiMissingWindow);
        Checked("help/clear extensions", HelpAndClear);
        Checked("extension module registration", ExtensionModule);
        Checked("bind commands", BindCommands);

        try {
            Directory.Delete(_root, recursive: true);
        } catch (Exception) {
            // best effort
        }

        Console.WriteLine(_failures == 0
            ? $"ConsoleTests PASS ({_checks} checks)"
            : $"ConsoleTests FAIL ({_failures}/{_checks} checks failed)");
        return _failures == 0 ? 0 : 1;
    }

    static ConsoleSession NewSession(out FakeHost host) {
        host = new FakeHost { DataDirectory = _root };
        var session = new ConsoleSession(host);
        session.Load(_root, "");
        session.InputBindings = new FakeBindings();
        return session;
    }

    static void TokenizerBasics() {
        var tokenizer = new ConsoleTokenizer();
        var result = tokenizer.Tokenize("echo  hello\tworld", expandVariables: false);
        Check(result.Tokens.Count == 3, "3 tokens");
        Check(result.Tokens[0] == "echo" && result.Tokens[1] == "hello" && result.Tokens[2] == "world", "token text");
        Check(tokenizer.Tokenize("", false).Tokens.Count == 0, "empty line");
    }

    static void TokenizerQuotesAndVars() {
        var tokenizer = new ConsoleTokenizer {
            ExpandCvar = name => name == "g_console" ? "1" : null,
        };
        var result = tokenizer.Tokenize("echo \"a b\" 'c d' e\\ f $g_console ${g_console} $missing", true);
        Check(result.Tokens.Count == 6, $"6 tokens, got {result.Tokens.Count}");
        Check(result.Tokens[1] == "a b", "double quoted");
        Check(result.Tokens[2] == "c d", "single quoted");
        Check(result.Tokens[3] == "e f", "escaped space");
        Check(result.Tokens[4] == "1" && result.Tokens[5] == "1", "cvar expansion");
        Check(!result.Tokens.Contains(""), "unknown cvar expands to nothing (no empty token)");
    }

    static void TokenizerLimits() {
        var tokenizer = new ConsoleTokenizer();
        string line = string.Join(' ', Enumerable.Repeat("x", 200));
        var result = tokenizer.Tokenize(line, false);
        Check(result.Tokens.Count == ConsoleTokenizer.MaxTokens, "token cap");
        Check(result.Truncated, "truncated flag");

        var quote = new ConsoleTokenizer().Tokenize("\"unterminated", false);
        Check(quote.UnterminatedQuote, "unterminated quote flag");
    }

    static void RegistryFirstWins() {
        var registry = new ConsoleCommandRegistry();
        var first = new ConsoleCommandDefinition("x", _ => -2);
        var second = new ConsoleCommandDefinition("x", _ => -3);
        Check(registry.TryRegister(first, out _), "first register");
        Check(!registry.TryRegister(second, out ConsoleCommandDefinition? existing) && existing == first, "duplicate rejected");
        Check(registry.Find("x") == first, "lookup first");
        registry.RegisterOrReplace(second);
        Check(registry.Find("x") == second, "replace");
    }

    static void EchoAndUnknown() {
        ConsoleSession session = NewSession(out _);
        int code = session.Execute("echo hello", ConsoleSource.Console);
        Check(code == -2, "echo code");
        Check(session.Log.Snapshot().Any(l => l.Text == "hello"), "echo logged");

        code = session.Execute("nosuchcmd", ConsoleSource.Console);
        Check(code == -3, "unknown code");
        Check(session.Log.Snapshot().Any(l => l.Text == "[cmd] 'nosuchcmd' - unknown command"), "unknown text");
    }

    static void CvarFallback() {
        ConsoleSession session = NewSession(out _);
        session.Execute("g_console", ConsoleSource.Console);
        Check(session.Log.Snapshot().Any(l => l.Text == "\"g_console\" is:\"0\""), "prints cvar value");
        session.Execute("g_console 1", ConsoleSource.Console);
        Check(session.Cvars.GetInt("g_console") == 1, "assignment");
    }

    static void UseSetCreatesCvar() {
        ConsoleSession session = NewSession(out _);
        session.Execute("uset port_test 7", ConsoleSource.Console);
        Check(session.Cvars.Find("port_test")?.Value == "7", "created");
        session.Execute("port_test", ConsoleSource.Console);
        Check(session.Log.Snapshot().Any(l => l.Text == "\"port_test\" is:\"7\""), "reads back");
        Check(session.Execute("uset onlyone", ConsoleSource.Console) == -2, "usage path");
        Check(session.Log.Snapshot().Any(l => l.Text == "uset : wrong param count"), "usage text");
    }

    static void ReadonlyRejected() {
        ConsoleSession session = NewSession(out _);
        ConsoleCvar? sysInfo = session.Cvars.Find("sys_info");
        Check(sysInfo is { ReadOnly: true }, "sys_info readonly");
        session.Execute("uset sys_info hello", ConsoleSource.Console);
        Check(sysInfo!.Value != "hello", "not changed");
    }

    static void PrivilegedCommand() {
        ConsoleSession session = NewSession(out _);
        session.Commands.Register(new ConsoleCommandDefinition("secret", _ => -2) { Privileged = true });
        Check(session.Execute("secret", ConsoleSource.Console, privileged: true) == -2, "console is privileged");
        Check(session.Execute("secret", ConsoleSource.Binding, privileged: false) == -3, "binding without flag");
        Check(session.Log.Snapshot().Any(l => l.Text.Contains("privileged")), "denied text");
    }

    static void ConfigRoundtrip() {
        _ = NewSession(out _); // creates nothing
        var host = new FakeHost { DataDirectory = _root };
        var session = new ConsoleSession(host);
        session.Load(_root, "");
        session.Execute("uset g_console 1", ConsoleSource.Console);
        session.Execute("uset port_test 9", ConsoleSource.Console);
        Check(session.SaveConfig(), "save");
        Check(File.Exists(Path.Combine(_root, "config.cfg")), "file exists");
        string text = File.ReadAllText(Path.Combine(_root, "config.cfg"));
        Check(text.StartsWith("# prism3d variable config data"), "header");
        Check(text.Contains("uset g_console \"1\""), "g_console written");
        Check(text.Contains("uset port_test \"9\""), "dynamic cvar written");

        var host2 = new FakeHost { DataDirectory = _root };
        var session2 = new ConsoleSession(host2);
        session2.Load(_root, "");
        Check(session2.Cvars.GetInt("g_console") == 1, "reloaded g_console");
        Check(session2.Cvars.Find("port_test")?.Value == "9", "reloaded dynamic cvar");
    }

    static void HistoryCapacity() {
        var history = new ConsoleHistory(25);
        for (int i = 0; i < 30; i++) {
            history.Add("cmd" + i);
        }
        Check(history.Count == 25, "capacity");
        Check(history.Items[0] == "cmd5" && history.Items[^1] == "cmd29", "drop oldest");
        history.Add("cmd29");
        Check(history.Count == 25 && history.Items[^1] == "cmd29", "no dedup");
    }

    static void HistoryRecall() {
        var history = new ConsoleHistory(25);
        history.Add("a");
        history.Add("b");
        Check(history.TryPrevious(out string first) && first == "b", "previous newest");
        Check(history.TryPrevious(out string second) && second == "a", "previous older");
        Check(history.TryPrevious(out string third) && third == "a", "clamped oldest");
        Check(history.TryNext(out string next) && next == "b", "next newer");
        Check(!history.TryNext(out _), "past newest");
    }

    static void HistoryFileRoundtrip() {
        string path = Path.Combine(_root, ".history.sii");
        var files = new ConsoleFileResolver(_root, "");
        var history = new ConsoleHistory(25);
        history.Add("edit bus1");
        history.Add("quit");
        Check(ConsoleHistoryFile.Save(path, files, history), "save");
        var loaded = new ConsoleHistory(25);
        loaded.Load(ConsoleHistoryFile.Load(path, files));
        Check(loaded.Count == 2 && loaded.Items[0] == "edit bus1" && loaded.Items[1] == "quit", "load");
    }

    static void ExecFile() {
        ConsoleSession session = NewSession(out _);
        string file = Path.Combine(_root, "test.cfg");
        string consolePath = file.Replace('\\', '/');
        File.WriteAllText(file, "# comment\necho first\n  echo   second  \n");
        int code = session.Execute($"exec {consolePath}", ConsoleSource.Console);
        Check(code == -2, "exec code");
        var texts = session.Log.Snapshot().Select(l => l.Text).ToList();
        Check(texts.Contains("first") && texts.Contains("second"), "executed file lines");
        Check(texts.Any(t => t.StartsWith("[sys] Executing")), "executing message");
        Check(!texts.Any(t => t.StartsWith("exec /")), "exec line echo");

        Check(session.Execute($"exec {Path.Combine(_root, "missing.cfg").Replace('\\', '/')}", ConsoleSource.Console) == -2, "missing exec still -2");
        Check(session.Log.Snapshot().Any(l => l.Text.Contains("does not exist")), "missing message");
    }

    static void Completion() {
        ConsoleCompletionResult unique = ConsoleCompletion.Complete("ech", new[] { "echo", "exec", "quit" });
        Check(unique.HasSingleCandidate && unique.Replacement == "echo", "unique");

        ConsoleCompletionResult multiple = ConsoleCompletion.Complete("e", new[] { "echo", "exec", "quit" });
        Check(multiple.Candidates.Count == 2 && multiple.Replacement == "e", "common prefix e");
        Check(ConsoleCompletion.Complete("zzz", new[] { "echo" }).Candidates.Count == 0, "no match");
    }

    static void UiWindows() {
        ConsoleSession session = NewSession(out _);
        var window = new FakeWindow("console", "system_02");
        session.Windows.Add(window);

        session.Execute("ui s console:system_02", ConsoleSource.Console);
        Check(window.Visible, "show");
        session.Execute("ui h console:system_02", ConsoleSource.Console);
        Check(!window.Visible, "hide");
        session.Execute("ui t console:system_02", ConsoleSource.Console);
        Check(window.Visible, "toggle on");
        session.Execute("ui t console:system_02", ConsoleSource.Console);
        Check(!window.Visible, "toggle off");
        session.Execute("ui ?", ConsoleSource.Console);
        Check(session.Log.Snapshot().Any(l => l.Text.Contains("ui command[")), "usage block");
        session.Execute("ui tz console:system_02", ConsoleSource.Console);
        Check(session.Log.Snapshot().Any(l => l.Text.Contains("not recognized")), "bad flag");
    }

    static void UiMissingWindow() {
        ConsoleSession session = NewSession(out _);
        session.Execute("ui t console:system_02", ConsoleSource.Console);
        Check(session.Log.Snapshot().Any(l =>
            l.Text == "[ui] (t) console:system_02 could not be created/found"), "toggle missing message");
        session.Execute("ui h console:system_02", ConsoleSource.Console);
        Check(session.Log.Snapshot().Any(l => l.Text.Contains("[ui] (h)")), "hide missing message");
        session.Execute("ui i console:system_02", ConsoleSource.Console);
        Check(session.Log.Snapshot().Any(l => l.Text.Contains("[ui] (i)")), "insert message");
    }

    static void HelpAndClear() {
        ConsoleSession session = NewSession(out _);
        session.Execute("help", ConsoleSource.Console);
        Check(session.Log.Snapshot().Any(l => l.Text.StartsWith("commands (")), "help list");
        session.Execute("help exec", ConsoleSource.Console);
        Check(session.Log.Snapshot().Any(l => l.Text.Contains("usage: exec")), "help detail");
        session.Execute("clear", ConsoleSource.Console);
        Check(session.Log.Count == 0, "clear");
    }

    sealed class TestModule : IConsoleCommandModule {
        public int Calls { get; private set; }

        public void Register(ConsoleSession session) {
            session.Commands.Register(new ConsoleCommandDefinition("testmod", _ => {
                Calls++;
                return -2;
            }) { PortExtension = true });
        }
    }

    static void ExtensionModule() {
        ConsoleSession session = NewSession(out _);
        var module = new TestModule();
        session.Register(module);
        Check(session.Execute("testmod", ConsoleSource.Console) == -2, "module command runs");
        Check(module.Calls == 1, "module call counted");

        session.Commands.Register(new ConsoleCommandDefinition("testext", _ => -2));
        Check(session.Execute("testext", ConsoleSource.Console) == -2, "runtime registration");
    }

    static void BindCommands() {
        ConsoleSession session = NewSession(out FakeHost _);
        var bindings = (FakeBindings)session.InputBindings!;
        session.Execute("bind_cmd f2 \"ui t console:system_02\" 1", ConsoleSource.Console);
        Check(bindings.Commands.TryGetValue("f2", out string? command) && command == "ui t console:system_02", "bound");
        session.Execute("unbind_cmd f2", ConsoleSource.Console);
        Check(!bindings.Commands.ContainsKey("f2"), "unbound");
        session.Execute("bind_imp f3 door_toggle", ConsoleSource.Console);
        Check(bindings.Impulses.TryGetValue("f3", out string? impulse) && impulse == "door_toggle", "impulse");
        session.Execute("bind_cmd f2", ConsoleSource.Console);
        Check(session.Log.Snapshot().Any(l => l.Text.StartsWith("bind_cmd: Bad args.")), "usage");
    }

    sealed class FakeWindow : IConsoleWindow {
        public FakeWindow(string name, string className) {
            Name = name;
            ClassName = className;
        }

        public string Name { get; }
        public string ClassName { get; }
        public bool Exists => true;
        public bool Visible { get; private set; }

        public bool Create(string uiScript, out string message) {
            message = "";
            return false;
        }

        public bool Show(out string message) {
            Visible = true;
            message = "";
            return true;
        }

        public bool Hide(out string message) {
            Visible = false;
            message = "";
            return true;
        }

        public bool Command(string component, IReadOnlyList<string> arguments, out string message) {
            message = "";
            return false;
        }
    }

    static void Checked(string name, Action action) {
        try {
            action();
            _checks++;
            Console.WriteLine($"  ok   {name}");
        } catch (Exception e) {
            _failures++;
            _checks++;
            Console.Error.WriteLine($"  FAIL {name}: {e.Message}");
        }
    }

    static void Check(bool condition, string message) {
        if (!condition) {
            throw new InvalidOperationException(message);
        }
    }
}
