using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using BusDriver.Core.Vfs;

namespace BusDriver.Core.Terminal;

/// <summary>
/// Resolves console file paths the way the original engine does:
/// <c>/home/...</c> lives in the user data directory (Documents/Bus Driver), every other
/// <c>/...</c> path is looked up in mounted game data (base.scs / base directory) and then on disk.
/// Used by <c>exec</c>, <c>autoexec.cfg</c>, config and history persistence.
/// </summary>
public sealed class ConsoleFileResolver {
    public ConsoleFileResolver(string dataDirectory, string baseDirectory) {
        DataDirectory = string.IsNullOrWhiteSpace(dataDirectory) ? "" : Path.GetFullPath(dataDirectory);
        BaseDirectory = string.IsNullOrWhiteSpace(baseDirectory) ? "" : Path.GetFullPath(baseDirectory);
    }

    public string DataDirectory { get; }
    public string BaseDirectory { get; }

    public static string Normalize(string path) {
        if (string.IsNullOrWhiteSpace(path)) {
            return "";
        }
        string p = path.Trim();
        if (p.Length >= 2 && p[0] == '"' && p[^1] == '"') {
            p = p[1..^1].Trim();
        }
        p = p.Replace('\\', '/');
        while (p.StartsWith('/')) {
            p = p[1..];
        }
        return p;
    }

    public string Resolve(string path) {
        string relative = Normalize(path);
        if (relative.StartsWith("home/", StringComparison.OrdinalIgnoreCase)) {
            string tail = relative["home/".Length..];
            return string.IsNullOrEmpty(DataDirectory) ? relative : Path.Combine(DataDirectory, tail);
        }
        if (!string.IsNullOrEmpty(BaseDirectory)) {
            return Path.Combine(BaseDirectory, relative);
        }
        return relative;
    }

    public bool Exists(string path) {
        if (TryGetDiskPath(path, out string diskPath) && File.Exists(diskPath)) {
            return true;
        }
        string relative = Normalize(path);
        try {
            return GamePaths.Vfs.Exists(relative);
        } catch (Exception) {
            return false;
        }
    }

    public long GetLength(string path) {
        if (TryGetDiskPath(path, out string diskPath) && File.Exists(diskPath)) {
            return new FileInfo(diskPath).Length;
        }
        string relative = Normalize(path);
        using Stream stream = GamePaths.Vfs.OpenRead(relative);
        return stream.Length;
    }

    public string ReadAllText(string path) {
        if (TryGetDiskPath(path, out string diskPath) && File.Exists(diskPath)) {
            return File.ReadAllText(diskPath, Encoding.UTF8);
        }
        string relative = Normalize(path);
        using Stream stream = GamePaths.Vfs.OpenRead(relative);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    public IEnumerable<string> Enumerate(string directoryPrefix, string searchPattern = "*") {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string prefix = Normalize(directoryPrefix);
        string diskDirectory = Resolve(prefix);
        if (Directory.Exists(diskDirectory)) {
            foreach (string file in Directory.EnumerateFiles(diskDirectory, searchPattern, SearchOption.TopDirectoryOnly)) {
                string name = Path.GetFileName(file);
                if (seen.Add(name)) {
                    yield return name;
                }
            }
        }

        if (prefix.StartsWith("home/", StringComparison.OrdinalIgnoreCase)) {
            yield break;
        }

        var vfsFiles = new List<string>();
        try {
            vfsFiles.AddRange(GamePaths.Vfs.EnumerateFiles(prefix, searchPattern));
        } catch (Exception) {
            // Mounted game data may be absent (headless core tests); enumeration is best effort.
        }
        foreach (string file in vfsFiles) {
            string name = Path.GetFileName(file.Replace('\\', '/'));
            if (seen.Add(name)) {
                yield return name;
            }
        }
    }

    bool TryGetDiskPath(string path, out string diskPath) {
        string relative = Normalize(path);
        if (relative.StartsWith("home/", StringComparison.OrdinalIgnoreCase)) {
            diskPath = string.IsNullOrEmpty(DataDirectory)
                ? ""
                : Path.Combine(DataDirectory, relative["home/".Length..]);
            return diskPath.Length > 0;
        }
        if (!string.IsNullOrEmpty(BaseDirectory)) {
            diskPath = Path.Combine(BaseDirectory, relative);
            return true;
        }
        diskPath = relative;
        return relative.Length > 0;
    }
}

/// <summary>Reader/writer for the original cvar persistence file
/// (<c>/home/config.cfg</c>, header <c># prism3d variable config data</c>, one <c>uset name "value"</c> per line).</summary>
public static class ConsoleConfigFile {
    static readonly Regex UseSetLine = new(
        "^uset\\s+(\\S+)\\s+\"?(.*?)\"?\\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Loads config.cfg into an existing cvar store. Unknown names become dynamic cvars so
    /// values written by a newer/older build are preserved on the next save.</summary>
    public static void Load(string path, ConsoleFileResolver files, ConsoleCvarStore cvars, IConsoleHost host) {
        if (!files.Exists(path)) {
            return;
        }
        string text;
        try {
            text = files.ReadAllText(path);
        } catch (Exception e) {
            CoreLog.Warn($"[console] failed to read config '{path}': {e.Message}");
            return;
        }

        foreach (string rawLine in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n')) {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#')) {
                continue;
            }
            Match match = UseSetLine.Match(line);
            if (!match.Success) {
                continue;
            }
            string name = match.Groups[1].Value;
            string value = match.Groups[2].Value.Trim();
            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"') {
                value = value[1..^1];
            }

