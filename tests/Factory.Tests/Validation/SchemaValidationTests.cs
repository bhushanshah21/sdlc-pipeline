using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Contracts.Artifacts;
using Factory.Contracts.Validation;
using Factory.Orchestrator.Agents;
using Factory.Orchestrator.Workflow;
using Factory.Tests.Infrastructure;

namespace Factory.Tests.Validation;

public sealed class SchemaValidationTests
{
    private static readonly Guid RunId = Guid.Parse("5f0c1c8e-3d2a-4b8e-9f6a-1b2c3d4e5f60");
    private readonly JsonSchemaArtifactValidator _validator = new();

    public static TheoryData<ArtifactKind> Kinds => new(Enum.GetValues<ArtifactKind>());

    internal static string Sample(ArtifactKind kind) => kind switch
    {
        ArtifactKind.Intake => FactoryJson.Serialize(SampleArtifacts.Intake(RunId, "FEAT-001")),
        ArtifactKind.Plan => FactoryJson.Serialize(SampleArtifacts.Plan(RunId, "FEAT-001")),
        ArtifactKind.DevResult => FactoryJson.Serialize(SampleArtifacts.DevResult(RunId, 1)),
        ArtifactKind.QaReport => FactoryJson.Serialize(SampleArtifacts.QaReport(RunId, 2, QaVerdict.Fail)),
        ArtifactKind.Review => FactoryJson.Serialize(SampleArtifacts.ScenarioReview(RunId, 1, ReviewCategory.UiUx, withCritical: true)),
        ArtifactKind.ReworkInstructions => FactoryJson.Serialize(SampleRework()),
        ArtifactKind.MemoryContext => FactoryJson.Serialize(SampleMemoryContext()),
        ArtifactKind.CuratedMemory => FactoryJson.Serialize(SampleArtifacts.CuratedMemory(RunId, "FEAT-001")),
        ArtifactKind.Design => FactoryJson.Serialize(Orchestrator.Design.SampleMockup.Design(RunId, "FEAT-002", 1, new string('a', 64)) with
        {
            TokenRequests = [new DesignTokenRequest { Name = "color.brand.tertiary", Value = "#00666b", Reason = "A third accent for charts." }],
        }),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private static MemoryContextArtifact SampleMemoryContext() => new()
    {
        RunId = RunId.ToString("D"),
        ItemId = "FEAT-002",
        RecalledAtStage = MemoryRecallStage.Intake,
        GeneratedUtc = new DateTime(2026, 12, 21, 9, 0, 0, DateTimeKind.Utc),
        QueryText = "Region filter on the sales page",
        MemoryAvailable = true,
        EmbeddingModel = "local-hash-384",
        DuplicateThreshold = 0.85,
        PotentialDuplicate = true,
        SimilarRuns =
        [
            new RecalledRun
            {
                RunId = Guid.Parse("11111111-2222-3333-4444-555555555555").ToString("D"), ItemId = "FEAT-001", Title = "Region filter",
                Summary = "Added a region filter.", Score = 0.91, IsPotentialDuplicate = true,
                ModifiedFiles = ["SampleApp/Components/Pages/Sales.razor"], ArchitecturePatterns = ["LINQ filter"],
                StackTags = [StackLayer.Blazor, StackLayer.Sql], CompletedUtc = new DateTime(2026, 12, 20, 9, 0, 0, DateTimeKind.Utc),
            },
        ],
        Lessons =
        [
            new RecalledLesson
            {
                LessonId = Guid.Parse("aaaaaaaa-2222-3333-4444-555555555555").ToString("D"),
                RunId = Guid.Parse("11111111-2222-3333-4444-555555555555").ToString("D"), ItemId = "FEAT-001",
                Category = LessonCategory.Owasp, Title = "SQL injection", Problem = "FromSqlRaw with interpolation.",
                Resolution = "Use FromSql or LINQ.", Score = 0.42, StackTags = [StackLayer.Sql],
            },
        ],
        Notes = "1 similar completed run(s) and 1 lesson(s) recalled.",
    };

    private static ReworkInstructionsArtifact SampleRework()
    {
        var now = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
        var first = ReworkInstructionsBuilder.Append(null, RunId, "FEAT-001", "feat/FEAT-001", 0, 2,
            ReworkInstructionsBuilder.ForDevFailure(null, "The build failed.", "error CS0103", 0, 1, now, fromVerification: false));
        var review = ReviewAggregator.Merge(RunId, 1, "abc1234", [new ReviewerOutput(ReviewCategory.Security,
            SampleArtifacts.ScenarioReview(RunId, 1, ReviewCategory.Security, withCritical: true))]);
        return ReworkInstructionsBuilder.Append(first, RunId, "FEAT-001", "feat/FEAT-001", 1, 1,
            ReworkInstructionsBuilder.ForReview(review, 0, 2, now));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void SerialisedDtos_ValidateAgainstTheirSchema(ArtifactKind kind)
    {
        var result = _validator.Validate(kind, Sample(kind));

        Assert.True(result.IsValid, result.ToString());
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void ValidJson_RoundTripsThroughTheDto(ArtifactKind kind)
    {
        var json = Sample(kind);

        var dto = JsonSerializer.Deserialize(json, kind.ClrType(), FactoryJson.Options);
        var again = JsonSerializer.Serialize(dto, kind.ClrType(), FactoryJson.Options);

        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), JsonNode.Parse(again)));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void SchemaProperties_MatchDtoProperties(ArtifactKind kind)
    {
        // Guards against drift: every DTO property must be in the schema and vice versa.
        var schema = JsonNode.Parse(SchemaCatalog.GetSchemaText(kind))!.AsObject();
        var schemaProps = schema["properties"]!.AsObject().Select(p => p.Key).Order().ToList();
        var dtoProps = kind.ClrType()
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name))
            .Order()
            .ToList();

