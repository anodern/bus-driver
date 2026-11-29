using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace BusDriver.Core.Terminal;

/// <summary>
/// Map-editor console host contract used by the <c>edit</c> command (and the port-extension
/// <c>editor</c> command module).
///
/// <para>The interface is defined in core (instead of <c>src/console/hosts</c>) because
/// <see cref="ConsoleBuiltins"/> is compiled into the headless <c>BusDriver.Smoke</c> project, which
/// only links <c>src/core/**</c>; a host type in the Godot layer would not resolve there. The Godot
/// editor scene implements it and publishes the active instance through
/// <see cref="MapEditorConsoleBridge"/> (set by <c>DebugConsole.RegisterMapEditorHost</c>).</para>
///
/// <para>没有编辑器宿主时，<c>edit</c> 先询问全局 <see cref="IMapEditorLauncher"/>（Godot 自动加载
/// <c>DebugConsole</c> 注册，负责切换到编辑器场景）；无启动器时（无头工具）保持原版行为，打印
/// <c>edit: not implemented in this port</c> 并返回 -2。</para>
/// </summary>
public interface IMapEditorConsoleHost {
    /// <summary>Current VFS map path (e.g. <c>/map/test-default.mbd</c>).</summary>
    string CurrentMap { get; }

    /// <summary>True when the open document has unsaved edits.</summary>
    bool IsDirty { get; }

    /// <summary>
    /// Enters/reloads the editor. <paramref name="mapArgument"/> empty = reload the open map;
    /// otherwise open that map (name or <c>/map/...mbd</c> path).
    /// </summary>
    bool EnterEditor(string mapArgument, out string message);

    bool SaveMap(out string message);

    bool ReloadMap(out string message);

    bool SelectOrigin(uint originIndex, out string message);

    bool SetStartPositionFromSelection(out string message);

    bool SetEditorCameraFromViewport(out string message);

    bool Undo(out string message);

    bool Redo(out string message);

    /// <summary>Multi-line editor state (<c>editor info</c>).</summary>
    string DescribeState();
}

/// <summary>Process-wide bridge that publishes the active <see cref="IMapEditorConsoleHost"/>.</summary>
public static class MapEditorConsoleBridge {
    /// <summary>Active editor host, or null when no editor scene is loaded.</summary>
    public static IMapEditorConsoleHost? Current { get; set; }
}

/// <summary>
/// Global fallback for the <c>edit</c> command: enters the map editor when no editor scene is loaded.
///
/// <para>Defined in core for the same reason as <see cref="IMapEditorConsoleHost"/> (the headless
/// <c>BusDriver.Smoke</c> project links <c>src/core/**</c> only). The Godot layer registers a launcher
/// on the autoload (<c>DebugConsole.Initialize</c>) that switches the current scene to the editor and
/// hands it the requested map; headless tools leave the bridge empty and keep the legacy
/// <c>edit: not implemented in this port</c> line.</para>
/// </summary>
public interface IMapEditorLauncher {
    /// <summary>
    /// Tries to enter the editor, optionally with <paramref name="mapArgument"/> (empty = editor default).
    /// Returns true when the entry was accepted (the scene switch is then already queued). A false result
    /// with an empty message means "not available here" (the command keeps the legacy fallback); a false
    /// result with a message is a user-visible failure.
    /// </summary>
    bool TryOpenEditor(string mapArgument, out string message);
}

/// <summary>Process-wide bridge that publishes the global <see cref="IMapEditorLauncher"/>.</summary>
public static class MapEditorLauncherBridge {
    /// <summary>Global editor launcher, or null in headless tools / before the autoload initializes.</summary>
    public static IMapEditorLauncher? Current { get; set; }
}

