using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using BusDriver.Core.Vfs;

namespace BusDriver.Core.fs;

/// <summary>One failed or suspicious <c>@include</c> directive.</summary>
public sealed class SiiIncludeError {
    public SiiIncludeError(string file, int line, string message) {
        File = file;
        Line = line;
        Message = message;
    }

    /// <summary>Game-relative path of the file containing the directive.</summary>
    public string File { get; }
    public int Line { get; }
    public string Message { get; }

    public override string ToString() => $"{File}:{Line}: {Message}";
}

/// <summary>
/// Resolves and textually expands <c>@include "file"</c> directives for SII text files.
/// ETS2 1.50+ def files mix <c>.sii</c> unit documents with <c>.sui</c> include fragments;
/// fragments are inserted verbatim, either inside a unit body (field fragment) or at
/// <c>SiiNunit</c> top level (unit fragment). Relative targets are resolved against the
/// including file's directory, targets starting with <c>/</c> are resolved from the data root.
/// Expansion is cached per path, cycle-safe, and records failures instead of throwing.
/// </summary>
public sealed class SiiIncludeResolver {
    readonly IVirtualFileSystem _fs;
    readonly Dictionary<string, string> _cache = new(StringComparer.OrdinalIgnoreCase);
    readonly List<string> _stack = new();
    const int MaxDepth = 64;

    public SiiIncludeResolver(IVirtualFileSystem fs) {
        _fs = fs ?? throw new ArgumentNullException(nameof(fs));
    }

    public List<SiiIncludeError> Errors { get; } = new();

    /// <summary>Number of <c>@include</c> directives seen in distinct expanded files.</summary>
    public int IncludeDirectives { get; private set; }

    public int IncludesResolved { get; private set; }

    public int IncludesMissing { get; private set; }

    /// <summary>Number of distinct files read from the VFS.</summary>
    public int FilesRead => _cache.Count;

    /// <summary>Expands all includes of <paramref name="gameRelativePath"/> and returns the text.</summary>
    public string Expand(string gameRelativePath) {
        var path = NormalizePath(gameRelativePath);
        _stack.Clear();
        return ExpandFile(path, 0);
    }

    /// <summary>True when the resolver has already read/expanded this path.</summary>
    public bool IsCached(string gameRelativePath) => _cache.ContainsKey(NormalizePath(gameRelativePath));

    string ExpandFile(string path, int depth) {
        if (depth > MaxDepth) {
            Errors.Add(new SiiIncludeError(path, 0, $"include nesting deeper than {MaxDepth}"));
            return "";
        }
        foreach (var entry in _stack) {
            if (string.Equals(entry, path, StringComparison.OrdinalIgnoreCase)) {
                Errors.Add(new SiiIncludeError(path, 0, "include cycle: " + string.Join(" -> ", _stack) + " -> " + path));
                return "";
            }
        }
        if (_cache.TryGetValue(path, out var cached)) {
            return cached;
        }

        string text;
        try {
            text = ReadAllText(path);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FileNotFoundException) {
            Errors.Add(new SiiIncludeError(path, 0, "read failed: " + ex.Message));
            return "";
        }

        _stack.Add(path);
        var directory = DirectoryOf(path);
        var builder = new StringBuilder(text.Length + 256);
        var lineNumber = 0;
        foreach (var rawLine in text.Split('\n')) {
            lineNumber++;
            var trimmed = rawLine.Trim();
            if (trimmed.StartsWith("@include", StringComparison.Ordinal)
                && (trimmed.Length == "@include".Length || char.IsWhiteSpace(trimmed["@include".Length]))) {
                IncludeDirectives++;
                var target = ExtractIncludeTarget(trimmed.Substring("@include".Length));
                if (target.Length == 0) {
                    Errors.Add(new SiiIncludeError(path, lineNumber, "malformed @include directive"));
                    builder.Append('\n');
                    continue;
                }
                var resolved = CombinePath(directory, target);
                if (!_fs.Exists(resolved)) {
                    IncludesMissing++;
                    Errors.Add(new SiiIncludeError(path, lineNumber, $"missing include '{target}' (resolved '{resolved}')"));
                    // Keep a newline so surrounding line-oriented syntax stays balanced.
                    builder.Append('\n');
                    continue;
                }
                IncludesResolved++;
                var included = ExpandFile(resolved, depth + 1);
                builder.Append(included);
                if (!included.EndsWith("\n", StringComparison.Ordinal)) {
                    builder.Append('\n');
                }
                continue;
            }
            builder.Append(rawLine);
            builder.Append('\n');
        }
        _stack.RemoveAt(_stack.Count - 1);

        var result = builder.ToString();
        _cache[path] = result;
        return result;
    }

    string ReadAllText(string path) {
        using var stream = _fs.OpenRead(path);
        using var reader = new StreamReader(stream, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    static string ExtractIncludeTarget(string remainder) {
        var text = remainder.Trim();
        if (text.Length == 0) {
            return "";
        }
        if (text[0] == '"' || text[0] == '\'') {
            var quote = text[0];
            var end = text.IndexOf(quote, 1);
            if (end <= 1) {
                return "";
            }
            return text.Substring(1, end - 1).Trim();
        }
        // Unquoted include: take the first whitespace-delimited token.
        var space = text.IndexOfAny(new[] { ' ', '\t' });
        return (space >= 0 ? text.Substring(0, space) : text).Trim();
    }

    /// <summary>Normalizes separators and collapses <c>.</c>/<c>..</c> segments.</summary>
    public static string NormalizePath(string? path) {
        if (string.IsNullOrWhiteSpace(path)) {
            return "";
        }
        var text = path.Trim().Trim('"').TrimStart('\uFEFF').Replace('\\', '/');
        var segments = new List<string>();
        foreach (var segment in text.Split('/')) {
            if (segment.Length == 0 || string.Equals(segment, ".", StringComparison.Ordinal)) {
                continue;
            }
            if (string.Equals(segment, "..", StringComparison.Ordinal)) {
                if (segments.Count > 0) {
                    segments.RemoveAt(segments.Count - 1);
                }
                continue;
            }
            segments.Add(segment);
        }
        return string.Join("/", segments);
    }

    /// <summary>Resolves an include target against the directory of the including file.</summary>
    public static string CombinePath(string baseDirectory, string target) {
        var text = target.Trim().Trim('"').Replace('\\', '/');
        if (text.StartsWith("/", StringComparison.Ordinal)) {
            return NormalizePath(text);
        }
        var directory = NormalizePath(baseDirectory);
        return NormalizePath(directory.Length == 0 ? text : directory + "/" + text);
    }

    public static string DirectoryOf(string path) {
        var normalized = NormalizePath(path);
        var slash = normalized.LastIndexOf('/');
        return slash < 0 ? "" : normalized.Substring(0, slash);
    }
}