            ConsoleCvar? cvar = cvars.Find(name);
            if (cvar == null) {
                cvar = cvars.GetOrCreate(name, value);
            }
            if (cvar.ReadOnly) {
                continue;
            }
            // Only persisted cvars are restored. Session-only cvars (g_show_mirrors) deliberately keep
            // their default even if an older build left a stale "uset g_show_mirrors 1" in config.cfg.
            // (base/autoexec.cfg replays the file through `uset`; that path is gated in UseSet too.)
            if (!cvar.Saved) {
                continue;
            }
            cvar.Value = value;
            cvar.Modified = false;
        }
        _ = host;
    }

    /// <summary>Writes all savable cvars (flags 0x1 or dynamically created) atomically; keeps a
    /// <c>.bak</c> copy of the previous file.</summary>
    public static bool Save(string path, ConsoleFileResolver files, ConsoleCvarStore cvars) {
        string directory = Path.GetDirectoryName(path) ?? "";
        if (directory.Length > 0) {
            Directory.CreateDirectory(directory);
        }
        var builder = new StringBuilder();
        builder.Append("# prism3d variable config data\n\n");
        foreach (ConsoleCvar cvar in cvars.All) {
            if (!cvar.Saved || cvar.IsShadow) {
                continue;
            }
            builder.Append("uset ").Append(cvar.Name).Append(" \"").Append(cvar.Value).Append("\"\n");
        }

        string temp = path + ".tmp";
        File.WriteAllText(temp, builder.ToString(), new UTF8Encoding(false));
        try {
            if (File.Exists(path)) {
                File.Copy(path, path + ".bak", overwrite: true);
            }
            File.Move(temp, path, overwrite: true);
            return true;
        } catch (Exception e) {
            CoreLog.Warn($"[console] failed to write config '{path}': {e.Message}");
            try {
                File.Delete(temp);
            } catch (Exception) {
                // ignored
            }
            _ = files;
            return false;
        }
    }
}

/// <summary>Reader/writer for the original console history file (<c>/home/.history.sii</c>,
/// <c>ui::history_storage</c> with <c>item: N</c> and <c>item[i]: "..."</c>).</summary>
public static class ConsoleHistoryFile {
    public static List<string> Load(string path, ConsoleFileResolver files) {
        var items = new List<string>();
        if (!files.Exists(path)) {
            return items;
        }
        string text;
        try {
            text = files.ReadAllText(path);
        } catch (Exception e) {
            CoreLog.Warn($"[console] failed to read history '{path}': {e.Message}");
            return items;
        }
        foreach (string rawLine in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n')) {
            string line = rawLine.Trim();
            Match match = Regex.Match(line, "^item\\[(\\d+)\\]\\s*:\\s*(.*)$");
            if (match.Success) {
                int index = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                string value = Unquote(match.Groups[2].Value.Trim());
                items.Add(value);
                continue;
            }
            match = Regex.Match(line, "^item\\s*:\\s*(\\d+)$");
            _ = match;
        }
        return items;
    }

    public static bool Save(string path, ConsoleFileResolver files, ConsoleHistory history) {
        string directory = Path.GetDirectoryName(path) ?? "";
        if (directory.Length > 0) {
            Directory.CreateDirectory(directory);
        }
        var builder = new StringBuilder();
        builder.Append("SiiNunit\n{\n");
        builder.Append("ui::history_storage : _nameless.0000.0000 {\n");
        builder.Append(" item: ").Append(history.Count).Append('\n');
        for (int i = 0; i < history.Count; i++) {
            builder.Append(" item[").Append(i).Append("]: ").Append(Quote(history.Items[i])).Append('\n');
        }
        builder.Append("}\n\n}\n");

        string temp = path + ".tmp";
        try {
            File.WriteAllText(temp, builder.ToString(), new UTF8Encoding(false));
            File.Move(temp, path, overwrite: true);
            return true;
        } catch (Exception e) {
            CoreLog.Warn($"[console] failed to write history '{path}': {e.Message}");
            _ = files;
            return false;
        }
    }