/// <summary>
/// Original console commands + a few port extensions. Every command returns the original-style int
/// code: -2 handled, -3 failure/unknown. Strings used by the original are copied verbatim where the
/// recon documented them.
/// </summary>
public static class ConsoleBuiltins {
    public static void Register(ConsoleSession session) {
        ConsoleCommandRegistry commands = session.Commands;

        commands.Register(Spec("exec",
            ctx => Exec(ctx),
            help: "Execute commands in files",
            usage: "exec filename1 [filename2 [filename3 ...]]"));
        commands.Register(Spec("echo", ctx => {
            if (ctx.Argc > 1) {
                ctx.Session.Log.Add(ctx.Arg(1));
            }
            return -2;
        }, help: "Print the first argument to the console log", usage: "echo <text>"));

        // The original `set` and `s_info` handlers are the same empty stub (mov eax,-2; ret).
        commands.Register(Spec("set", _ => -2, help: "Original stub - does nothing"));
        commands.Register(Spec("s_info", _ => -2, help: "Original stub - does nothing"));

        commands.Register(Spec("uset", ctx => UseSet(ctx),
            help: "Set a cvar and persist it to config.cfg",
            usage: "uset <name> <value>"));

        commands.Register(Spec("ui", ctx => Ui(ctx),
            help: "UI window command (show/hide/toggle/insert/remove/command)",
            usage: "ui command[[:flags] name[:class] [\"parameters\"]]"));

        commands.Register(Spec("bind_cmd", ctx => BindCommand(ctx),
            help: "Bind a trigger key to a console command",
            usage: "bind_cmd trigger_name command [privileged]"));
        commands.Register(Spec("unbind_cmd", ctx => UnbindCommand(ctx),
            help: "Remove a command binding", usage: "unbind_cmd trigger_name"));
        commands.Register(Spec("bind_imp", ctx => BindImpulse(ctx),
            help: "Bind a trigger key to an existing game action (port adaptation)",
            usage: "bind_imp trigger_name impulse_name"));
        commands.Register(Spec("unbind_imp", ctx => UnbindImpulse(ctx),
            help: "Remove an impulse binding", usage: "unbind_imp trigger_name"));
        commands.Register(Spec("imp_alias", ctx => AliasImpulse(ctx),
            help: "Rename an impulse alias (port adaptation)", usage: "imp_alias number name"));

        // Engine/game shell commands (original queue 1 - the port executes them immediately on the
        // calling (main) thread).
        commands.Register(Spec("quit", ctx => {
            ctx.Session.Host.Quit();
            return -2;
        }, help: "Quit the game"));
        commands.Register(Spec("exit", ctx => {
            ctx.Session.Host.Quit();
            return -2;
        }, help: "Quit the game"));
        commands.Register(Spec("pause", ctx => {
            if (ctx.Session.Host.TogglePause(out bool paused)) {
                ctx.Session.Log.Add($"[sys] pause: {(paused ? "paused" : "resumed")}");
                return -2;
            }
            ctx.Session.Log.Add("[sys] pause: not available");
            return -3;
        }, help: "Pause/resume the game (original binding: privileged)", privileged: true));
        commands.Register(Spec("screenshot", ctx => {
            if (ctx.Session.Host.TryScreenshot(out string message)) {
                ctx.Session.Log.Add(message);
                return -2;
            }
            ctx.Session.Log.Add(message, ConsoleLineType.Error);
            return -3;
        }, help: "Save a screenshot to /home/screenshot/bus_%05u.png"));
        commands.Register(Spec("map", ctx => NotInPort(ctx, "map"), help: "Original: load a map (not in port)"));
        commands.Register(Spec("preview", ctx => NotInPort(ctx, "preview"), help: "Original: preview (not in port)"));
        commands.Register(Spec("edit", ctx => Edit(ctx),
            help: "Enter/reload the map editor (switches to the editor scene when needed)",
            usage: "edit [map]"));
        commands.Register(Spec("g_path", ctx => NotInPort(ctx, "g_path"), help: "Original: render path (not in port)"));
        commands.Register(Spec("g_mode", ctx => {
            if (ctx.Session.Host.TrySetWindowMode(out string message)) {
                ctx.Session.Log.Add(message);
                return -2;
            }
            ctx.Session.Log.Add(message, ConsoleLineType.Error);
            return -3;
        }, help: "Toggle fullscreen/windowed (port)"));
        commands.Register(Spec("g_msaa", ctx => {
            string arg = ctx.Argc > 1 ? ctx.Arg(1) : "";
            if (ctx.Session.Host.TrySetMsaa(arg, out string message)) {
                ctx.Session.Log.Add(message);
                return -2;
            }
            ctx.Session.Log.Add(message, ConsoleLineType.Error);
            return -3;
        }, help: "Set MSAA: g_msaa 0|2|4|8", usage: "g_msaa <0|2|4|8>"));
        commands.Register(Spec("g_ui_recache", ctx => {
            ctx.Session.Host.RebuildConsoleUi();
            ctx.Session.Log.Add("[ui] UI recached");
            return -2;
        }, help: "Rebuild console UI resources (port)"));

        // Memory debug commands (mm_*). The port reports Godot/OS counters instead of the original
        // Prism memory server.
        commands.Register(Spec("mm_dump", ctx => MmDump(ctx), help: "Dump memory/object/resource counters",
            usage: "mm_dump [?bim] (help, blocks, items, mlru) [c] (children)"));
        commands.Register(Spec("mm_sys", ctx => MmSys(ctx), help: "Print system memory usage"));
        commands.Register(Spec("mm_flush", ctx => MemoryOp(ctx, host => host.TryFlushMemory(out _)), "Flush memory pools"));
        commands.Register(Spec("mm_defrag", ctx => MemoryOp(ctx, host => host.TryDefragmentMemory(out _)), "Defragment memory pools"));
        commands.Register(Spec("mm_check", ctx => MemoryOp(ctx, host => host.TryCheckMemory(out _)), "Check memory integrity"));

        commands.Register(Spec("s_restart", ctx => {
            ctx.Session.Host.RestartAudio();
            ctx.Session.Log.Add("[snd] audio restarted");
            return -2;
        }, help: "Restart the audio device (port: reapply s_* bus state)"));

        // World/game debug commands. Providers are supplied by scenes (MapDrive/RouteDrive).
        commands.Register(Spec("g_info", ctx => HostMessage(ctx, h => h.TryGetWorldStats(out _), h => {
            h.TryGetWorldStats(out string m);
            return m;
        }), help: "Print world item/node/chunk statistics"));
        commands.Register(Spec("g_set_sun", ctx => HostMessage(ctx, h => h.TryApplySun(ctx.Arg(1), out _),
            h => { h.TryApplySun(ctx.Arg(1), out string m); return m; }), help: "Switch sun preset: g_set_sun <index>",
            usage: "g_set_sun <index>"));
        commands.Register(Spec("g_set_sky", ctx => HostMessage(ctx, h => h.TryApplySky(ctx.Arg(1), out _),
            h => { h.TryApplySky(ctx.Arg(1), out string m); return m; }), help: "Switch sky preset: g_set_sky <index>",
            usage: "g_set_sky <index>"));
        commands.Register(Spec("g_bus_stop_dump", ctx => HostMessage(ctx, h => h.TryDumpBusStops(out _),
            h => { h.TryDumpBusStops(out string m); return m; }), help: "Dump bus stops of the loaded route/map"));
        commands.Register(Spec("g_find_stop", ctx => HostMessage(ctx, h => h.TryFindStop(ctx.Arg(1), out _),
            h => { h.TryFindStop(ctx.Arg(1), out string m); return m; }), help: "Find a bus stop by id",
            usage: "g_find_stop <id>"));
        commands.Register(Spec("g_sel_dist", ctx => NotInPort(ctx, "g_sel_dist"), help: "Original world selection tool (not in port)"));
        commands.Register(Spec("g_sel_type", ctx => NotInPort(ctx, "g_sel_type"), help: "Original world selection tool (not in port)"));
        commands.Register(Spec("g_item_count", ctx => NotInPort(ctx, "g_item_count"), help: "Original world selection tool (not in port)"));
        commands.Register(Spec("phys_info", ctx => HostMessage(ctx, h => h.TryGetPhysicsInfo(out _),
            h => { h.TryGetPhysicsInfo(out string m); return m; }), help: "Print physics/engine information"));

        // Port extensions.
        commands.Register(Spec("help", ctx => Help(ctx), help: "List commands or show command help",
            usage: "help [command]", portExtension: true));
        commands.Register(Spec("clear", ctx => {
            ctx.Session.Log.Clear();
            return -2;
        }, help: "Clear the console log (port)", portExtension: true));
    }

