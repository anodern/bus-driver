using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.fs.units;
using BusDriver.Core.Vfs;

namespace BusDriver.Smoke;

/// <summary>
/// Headless acceptance tests for the SCS <c>SiiNunit</c> text parser
/// (<see cref="SiiNunit"/>), with emphasis on the comment rules documented at
/// https://modding.scssoft.com/wiki/Documentation/Engine/Units:
///  - <c>#</c> and <c>//</c> line comments, <c>/* ... */</c> block comments, anywhere outside a
///    quoted string (including between a unit header and its opening brace);
///  - comment characters inside quoted values stay literal;
///  - braces/colons inside comments and strings do not change the document structure;
///  - the legacy <see cref="Unit.rawData"/> shape (scalars, arrays, declared counts) is unchanged;
///  - <c>@include</c> expansion through a VFS;
///  - the real <c>vehicle/driveable/velven1.sii</c> definition (skipped when base is not mounted).
/// </summary>
internal static class SiiParserTests {
    static int _checks;
    static int _failures;

    public static int Run() {
        _checks = 0;
        _failures = 0;

        // The real-data check needs the user-provided base/; the in-memory checks do not.
        GamePaths.MountGameData();

        TestCommentBetweenHeaderAndBrace();
        TestInlineLineComments();
        TestBlockComments();
        TestQuotedDelimitersStayLiteral();
        TestArraysAndDeclaredCounts();
        TestColonClassNames();
        TestClasslessUnitTolerated();
        TestMissingHeaderThrows();
        TestIncludeExpansion();
        TestSiiTextParserComments();
        TestRealVelvenDefinition();

        Console.WriteLine($"SiiParserTests: {_checks} checks, {_failures} failures");
        if (_failures == 0) {
            Console.WriteLine("SiiParserTests PASS");
            return 0;
        }

        Console.WriteLine("SiiParserTests FAIL");
        return 1;
    }

    // -------------------------------------------------------------------------------------------
    // velven1 pattern: a commented-out unit line between the header and its opening brace.
    // -------------------------------------------------------------------------------------------
    static void TestCommentBetweenHeaderAndBrace() {
        SiiNunit doc = Parse("""
SiiNunit
{
driveable_vehicle_data: vehicle.velven1
#driveable_vehicle_data: vehicle.schoolbus1
{
	model: "/vehicle/driveable/velven/velven.pmd"
	wheel_mass: 50.0
	capacity_sitting: 32
}
}
""");

        Check(doc.unitMap.Count == 1, $"commented unit line does not create an extra unit ({doc.unitMap.Count})");
        Check(doc.unitMap.ContainsKey("vehicle.velven1"),
            "the unit keeps the name from the live header line");
        Check(!doc.unitMap.ContainsKey("vehicle.schoolbus1"),
            "the commented-out header line is not parsed as a unit");

        Unit? unit = Get(doc, "vehicle.velven1");
        Check(unit?.ClassName == "driveable_vehicle_data", "the class name is not taken from the comment");
        Check(Value(unit, "model") == "\"/vehicle/driveable/velven/velven.pmd\"",
            "quoted paths keep their quotes like the legacy parser");
        Check(Value(unit, "wheel_mass") == "50.0", "numeric fields parse after a commented header line");
        Check(Value(unit, "capacity_sitting") == "32", "fields after the comment block are kept");
    }

    // -------------------------------------------------------------------------------------------
    // Inline # and // comments after values.
    // -------------------------------------------------------------------------------------------
    static void TestInlineLineComments() {
        SiiNunit doc = Parse("""
SiiNunit
{
driveable_vehicle_data: vehicle.inline // Some unit
{
	a: 1 # trailing hash comment
	b: 2 // trailing slash comment
	c: "keep # and // inside" # strip this
	d: "" // empty value
	corner:"/material/ui/frame/c01.mat"   # no space before the colon
}
}
""");

        Unit? unit = Get(doc, "vehicle.inline");
        Check(unit != null, "unit with a trailing // header comment still loads");
        Check(Value(unit, "a") == "1", "trailing # comment is stripped from a numeric value");
        Check(Value(unit, "b") == "2", "trailing // comment is stripped from a numeric value");
        Check(Value(unit, "c") == "\"keep # and // inside\"",
            "comment markers inside a quoted value stay literal");
        Check(Value(unit, "d") == "\"\"", "an empty quoted value stays empty");
        Check(Value(unit, "corner") == "\"/material/ui/frame/c01.mat\"",
            "a value comment is stripped when the key has no space before ':'");
    }

    // -------------------------------------------------------------------------------------------
    // Block comments, including braces/colons inside them and comments around the header.
    // -------------------------------------------------------------------------------------------
    static void TestBlockComments() {
        SiiNunit doc = Parse("""
/* File header comment with braces { } and a colon: that must not open a unit. */
SiiNunit
{
driveable_vehicle_data: vehicle.block
{
	/* block comment with } and # and // and : inside
	   spanning two lines, still inside the unit */
	value: 3.5
	text: "/* not a comment */"
}
}
""");

        Check(doc.unitMap.Count == 1, $"block comments do not create stray units ({doc.unitMap.Count})");
        Unit? unit = Get(doc, "vehicle.block");
        Check(unit != null, "unit after a block comment loads");
        Check(Value(unit, "value") == "3.5", "block comments are ignored inside a unit body");
        Check(Value(unit, "text") == "\"/* not a comment */\"",
            "block-comment markers inside a quoted value stay literal");
    }

