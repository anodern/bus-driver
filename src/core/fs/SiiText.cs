using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace BusDriver.Core.fs;

/// <summary>
/// One <c>field: value</c> entry inside an SII unit block. Array entries written as
/// <c>field[]: v</c> have <see cref="IsArray"/> set with no index, indexed entries such as
/// <c>kerb_weight[0]: 4420</c> additionally carry <see cref="Index"/>.
/// </summary>
public sealed class SiiField {
    public SiiField(string name, int? index, bool isArray, string value, bool isQuoted, bool isTuple, int line) {
        Name = name;
        Index = index;
        IsArray = isArray;
        Value = value;
        IsQuoted = isQuoted;
        IsTuple = isTuple;
        Line = line;
    }

    /// <summary>Field name without the array suffix (<c>kerb_weight</c>).</summary>
    public string Name { get; }

    /// <summary>Explicit array index for indexed entries, otherwise null.</summary>
    public int? Index { get; }

    public bool IsArray { get; }

    /// <summary>Raw value: quoted strings are unquoted, tuples keep their parentheses.</summary>
    public string Value { get; }

    public bool IsQuoted { get; }

    /// <summary>True for tuple-ish values such as <c>(0.01, 0.02, 0.03)</c>.</summary>
    public bool IsTuple { get; }

    /// <summary>1-based line in the expanded text this entry was parsed from.</summary>
    public int Line { get; }

    public override string ToString() {
        if (!IsArray) {
            return $"{Name}: {Value}";
        }
        return Index.HasValue
            ? $"{Name}[{Index.Value.ToString(CultureInfo.InvariantCulture)}]: {Value}"
            : $"{Name}[]: {Value}";
    }
}

/// <summary>One SII unit block: <c>unit_class : unit.name { ... }</c>.</summary>
public sealed class SiiUnit {
    public SiiUnit(string className, string name, int line) {
        ClassName = className;
        Name = name;
        Line = line;
    }

    public string ClassName { get; }
    public string Name { get; }
    public int Line { get; }
    public List<SiiField> Fields { get; } = new();

    public bool Has(string fieldName) {
        foreach (var field in Fields) {
            if (string.Equals(field.Name, fieldName, StringComparison.Ordinal)) {
                return true;
            }
        }
        return false;
    }

    public IEnumerable<SiiField> All(string fieldName) {
        foreach (var field in Fields) {
            if (string.Equals(field.Name, fieldName, StringComparison.Ordinal)) {
                yield return field;
            }
        }
    }

    public SiiField? Last(string fieldName) {
        for (var i = Fields.Count - 1; i >= 0; i--) {
            if (string.Equals(Fields[i].Name, fieldName, StringComparison.Ordinal)) {
                return Fields[i];
            }
        }
        return null;
    }

    /// <summary>Last non-array occurrence of a field; used so declared array counts (for example
    /// <c>sounds:4</c> followed by four <c>sounds[]</c> entries) do not shadow the array values.</summary>
    public SiiField? LastScalar(string fieldName) {
        for (var i = Fields.Count - 1; i >= 0; i--) {
            if (!Fields[i].IsArray && string.Equals(Fields[i].Name, fieldName, StringComparison.Ordinal)) {
                return Fields[i];
            }
        }
        return null;
    }

    /// <summary>Finds the fields feeding a value accessor: when a name appears as an array
    /// (<c>foo[]</c> or <c>foo[i]</c>), only the array occurrences are returned; otherwise every
    /// occurrence is a scalar value.</summary>
    List<SiiField> ValueFields(string fieldName) {
        var matches = new List<SiiField>();
        var arrays = new List<SiiField>();
        foreach (var field in Fields) {
            if (!string.Equals(field.Name, fieldName, StringComparison.Ordinal)) {
                continue;
            }
            matches.Add(field);
            if (field.IsArray) {
                arrays.Add(field);
            }
        }
        return arrays.Count > 0 ? arrays : matches;
    }

    public string? Str(string fieldName) => (LastScalar(fieldName) ?? Last(fieldName))?.Value;

    public IReadOnlyList<string> Strings(string fieldName) {
        var values = new List<string>();
        foreach (var field in ValueFields(fieldName)) {
            values.Add(field.Value);
        }
        return values;
    }

    public int? Int(string fieldName) =>
        int.TryParse(Str(fieldName), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;

    public double? Double(string fieldName) =>
        double.TryParse(Str(fieldName), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;

    public bool? Bool(string fieldName) {
        var raw = Str(fieldName);
        if (string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase)) {
            return true;
        }
        if (string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase)) {
            return false;
        }
        return null;
    }

    public IReadOnlyList<int> Ints(string fieldName) {
        var values = new List<int>();
        foreach (var field in ValueFields(fieldName)) {
            if (int.TryParse(field.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)) {
                values.Add(value);
            }
        }
        return values;
    }