    static ConsoleCommandDefinition Spec(string name, ConsoleCommandHandler handler, string help = "",
        string usage = "", bool privileged = false, bool portExtension = false) =>
        new(name, handler) {
            Help = help,
            Usage = usage,
            Privileged = privileged,
            PortExtension = portExtension,
        };

    static int Exec(ConsoleCommandContext ctx) {
        if (ctx.Argc < 2) {
            ctx.Session.Log.Add("Execute commands in files : exec filename1 [filename2 [filename3 ...]]");
            return -2;
        }
        for (int i = 1; i < ctx.Argc; i++) {
            ctx.Session.Executor.ExecuteFile(ctx.Arg(i));
        }
        return -2;
    }

    static int UseSet(ConsoleCommandContext ctx) {
        if (ctx.Argc != 3) {
            ctx.Session.Log.Add("uset : wrong param count");
            return -2;
        }
        string name = ctx.Arg(1);
        string value = ctx.Arg(2);
        ConsoleCvar? cvar = ctx.Session.Cvars.Find(name);
        if (cvar != null) {
            // base/autoexec.cfg replays `exec /home/config.cfg` as console lines on every boot. A
            // session-only cvar (g_show_mirrors) must not be restored by that replay, otherwise an old
            // F9-written value overrides the default again. Explicit interactive `uset` still works.
            if (!cvar.Saved && ctx.Source == ConsoleSource.ExecFile) {
                return -2;
            }
            if (!ctx.Session.Cvars.SetString(name, value, out string error)) {
                ctx.Session.Log.Add($"[cvar] {error}", ConsoleLineType.Error);
                return -3;
            }
        } else {
            // Original uset would create a shadow cvar; the port keeps it persistent so tunables
            // created by console commands survive a restart.
            cvar = ctx.Session.Cvars.GetOrCreate(name, value);
            cvar.Value = value;
            cvar.Modified = true;
        }
        // Session-only cvars apply to this session only and must not dirty config.cfg.
        if (cvar.Saved) {
            ctx.Session.MarkDirty();
        }
        return -2;
    }

