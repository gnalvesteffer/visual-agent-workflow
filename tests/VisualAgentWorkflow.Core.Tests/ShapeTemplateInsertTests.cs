using System.Collections.Immutable;
using System.Text.Json;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Core.Tests;

/// <summary>
/// Decision 0082, "Records first slice": a shape template is a copy source. Inserting regenerates every field ID, validates against the carrier
/// limits and leaves no trace of the template in the definition, its saved JSON or its hash.
/// </summary>
public sealed class ShapeTemplateInsertTests
{
    private static JsonObjectShape Template() => new(
    [
        new("customer", "Customer", "string", true),
        new("address", "Address", "object", true) { Shape = new([new("city", "City", "string", true), new("zip", "Zip", "string", false)]) },
        new("tags", "Tags", "array", false) { Element = "string" },
        new("lines", "Lines", "array", true) { ElementShape = new([new("sku", "SKU", "string", true), new("qty", "Quantity", "integer", true)]) }
    ]);

    private static WorkflowDefinition Workflow(JsonObjectShape? inputShape = null, string? outputType = "json") => new(
        WorkflowSchemaVersions.UnifiedWorkflowGraph, "order-intake", "input",
        ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = inputShape })
            .Add("output", new(NodeTypes.Output, "1.0.0") { OutputDataType = outputType }),
        ImmutableSortedDictionary<string, ConnectionDefinition>.Empty.Add("data", new(new("input", "out"), new("output", "in"), "data")))
    {
        ExecutionConnections = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty.Add("run", new(new("input", "then"), new("output", "execute"), "execution"))
    };

    private static IEnumerable<string> AllIds(JsonObjectShape? shape) => shape is null ? [] : shape.Fields.SelectMany(field =>
        new[] { field.Id }.Concat(AllIds(field.Shape)).Concat(AllIds(field.ElementShape)));

    private static IEnumerable<string> PropertyNames(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject().SelectMany(property => new[] { property.Name }.Concat(PropertyNames(property.Value))),
        JsonValueKind.Array => element.EnumerateArray().SelectMany(PropertyNames),
        _ => []
    };

    [Fact]
    public void An_inserted_shape_is_the_same_definition_as_the_shape_authored_inline_and_adds_no_member()
    {
        var inserted = GraphEditing.InsertInputShape(Workflow(), "input", Template());
        var shape = inserted.Nodes["input"].InputShape!;
        var inline = Workflow(new JsonObjectShape([.. shape.Fields.Select(field => field with { })]));

        Assert.Equal(WorkflowJson.SerializeDraft(inline), WorkflowJson.SerializeDraft(inserted));
        Assert.Equal(WorkflowJson.ComputeDraftHash(inline), WorkflowJson.ComputeDraftHash(inserted));
        Assert.Empty(WorkflowValidator.Validate(inserted));
        Assert.Equal(WorkflowJson.ComputeHash(inline), WorkflowJson.ComputeHash(inserted));

        // The saved JSON carries no member that a hand-authored shape would not: nothing names a template or links to one.
        using var json = JsonDocument.Parse(WorkflowJson.SerializeDraft(inserted));
        var baseline = PropertyNames(JsonDocument.Parse(WorkflowJson.SerializeDraft(Workflow(Template()))).RootElement).ToHashSet();
        Assert.All(PropertyNames(json.RootElement), name => Assert.Contains(name, baseline));
        Assert.DoesNotContain("template", WorkflowJson.SerializeDraft(inserted), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Template().Fields.Select(field => field.Name), shape.Fields.Select(field => field.Name));
    }

    [Fact]
    public void Two_inserts_give_distinct_ids_at_every_level_and_never_reuse_the_template_or_the_replaced_ids()
    {
        var template = Template();
        var first = GraphEditing.InsertInputShape(Workflow(), "input", template);
        var firstIds = AllIds(first.Nodes["input"].InputShape).ToArray();
        var second = GraphEditing.InsertInputShape(first, "input", template);
        var secondIds = AllIds(second.Nodes["input"].InputShape).ToArray();
        var third = GraphEditing.InsertInputShape(Workflow(), "input", template);

        Assert.All(firstIds.Concat(secondIds), id => Assert.True(JsonObjectShapes.IsValidFieldId(id)));
        Assert.Empty(firstIds.Intersect(secondIds));
        Assert.Empty(firstIds.Intersect(AllIds(third.Nodes["input"].InputShape)));
        Assert.DoesNotContain(AllIds(template), id => firstIds.Concat(secondIds).Contains(id));
        Assert.Equal(firstIds.Length, firstIds.Distinct().Count());
    }

    [Fact]
    public void Insertion_into_an_output_and_a_function_port_regenerates_ids_too()
    {
        var output = GraphEditing.InsertOutputShape(Workflow(), "output", Template());
        Assert.Empty(AllIds(output.Nodes["output"].OutputShape).Intersect(AllIds(Template())));
        Assert.Empty(WorkflowValidator.Validate(output));

        var port = FunctionWithJsonInput();
        var withShape = GraphFunctionShapeEditing.InsertShape(port, "order", PortSafeTemplate());
        Assert.Empty(AllIds(withShape.Inputs["order"].Shape).Intersect(AllIds(PortSafeTemplate())));
        var again = GraphFunctionShapeEditing.InsertShape(withShape, "order", PortSafeTemplate());
        Assert.Empty(AllIds(withShape.Inputs["order"].Shape).Intersect(AllIds(again.Inputs["order"].Shape)));
    }

    private static JsonObjectShape PortSafeTemplate() => new(Template().Fields.Take(3).ToImmutableArray());

    private static GraphFunctionDefinition FunctionWithJsonInput(JsonObjectShape? shape = null) =>
        GraphFunctionJsonPortTests.Passthrough(shape ?? new JsonObjectShape([new("old", "Old", "string", true)]), new JsonObjectShape([new("old", "Old", "string", true)])) with
        {
            Outputs = GraphFunctionJsonPortTests.Passthrough().Outputs.SetItem("order", new("Order", "string")),
            Nodes = GraphFunctionJsonPortTests.Passthrough().Nodes.SetItem("output", new NodeDefinition(NodeTypes.FunctionOutput, "1.0.0") { FunctionPortId = "order", InputDataType = "string" }),
            Connections = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
        };

    [Fact]
    public void Over_limit_and_port_forbidden_shapes_are_refused_clearly_and_never_truncated()
    {
        var tooManyFields = new JsonObjectShape([.. Enumerable.Range(0, JsonObjectShapeLimits.MaximumFields + 1).Select(index => new JsonObjectFieldShape($"f{index}", $"F{index}", "string", true))]);
        var tooManyLeaves = new JsonObjectShape([.. Enumerable.Range(0, 3).Select(group => new JsonObjectFieldShape($"g{group}", $"G{group}", "object", true)
            { Shape = new([.. Enumerable.Range(0, 25).Select(index => new JsonObjectFieldShape($"l{index}", $"L{index}", "string", true))]) })]);
        var tooDeep = new JsonObjectShape([new("a", "A", "object", true) { Shape = new([new("b", "B", "object", true) { Shape = new([new("c", "C", "string", true)]) }]) }]);
        var duplicate = new JsonObjectShape([new("a", "A", "string", true), new("a", "A again", "string", true)]);
        var workflow = Workflow(new JsonObjectShape([new("keep", "Keep", "string", true)]));
        var function = FunctionWithJsonInput();

        foreach (var refused in new[] { tooManyFields, tooManyLeaves, tooDeep, duplicate })
        {
            Assert.Throws<ArgumentException>(() => GraphEditing.InsertInputShape(workflow, "input", refused));
            Assert.Throws<ArgumentException>(() => GraphEditing.InsertOutputShape(workflow, "output", refused));
            Assert.Throws<ArgumentException>(() => GraphFunctionShapeEditing.InsertShape(function, "order", refused));
        }
        Assert.Equal(WorkflowJson.SerializeDraft(Workflow(new JsonObjectShape([new("keep", "Keep", "string", true)]))), WorkflowJson.SerializeDraft(workflow));
        Assert.Equal(GraphFunctionJson.Serialize(FunctionWithJsonInput()), GraphFunctionJson.Serialize(function));

        var elements = Assert.Throws<ArgumentException>(() => GraphFunctionShapeEditing.InsertShape(function, "order", Template()));
        Assert.Contains(JsonObjectShapes.FunctionElementsCode, elements.Message, StringComparison.Ordinal);
        Assert.NotNull(GraphEditing.InsertInputShape(workflow, "input", Template()));
        Assert.Throws<ArgumentException>(() => GraphEditing.InsertInputShape(workflow, "input", null!));
        Assert.Throws<ArgumentException>(() => GraphEditing.InsertInputShape(Workflow() with { SchemaVersion = "1.30" }, "input", Template()));
    }

    [Fact]
    public void A_shaped_source_or_a_reader_blocks_a_replacing_insert_so_nothing_dangles()
    {
        var shaped = Workflow(new JsonObjectShape([new("quantity", "Quantity", "integer", true)]));
        var withGet = shaped with
        {
            Nodes = shaped.Nodes.Add("get", new(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("quantity", "integer") }),
            Connections = shaped.Connections.Add("read", new(new("input", "out"), new("get", "in"), "data"))
        };
        var reader = Assert.Throws<ArgumentException>(() => GraphEditing.InsertInputShape(withGet, "input", Template()));
        Assert.Contains("replaced", reader.Message, StringComparison.Ordinal);

        // An Output fed by a shaped Input must copy that shape; a template copy can never match its field IDs.
        var shapedSource = Assert.Throws<ArgumentException>(() => GraphEditing.InsertOutputShape(shaped, "output", Template()));
        Assert.Contains("connected shape", shapedSource.Message, StringComparison.Ordinal);

        var readerFunction = GraphFunctionJsonPortTests.Quantity();
        var functionReader = Assert.Throws<ArgumentException>(() => GraphFunctionShapeEditing.InsertShape(readerFunction, "order", PortSafeTemplate()));
        Assert.Contains("replaced", functionReader.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Insert_edit_and_round_trip_stay_valid_with_unchanged_hash_semantics()
    {
        var inserted = GraphEditing.InsertInputShape(Workflow(), "input", Template());
        var firstId = inserted.Nodes["input"].InputShape!.Fields[0].Id;
        var edited = GraphEditing.RenameInputShapeField(inserted, "input", firstId, "Buyer");
        edited = GraphEditing.AddInputShapeField(edited, "input");
        Assert.Empty(WorkflowValidator.Validate(edited));

        var reread = WorkflowJson.DeserializeDraft(WorkflowJson.SerializeDraft(edited));
        Assert.Equal(WorkflowJson.SerializeDraft(edited), WorkflowJson.SerializeDraft(reread));
        Assert.Equal(WorkflowJson.ComputeDraftHash(edited), WorkflowJson.ComputeDraftHash(reread));

        var port = GraphFunctionShapeEditing.InsertShape(FunctionWithJsonInput(), "order", PortSafeTemplate());
        var portReread = GraphFunctionJson.Deserialize(GraphFunctionJson.Serialize(port));
        Assert.Equal(GraphFunctionJson.ComputeHash(port), GraphFunctionJson.ComputeHash(portReread));
        Assert.Equal(port.Inputs["order"].Shape, portReread.Inputs["order"].Shape);
    }

    [Fact]
    public void Boundary_nodes_carrying_an_inserted_shape_are_not_clipboard_eligible_so_no_copy_leaves_by_clipboard()
    {
        var inserted = GraphEditing.InsertInputShape(Workflow(), "input", Template());
        var refusal = Assert.ThrowsAny<ArgumentException>(() => GraphClipboardEditing.Extract(inserted, WorkflowLayout.Create(inserted), ["input"], [], []));
        Assert.NotEmpty(refusal.Message);
    }

    [Theory]
    [InlineData("record<x@1>")]
    [InlineData("record<order@3>")]
    [InlineData("array<record<x@1>>")]
    public void The_record_type_string_is_still_rejected_by_every_type_parser(string type)
    {
        Assert.False(JsonObjectShapes.IsFieldType(type));
        Assert.False(WorkflowDataTypeCatalog.IsSupported(type));
        var badField = new JsonObjectShape([new("a", "A", type, true)]);
        Assert.NotNull(JsonObjectShapes.ValidateIssue(badField));
        Assert.Throws<ArgumentException>(() => ShapeTemplates.CopyForInsert(badField));
        Assert.Throws<ArgumentException>(() => GraphFunctionShapeEditing.InsertShape(FunctionWithJsonInput(), "order", badField));
        Assert.NotEmpty(WorkflowValidator.Validate(Workflow() with { Nodes = Workflow().Nodes.SetItem("input", new(NodeTypes.Input, "1.0.0") { InputDataType = type }) }));
        var port = FunctionWithJsonInput() with { Inputs = FunctionWithJsonInput().Inputs.SetItem("order", new("Order", type)) };
        Assert.NotEmpty(GraphFunctionJson.Validate(port, allowNumber: true, allowNumberAdd: true, allowPrimitiveArrays: true, allowJsonArrays: true, allowJsonPorts: true));
    }

    [Fact]
    public void Template_names_are_trimmed_and_bounded()
    {
        Assert.Equal("Order", ShapeTemplates.RequireName("  Order "));
        Assert.Throws<ArgumentException>(() => ShapeTemplates.RequireName("   "));
        Assert.Throws<ArgumentException>(() => ShapeTemplates.RequireName(new string('x', ShapeTemplates.MaximumNameCharacters + 1)));
        Assert.Throws<ArgumentException>(() => ShapeTemplates.RequireName("bad\nname"));
    }
}