    static string Quote(string value) {
        if (value.Length == 0) {
            return "\"\"";
        }
        bool needsQuotes = value.Contains(' ') || value.Contains('\t') || value.Contains('"');
        if (!needsQuotes) {
            return value;
        }
        return "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    }

    static string Unquote(string value) {
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"') {
            value = value[1..^1];
        }
        return value.Replace("\\\"", "\"").Replace("\\\\", "\\");
    }
}

/// <summary>One user input binding: a trigger bound to a console command or a game impulse
/// (original <c>def &lt;trigger&gt; { command:"..." privileged:1 }</c> / <c>{ impulse:"..." }</c>).</summary>
public sealed class ConsoleBinding {
    public ConsoleBinding(string trigger, bool isCommand, string value, bool privileged) {
        Trigger = trigger;
        IsCommand = isCommand;
        Value = value;
        Privileged = privileged;
    }

    public string Trigger { get; }
    public bool IsCommand { get; }
    public string Value { get; }
    public bool Privileged { get; }

    public override string ToString() =>
        $"def {Trigger} {{ {(IsCommand ? "command" : "impulse")}:\"{Value}\"{(Privileged ? " privileged:1" : "")} }}";
}

/// <summary>In-memory + persisted user bindings (<c>/home/controls.def</c>).</summary>
public sealed class ConsoleBindings {
    readonly Dictionary<string, ConsoleBinding> _byTrigger = new(StringComparer.OrdinalIgnoreCase);

    public IEnumerable<ConsoleBinding> All => _byTrigger.Values;

    public ConsoleBinding? Find(string trigger) =>
        !string.IsNullOrEmpty(trigger) && _byTrigger.TryGetValue(trigger, out ConsoleBinding? binding) ? binding : null;

    public void Set(ConsoleBinding binding) => _byTrigger[binding.Trigger] = binding;

    public bool Remove(string trigger) => _byTrigger.Remove(trigger);

    public void Clear() => _byTrigger.Clear();

    public void Load(string path, ConsoleFileResolver files) {
        if (!files.Exists(path)) {
            return;
        }
        string text;
        try {
            text = files.ReadAllText(path);
        } catch (Exception e) {
            CoreLog.Warn($"[console] failed to read bindings '{path}': {e.Message}");
            return;
        }
        foreach (Match match in Regex.Matches(text,
                     "def\\s+(\\w+)\\s*\\{\\s*(command|impulse)\\s*:\\s*\"((?:\\\\.|[^\"])*)\"\\s*(?:privileged\\s*:\\s*(\\d))?\\s*\\}",
                     RegexOptions.CultureInvariant)) {
            string trigger = match.Groups[1].Value;
            bool isCommand = match.Groups[2].Value == "command";
            string value = match.Groups[3].Value.Replace("\\\"", "\"").Replace("\\\\", "\\");
            bool privileged = match.Groups[4].Success && match.Groups[4].Value != "0";
            _byTrigger[trigger] = new ConsoleBinding(trigger, isCommand, value, privileged);
        }
    }

    public bool Save(string path) {
        string directory = Path.GetDirectoryName(path) ?? "";
        if (directory.Length > 0) {
            Directory.CreateDirectory(directory);
        }
        var builder = new StringBuilder();
        builder.Append("# prism3d user bindings (port subset)\n");
        builder.Append("def commands {\n");
        foreach (ConsoleBinding binding in _byTrigger.Values) {
            if (!binding.IsCommand) {
                continue;
            }
            builder.Append(" def ").Append(binding.Trigger).Append(" { command:\"")
                .Append(binding.Value.Replace("\\", "\\\\").Replace("\"", "\\\""))
                .Append('"');
            if (binding.Privileged) {
                builder.Append(" privileged:1");
            }
            builder.Append(" }\n");
        }
        builder.Append("}\n");
        builder.Append("def impulses {\n");
        foreach (ConsoleBinding binding in _byTrigger.Values) {
            if (binding.IsCommand) {
                continue;
            }
            builder.Append(" def ").Append(binding.Trigger).Append(" { impulse:\"")
                .Append(binding.Value.Replace("\\", "\\\\").Replace("\"", "\\\"")).Append("\" }\n");
        }
        builder.Append("}\n");

        string temp = path + ".tmp";
        try {
            File.WriteAllText(temp, builder.ToString(), new UTF8Encoding(false));
            File.Move(temp, path, overwrite: true);
            return true;
        } catch (Exception e) {
            CoreLog.Warn($"[console] failed to write bindings '{path}': {e.Message}");
            return false;
        }
    }
}