    static int Ui(ConsoleCommandContext ctx) {
        if (ctx.Argc < 2) {
            PrintUiUsage(ctx.Session);
            return -2;
        }
        string verbToken = ctx.Arg(1);
        if (verbToken == "?") {
            PrintUiUsage(ctx.Session);
            return -2;
        }

        char verb = verbToken[0];
        string flags = "";
        string target = "";
        if (verbToken.Length > 1) {
            string rest = verbToken[1..];
            int colon = rest.IndexOf(':');
            if (colon >= 0) {
                flags = rest[..colon];
                target = rest[(colon + 1)..];
            } else {
                flags = rest;
            }
        }
        if (target.Length == 0 && ctx.Argc > 2) {
            target = ctx.Arg(2);
        }
        if (target.Length == 0) {
            PrintUiUsage(ctx.Session);
            return -2;
        }

        // Validate flags like the original (only known flag characters are accepted).
        foreach (char flag in flags) {
            if ("vlmfetb".IndexOf(flag) < 0) {
                ctx.Session.Log.Add($"[ui] command flag '{flag}' not recognized", ConsoleLineType.Error);
                return -2;
            }
        }

        string name = target;
        string className = "";
        int colonIndex = target.IndexOf(':');
        if (colonIndex >= 0) {
            name = target[..colonIndex];
            className = target[(colonIndex + 1)..];
        }

        string label = className.Length > 0 ? $"{name}:{className}" : name;
        IConsoleWindow? window = ctx.Session.Windows.Find(name, className);

        switch (verb) {
            case 's':
                if (window == null) {
                    ctx.Session.Log.Add($"[ui] (s) {label} could not be created/found", ConsoleLineType.Error);
                    return -2;
                }
                if (window.Show(out string showMessage)) {
                    return -2;
                }
                ctx.Session.Log.Add(showMessage, ConsoleLineType.Error);
                return -2;
            case 'h':
                if (window == null) {
                    ctx.Session.Log.Add($"[ui] (h) {label} was not found", ConsoleLineType.Error);
                    return -2;
                }
                if (window.Hide(out string hideMessage)) {
                    return -2;
                }
                ctx.Session.Log.Add(hideMessage, ConsoleLineType.Error);
                return -2;
            case 't':
                if (window == null) {
                    // The original prints this exact text when the window does not exist and no
                    // ui_script parameter can create it (g_console=0 path).
                    ctx.Session.Log.Add($"[ui] (t) {label} could not be created/found", ConsoleLineType.Error);
                    return -2;
                }
                bool ok = window.Visible ? window.Hide(out string message) : window.Show(out message);
                if (!ok) {
                    ctx.Session.Log.Add(message, ConsoleLineType.Error);
                }
                return -2;
            case 'i':
                if (window != null) {
                    ctx.Session.Log.Add($"[ui] (i) {label} already exists", ConsoleLineType.Error);
                    return -2;
                }
                string script = ctx.Argc > 3 ? ctx.Arg(3) : (target.Length > 0 ? "" : "");
                if (window == null) {
                    ctx.Session.Log.Add($"[ui] (i) {label} could not be created/found", ConsoleLineType.Error);
                }
                _ = script;
                return -2;
            case 'r':
                if (window == null) {
                    ctx.Session.Log.Add($"[ui] (r) {label} does not exist", ConsoleLineType.Error);
                    return -2;
                }
                ctx.Session.Log.Add($"[ui] (r) {label}: removing windows is not supported in this port", ConsoleLineType.Error);
                return -2;
            case 'c': {
                if (window == null) {
                    ctx.Session.Log.Add($"[ui] (c) {label} does not exist", ConsoleLineType.Error);
                    return -2;
                }
                string component = ctx.Argc > 2 ? ctx.Arg(2) : "";
                var arguments = ctx.ArgsFrom(3);
                if (window.Command(component, arguments, out string commandMessage)) {
                    return -2;
                }
                ctx.Session.Log.Add(commandMessage, ConsoleLineType.Error);
                return -2;
            }
            default:
                PrintUiUsage(ctx.Session);
                return -2;
        }
    }

