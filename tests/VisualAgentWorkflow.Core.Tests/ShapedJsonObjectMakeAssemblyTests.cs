using System.Text.Json;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Core.Tests;

/// <summary>
/// Decision 0082, 2026-12-03 ruling "Typed core.object.make reopened", gate (3) at the Core seam the runtime uses: typed values are written
/// once and canonicalized through the shared path, so the canonical output is exactly what <c>core.object.get</c> reads back.
/// </summary>
public sealed class ShapedJsonObjectMakeAssemblyTests
{
    private static JsonElement Array(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static readonly JsonObjectShape All = ShapedJsonObjectMakeTests.Shape(
        ShapedJsonObjectMakeTests.Scalar("zeta", "string"), ShapedJsonObjectMakeTests.Scalar("alpha", "integer"), ShapedJsonObjectMakeTests.Scalar("mid", "number"),
        ShapedJsonObjectMakeTests.Scalar("flag", "boolean"), ShapedJsonObjectMakeTests.Array("tags", "string", false), ShapedJsonObjectMakeTests.Scalar("note", "string", false));

    private static Dictionary<string, object?> Values() => new()
    {
        ["zeta"] = "é\"z", ["alpha"] = -0L, ["mid"] = 1.5, ["flag"] = true, ["tags"] = Array("""["b","a"]""")
    };

    [Fact]
    public void Typed_values_assemble_into_the_canonical_ordinal_ordered_text_and_absent_optional_fields_are_omitted()
    {
        Assert.True(JsonObjectShapes.TryMake(All, Values(), out var canonical, out var error), error);
        Assert.Equal("{\"alpha\":0,\"flag\":true,\"mid\":1.5,\"tags\":[\"b\",\"a\"],\"zeta\":\"\\u00E9\\u0022z\"}", canonical);
        Assert.DoesNotContain("note", canonical, StringComparison.Ordinal);
    }

    [Fact]
    public void The_assembled_text_is_idempotent_under_canonicalization_and_every_field_reads_back_through_the_get_reader()
    {
        Assert.True(JsonObjectShapes.TryMake(All, Values(), out var canonical, out _));
        Assert.True(JsonObjectShapes.TryCanonicalize(All, canonical, out var again, out _));
        Assert.Equal(canonical, again);
        Assert.True(JsonObjectShapes.TryReadField(All, canonical, "zeta", out var zeta, out _));
        Assert.Equal("é\"z", zeta);
        Assert.True(JsonObjectShapes.TryReadField(All, canonical, "alpha", out var alpha, out _));
        Assert.Equal(0L, alpha);
        Assert.True(JsonObjectShapes.TryReadField(All, canonical, "mid", out var mid, out _));
        Assert.Equal(1.5, mid);
        Assert.True(JsonObjectShapes.TryReadField(All, canonical, "tags", out var tags, out _));
        Assert.Equal("""["b","a"]""", ((JsonElement)tags!).GetRawText());
        Assert.False(JsonObjectShapes.TryReadField(All, canonical, "note", out _, out var absent));
        Assert.Contains("absent", absent, StringComparison.Ordinal);
    }

    [Fact]
    public void A_null_a_wrong_type_a_missing_required_field_and_an_undeclared_key_are_refused_with_the_field_named()
    {
        var withNull = Values(); withNull["zeta"] = null;
        Assert.False(JsonObjectShapes.TryMake(All, withNull, out var empty, out var nullError));
        Assert.Equal(string.Empty, empty);
        Assert.Contains("'zeta'", nullError, StringComparison.Ordinal);
        var optionalNull = Values(); optionalNull["note"] = null;
        Assert.Contains("'note'", Fail(optionalNull), StringComparison.Ordinal);
        var wrong = Values(); wrong["alpha"] = "3";
        Assert.Contains("'alpha'", Fail(wrong), StringComparison.Ordinal);
        var wrongArray = Values(); wrongArray["tags"] = Array("""{"a":1}""");
        Assert.Contains("'tags'", Fail(wrongArray), StringComparison.Ordinal);
        var itemType = Values(); itemType["tags"] = Array("""["a",2]""");
        Assert.Contains("'tags' item 1", Fail(itemType), StringComparison.Ordinal);
        var itemNull = Values(); itemNull["tags"] = Array("""["a",null]""");
        Assert.Contains("'tags' item 1", Fail(itemNull), StringComparison.Ordinal);
        var missing = Values(); missing.Remove("zeta");
        Assert.Equal("Required field 'zeta' is missing.", Fail(missing));
        var extra = Values(); extra["nope"] = "x";
        Assert.Contains("'nope'", Fail(extra), StringComparison.Ordinal);
        var infinite = Values(); infinite["mid"] = double.PositiveInfinity;
        Assert.Contains("'mid'", Fail(infinite), StringComparison.Ordinal);
        var unpaired = Values(); unpaired["zeta"] = "\ud800";
        Assert.Contains("Unicode", Fail(unpaired), StringComparison.Ordinal);
    }

    private static string Fail(Dictionary<string, object?> values)
    {
        Assert.False(JsonObjectShapes.TryMake(All, values, out var canonical, out var error));
        Assert.Equal(string.Empty, canonical);
        return error!;
    }

    [Fact]
    public void The_sixteen_kib_cap_applies_to_the_canonical_text_and_a_shape_a_make_cannot_assemble_is_refused()
    {
        var wide = ShapedJsonObjectMakeTests.Shape(ShapedJsonObjectMakeTests.Scalar("a", "string"), ShapedJsonObjectMakeTests.Scalar("b", "string"));
        Assert.True(JsonObjectShapes.TryMake(wide, new Dictionary<string, object?> { ["a"] = new string('x', 8_000), ["b"] = new string('y', 8_000) }, out _, out _));
        // 3,000 characters that each escape to six in canonical form are 18,000 characters after expansion, though 3,000 characters as raw input.
        Assert.False(JsonObjectShapes.TryMake(wide, new Dictionary<string, object?> { ["a"] = new string('é', 3_000), ["b"] = new string('y', 8_000) }, out _, out var escapeError));
        Assert.Contains("16384", escapeError, StringComparison.Ordinal);
        Assert.False(JsonObjectShapes.TryMake(wide, new Dictionary<string, object?> { ["a"] = new string('x', 9_000), ["b"] = new string('y', 9_000) }, out var tooBig, out var capError));
        Assert.Contains("16384", capError, StringComparison.Ordinal);
        Assert.Equal(string.Empty, tooBig);
        // A shape too deep for any shape (an object inside a nested object) is still refused before assembly starts.
        var tooDeep = ShapedJsonObjectMakeTests.Shape(new JsonObjectFieldShape("o", "O", "object", true) { Shape = ShapedJsonObjectMakeTests.Shape(new JsonObjectFieldShape("p", "P", "object", true) { Shape = wide }) });
        Assert.False(JsonObjectShapes.TryMake(tooDeep, new Dictionary<string, object?>(), out _, out var deepError));
        Assert.Contains("nests deeper", deepError, StringComparison.Ordinal);
    }
}
