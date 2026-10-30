using System;
using BusDriver.Core.Terminal;

namespace BusDriver.ConsoleHosts;

/// <summary>
/// Port-extension command module for the map editor (<c>editor …</c>).
///
/// <para>The original command <c>edit</c> is registered by the core built-ins (first registration
/// wins), so this module deliberately only adds the port-only <c>editor</c> sub-command surface:
/// <c>info</c>, <c>reload</c>, <c>save</c>, <c>select</c>, <c>start</c>, <c>camera</c>, <c>undo</c>
/// and <c>redo</c>. It delegates to the active <see cref="IMapEditorConsoleHost"/> through
/// <see cref="MapEditorConsoleBridge"/> (published by <c>DebugConsole.RegisterMapEditorHost</c>), so
/// it is usable both from the console and from headless self-tests without a Godot type reference.</para>
///
/// <para>没有编辑器场景时命令打印 <c>editor: no active map editor host</c> 并返回 -3（与
/// <c>vehicle</c>/<c>route</c> 无宿主时的行为一致）。</para>
/// </summary>
public sealed class MapEditorConsoleCommands : IConsoleCommandModule {
    public const string CommandName = "editor";

    public void Register(ConsoleSession session) {
        if (session == null) {
            throw new ArgumentNullException(nameof(session));
        }

        session.Commands.Register(new ConsoleCommandDefinition(CommandName, Dispatch) {
            Help = "Map editor operations (port)",
            Usage = "editor [info|reload|save|select <origin>|start|camera|undo|redo]",
            PortExtension = true,
        });
    }

    static int Dispatch(ConsoleCommandContext context) {
        IMapEditorConsoleHost? host = MapEditorConsoleBridge.Current;
        if (host == null) {
            context.Session.Log.Add($"{CommandName}: no active map editor host", ConsoleLineType.Error);
            return -3;
        }

        string sub = context.Arg(1).Trim().ToLowerInvariant();
        if (sub.Length == 0 || sub == "info") {
            context.Session.Log.Add(host.DescribeState());
            return -2;
        }

        bool ok;
        string message;
        switch (sub) {
            case "reload":
                ok = host.ReloadMap(out message);
                break;
            case "save":
                ok = host.SaveMap(out message);
                break;
            case "select": {
                string arg = context.Arg(2).Trim();
                if (!uint.TryParse(arg, out uint originIndex)) {
                    context.Session.Log.Add($"{CommandName} select: expected an origin index, got '{arg}'",
                        ConsoleLineType.Error);
                    return -3;
                }

                ok = host.SelectOrigin(originIndex, out message);
                break;
            }
            case "start":
                ok = host.SetStartPositionFromSelection(out message);
                break;
            case "camera":
                ok = host.SetEditorCameraFromViewport(out message);
                break;
            case "undo":
                ok = host.Undo(out message);
                break;
            case "redo":
                ok = host.Redo(out message);
                break;
            default:
                context.Session.Log.Add(
                    $"{CommandName}: unknown sub-command '{sub}' (info|reload|save|select|start|camera|undo|redo)",
                    ConsoleLineType.Error);
                return -3;
        }

        if (ok) {
            context.Session.Log.Add(message);
            return -2;
        }

        context.Session.Log.Add(message, ConsoleLineType.Error);
        return -3;
    }
}