    static void PrintUiUsage(ConsoleSession session) {
        session.Log.Add("[ui] bad command arguments");
        session.Log.Add("ui command[[:flags] name[:class] [\"parameters\"]]");
        session.Log.Add("  's'(how)    - shows a window. Parameters [ui_script [left=0 bottom=0]]");
        session.Log.Add("  'h'(ide)    - hides a window");
        session.Log.Add("  't'(oggle)  - toggles window. For parameters see 's'");
        session.Log.Add("  'i'(nsert)  - inserts a window. For parameters see 's'");
        session.Log.Add("  'r'(emove)  - removes a window");
        session.Log.Add("  'c'(ommand) - commands ui component. Parameters [component_name parameters]");
        session.Log.Add("flags: 'v'(iew) 'l'(ock 0) 'm'(odular) 'f'(ocus 0) 'e'(vfiltr) 't'(opmost) 'b'(ottomm)");
    }

    static int BindCommand(ConsoleCommandContext ctx) {
        if (ctx.Session.InputBindings == null) {
            ctx.Session.Log.Add("[inp] input bindings are not available", ConsoleLineType.Error);
            return -3;
        }
        if (ctx.Argc < 3) {
            ctx.Session.Log.Add("bind_cmd: Bad args. Usage: bind_cmd trigger_name command [privileged]");
            return -2;
        }
        bool privileged = ctx.Argc > 3 && int.TryParse(ctx.Arg(3), out int p) && p != 0;
        if (!ctx.Session.InputBindings.TryBindCommand(ctx.Arg(1), ctx.Arg(2), privileged, out string message)) {
            ctx.Session.Log.Add(message, ConsoleLineType.Error);
            return -3;
        }
        return -2;
    }

