using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using BusDriver.Core.Vfs;

namespace BusDriver.Core.fs;

/// <summary>
/// One <c>texture</c> entry of an ETS2 <c>.mat</c> automat file: the slot name the material
/// shader binds it to (<c>texture</c>, <c>texture_reflection</c>, <c>fuzzy_reflection</c>, ...),
/// the <c>.tobj</c> source path and the sampler settings that were stored next to it.
/// </summary>
public sealed class Ets2AutomatTexture {
    public string Slot = "";
    /// <summary>Source path exactly as stored (usually with a leading slash, e.g. <c>/vehicle/...</c>).</summary>
    public string Source = "";
    public Dictionary<string, string> Parameters = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Source path converted to a mounted-VFS path (no leading slash).</summary>
    public string VfsPath => Ets2ModelIo.Normalize(Source);

    public override string ToString() => $"{Slot} -> {Source}";
}

/// <summary>
/// Parser for ETS2 <c>.mat</c> automat material files (the files under <c>/automat/xx/&lt;hash&gt;.mat</c>
/// that a PMD material slot points at). The text is an engine unit file: an <c>effect</c> name plus
/// scalar parameters and nested <c>texture</c> blocks. The parser is deliberately tolerant: unknown
/// keys are kept as raw parameter text and never cause a failure.
/// </summary>
public sealed class Ets2Automat {
    public string Name = "";
    /// <summary>Shader effect, e.g. <c>eut2.dif.spec.rfx</c> or <c>eut2.fakeshadow.rfx</c>.</summary>
    public string Effect = "";
    /// <summary>Scalar parameters of the effect block (raw values; brace blocks keep their raw text).</summary>
    public Dictionary<string, string> Parameters = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Material textures in file order.</summary>
    public List<Ets2AutomatTexture> Textures { get; } = new();

    private readonly List<string> _problems = new();

    /// <summary>Non-fatal parse problems (unbalanced braces, missing effect, ...).</summary>
    public IReadOnlyList<string> Problems => _problems;

    /// <summary>True when the material is one of the shadow-pass effects that render no visible surface.</summary>
    public bool IsShadowEffect =>
        Effect.Contains("shadow", StringComparison.OrdinalIgnoreCase);

    /// <summary>Parameter value by key, "" when absent.</summary>
    public string GetParameter(string key) => Parameters.TryGetValue(key, out string? value) ? value : "";

    /// <summary>Texture by slot name (case-insensitive), null when absent.</summary>
    public Ets2AutomatTexture? FindTexture(string slot) {
        foreach (Ets2AutomatTexture texture in Textures) {
            if (string.Equals(texture.Slot, slot, StringComparison.OrdinalIgnoreCase)) {
                return texture;
            }
        }
        return null;
    }

    /// <summary>Reads and parses an automat through the mounted VFS (game-relative path).</summary>
    public static Ets2Automat Load(IVirtualFileSystem vfs, string gamePath) {
        if (!TryLoad(vfs, gamePath, out Ets2Automat? automat, out string error)) {
            throw new InvalidDataException(error);
        }
        return automat!;
    }

    /// <summary>Reads and parses an automat; returns false with a message instead of throwing.</summary>
    public static bool TryLoad(IVirtualFileSystem vfs, string gamePath, out Ets2Automat? automat, out string error) {
        automat = null;
        if (!Ets2ModelIo.TryReadAll(vfs, gamePath, out byte[] data, out error)) {
            return false;
        }
        string text = Encoding.UTF8.GetString(data);
        automat = Parse(text, gamePath);
        return true;
    }

    /// <summary>Parses automat text. Never throws; structural oddities are reported in <see cref="Problems"/>.</summary>
    public static Ets2Automat Parse(string text, string name = "") {
        var automat = new Ets2Automat { Name = name };
        automat.Decode(text);
        return automat;
    }

    private void Decode(string text) {
        var parser = new AutomatTextParser(text);
        try {
            ParseEntries(parser, Parameters, Textures, topLevel: true);
        } catch (FormatException ex) {
            _problems.Add(ex.Message);
        }
        if (Parameters.TryGetValue("effect", out string? effect)) {
            Effect = effect;
        } else {
            _problems.Add("missing 'effect' key");
        }
    }

