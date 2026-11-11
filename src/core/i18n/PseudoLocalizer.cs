using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace BusDriver.Core.I18n;

/// <summary>
/// Pseudo-localization used to catch hard-coded English text and layout overflow before real
/// translations arrive (docs/ui-development-plan.md §5 M5). The transform wraps the text in
/// <c>⟦…⟧</c>, replaces ASCII letters with accented look-alikes and repeats every third letter
/// (CJK characters repeat every second one) so the string grows roughly 1.3–1.5×. Runtime
/// placeholders (<c>{0}</c>, <c>{name}</c>) and unresolved <c>@@token@@</c> references are left
/// untouched so formatting keeps working.
/// </summary>
public static class PseudoLocalizer {
    /// <summary>Left marker prefixed to every pseudo-localized string.</summary>
    public const string OpenMarker = "⟦";

    /// <summary>Right marker appended to every pseudo-localized string.</summary>
    public const string CloseMarker = "⟧";

    static readonly Regex s_protected = new(@"\{[^}\r\n]*\}|@@[^@\r\n]+@@", RegexOptions.Compiled);

    static readonly Dictionary<char, char> s_accents = new() {
        ['a'] = 'á', ['b'] = 'ƀ', ['c'] = 'ć', ['d'] = 'đ', ['e'] = 'é', ['f'] = 'ƒ',
        ['g'] = 'ĝ', ['h'] = 'ĥ', ['i'] = 'í', ['j'] = 'ĵ', ['k'] = 'ķ', ['l'] = 'ĺ',
        ['m'] = 'ḿ', ['n'] = 'ń', ['o'] = 'ó', ['p'] = 'ṕ', ['q'] = 'ʠ', ['r'] = 'ŕ',
        ['s'] = 'š', ['t'] = 'ţ', ['u'] = 'ú', ['v'] = 'ṽ', ['w'] = 'ŵ', ['x'] = 'ẋ',
        ['y'] = 'ý', ['z'] = 'ž',
    };

    /// <summary>
    /// Pseudo-localizes <paramref name="text"/>. Null and empty strings are returned unchanged
    /// (an intentionally empty label must stay empty).
    /// </summary>
    public static string Transform(string? text) {
        if (string.IsNullOrEmpty(text)) {
            return text ?? string.Empty;
        }

        var builder = new StringBuilder(text.Length + 8);
        builder.Append(OpenMarker);
        int counter = 0;
        int index = 0;
        while (index < text.Length) {
            Match protectedMatch = s_protected.Match(text, index);
            if (protectedMatch.Success && protectedMatch.Index == index) {
                builder.Append(protectedMatch.Value);
                index += protectedMatch.Length;
                continue;
            }

            char ch = text[index];
            index++;
            if (IsCjk(ch)) {
                builder.Append(ch);
                counter++;
                if (counter % 2 == 0) {
                    builder.Append(ch);
                }
                continue;
            }

            if (ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z') {
                char accented = Accent(ch);
                builder.Append(accented);
                counter++;
                if (counter % 3 == 0) {
                    builder.Append(accented);
                }
                continue;
            }

            builder.Append(ch);
        }

        builder.Append(CloseMarker);
        return builder.ToString();
    }

    /// <summary>Accents one ASCII letter (uppercase keeps its case).</summary>
    public static char Accent(char ch) {
        if (ch is >= 'a' and <= 'z') {
            return s_accents.TryGetValue(ch, out char mapped) ? mapped : ch;
        }

        if (ch is >= 'A' and <= 'Z') {
            char lower = char.ToLowerInvariant(ch);
            if (s_accents.TryGetValue(lower, out char mapped)) {
                return char.ToUpperInvariant(mapped);
            }
        }

        return ch;
    }

    /// <summary>True for the CJK unified ideographs (and CJK punctuation) the UI may contain.</summary>
    public static bool IsCjk(char ch) {
        return ch is >= '\u3400' and <= '\u4DBF'
            or >= '\u4E00' and <= '\u9FFF'
            or >= '\uF900' and <= '\uFAFF'
            or >= '\u3000' and <= '\u303F';
    }
}