    public IReadOnlyList<double> Doubles(string fieldName) {
        var values = new List<double>();
        foreach (var field in ValueFields(fieldName)) {
            if (TryParseDouble(field.Value, out var value)) {
                values.Add(value);
            }
        }
        return values;
    }

    public IReadOnlyList<bool> Bools(string fieldName) {
        var values = new List<bool>();
        foreach (var field in ValueFields(fieldName)) {
            if (string.Equals(field.Value, "true", StringComparison.OrdinalIgnoreCase)) {
                values.Add(true);
            } else if (string.Equals(field.Value, "false", StringComparison.OrdinalIgnoreCase)) {
                values.Add(false);
            }
        }
        return values;
    }

    /// <summary>Parses a tuple field such as <c>(0.5, 0.25, -1)</c> into its numeric components.</summary>
    public IReadOnlyList<double> Tuple(string fieldName) {
        var raw = Str(fieldName);
        var values = new List<double>();
        if (raw == null) {
            return values;
        }
        raw = raw.Trim();
        if (raw.Length >= 2 && raw[0] == '(' && raw[^1] == ')') {
            raw = raw.Substring(1, raw.Length - 2);
        }
        foreach (var part in raw.Split(',')) {
            if (TryParseDouble(part.Trim(), out var value)) {
                values.Add(value);
            }
        }
        return values;
    }

    public static bool TryParseDouble(string? raw, out double value) {
        value = 0;
        if (string.IsNullOrWhiteSpace(raw)) {
            return false;
        }
        return double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    public override string ToString() => $"{ClassName} : {Name} ({Fields.Count} fields)";
}

/// <summary>Parsed content of one SII text file (after <c>@include</c> expansion).</summary>
public sealed class SiiDocument {
    public SiiDocument(string path) {
        Path = path;
    }

    /// <summary>Game-relative path of the expanded root file.</summary>
    public string Path { get; }
    public List<SiiUnit> Units { get; } = new();
    public List<string> Errors { get; } = new();
    public List<string> Warnings { get; } = new();

    public int UnitCount => Units.Count;

    public int FieldCount {
        get {
            var count = 0;
            foreach (var unit in Units) {
                count += unit.Fields.Count;
            }
            return count;
        }
    }

    public SiiUnit? FindUnit(string name) {
        foreach (var unit in Units) {
            if (string.Equals(unit.Name, name, StringComparison.Ordinal)) {
                return unit;
            }
        }
        return null;
    }

    public IEnumerable<SiiUnit> UnitsOfClass(string className) {
        foreach (var unit in Units) {
            if (string.Equals(unit.ClassName, className, StringComparison.Ordinal)) {
                yield return unit;
            }
        }
    }

    public SiiUnit? FirstUnitOfClassPrefix(string classPrefix) {
        foreach (var unit in Units) {
            if (unit.ClassName.StartsWith(classPrefix, StringComparison.Ordinal)) {
                return unit;
            }
        }
        return null;
    }

    public SiiUnit? FirstUnitWithField(string fieldName) {
        foreach (var unit in Units) {
            if (unit.Has(fieldName)) {
                return unit;
            }
        }
        return null;
    }
}

/// <summary>
/// Minimal, engine-free parser for the SII text syntax used by ETS2/ATS 1.50+ (<c>SiiNunit</c>
/// header, <c>unit_class : unit.name { field: value }</c> blocks, <c>[]</c> arrays, indexed
/// fields, comments, tuples). <c>@include</c> directives are expanded before parsing by
/// <see cref="SiiIncludeResolver"/>; quoting and <c>@@token@@</c> localization values are kept
/// verbatim.
/// </summary>
public static class SiiText {
    enum ChunkKind {
        Word,
        OpenBrace,
        CloseBrace,
    }

    readonly struct Chunk {
        public Chunk(ChunkKind kind, string text, int line) {
            Kind = kind;
            Text = text;
            Line = line;
        }

        public ChunkKind Kind { get; }
        public string Text { get; }
        public int Line { get; }
    }