    private void ParseEntries(AutomatTextParser parser, Dictionary<string, string> parameters,
        List<Ets2AutomatTexture> textures, bool topLevel) {
        while (true) {
            AutomatToken key = parser.Next();
            if (key.Kind == AutomatTokenKind.EndOfFile) {
                if (!topLevel) {
                    _problems.Add("unexpected end of file inside a block");
                }
                return;
            }
            if (key.Kind == AutomatTokenKind.RightBrace) {
                if (!topLevel) {
                    return;
                }
                _problems.Add("stray '}' at top level");
                continue;
            }
            if (key.Kind == AutomatTokenKind.Colon) {
                _problems.Add("stray ':' at top level");
                continue;
            }

            AutomatToken colon = parser.Next();
            if (colon.Kind != AutomatTokenKind.Colon) {
                _problems.Add($"expected ':' after '{key.Text}'");
                if (colon.Kind == AutomatTokenKind.EndOfFile) {
                    return;
                }
                continue;
            }

            if (parser.Peek().Kind == AutomatTokenKind.LeftBrace) {
                string block = parser.ReadBalancedBlock();
                if (string.Equals(key.Text, "texture", StringComparison.OrdinalIgnoreCase)) {
                    _problems.Add("'texture' entry without a slot name");
                } else {
                    parameters[key.Text] = block;
                }
                continue;
            }

            AutomatToken value = parser.Next();
            if (value.Kind == AutomatTokenKind.EndOfFile) {
                _problems.Add($"missing value for '{key.Text}'");
                return;
            }

            if (parser.Peek().Kind == AutomatTokenKind.LeftBrace) {
                if (string.Equals(key.Text, "texture", StringComparison.OrdinalIgnoreCase)) {
                    var texture = new Ets2AutomatTexture { Slot = value.Text };
                    ParseTextureBlock(parser, texture);
                    textures.Add(texture);
                } else if (string.Equals(key.Text, "effect", StringComparison.OrdinalIgnoreCase)) {
                    parameters[key.Text] = value.Text;
                    ParseBlockEntries(parser, parameters, textures);
                } else {
                    parameters[key.Text] = value.Text + " " + parser.ReadBalancedBlock();
                }
                continue;
            }

            parameters[key.Text] = value.Text;
        }
    }

    /// <summary>Parses an already-looked-at <c>{ ... }</c> block into parameters/textures.</summary>
    private void ParseBlockEntries(AutomatTextParser parser, Dictionary<string, string> parameters,
        List<Ets2AutomatTexture> textures) {
        parser.Next(); // consume '{'
        ParseEntries(parser, parameters, textures, topLevel: false);
    }

    private void ParseTextureBlock(AutomatTextParser parser, Ets2AutomatTexture texture) {
        parser.Next(); // consume '{'
        while (true) {
            AutomatToken key = parser.Next();
            if (key.Kind == AutomatTokenKind.EndOfFile) {
                _problems.Add($"unterminated texture block '{texture.Slot}'");
                return;
            }
            if (key.Kind == AutomatTokenKind.RightBrace) {
                return;
            }
            AutomatToken colon = parser.Next();
            if (colon.Kind != AutomatTokenKind.Colon) {
                _problems.Add($"texture '{texture.Slot}': expected ':' after '{key.Text}'");
                continue;
            }
            if (parser.Peek().Kind == AutomatTokenKind.LeftBrace) {
                texture.Parameters[key.Text] = parser.ReadBalancedBlock();
                continue;
            }
            AutomatToken value = parser.Next();
            if (value.Kind == AutomatTokenKind.EndOfFile) {
                _problems.Add($"texture '{texture.Slot}': missing value for '{key.Text}'");
                return;
            }
            if (string.Equals(key.Text, "source", StringComparison.OrdinalIgnoreCase)) {
                texture.Source = value.Text;
            } else {
                texture.Parameters[key.Text] = value.Text;
            }
        }
    }