    // -------------------------------------------------------------------------------------------
    // A quoted '}' must not terminate the unit, and a quoted '{' must not nest it.
    // -------------------------------------------------------------------------------------------
    static void TestQuotedDelimitersStayLiteral() {
        SiiNunit doc = Parse("""
SiiNunit
{
driveable_vehicle_data: vehicle.quoted
{
	text: "} {"
	nested: "a \"quoted\" value"
	after: 7
}
}
""");

        Unit? unit = Get(doc, "vehicle.quoted");
        Check(unit != null, "quoted braces do not end the unit block");
        Check(Value(unit, "text") == "\"} {\"", "quoted braces are preserved verbatim");
        Check(Value(unit, "nested") == "\"a \\\"quoted\\\" value\"",
            "escaped quotes inside a string do not end it");
        Check(Value(unit, "after") == "7", "fields after a quoted brace still parse");
    }

    // -------------------------------------------------------------------------------------------
    // Legacy rawData shape: [] arrays, indexed entries, declared counts, last scalar wins.
    // -------------------------------------------------------------------------------------------
    static void TestArraysAndDeclaredCounts() {
        SiiNunit doc = Parse("""
SiiNunit
{
mission: mission.test
{
	sun_idx: 1
	sun_idx[0]: 12
	icons: 2
	icons[]: "a"
	icons[]: "b"
	flags[0]: true
	flags[1]: false
	plain: 5
	plain: 6
}
}
""");

        Unit? unit = Get(doc, "mission.test");
        Check(unit != null, "array-bearing unit loads");
        Check(unit?.GetDeclaredCount("sun_idx") == 1,
            "name: N before an indexed array is kept as the declared count");
        Check(unit?.GetIntArray("sun_idx") is { Length: 1 } sun && sun[0] == 12,
            "indexed arrays keep their values");
        Check(unit?.GetStringArray("icons") is { Length: 2 } icons &&
              icons[0] == "\"a\"" && icons[1] == "\"b\"",
            "name[] arrays preserve order and quoting");
        Check(unit?.GetDeclaredCount("icons") == 2, "name: N before a [] array is kept as the count");
        Check(unit?.GetStringArray("flags") is { Length: 2 } flags &&
              flags[0] == "true" && flags[1] == "false",
            "indexed arrays with gaps keep their indices");
        Check(Value(unit, "plain") == "6", "the last scalar occurrence wins (legacy behavior)");
    }

    // -------------------------------------------------------------------------------------------
    // Unit class names may contain '::' (ui::window); the unit name is after the last colon.
    // -------------------------------------------------------------------------------------------
    static void TestColonClassNames() {
        SiiNunit doc = Parse("""
SiiNunit
{
ui::window: ui.test.window
{
	coords_l: 1
}
}
""");

        Unit? unit = Get(doc, "ui.test.window");
        Check(unit?.ClassName == "ui::window", "class names with '::' split at the last colon");
        Check(Value(unit, "coords_l") == "1", "ui::window fields parse");
    }

    // -------------------------------------------------------------------------------------------
    // base/ui/options/gameplay_menu.sii has ": .handler" (no class name); the legacy parser
    // tolerated it at the syntax level and let the unit factory decide, so keep doing that.
    // -------------------------------------------------------------------------------------------
    static void TestClasslessUnitTolerated() {
        SiiNunit doc = Parse("""
SiiNunit
{
ui::window : .entity0
{
	window_handler: .handler
}
 : .handler
{
	window_link: .entity0
}
}
""");

        Unit? handler = Get(doc, ".handler");
        Check(handler != null, "a unit header without a class name is still registered");
        Check(handler?.ClassName == "", "the empty class name is passed through to the unit factory");
        Check(Value(handler, "window_link") == ".entity0", "class-less unit fields parse");
    }

    // -------------------------------------------------------------------------------------------
    // Documents without the SiiNunit magic mark are rejected.
    // -------------------------------------------------------------------------------------------
    static void TestMissingHeaderThrows() {
        bool threw = false;
        try {
            Parse("""
driveable_vehicle_data: vehicle.bad
{
	model: "/x.pmd"
}
""");
        } catch (FsException) {
            threw = true;
        }
        Check(threw, "a document without the SiiNunit header is rejected");

        bool missingBrace = false;
        try {
            Parse("SiiNunit\n driveable_vehicle_data: vehicle.bad\n}\n");
        } catch (FsException) {
            missingBrace = true;
        }
        Check(missingBrace, "a SiiNunit header without its opening brace is rejected");
    }

