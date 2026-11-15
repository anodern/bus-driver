using BusDriver.Core;
using BusDriver.Core.fs.units;
using BusDriver.Core.Vfs;
using SimpleJSON;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace BusDriver.Core.fs {
    /// <summary>
    /// Parser for the SCS <c>SiiNunit</c> plain-text format.
    ///
    /// <para>Grammar (as documented at
    /// https://modding.scssoft.com/wiki/Documentation/Engine/Units): a <c>SiiNunit</c> header,
    /// an opening <c>{</c>, then any number of <c>unit_class : unit.name { field: value }</c>
    /// blocks and a closing <c>}</c>. Comments are <c>#</c> or <c>//</c> up to the end of the line
    /// and <c>/* ... */</c> blocks; they may appear anywhere outside a quoted string, including
    /// between a unit header and its opening brace and after a value on the same line.
    /// <c>@include "file"</c> directives at the start of a line are expanded before parsing when
    /// the document is read through a VFS.</para>
    ///
    /// <para>Attribute values are intentionally kept textual, exactly like the legacy parser did:
    /// quotes, tuples, placement syntax and <c>&hex</c> IEEE-754 floats stay verbatim and the
    /// historical <see cref="Unit.rawData"/> shape (scalars, <c>[]</c> arrays, indexed entries and
    /// the <c>name: N</c> declared count) is preserved. Only comment handling changed, which is
    /// what made documents such as <c>vehicle/driveable/velven1.sii</c> load in the original game
    /// but not here.</para>
    /// </summary>
    public class SiiNunit {
        public Dictionary<string, Unit> unitMap;
        public Dictionary<string, Unit> root;
        public Unit baseUnit;

        /// <summary>
        /// Unit class → instance mapping used while parsing. The one-argument constructor uses
        /// <see cref="CoreUnitFactory"/> so this parser stays usable in the engine-independent
        /// (headless) layer; runtime callers that need the Godot-coupled units pass
        /// <c>GameUnitFactory.Instance</c> explicitly.
        /// </summary>
        public readonly IUnitFactory UnitFactory;

        public SiiNunit(string path) : this(path, CoreUnitFactory.Instance) {
        }

        public SiiNunit(string path, IUnitFactory unitFactory) : this(path, unitFactory, null) {
        }

        /// <summary>
        /// Parses a SII document through <paramref name="vfs"/> (defaults to <see cref="GamePaths.Vfs"/>).
        /// The explicit VFS overload exists for headless tests that do not mount game data.
        /// </summary>
        public SiiNunit(string path, IUnitFactory unitFactory, IVirtualFileSystem vfs) {
            UnitFactory = unitFactory ?? CoreUnitFactory.Instance;
            unitMap = new Dictionary<string, Unit>();
            var normalized = GamePaths.NormalizeRelativePath(path);
            var fs = vfs ?? GamePaths.Vfs;

            // Read once through the VFS so a missing document still throws the same exception the
            // legacy parser produced (the include resolver would swallow the failure instead).
            string text;
            using (StreamReader sr = new(fs.OpenRead(normalized))) {
                text = sr.ReadToEnd();
            }

            // SII preprocessor: the original engine expands @include directives before parsing.
            // Only pay for the resolver when the raw document actually mentions one.
            if (text.Contains("@include", StringComparison.Ordinal)) {
                var includes = new SiiIncludeResolver(fs);
                text = includes.Expand(normalized);
                foreach (SiiIncludeError error in includes.Errors) {
                    System.Diagnostics.Debug.WriteLine($"SII include: {error}");
                }
            }

            ParseDocument(text);
        }

        SiiNunit(IUnitFactory unitFactory) {
            UnitFactory = unitFactory ?? CoreUnitFactory.Instance;
            unitMap = new Dictionary<string, Unit>();
        }

        /// <summary>
        /// Parses an in-memory SII document. Save files (high scores) are user data outside the game
        /// VFS, so they are read from text and parsed with the same SII grammar and unit factory as
        /// game documents. The text must still start with a <c>SiiNunit</c> header.
        /// </summary>
        public static SiiNunit ParseText(string text, IUnitFactory unitFactory) {
            var document = new SiiNunit(unitFactory);
            document.ParseDocument(text ?? "");
            return document;
        }

        void ParseDocument(string text) {
            var scanner = new Scanner(text);
            scanner.SkipTrivia();
            if (!scanner.TryReadMagic("SiiNunit")) {
                throw new FsException("不是有效的SiiNunit：缺少 SiiNunit 文件头");
            }
            if (!scanner.TryConsume('{')) {
                throw new FsException("不是有效的SiiNunit：SiiNunit 后缺少 '{'");
            }

            while (true) {
                scanner.SkipTrivia();
                if (scanner.AtEnd) {
                    // Tolerated by the original loader: stop at EOF even without the final brace.
                    break;
                }
                if (scanner.TryConsume('}')) {
                    // End of the SiiNunit document. Trailing text is ignored, as before.
                    break;
                }
                if (scanner.PeekChar == '@') {
                    // An unresolved @include directive (ParseText has no VFS to expand it from).
                    // The directive cannot contribute units here; skip the whole line instead of
                    // misinterpreting it as a unit header.
                    scanner.SkipLine();
                    continue;
                }

                int headerLine = scanner.Line;
                string header = scanner.ReadUntilOpenBrace();
                if (header == null) {
                    break;
                }

                string body = scanner.ReadUnitBody();
                if (body == null) {
                    break;
                }

                AddUnit(header, body, headerLine);
            }

            LinkNodes();
        }

        void AddUnit(string header, string body, int headerLine) {
            int colon = header.LastIndexOf(':');
            if (colon < 0) {
                throw new FsException($"不是有效的SiiNunit：第 {headerLine} 行的单元头缺少 ':'");
            }

            // Keep the legacy split exactly (last colon, so ui::window and other '::' class names
            // work). A missing class name (base/ui/options/gameplay_menu.sii has ": .handler") is
            // passed through to the factory like the legacy parser did instead of being rejected
            // here; the factory decides whether the class is usable.
            string className = header[..colon].Trim();
            string unitName = header.Substring(colon + 1).Trim().Trim('"');

            Unit unit = UnitFactory.Create(className);
            unit.UnitName = unitName;
            unit.rawData = GetKeyValues(body);
            unitMap.Add(unitName, unit);
        }

        private void LinkNodes() {
            foreach (KeyValuePair<string, Unit> kvp in unitMap) {
                try {
                    kvp.Value.Init(unitMap);
                } catch (Exception e) {
                    throw e;
                }
            }

            root = new Dictionary<string, Unit>();
            foreach (KeyValuePair<string, Unit> kvp in unitMap) {
                if (!kvp.Value.rawData.HasKey("my_parent")) {
                    root.Add(kvp.Key, kvp.Value);
                } else {
                    string na = kvp.Value.rawData["my_parent"];
                    if (na.Equals("null")) {
                        root.Add(kvp.Key, kvp.Value);
                    }
                }
            }
        }

        /// <summary>
        /// Turns one unit body into the historical <see cref="Unit.rawData"/> JSON shape. The body
        /// arrives with comments already replaced by whitespace, so a <c>#</c> or <c>//</c> inside
        /// a quoted value is preserved instead of truncating the value.
        /// </summary>
        private JSONObject GetKeyValues(string total) {
            if (string.IsNullOrEmpty(total)) {
                return null;
            }
            JSONObject keys = new();
            foreach (string rawLine in total.Split('\n')) {
                string temp = rawLine.Trim();

                if (temp.Contains(":")) {
                    //属性行
                    int index = temp.IndexOf(':');
                    string keyName = temp[..index].Trim();
                    string value = temp.Substring(index + 1, temp.Length - index - 1).Trim();
                    if (keyName.Length == 0) {
                        continue;
                    }

                    // "name: N" is the explicit element count for a following "name[i]" / "name[]"
                    // block. Preserve it under name+DeclaredCountSuffix instead of letting the array
                    // overwrite it (or the count overwrite a previously built array).
                    int bracket = keyName.IndexOf('[');
                    if (bracket > 0 && keyName.EndsWith("]")) {
                        string arrName = keyName[..bracket].Trim();
                        string idxStr = keyName.Substring(bracket + 1, keyName.Length - bracket - 2).Trim();
                        PromoteDeclaredCount(keys, arrName);
                        if (keys[arrName] is not JSONArray) {
                            keys[arrName] = new JSONArray();
                        }
                        if (idxStr.Length == 0) {
                            // "name[]:" entries are sequential (order is the declaration order).
                            keys[arrName].Add(value);
                            continue;
                        }
                        if (int.TryParse(idxStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int arrIdx) && arrIdx >= 0) {
                            keys[arrName][arrIdx] = value;
                            continue;
                        }
                        // Unrecognised index syntax: keep the raw key so nothing is silently dropped.
                        keys[keyName] = value;
                        continue;
                    }

                    if (keys[keyName] is JSONArray) {
                        PromoteDeclaredCount(keys, keyName);
                        keys[keyName + Unit.DeclaredCountSuffix] = value;
                        continue;
                    }

                    keys[keyName] = value;
                }
            }
            return keys;
        }

        /// <summary>
        /// Moves a scalar <c>name: N</c> already stored under <paramref name="key"/> to
        /// <c>name+DeclaredCountSuffix</c> before the array form of the same key replaces it.
        /// </summary>
        static void PromoteDeclaredCount(JSONObject keys, string key) {
            if (keys[key] is JSONArray || !keys.HasKey(key)) {
                return;
            }
            if (!keys.HasKey(key + Unit.DeclaredCountSuffix)) {
                keys[key + Unit.DeclaredCountSuffix] = keys[key];
            }
        }

        /// <summary>
        /// Character scanner that removes SII comments while preserving every other character.
        /// Quoted strings are copied verbatim (so <c>#</c>, <c>//</c>, <c>{</c> and <c>}</c> inside
        /// them are not interpreted); comments are replaced by spaces and their newlines are kept,
        /// so the line-oriented attribute parser still receives one attribute per line.
        /// </summary>
        sealed class Scanner {
            readonly string _text;
            int _pos;
            int _line = 1;

            public Scanner(string text) {
                _text = text;
            }

            public bool AtEnd => _pos >= _text.Length;

            public int Line => _line;

            public char PeekChar => AtEnd ? '\0' : _text[_pos];

            char Peek(int offset) {
                int index = _pos + offset;
                return index >= 0 && index < _text.Length ? _text[index] : '\0';
            }

            /// <summary>Skips whitespace (including a UTF-8 BOM), line comments and block comments.</summary>
            public void SkipTrivia() {
                while (!AtEnd) {
                    char c = _text[_pos];
                    if (c == '\uFEFF' || char.IsWhiteSpace(c)) {
                        if (c == '\n') {
                            _line++;
                        }
                        _pos++;
                        continue;
                    }
                    if (c == '#') {
                        SkipLine();
                        continue;
                    }
                    if (c == '/' && Peek(1) == '/') {
                        SkipLine();
                        continue;
                    }
                    if (c == '/' && Peek(1) == '*') {
                        SkipBlockComment();
                        continue;
                    }
                    break;
                }
            }

            /// <summary>Skips one whole line, consuming its newline.</summary>
            public void SkipLine() {
                while (!AtEnd && _text[_pos] != '\n') {
                    _pos++;
                }
                if (!AtEnd) {
                    _pos++;
                    _line++;
                }
            }

            /// <summary>Reads a keyword after trivia; returns false when the text does not start with it.</summary>
            public bool TryReadMagic(string magic) {
                SkipTrivia();
                if (_pos + magic.Length > _text.Length) {
                    return false;
                }
                if (string.CompareOrdinal(_text, _pos, magic, 0, magic.Length) != 0) {
                    return false;
                }
                _pos += magic.Length;
                return true;
            }

            /// <summary>Consumes <paramref name="expected"/> after trivia; returns false otherwise.</summary>
            public bool TryConsume(char expected) {
                SkipTrivia();
                if (AtEnd || _text[_pos] != expected) {
                    return false;
                }
                _pos++;
                return true;
            }

            /// <summary>
            /// Reads the unit header (<c>class : name</c>) up to and including the opening brace.
            /// Returns null at EOF before a brace, matching the legacy parser's tolerance.
            /// </summary>
            public string ReadUntilOpenBrace() {
                var builder = new StringBuilder();
                while (!AtEnd) {
                    char c = _text[_pos];
                    if (c == '"') {
                        CopyQuoted(builder);
                        continue;
                    }
                    if (c == '#') {
                        CopyLineComment(builder);
                        continue;
                    }
                    if (c == '/' && Peek(1) == '/') {
                        CopyLineComment(builder);
                        continue;
                    }
                    if (c == '/' && Peek(1) == '*') {
                        CopyBlockComment(builder);
                        continue;
                    }
                    if (c == '{') {
                        _pos++;
                        return builder.ToString();
                    }
                    if (c == '\n') {
                        _line++;
                    }
                    builder.Append(c);
                    _pos++;
                }
                return null;
            }

            /// <summary>
            /// Reads a unit body up to the matching closing brace, honouring quoted strings and
            /// comments. Returns null at EOF before the brace, matching the legacy tolerance.
            /// </summary>
            public string ReadUnitBody() {
                var builder = new StringBuilder();
                int depth = 0;
                while (!AtEnd) {
                    char c = _text[_pos];
                    if (c == '"') {
                        CopyQuoted(builder);
                        continue;
                    }
                    if (c == '#') {
                        CopyLineComment(builder);
                        continue;
                    }
                    if (c == '/' && Peek(1) == '/') {
                        CopyLineComment(builder);
                        continue;
                    }
                    if (c == '/' && Peek(1) == '*') {
                        CopyBlockComment(builder);
                        continue;
                    }
                    if (c == '{') {
                        depth++;
                        builder.Append(c);
                        _pos++;
                        continue;
                    }
                    if (c == '}') {
                        _pos++;
                        if (depth == 0) {
                            return builder.ToString();
                        }
                        depth--;
                        builder.Append(c);
                        continue;
                    }
                    if (c == '\n') {
                        _line++;
                    }
                    builder.Append(c);
                    _pos++;
                }
                return null;
            }

            /// <summary>Copies a quoted string verbatim; a backslash escapes the next character.</summary>
            void CopyQuoted(StringBuilder builder) {
                builder.Append('"');
                _pos++;
                while (!AtEnd) {
                    char c = _text[_pos];
                    if (c == '\\' && _pos + 1 < _text.Length) {
                        builder.Append(c).Append(_text[_pos + 1]);
                        if (_text[_pos + 1] == '\n') {
                            _line++;
                        }
                        _pos += 2;
                        continue;
                    }
                    if (c == '"') {
                        builder.Append(c);
                        _pos++;
                        return;
                    }
                    if (c == '\n') {
                        _line++;
                    }
                    builder.Append(c);
                    _pos++;
                }
            }

            /// <summary>Replaces the rest of the line with spaces; the newline is left to the caller.</summary>
            void CopyLineComment(StringBuilder builder) {
                while (!AtEnd && _text[_pos] != '\n') {
                    builder.Append(' ');
                    _pos++;
                }
            }

            void SkipBlockComment() {
                _pos += 2;
                while (!AtEnd) {
                    char c = _text[_pos];
                    if (c == '*' && Peek(1) == '/') {
                        _pos += 2;
                        return;
                    }
                    if (c == '\n') {
                        _line++;
                    }
                    _pos++;
                }
            }

            void CopyBlockComment(StringBuilder builder) {
                _pos += 2;
                builder.Append("  ");
                while (!AtEnd) {
                    char c = _text[_pos];
                    if (c == '*' && Peek(1) == '/') {
                        builder.Append("  ");
                        _pos += 2;
                        return;
                    }
                    if (c == '\n') {
                        _line++;
                        builder.Append('\n');
                    } else {
                        builder.Append(' ');
                    }
                    _pos++;
                }
            }
        }
    }

}