    public override string ToString() =>
        $"{Name}: effect={Effect} textures={Textures.Count}";
}

internal enum AutomatTokenKind {
    Word,
    String,
    Colon,
    LeftBrace,
    RightBrace,
    EndOfFile,
}

internal readonly struct AutomatToken {
    public AutomatToken(AutomatTokenKind kind, string text) {
        Kind = kind;
        Text = text;
    }

    public AutomatTokenKind Kind { get; }
    public string Text { get; }
}

/// <summary>
/// Minimal tokenizer for ETS2 unit text: bare words, double-quoted strings, <c>:</c>, <c>{</c>,
/// <c>}</c>; <c>#</c> starts a line comment. Commas and whitespace are separators.
/// </summary>
internal sealed class AutomatTextParser {
    private readonly string _text;
    private int _position;
    private AutomatToken? _peeked;

    public AutomatTextParser(string text) {
        _text = text ?? "";
    }

    public AutomatToken Peek() {
        _peeked ??= ReadToken();
        return _peeked.Value;
    }

    public AutomatToken Next() {
        if (_peeked.HasValue) {
            AutomatToken token = _peeked.Value;
            _peeked = null;
            return token;
        }
        return ReadToken();
    }

    /// <summary>Consumes a balanced <c>{ ... }</c> block and returns its raw inner text.</summary>
    public string ReadBalancedBlock() {
        AutomatToken open = Next();
        if (open.Kind != AutomatTokenKind.LeftBrace) {
            throw new FormatException("expected '{'");
        }
        int depth = 1;
        var builder = new StringBuilder();
        while (true) {
            AutomatToken token = Next();
            switch (token.Kind) {
                case AutomatTokenKind.EndOfFile:
                    throw new FormatException("unbalanced '{'");
                case AutomatTokenKind.LeftBrace:
                    depth++;
                    builder.Append('{');
                    break;
                case AutomatTokenKind.RightBrace:
                    depth--;
                    if (depth == 0) {
                        return builder.ToString().Trim();
                    }
                    builder.Append('}');
                    break;
                case AutomatTokenKind.Colon:
                    builder.Append(':');
                    break;
                default:
                    if (builder.Length > 0 && builder[^1] != '{' && builder[^1] != ':') {
                        builder.Append(' ');
                    }
                    builder.Append(token.Text);
                    break;
            }
        }
    }

    private AutomatToken ReadToken() {
        while (_position < _text.Length) {
            char c = _text[_position];
            if (char.IsWhiteSpace(c) || c == ',') {
                _position++;
                continue;
            }
            if (c == '#') {
                while (_position < _text.Length && _text[_position] != '\n') {
                    _position++;
                }
                continue;
            }
            break;
        }

        if (_position >= _text.Length) {
            return new AutomatToken(AutomatTokenKind.EndOfFile, "");
        }

        char current = _text[_position];
        switch (current) {
            case ':':
                _position++;
                return new AutomatToken(AutomatTokenKind.Colon, ":");
            case '{':
                _position++;
                return new AutomatToken(AutomatTokenKind.LeftBrace, "{");
            case '}':
                _position++;
                return new AutomatToken(AutomatTokenKind.RightBrace, "}");
            case '"': {
                _position++;
                var builder = new StringBuilder();
                while (_position < _text.Length) {
                    char c = _text[_position++];
                    if (c == '\\' && _position < _text.Length) {
                        builder.Append(_text[_position++]);
                        continue;
                    }
                    if (c == '"') {
                        break;
                    }
                    builder.Append(c);
                }
                return new AutomatToken(AutomatTokenKind.String, builder.ToString());
            }
        }

        int start = _position;
        while (_position < _text.Length) {
            char c = _text[_position];
            if (char.IsWhiteSpace(c) || c == ',' || c == ':' || c == '{' || c == '}' || c == '#') {
                break;
            }
            _position++;
        }
        return new AutomatToken(AutomatTokenKind.Word, _text[start.._position]);
    }
}