        Assert.Equal(schemaProps, dtoProps);
        Assert.False(schema["additionalProperties"]!.GetValue<bool>());
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void EmbeddedSchemas_AreTheFilesIn_SdlcSchemas(ArtifactKind kind)
    {
        var onDisk = File.ReadAllText(Path.Combine(RepoPaths.Root, ".sdlc", "schemas", kind.SchemaFileName()));

        Assert.Equal(onDisk, SchemaCatalog.GetSchemaText(kind));
        Assert.Equal("https://json-schema.org/draft/2020-12/schema", (string?)JsonNode.Parse(onDisk)!["$schema"]);
    }

    [Fact]
    public void MissingRequiredProperty_IsRejected()
    {
        var node = JsonNode.Parse(Sample(ArtifactKind.Intake))!.AsObject();
        node.Remove("affectedLayers");

        var result = _validator.Validate(ArtifactKind.Intake, node.ToJsonString());

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("affectedLayers", StringComparison.Ordinal));
    }

    [Fact]
    public void ExtraProperty_IsRejected()
    {
        var node = JsonNode.Parse(Sample(ArtifactKind.Plan))!.AsObject();
        node["notes"] = "agents must not invent fields";

        Assert.False(_validator.Validate(ArtifactKind.Plan, node.ToJsonString()).IsValid);
    }

    [Theory]
    [InlineData("affectedLayers", "[\"Blazor\", \"Excel\"]")]
    [InlineData("affectedLayers", "[]")]
    [InlineData("itemType", "\"feature\"")]
    [InlineData("runId", "\"not-a-guid\"")]
    [InlineData("schemaVersion", "\"2.0\"")]
    public void WrongValues_AreRejected(string property, string valueJson)
    {
        var node = JsonNode.Parse(Sample(ArtifactKind.Intake))!.AsObject();
        node[property] = JsonNode.Parse(valueJson);

        Assert.False(_validator.Validate(ArtifactKind.Intake, node.ToJsonString()).IsValid);
    }

    [Fact]
    public void NonIdempotentMigration_IsRejectedByDevResultSchema()
    {
        var node = JsonNode.Parse(Sample(ArtifactKind.DevResult))!.AsObject();
        node["migrations"] = JsonNode.Parse("[{\"name\":\"DropOldTable\",\"idempotent\":false}]");

        Assert.False(_validator.Validate(ArtifactKind.DevResult, node.ToJsonString()).IsValid);
    }

    [Fact]
    public void ReviewCategories_OnlyAllowCodebaseSecurityAndUiUx()
    {
        var node = JsonNode.Parse(Sample(ArtifactKind.Review))!.AsObject();
        node["categories"]![0]!["category"] = "Performance";

        Assert.False(_validator.Validate(ArtifactKind.Review, node.ToJsonString()).IsValid);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Here is your plan: {")]
    public void NonJson_IsRejectedWithAMessage(string text)
    {
        var result = _validator.Validate(ArtifactKind.Plan, text);

        Assert.False(result.IsValid);
        Assert.NotEmpty(result.Errors);
    }

    [Theory]
    [InlineData("CLAUDE.md", true)]
    [InlineData(".claude/rules/data-access.md", true)]
    [InlineData(".claude/rules/postgres.md", true)]
    [InlineData(".claude/rules/blazor.md", true)]
    [InlineData("src/Factory.Orchestrator/Workflow/WorkflowEngine.cs", false)]
    [InlineData(".claude/agents/curator.md", false)]
    [InlineData(".claude/rules/../../CLAUDE.md", false)]
    [InlineData("claude.md", false)]
    public void CuratedMemory_RuleSuggestionsMayOnlyTargetClaudeMdOrRules(string targetFile, bool valid)
    {
        var node = JsonNode.Parse(Sample(ArtifactKind.CuratedMemory))!.AsObject();
        node["ruleSuggestions"]![0]!["targetFile"] = targetFile;

        Assert.Equal(valid, _validator.Validate(ArtifactKind.CuratedMemory, node.ToJsonString()).IsValid);
    }

    [Theory]
    [InlineData("outcome", "\"Merged\"")]
    [InlineData("lessonsLearned", "[{\"category\":\"Performance\",\"title\":\"t\",\"problem\":\"p\",\"resolution\":\"r\",\"recurring\":false,\"ruleIds\":[]}]")]
    [InlineData("summary", "\"\"")]
    [InlineData("stackTags", "[\"Excel\"]")]
    public void CuratedMemory_WrongValues_AreRejected(string property, string valueJson)
    {
        var node = JsonNode.Parse(Sample(ArtifactKind.CuratedMemory))!.AsObject();
        node[property] = JsonNode.Parse(valueJson);

        Assert.False(_validator.Validate(ArtifactKind.CuratedMemory, node.ToJsonString()).IsValid);
    }

    [Fact]
    public void MemoryContext_ScoreOutsideCosineRange_IsRejected()
    {
        var node = JsonNode.Parse(Sample(ArtifactKind.MemoryContext))!.AsObject();
        node["similarRuns"]![0]!["score"] = 1.5;

        Assert.False(_validator.Validate(ArtifactKind.MemoryContext, node.ToJsonString()).IsValid);
    }

    [Fact]
    public void Enums_SerialiseWithTheSchemaSpelling()
    {
        var json = FactoryJson.Serialize(SampleArtifacts.Intake(RunId, "FEAT-001") with
        {
            AffectedLayers = [StackLayer.Sql, StackLayer.Ssrs, StackLayer.PowerBi, StackLayer.Blazor],
        });

        var layers = JsonNode.Parse(json)!["affectedLayers"]!.AsArray().Select(n => (string?)n).ToList();
        Assert.Equal(["SQL", "SSRS", "PowerBI", "Blazor"], layers);
    }
}