    public static SiiDocument Parse(string text, string sourcePath = "") {
        var document = new SiiDocument(sourcePath ?? "");
        var chunks = Tokenize(text);
        var depth = 0; // 0 = outside SiiNunit, 1 = inside SiiNunit, 2 = inside a unit, >2 = nested
        var current = (SiiUnit?)null;
        var pendingClass = (string?)null;
        var pendingName = (string?)null;
        var implicitDocument = false;

        foreach (var chunk in chunks) {
            switch (chunk.Kind) {
                case ChunkKind.Word: {
                    if (depth == 0) {
                        if (!implicitDocument && string.Equals(chunk.Text, "SiiNunit", StringComparison.Ordinal)) {
                            continue;
                        }
                        if (TrySplitUnitHeader(chunk.Text, out var rootClass, out var rootName)) {
                            pendingClass = rootClass;
                            pendingName = rootName;
                            implicitDocument = true;
                        } else {
                            document.Warnings.Add($"line {chunk.Line}: unexpected top-level token '{Shorten(chunk.Text)}'");
                        }
                    } else if (depth == 1) {
                        if (TrySplitUnitHeader(chunk.Text, out var unitClass, out var unitName)) {
                            pendingClass = unitClass;
                            pendingName = unitName;
                        } else {
                            document.Warnings.Add($"line {chunk.Line}: unexpected token inside SiiNunit '{Shorten(chunk.Text)}'");
                        }
                    } else if (depth == 2 && current != null) {
                        if (TryParseField(chunk, out var field, out var error)) {
                            current.Fields.Add(field);
                        } else {
                            document.Errors.Add($"line {chunk.Line}: {error} ('{Shorten(chunk.Text)}')");
                        }
                    }
                    break;
                }

                case ChunkKind.OpenBrace: {
                    if (depth == 0) {
                        if (pendingClass != null) {
                            // Header-less fragment: the pending unit opens the implicit document.
                            current = new SiiUnit(pendingClass, pendingName ?? "", chunk.Line);
                            pendingClass = null;
                            pendingName = null;
                            depth = 2;
                        } else {
                            depth = 1;
                        }
                    } else if (depth == 1) {
                        if (pendingClass != null) {
                            current = new SiiUnit(pendingClass, pendingName ?? "", chunk.Line);
                            pendingClass = null;
                            pendingName = null;
                            depth = 2;
                        } else {
                            document.Errors.Add($"line {chunk.Line}: block opened without a unit header");
                            depth = 2;
                        }
                    } else {
                        depth++;
                    }
                    break;
                }

                case ChunkKind.CloseBrace: {
                    if (depth > 2) {
                        depth--;
                    } else if (depth == 2) {
                        if (current != null) {
                            document.Units.Add(current);
                            current = null;
                        }
                        // A header-less fragment owns no SiiNunit wrapper: closing its unit returns
                        // straight to the implicit top level so a second unit block may start there.
                        depth = implicitDocument ? 0 : 1;
                    } else if (depth == 1) {
                        depth = 0;
                    } else {
                        document.Errors.Add($"line {chunk.Line}: unbalanced '}}'");
                    }
                    break;
                }
            }
        }

        if (current != null) {
            document.Units.Add(current);
            document.Warnings.Add("unterminated unit block");
        }
        if (depth != 0) {
            document.Errors.Add($"unbalanced braces at end of file (depth {depth.ToString(CultureInfo.InvariantCulture)})");
        }
        return document;
    }

    static bool TrySplitUnitHeader(string text, out string unitClass, out string unitName) {
        unitClass = "";
        unitName = "";
        var colon = text.IndexOf(':');
        if (colon <= 0) {
            return false;
        }
        var left = text.Substring(0, colon).Trim();
        var right = text.Substring(colon + 1).Trim();
        if (!IsIdentifier(left)) {
            return false;
        }
        if (right.Length == 0) {
            return false;
        }
        if (right.Length >= 2 && right[0] == '"' && right[^1] == '"') {
            right = right.Substring(1, right.Length - 2);
        }
        unitClass = left;
        unitName = right;
        return true;
    }

    static bool TryParseField(Chunk chunk, out SiiField field, out string error) {
        field = null!;
        error = "";
        var text = chunk.Text;
        var colon = text.IndexOf(':');
        if (colon <= 0) {
            error = "missing ':'";
            return false;
        }
        var namePart = text.Substring(0, colon).Trim();
        var valuePart = text.Substring(colon + 1).Trim();
        var name = namePart;
        var index = (int?)null;
        var isArray = false;
        var bracket = namePart.IndexOf('[');
        if (bracket >= 0) {
            if (!namePart.EndsWith("]", StringComparison.Ordinal)) {
                error = "malformed array suffix";
                return false;
            }
            name = namePart.Substring(0, bracket).Trim();
            var inner = namePart.Substring(bracket + 1, namePart.Length - bracket - 2).Trim();
            isArray = true;
            if (inner.Length > 0) {
                if (!int.TryParse(inner, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) {
                    error = $"malformed array index '{inner}'";
                    return false;
                }
                index = parsed;
            }
        }
        if (!IsIdentifier(name)) {
            error = $"malformed field name '{Shorten(name)}'";
            return false;
        }

        var isQuoted = false;
        var isTuple = false;
        var value = valuePart;
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"') {
            value = value.Substring(1, value.Length - 2);
            isQuoted = true;
        } else if (value.Length >= 2 && value[0] == '\'' && value[^1] == '\'') {
            value = value.Substring(1, value.Length - 2);
            isQuoted = true;
        } else if (value.Length >= 2 && value[0] == '(' && value[^1] == ')') {
            isTuple = true;
        }

        field = new SiiField(name, index, isArray, value, isQuoted, isTuple, chunk.Line);
        return true;
    }