    static int UnbindCommand(ConsoleCommandContext ctx) {
        if (ctx.Session.InputBindings == null) {
            ctx.Session.Log.Add("[inp] input bindings are not available", ConsoleLineType.Error);
            return -3;
        }
        if (ctx.Argc < 2) {
            ctx.Session.Log.Add("unbind_cmd: Bad args. Usage: unbind_cmd trigger_name");
            return -2;
        }
        if (!ctx.Session.InputBindings.TryUnbindCommand(ctx.Arg(1), out string message)) {
            ctx.Session.Log.Add(message, ConsoleLineType.Error);
            return -3;
        }
        return -2;
    }

    static int BindImpulse(ConsoleCommandContext ctx) {
        if (ctx.Session.InputBindings == null) {
            ctx.Session.Log.Add("[inp] input bindings are not available", ConsoleLineType.Error);
            return -3;
        }
        if (ctx.Argc < 3) {
            ctx.Session.Log.Add("bind_imp: Bad args. Usage: bind_imp trigger_name impulse_name");
            return -2;
        }
        if (!ctx.Session.InputBindings.TryBindImpulse(ctx.Arg(1), ctx.Arg(2), out string message)) {
            ctx.Session.Log.Add(message, ConsoleLineType.Error);
            return -3;
        }
        return -2;
    }

    static int UnbindImpulse(ConsoleCommandContext ctx) {
        if (ctx.Session.InputBindings == null) {
            ctx.Session.Log.Add("[inp] input bindings are not available", ConsoleLineType.Error);
            return -3;
        }
        if (ctx.Argc < 2) {
            ctx.Session.Log.Add("unbind_imp: Bad args. Usage: unbind_imp trigger_name");
            return -2;
        }
        if (!ctx.Session.InputBindings.TryUnbindImpulse(ctx.Arg(1), out string message)) {
            ctx.Session.Log.Add(message, ConsoleLineType.Error);
            return -3;
        }
        return -2;
    }

    static int AliasImpulse(ConsoleCommandContext ctx) {
        if (ctx.Session.InputBindings == null) {
            ctx.Session.Log.Add("[inp] input bindings are not available", ConsoleLineType.Error);
            return -3;
        }
        if (ctx.Argc < 3) {
            ctx.Session.Log.Add("imp_alias: Bad args. Usage: imp_alias number name");
            return -2;
        }
        if (!ctx.Session.InputBindings.TryAliasImpulse(ctx.Arg(1), ctx.Arg(2), out string message)) {
            ctx.Session.Log.Add(message, ConsoleLineType.Error);
            return -3;
        }
        return -2;
    }

    static int MmDump(ConsoleCommandContext ctx) {
        if (!ctx.Session.Host.TryGetMemoryStats(out ConsoleMemoryStats stats)) {
            ctx.Session.Log.Add("mm_dump: not available", ConsoleLineType.Error);
            return -3;
        }
        if (ctx.Argc > 1 && ctx.Arg(1).Contains('?')) {
            ctx.Session.Log.Add("Flags: r - referenced  f - fixed  l - locked  s - shared");
            ctx.Session.Log.Add("Usage: mm_dump [?bim] (help, blocks, items, mlru) [c] (children)");
            return -2;
        }
        ctx.Session.Log.Add($"system memory usage : {stats.StaticMemoryBytes} bytes");
        ctx.Session.Log.Add($"managed memory usage : {stats.ManagedMemoryBytes} bytes");
        ctx.Session.Log.Add($"objects : {stats.ObjectCount}  resources : {stats.ResourceCount}  nodes : {stats.NodeCount}");
        if (!string.IsNullOrEmpty(stats.Details)) {
            ctx.Session.Log.Add(stats.Details);
        }
        return -2;
    }

