using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace BusDriver.Core.I18n;

/// <summary>One row of an i18n CSV file (<c>key,text</c>, RFC 4180).</summary>
public readonly struct I18nCsvRow {
    public I18nCsvRow(string key, string text) {
        Key = key;
        Text = text;
    }

    public string Key { get; }

    public string Text { get; }
}

/// <summary>
/// RFC 4180 reader / writer for the project's i18n CSV format:
/// UTF-8 (no BOM when written), header line <c>key,text</c>, blank lines and
/// full-line <c>#</c> comments ignored. Quoted fields support embedded commas,
/// doubled quotes (<c>""</c>) and embedded line breaks. Output is sorted by key
/// (ordinal) so re-running extraction produces stable diffs.
/// </summary>
public static class I18nCsv {
    public const string HeaderLine = "key,text";

    static readonly UTF8Encoding s_utf8Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    static readonly UTF8Encoding s_utf8Write = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    /// <summary>
    /// Parses CSV text into rows. Malformed-but-recoverable input is reported
    /// through <paramref name="warnings"/> instead of throwing.
    /// </summary>
    public static List<I18nCsvRow> Parse(string? csvText, ICollection<string>? warnings = null) {
        var rows = new List<I18nCsvRow>();
        if (string.IsNullOrEmpty(csvText)) {
            return rows;
        }

        var text = csvText!;
        int length = text.Length;
        int index = 0;
        if (length > 0 && text[0] == '\uFEFF') {
            index = 1;
        }

        while (index < length) {
            // Skip blank lines and full-line comments between records.
            while (index < length) {
                char first = text[index];
                if (first == '#') {
                    while (index < length && text[index] != '\n') {
                        index++;
                    }

                    if (index < length) {
                        index++;
                    }

                    continue;
                }

                if (first == '\r' || first == '\n') {
                    index += ConsumeLineEnding(text, index);
                    continue;
                }

                if (first == ' ' || first == '\t') {
                    // Leading whitespace before a record is not significant (keys are trimmed).
                    index++;
                    continue;
                }

                break;
            }

            if (index >= length) {
                break;
            }

            var fields = new List<string>();
            var field = new StringBuilder();
            var state = FieldState.Start;
            while (index < length) {
                char c = text[index];
                if (state == FieldState.Quoted) {
                    if (c == '"') {
                        if (index + 1 < length && text[index + 1] == '"') {
                            field.Append('"');
                            index += 2;
                            continue;
                        }

                        state = FieldState.AfterQuote;
                        index++;
                        continue;
                    }

                    field.Append(c);
                    index++;
                    continue;
                }

                if (state == FieldState.AfterQuote) {
                    if (c == ',') {
                        fields.Add(field.ToString());
                        field.Clear();
                        state = FieldState.Start;
                        index++;
                        continue;
                    }

                    if (c == '\r' || c == '\n') {
                        break;
                    }

                    if (c == ' ' || c == '\t') {
                        index++;
                        continue;
                    }

                    warnings?.Add($"unexpected character '{c}' after closing quote");
                    state = FieldState.Unquoted;
                    continue;
                }

                if (c == ',') {
                    fields.Add(field.ToString());
                    field.Clear();
                    state = FieldState.Start;
                    index++;
                    continue;
                }

                if (c == '\r' || c == '\n') {
                    break;
                }

                if (c == '"') {
                    if (state == FieldState.Start) {
                        state = FieldState.Quoted;
                        index++;
                        continue;
                    }

                    warnings?.Add("unexpected '\"' inside an unquoted field (kept literally)");
                    field.Append('"');
                    index++;
                    continue;
                }

                field.Append(c);
                index++;
                if (state == FieldState.Start) {
                    state = FieldState.Unquoted;
                }
            }

            if (state == FieldState.Quoted) {
                warnings?.Add("unterminated quoted field at end of file");
            }

            fields.Add(field.ToString());
            if (index < length) {
                index += ConsumeLineEnding(text, index);
            }

            if (fields.Count == 1 && fields[0].Length == 0) {
                continue; // blank record
            }

            if (fields.Count == 1) {
                warnings?.Add($"expected 2 columns (key,text), found 1: '{fields[0]}'");
                continue;
            }

            if (fields.Count > 2) {
                warnings?.Add($"expected 2 columns (key,text), found {fields.Count}; extra columns ignored");
            }

            // The first record is the header line written by Format.
            if (rows.Count == 0
                && fields[0].Trim().Equals("key", StringComparison.OrdinalIgnoreCase)
                && fields[1].Trim().Equals("text", StringComparison.OrdinalIgnoreCase)) {
                continue;
            }

            string key = fields[0].Trim();
            if (key.Length == 0) {
                warnings?.Add("empty key row skipped");
                continue;
            }

            rows.Add(new I18nCsvRow(key, fields[1]));
        }

        return rows;
    }

    /// <summary>Serializes rows to CSV text: header, UTF-8 safe, sorted by key (ordinal, stable).</summary>
    public static string Format(IEnumerable<I18nCsvRow> rows) {
        ArgumentNullException.ThrowIfNull(rows);
        var sorted = rows.OrderBy(static row => row.Key, StringComparer.Ordinal).ToList();
        var builder = new StringBuilder();
        builder.Append(HeaderLine).Append('\n');
        foreach (var row in sorted) {
            builder.Append(Quote(row.Key)).Append(',').Append(Quote(row.Text)).Append('\n');
        }

        return builder.ToString();
    }

    /// <summary>Writes rows as UTF-8 without BOM (creates the parent directory).</summary>
    public static void WriteFile(string path, IEnumerable<I18nCsvRow> rows) {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory)) {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(path, Format(rows), s_utf8Write);
    }

    /// <summary>
    /// Reads a CSV file as strict UTF-8 (no BOM expected). Returns false with a
    /// reason instead of throwing on missing files / invalid encoding.
    /// </summary>
    public static bool TryReadFile(string path, out string text, out string? error) {
        text = string.Empty;
        error = null;
        try {
            byte[] bytes = File.ReadAllBytes(path);
            // GetString throws DecoderFallbackException for invalid UTF-8 (strict instance).
            text = s_utf8Strict.GetString(bytes);
            return true;
        } catch (FileNotFoundException) {
            error = "file not found";
            return false;
        } catch (DirectoryNotFoundException) {
            error = "directory not found";
            return false;
        } catch (DecoderFallbackException) {
            error = "not valid UTF-8";
            return false;
        } catch (IOException exception) {
            error = exception.Message;
            return false;
        } catch (UnauthorizedAccessException exception) {
            error = exception.Message;
            return false;
        }
    }

    /// <summary>True when the file starts with a UTF-8 byte-order mark.</summary>
    public static bool HasUtf8Bom(byte[] bytes) {
        return bytes is { Length: >= 3 } && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
    }

    static int ConsumeLineEnding(string text, int index) {
        if (text[index] == '\r' && index + 1 < text.Length && text[index + 1] == '\n') {
            return 2;
        }

        return 1;
    }

    static string Quote(string value) {
        if (value.Length == 0) {
            return string.Empty;
        }

        bool needsQuotes = value.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0
            || char.IsWhiteSpace(value[0])
            || char.IsWhiteSpace(value[^1]);
        if (!needsQuotes) {
            return value;
        }

        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    enum FieldState {
        Start,
        Unquoted,
        Quoted,
        AfterQuote,
    }
}
