using System.Text.Json.Nodes;
using Factory.Contracts.Artifacts;
using Factory.Contracts.Validation;
using Factory.Orchestrator.Agents;
using Factory.Tests.Validation;

namespace Factory.Tests.Agents;

public sealed class ClaudeCliSchemaTests
{
    public static TheoryData<ArtifactKind> Kinds()
    {
        var data = new TheoryData<ArtifactKind>();
        foreach (var kind in SchemaCatalog.AllKinds)
        {
            data.Add(kind);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void EverySchema_ConvertsToTheSameSchemaWithoutTheDraft202012Declaration(ArtifactKind kind)
    {
        var original = JsonNode.Parse(SchemaCatalog.GetSchemaText(kind))!.AsObject();

        var cli = ClaudeCliSchema.ToCliSchema(original.ToJsonString());

        Assert.DoesNotContain("$schema", cli, StringComparison.Ordinal);
        Assert.DoesNotContain("draft/2020-12", cli, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', cli);
        Assert.InRange(cli.Length, 1, ClaudeCliSchema.MaxLength);

        original.Remove("$schema");
        Assert.True(JsonNode.DeepEquals(original, JsonNode.Parse(cli)), $"{kind}: only $schema may change.");
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void EverySchema_StillValidatesAgentOutputTheSameWay(ArtifactKind kind)
    {
        // The CLI copy is a draft-07 compatible view of the same contract, so a sample artifact that passes the
        // full schema must pass the CLI copy too.
        var cli = ClaudeCliSchema.ToCliSchema(SchemaCatalog.GetSchemaText(kind));
        var validator = new JsonSchemaArtifactValidator(_ => cli);

        var result = validator.Validate(kind, SchemaValidationTests.Sample(kind));
        Assert.True(result.IsValid, string.Join("; ", result.Errors));
    }

    [Fact]
    public void RemovesNestedDeclarations_ButKeepsAPropertyNamedSchema_AndLeavesDataAlone()
    {
        const string schema = """
            {
              "$schema": "https://json-schema.org/draft/2020-12/schema",
              "type": "object",
              "properties": {
                "$schema": { "type": "string", "const": "https://json-schema.org/draft/2020-12/schema" },
                "child": { "$schema": "https://json-schema.org/draft/2020-12/schema", "type": "object", "default": { "$schema": "keep" } }
              },
              "$defs": { "x": { "$schema": "https://json-schema.org/draft/2020-12/schema", "type": "string" } },
              "anyOf": [ { "$schema": "https://json-schema.org/draft/2020-12/schema", "required": ["$schema"] } ]
            }
            """;

        var cli = JsonNode.Parse(ClaudeCliSchema.ToCliSchema(schema))!.AsObject();

        Assert.False(cli.ContainsKey("$schema"));
        var properties = cli["properties"]!.AsObject();
        Assert.Equal("https://json-schema.org/draft/2020-12/schema", (string?)properties["$schema"]!["const"]);
        Assert.False(properties["child"]!.AsObject().ContainsKey("$schema"));
        Assert.Equal("keep", (string?)properties["child"]!["default"]!["$schema"]);
        Assert.False(cli["$defs"]!["x"]!.AsObject().ContainsKey("$schema"));
        Assert.False(cli["anyOf"]![0]!.AsObject().ContainsKey("$schema"));
        Assert.Equal("$schema", (string?)cli["anyOf"]![0]!["required"]![0]);
    }

    [Fact]
    public void KeepsId_DefsAndRefs()
    {
        var cli = JsonNode.Parse(ClaudeCliSchema.ToCliSchema(SchemaCatalog.GetSchemaText(ArtifactKind.Intake)))!;

        Assert.Equal("urn:enterprise-factory:schemas:01_intake", (string?)cli["$id"]);
        Assert.Equal("#/$defs/stackLayer", (string?)cli["properties"]!["affectedLayers"]!["items"]!["$ref"]);
        Assert.NotNull(cli["$defs"]!["stackLayer"]);
    }

    [Theory]
    [InlineData("""{ "type": "array", "prefixItems": [ { "type": "string" } ] }""", "prefixItems at #")]
    [InlineData("""{ "type": "object", "properties": { "a": { "type": "object", "unevaluatedProperties": false } } }""", "unevaluatedProperties at #/properties/a")]
    [InlineData("""{ "$defs": { "n": { "$dynamicAnchor": "n" } }, "$ref": "#/$defs/n" }""", "$dynamicAnchor at #/$defs/n")]
    [InlineData("""{ "type": "object", "dependentRequired": { "a": ["b"] } }""", "dependentRequired at #")]
    public void RefusesKeywordsTheCliCannotApply(string schema, string expected)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => ClaudeCliSchema.ToCliSchema(schema));

        Assert.Contains(expected, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AKeywordNameUsedAsAPropertyName_IsNotRefused()
    {
        var cli = ClaudeCliSchema.ToCliSchema("""{ "type": "object", "properties": { "prefixItems": { "type": "string" } } }""");

        Assert.Contains("prefixItems", cli, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[1, 2]")]
    [InlineData("true")]
    public void RefusesTextThatIsNotASchemaObject(string text)
    {
        Assert.Throws<InvalidOperationException>(() => ClaudeCliSchema.ToCliSchema(text));
    }

    [Fact]
    public void RefusesASchemaTooLongForTheCommandLine()
    {
        var properties = new JsonObject();
        for (var i = 0; i < 1_000; i++)
        {
            properties[$"property{i}"] = new JsonObject { ["type"] = "string", ["description"] = "padding" };
        }

        var schema = new JsonObject { ["type"] = "object", ["properties"] = properties }.ToJsonString();

        var ex = Assert.Throws<InvalidOperationException>(() => ClaudeCliSchema.ToCliSchema(schema));
        Assert.Contains("command line", ex.Message, StringComparison.Ordinal);
    }
}