    static int MmSys(ConsoleCommandContext ctx) {
        if (!ctx.Session.Host.TryGetMemoryStats(out ConsoleMemoryStats stats)) {
            ctx.Session.Log.Add("mm_sys: not available", ConsoleLineType.Error);
            return -3;
        }
        ctx.Session.Log.Add($"system memory usage : {stats.StaticMemoryBytes} bytes");
        return -2;
    }

    static int MemoryOp(ConsoleCommandContext ctx, Func<IConsoleHost, bool> operation) {
        if (!operation(ctx.Session.Host)) {
            ctx.Session.Log.Add($"{ctx.Command.Name}: not available", ConsoleLineType.Error);
            return -3;
        }
        ctx.Session.Log.Add($"{ctx.Command.Name}: done");
        return -2;
    }

    static int HostMessage(ConsoleCommandContext ctx, Func<IConsoleHost, bool> operation, Func<IConsoleHost, string> message) {
        if (operation(ctx.Session.Host)) {
            string text = message(ctx.Session.Host);
            if (!string.IsNullOrEmpty(text)) {
                ctx.Session.Log.Add(text);
            }
            return -2;
        }
        ctx.Session.Log.Add(message(ctx.Session.Host), ConsoleLineType.Error);
        return -3;
    }

    static int NotInPort(ConsoleCommandContext ctx, string name) {
        ctx.Session.Log.Add($"{name}: not implemented in this port");
        return -2;
    }

    /// <summary>
    /// <c>edit [map]</c>: with an active editor scene it delegates to the editor host (open/reload);
    /// otherwise it asks the global <see cref="IMapEditorLauncher"/> (Godot autoload) to switch to the
    /// editor and open <c>map</c>. Without either (headless tools) it keeps the original port behaviour
    /// (prints the not-implemented line).
    /// </summary>
    static int Edit(ConsoleCommandContext ctx) {
        string mapArgument = ctx.Arg(1).Trim();

        IMapEditorConsoleHost? host = MapEditorConsoleBridge.Current;
        if (host != null) {
            if (!host.EnterEditor(mapArgument, out string hostMessage)) {
                ctx.Session.Log.Add(hostMessage, ConsoleLineType.Error);
                return -3;
            }
            ctx.Session.Log.Add(hostMessage);
            return -2;
        }

        IMapEditorLauncher? launcher = MapEditorLauncherBridge.Current;
        if (launcher != null) {
            if (!launcher.TryOpenEditor(mapArgument, out string launchMessage)) {
                if (!string.IsNullOrEmpty(launchMessage)) {
                    ctx.Session.Log.Add(launchMessage, ConsoleLineType.Error);
                    return -3;
                }
                // The launcher declined (e.g. the editor scene is already current): keep the legacy line.
                return NotInPort(ctx, "edit");
            }
            ctx.Session.Log.Add(launchMessage);
            return -2;
        }

        return NotInPort(ctx, "edit");
    }

    static int Help(ConsoleCommandContext ctx) {
        ConsoleCommandRegistry commands = ctx.Session.Commands;
        if (ctx.Argc > 1) {
            ConsoleCommandDefinition? command = commands.Find(ctx.Arg(1));
            if (command == null) {
                ctx.Session.Log.Add($"[cmd] '{ctx.Arg(1)}' - unknown command", ConsoleLineType.Error);
                return -3;
            }
            ctx.Session.Log.Add($"{command.Name}: {command.Help}");
            if (!string.IsNullOrEmpty(command.Usage)) {
                ctx.Session.Log.Add($"  usage: {command.Usage}");
            }
            if (command.Privileged) {
                ctx.Session.Log.Add("  privileged");
            }
            return -2;
        }

        var names = commands.All.Select(c => c.Name).OrderBy(n => n, StringComparer.Ordinal).ToList();
        var builder = new StringBuilder();
        builder.Append("commands (").Append(names.Count).Append("): ");
        builder.Append(string.Join(' ', names));
        ctx.Session.Log.Add(builder.ToString());
        ctx.Session.Log.Add("type 'help <command>' for usage");
        return -2;
    }
}
