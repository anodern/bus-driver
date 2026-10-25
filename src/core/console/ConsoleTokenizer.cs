using System;
using System.Collections.Generic;
using System.Text;

namespace BusDriver.Core.Terminal;

/// <summary>Result of tokenising a console line.</summary>
public sealed class ConsoleTokenizeResult {
    public List<string> Tokens { get; } = new();
    public bool Truncated { get; set; }
    public bool UnterminatedQuote { get; set; }
    public bool Empty => Tokens.Count == 0;
}

/// <summary>
/// Port of the original Prism3D console tokenizer (<c>FUN_00427F10</c>):
/// <list type="bullet">
/// <item>separators are spaces; when the separator is a space, TAB also separates;</item>
/// <item><c>'...'</c> copies verbatim; <c>"..."</c> supports backslash escapes;</item>
/// <item>unquoted backslash escapes the next character;</item>
/// <item><c>$name</c> / <c>${name}</c> expand to the cvar value when expansion is enabled
/// (unknown variables expand to nothing);</item>
/// <item>limits: 128 tokens and 2047 characters of token text.</item>
/// </list>
/// There is no comment syntax here; <c>#</c> comments are handled by the exec file line reader.
/// </summary>
public sealed class ConsoleTokenizer {
    public const int MaxTokens = 128;
    public const int MaxTokenText = 2047;

    /// <summary>Resolves a cvar name to its current value, or null when the variable is unknown.</summary>
    public Func<string, string?>? ExpandCvar { get; set; }

    public ConsoleTokenizeResult Tokenize(string line, bool expandVariables) {
        var result = new ConsoleTokenizeResult();
        if (string.IsNullOrEmpty(line)) {
            return result;
        }

        var token = new StringBuilder();
        int totalText = 0;
        int i = 0;

        void Flush() {
            if (result.Tokens.Count >= MaxTokens) {
                result.Truncated = true;
                token.Clear();
                return;
            }
            if (token.Length == 0) {
                return;
            }
            if (totalText + token.Length > MaxTokenText) {
                int room = Math.Max(0, MaxTokenText - totalText);
                if (room > 0) {
                    result.Tokens.Add(token.ToString(0, room));
                    totalText += room;
                }
                result.Truncated = true;
                token.Clear();
                return;
            }
            string text = token.ToString();
            result.Tokens.Add(text);
            totalText += text.Length;
            token.Clear();
        }

        while (i < line.Length && result.Tokens.Count < MaxTokens) {
            char c = line[i];

            if (c == ' ' || c == '\t') {
                Flush();
                i++;
                continue;
            }

            if (c == '\'') {
                i++;
                while (i < line.Length && line[i] != '\'') {
                    token.Append(line[i]);
                    i++;
                }
                if (i < line.Length) {
                    i++; // closing quote
                } else {
                    result.UnterminatedQuote = true;
                }
                continue;
            }

            if (c == '"') {
                i++;
                while (i < line.Length && line[i] != '"') {
                    if (line[i] == '\\' && i + 1 < line.Length) {
                        token.Append(line[i + 1]);
                        i += 2;
                        continue;
                    }
                    token.Append(line[i]);
                    i++;
                }
                if (i < line.Length) {
                    i++;
                } else {
                    result.UnterminatedQuote = true;
                }
                continue;
            }

            if (c == '\\' && i + 1 < line.Length) {
                token.Append(line[i + 1]);
                i += 2;
                continue;
            }

            if (expandVariables && c == '$') {
                int start = i;
                i++;
                string name;
                if (i < line.Length && line[i] == '{') {
                    int close = line.IndexOf('}', i + 1);
                    if (close < 0) {
                        name = line.Substring(i + 1);
                        i = line.Length;
                    } else {
                        name = line.Substring(i + 1, close - i - 1);
                        i = close + 1;
                    }
                } else {
                    int nameStart = i;
                    while (i < line.Length && (char.IsLetterOrDigit(line[i]) || line[i] == '_') && i - nameStart < 31) {
                        i++;
                    }
                    name = line.Substring(nameStart, i - nameStart);
                }

                if (name.Length > 0 && ExpandCvar != null) {
                    string? value = ExpandCvar(name);
                    if (value != null) {
                        token.Append(value);
                    }
                } else if (start == i) {
                    // Lone '$' at end of input: keep it literal (defensive, original ends the loop).
                    token.Append('$');
                }
                continue;
            }

            token.Append(c);
            i++;
        }

        if (result.Tokens.Count >= MaxTokens || i < line.Length) {
            result.Truncated = result.Truncated || i < line.Length;
        }
        Flush();
        return result;
    }
}
