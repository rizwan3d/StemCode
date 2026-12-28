using FluentAssertions;
using StemCode.Application.Models;

namespace StemCode.Tests.Application.Models;

public sealed class StructuredOutputSchemaTests
{
    private const string ReportSchema = """
        {
          "type": "object",
          "properties": {
            "summary": { "type": "string", "minLength": 1 },
            "count": { "type": "integer", "minimum": 0 }
          },
          "required": ["summary", "count"],
          "additionalProperties": false
        }
        """;

    [Fact]
    public void Validate_Should_AcceptMatchingResponse_AndNormalizeIt()
    {
        StructuredOutputSchema schema = StructuredOutputSchema.Parse(ReportSchema);

        StructuredOutputValidationResult result = schema.Validate("{ \"summary\": \"done\", \"count\": 2 }");

        result.IsValid.Should().BeTrue();
        result.Errors.Should().BeEmpty();
        result.NormalizedJson.Should().Be("{\"summary\":\"done\",\"count\":2}");
    }

    [Fact]
    public void Validate_Should_ExtractJsonFromCodeFence()
    {
        StructuredOutputSchema schema = StructuredOutputSchema.Parse(ReportSchema);

        StructuredOutputValidationResult result = schema.Validate(
            "Here is the result:\n```json\n{\"summary\":\"done\",\"count\":0}\n```");

        result.IsValid.Should().BeTrue();
        result.NormalizedJson.Should().Be("{\"summary\":\"done\",\"count\":0}");
    }

    [Fact]
    public void Validate_Should_ReportEachViolation()
    {
        StructuredOutputSchema schema = StructuredOutputSchema.Parse(ReportSchema);

        StructuredOutputValidationResult result = schema.Validate("{\"count\": 1.5, \"extra\": true}");

        result.IsValid.Should().BeFalse();
        result.NormalizedJson.Should().BeNull();
        result.Errors.Should().Equal(
            "$: missing required property 'summary'.",
            "$.count: expected integer but found number.",
            "$: property 'extra' is not allowed.");
    }

    [Fact]
    public void Validate_Should_RejectNonJsonResponse()
    {
        StructuredOutputSchema schema = StructuredOutputSchema.Parse(ReportSchema);

        StructuredOutputValidationResult result = schema.Validate("All done, no JSON here.");

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Equal("The final message is not valid JSON.");
    }

    [Fact]
    public void Validate_Should_SupportRefsEnumsArraysAndAnyOf()
    {
        const string schemaJson = """
            {
              "$defs": {
                "finding": {
                  "type": "object",
                  "properties": {
                    "severity": { "enum": ["low", "high"] },
                    "line": { "anyOf": [ { "type": "integer" }, { "type": "null" } ] }
                  },
                  "required": ["severity"]
                }
              },
              "type": "array",
              "items": { "$ref": "#/$defs/finding" },
              "minItems": 1
            }
            """;
        StructuredOutputSchema schema = StructuredOutputSchema.Parse(schemaJson);

        schema.Validate("[{\"severity\":\"high\",\"line\":12},{\"severity\":\"low\",\"line\":null}]")
            .IsValid.Should().BeTrue();

        schema.Validate("[{\"severity\":\"medium\",\"line\":\"x\"}]").Errors.Should().Equal(
            "$[0].severity: value must be one of [\"low\",\"high\"].",
            "$[0].line: value does not match any of the allowed schemas (anyOf).");

        schema.Validate("[]").Errors.Should().Equal("$: must contain at least 1 item(s).");
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("[\"type\"]")]
    public void Parse_Should_RejectInvalidSchema(string schemaJson)
    {
        Action act = () => StructuredOutputSchema.Parse(schemaJson);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Parse_Should_RejectUnsupportedAssertionInNestedSchema()
    {
        Action act = () => StructuredOutputSchema.Parse(
            """{"properties":{"result":{"patternProperties":{"^x":{"type":"string"}}}}}""");

        act.Should().Throw<ArgumentException>().WithMessage("*patternProperties*not supported*");
    }

    [Fact]
    public void Parse_Should_AcceptBooleanSchema()
    {
        StructuredOutputSchema.Parse("true").Validate("42").IsValid.Should().BeTrue();
        StructuredOutputSchema.Parse("false").Validate("42").IsValid.Should().BeFalse();
    }

    [Fact]
    public void CreateSystemPromptInstruction_Should_EmbedCompactSchema()
    {
        StructuredOutputSchema schema = StructuredOutputSchema.Parse(ReportSchema);

        string instruction = schema.CreateSystemPromptInstruction();

        instruction.Should().Contain(schema.SchemaJson);
        instruction.Should().Contain("only that JSON");
        schema.SchemaJson.Should().StartWith("{\"type\":\"object\",");
    }

    [Fact]
    public void CreateCorrectionPrompt_Should_ListErrorsAndSchema()
    {
        StructuredOutputSchema schema = StructuredOutputSchema.Parse(ReportSchema);

        string prompt = schema.CreateCorrectionPrompt(["$: missing required property 'summary'."]);

        prompt.Should().Contain("- $: missing required property 'summary'.");
        prompt.Should().Contain(schema.SchemaJson);
    }
}