    // -------------------------------------------------------------------------------------------
    // @include directives are expanded through the VFS before parsing (top level and body).
    // -------------------------------------------------------------------------------------------
    static void TestIncludeExpansion() {
        string root = Path.Combine(Path.GetTempPath(), "busdriver-sii-" + Guid.NewGuid().ToString("N"));
        try {
            Directory.CreateDirectory(root);
            Write(root, "root.sii", """
SiiNunit
{
driveable_vehicle_data: vehicle.root
{
@include "fields.sui"
	model: "/vehicle/root.pmd"
}
@include "other.sii"
}
""");
            Write(root, "fields.sui", "	wheel_mass: 12.5\n");
            Write(root, "other.sii", """
driveable_vehicle_data: vehicle.other
{
	n: 1
}
""");

            var doc = new SiiNunit("root.sii", new TestUnitFactory(), new DirectoryFs(root));
            Check(doc.unitMap.ContainsKey("vehicle.root"), "the including document's unit loads");
            Check(Value(Get(doc, "vehicle.root"), "wheel_mass") == "12.5",
                "an @include inside a unit body contributes fields");
            Check(Value(Get(doc, "vehicle.root"), "model") == "\"/vehicle/root.pmd\"",
                "fields after a body include are kept");
            Check(doc.unitMap.ContainsKey("vehicle.other"), "a top-level @include contributes whole units");
        } finally {
            try {
                Directory.Delete(root, recursive: true);
            } catch (IOException) {
            }
        }
    }

    // -------------------------------------------------------------------------------------------
    // The ETS2-side tokenizer (SiiText) follows the same comment rules.
    // -------------------------------------------------------------------------------------------
    static void TestSiiTextParserComments() {
        SiiDocument doc = SiiText.Parse("""
driver_vehicle: unit.name // trailing // comment
{
	a: 1 # trailing # comment
	b: "keep # // { } inside" # strip this
	c: 2 /* same-line block */
	/* multi-line block with { } and : inside */
	d: 3
}
""");

        Check(doc.Errors.Count == 0, $"SiiText tokenizer reports no errors ({string.Join("; ", doc.Errors)})");
        SiiUnit? unit = doc.FindUnit("unit.name");
        Check(unit != null, "SiiText parses a unit after an inline // header comment");
        Check(unit?.Int("a") == 1, "SiiText strips an inline # comment");
        Check(unit?.Str("b") == "keep # // { } inside",
            "SiiText keeps comment markers inside a quoted value");
        Check(unit?.Int("c") == 2, "SiiText strips a same-line /* */ comment");
        Check(unit?.Int("d") == 3, "SiiText skips a multi-line /* */ block comment");
    }

    // -------------------------------------------------------------------------------------------
    // Regression for the reported case: base/vehicle/driveable/velven1.sii must parse.
    // -------------------------------------------------------------------------------------------
    static void TestRealVelvenDefinition() {
        if (!GamePaths.ValidateBase(out string reason)) {
            Console.WriteLine($"  [skip] real velven1.sii: {reason}");
            return;
        }
        if (!GamePaths.Vfs.Exists("vehicle/driveable/velven1.sii")) {
            Console.WriteLine("  [skip] real velven1.sii: not present in the mounted data");
            return;
        }

        var doc = new SiiNunit("/vehicle/driveable/velven1.sii", new TestUnitFactory(), GamePaths.Vfs);
        Check(doc.unitMap.ContainsKey("vehicle.velven1"),
            "velven1.sii exposes the vehicle.velven1 unit (commented header ignored)");
        Unit? unit = Get(doc, "vehicle.velven1");
        Check(unit?.ClassName == "driveable_vehicle_data", "velven1.sii unit class is driveable_vehicle_data");
        Check(Value(unit, "model") == "\"/vehicle/driveable/velven/velven.pmd\"",
            "velven1.sii model path parses");
        Check(Value(unit, "capacity_sitting") == "32", "velven1.sii seating capacity parses");
    }

    // -------------------------------------------------------------------------------------------
    // helpers
    // -------------------------------------------------------------------------------------------
    static SiiNunit Parse(string text) {
        return SiiNunit.ParseText(text, new TestUnitFactory());
    }

    static Unit? Get(SiiNunit doc, string unitName) {
        return doc.unitMap.TryGetValue(unitName, out Unit unit) ? unit : null;
    }

    static string? Value(Unit? unit, string key) {
        return unit?.rawData != null && unit.rawData.HasKey(key) ? unit.rawData[key].Value : null;
    }

    static void Check(bool condition, string message) {
        _checks++;
        if (condition) {
            Console.WriteLine("  [ok] " + message);
            return;
        }
        _failures++;
        Console.WriteLine("  [FAIL] " + message);
    }

    static void Write(string root, string relativePath, string text) {
        File.WriteAllText(Path.Combine(root, relativePath), text, new UTF8Encoding(false));
    }

    /// <summary>Test factory: every class becomes an inspectable unit that never resolves children.</summary>
    sealed class TestUnitFactory : IUnitFactory {
        public Unit Create(string className) => new TestUnit(className);
    }

    sealed class TestUnit : Unit {
        readonly string _className;

        public TestUnit(string className) {
            _className = className;
        }

        public override string ClassName => _className;

        public override void Init(Dictionary<string, Unit> unit) {
        }
    }
}
