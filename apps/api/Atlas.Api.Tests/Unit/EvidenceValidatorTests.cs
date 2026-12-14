using System.Text.Json;
using Atlas.Api.Domain;
using FluentAssertions;

namespace Atlas.Api.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class EvidenceValidatorTests
{
    private static readonly string[] Criteria = ["ac_1", "ac_2"];

    private static JsonElement Evidence(
        object? testsAdded = null,
        object? diffClusters = null,
        object? selfAssessment = null,
        object? deviations = null) =>
        JsonSerializer.SerializeToElement(new
        {
            tests_added = testsAdded ?? new object[] { new { repo = "acme/app@main", path = "tests/a.test.ts", symbol = (string?)null, generated = true } },
            diff_clusters = diffClusters ?? new object[]
            {
                new { intent = "Add the thing", files = new[] { new { path = "src/a.ts", added = 10, removed = 2 } }, commit_range = new { from = "aaa", to = "bbb" } },
            },
            self_assessment = selfAssessment ?? new object[]
            {
                new { criterion = "ac_1", status = "passing", rationale = "covered by a.test.ts", evidence_refs = new[] { "tests/a.test.ts" } },
                new { criterion = "ac_2", status = "passing", rationale = "covered by a.test.ts", evidence_refs = Array.Empty<string>() },
            },
            deviations = deviations ?? Array.Empty<object>(),
        });

    [Fact]
    public void Complete_passing_evidence_is_valid_and_normalized()
    {
        var check = EvidenceValidator.Validate(Evidence(), Criteria);

        check.IsValid.Should().BeTrue(check.Error);
        check.AllPassing.Should().BeTrue();
        check.Normalized!["schema_version"]!.GetValue<int>().Should().Be(1);
        // Optional arrays the agent omitted are materialized empty.
        check.Normalized["benchmarks"]!.AsArray().Should().BeEmpty();
        check.Normalized["tests_modified"]!.AsArray().Should().BeEmpty();
    }

    [Fact]
    public void Requires_at_least_one_test_added_or_modified()
    {
        var check = EvidenceValidator.Validate(Evidence(testsAdded: Array.Empty<object>()), Criteria);
        check.Error.Should().Contain("tests_added or tests_modified");
    }

    [Fact]
    public void Requires_a_diff_cluster()
    {
        var check = EvidenceValidator.Validate(Evidence(diffClusters: Array.Empty<object>()), Criteria);
        check.Error.Should().Contain("diff_clusters");
    }

    [Fact]
    public void Self_assessment_must_cover_every_criterion()
    {
        var check = EvidenceValidator.Validate(Evidence(selfAssessment: new object[]
        {
            new { criterion = "ac_1", status = "passing", rationale = "ok" },
        }), Criteria);

        check.Error.Should().Contain("missing: ac_2");
    }

    [Fact]
    public void Self_assessment_rejects_unknown_and_duplicate_criteria()
    {
        EvidenceValidator.Validate(Evidence(selfAssessment: new object[]
        {
            new { criterion = "ac_9", status = "passing", rationale = "ok" },
        }), Criteria).Error.Should().Contain("unknown criterion ac_9");

        EvidenceValidator.Validate(Evidence(selfAssessment: new object[]
        {
            new { criterion = "ac_1", status = "passing", rationale = "ok" },
            new { criterion = "ac_1", status = "passing", rationale = "ok" },
        }), Criteria).Error.Should().Contain("more than once");
    }

    [Theory]
    [InlineData("failing")]
    [InlineData("flaky")]
    [InlineData("unverified")]
    public void Any_non_passing_criterion_is_valid_but_not_all_passing(string status)
    {
        var check = EvidenceValidator.Validate(Evidence(selfAssessment: new object[]
        {
            new { criterion = "ac_1", status = "passing", rationale = "ok" },
            new { criterion = "ac_2", status, rationale = "could not make it pass" },
        }), Criteria);

        check.IsValid.Should().BeTrue(check.Error);
        check.AllPassing.Should().BeFalse();
    }

    [Fact]
    public void Rejects_unknown_status_and_malformed_deviation()
    {
        EvidenceValidator.Validate(Evidence(selfAssessment: new object[]
        {
            new { criterion = "ac_1", status = "green", rationale = "ok" },
            new { criterion = "ac_2", status = "passing", rationale = "ok" },
        }), Criteria).IsValid.Should().BeFalse();

        EvidenceValidator.Validate(Evidence(deviations: new object[]
        {
            new { from_spec_section = "vibes", description = "d", justification = "j", escalate = true },
        }), Criteria).Error.Should().Contain("from_spec_section");
    }

    [Fact]
    public void Spec_without_criteria_accepts_an_empty_self_assessment()
    {
        var check = EvidenceValidator.Validate(Evidence(selfAssessment: Array.Empty<object>()), []);
        check.IsValid.Should().BeTrue(check.Error);
        check.AllPassing.Should().BeTrue();
    }

    [Fact]
    public void Non_object_evidence_is_rejected()
    {
        EvidenceValidator.Validate(JsonSerializer.SerializeToElement("nope"), Criteria).IsValid.Should().BeFalse();
    }
}