    static bool IsIdentifier(string text) {
        if (text.Length == 0) {
            return false;
        }
        for (var i = 0; i < text.Length; i++) {
            var c = text[i];
            if (char.IsLetterOrDigit(c) || c == '_' || c == '.') {
                continue;
            }
            return false;
        }
        return char.IsLetter(text[0]) || text[0] == '_' || text[0] == '.';
    }

    static string Shorten(string text) => text.Length <= 60 ? text : text.Substring(0, 57) + "...";

    static List<Chunk> Tokenize(string text) {
        var chunks = new List<Chunk>();
        var builder = new StringBuilder();
        var line = 1;
        var wordLine = 1;
        var inQuote = false;
        var quoteChar = '\0';
        var parenDepth = 0;

        // SII defines three comment forms (modding.scssoft.com/wiki/Documentation/Engine/Units),
        // all legal anywhere outside a quoted string: '#' and '//' up to the end of the line, and
        // '/* ... */' blocks that may span lines.

        void Flush() {
            var value = builder.ToString().Trim();
            if (value.Length > 0) {
                chunks.Add(new Chunk(ChunkKind.Word, value, wordLine));
            }
            builder.Clear();
            wordLine = line;
        }

        for (var i = 0; i < text.Length; i++) {
            var c = text[i];
            if (inQuote) {
                builder.Append(c);
                if (c == '\\' && i + 1 < text.Length) {
                    // Backslash-escaped quote (used by some mods) keeps the string open.
                    builder.Append(text[i + 1]);
                    if (text[i + 1] == '\n') {
                        line++;
                        wordLine = line;
                    }
                    i++;
                    continue;
                }
                if (c == quoteChar) {
                    inQuote = false;
                } else if (c == '\n') {
                    line++;
                    wordLine = line;
                }
                continue;
            }

            switch (c) {
                case '\uFEFF':
                    continue;

                case '"':
                case '\'':
                    if (builder.Length == 0) {
                        wordLine = line;
                    }
                    inQuote = true;
                    quoteChar = c;
                    builder.Append(c);
                    continue;

                case '#':
                    Flush();
                    while (i + 1 < text.Length && text[i + 1] != '\n') {
                        i++;
                    }
                    continue;

                case '/':
                    if (i + 1 < text.Length && text[i + 1] == '/') {
                        // One-line comment, either at the start of a line or after a value.
                        Flush();
                        while (i + 1 < text.Length && text[i + 1] != '\n') {
                            i++;
                        }
                        continue;
                    }
                    if (i + 1 < text.Length && text[i + 1] == '*') {
                        // Block comment: behaves like whitespace between tokens. A newline inside
                        // it still ends the current attribute chunk (outside tuple values).
                        builder.Append(' ');
                        i += 2;
                        while (i < text.Length) {
                            if (text[i] == '*' && i + 1 < text.Length && text[i + 1] == '/') {
                                i++;
                                break;
                            }
                            if (text[i] == '\n') {
                                if (parenDepth == 0) {
                                    Flush();
                                } else {
                                    builder.Append(' ');
                                }
                                line++;
                                wordLine = line;
                            }
                            i++;
                        }
                        builder.Append(' ');
                        continue;
                    }
                    if (builder.Length == 0) {
                        wordLine = line;
                    }
                    builder.Append(c);
                    continue;

                case '{':
                    Flush();
                    chunks.Add(new Chunk(ChunkKind.OpenBrace, "{", line));
                    continue;

                case '}':
                    Flush();
                    chunks.Add(new Chunk(ChunkKind.CloseBrace, "}", line));
                    continue;

                case '\r':
                    continue;

                case '\n':
                    if (parenDepth == 0) {
                        Flush();
                    } else {
                        builder.Append(' ');
                    }
                    line++;
                    wordLine = line;
                    continue;

                case '(':
                    parenDepth++;
                    if (builder.Length == 0) {
                        wordLine = line;
                    }
                    builder.Append(c);
                    continue;

                case ')':
                    if (parenDepth > 0) {
                        parenDepth--;
                    }
                    builder.Append(c);
                    continue;

                default:
                    if (char.IsWhiteSpace(c) && parenDepth == 0 && builder.Length == 0) {
                        wordLine = line;
                        continue;
                    }
                    if (builder.Length == 0) {
                        wordLine = line;
                    }
                    builder.Append(c);
                    continue;
            }
        }

        Flush();
        return chunks;
    }
}
