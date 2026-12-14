using Atlas.Api.Domain;
using FluentAssertions;

namespace Atlas.Api.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class TrustRulesTests
{
    [Theory]
    [InlineData("L0", "green", true)]
    [InlineData("L0", "amber", false)]
    [InlineData("L0", "red", false)]
    [InlineData("L1", "green", true)]
    [InlineData("L1", "amber", true)]
    [InlineData("L1", "red", false)]
    [InlineData("L2", "amber", true)]
    [InlineData("L2", "red", true)]
    [InlineData("L2", "purple", false)]
    public void Claim_matrix(string tier, string risk, bool allowed) =>
        TrustRules.CanClaim(tier, risk).Should().Be(allowed);

    [Fact]
    public void Tier_is_the_latest_entry_for_the_project()
    {
        const string history = """
            [
              {"project":"prj_core","tier":"L1","promoted_at":"2025-10-02T00:00:00Z"},
              {"project":"prj_core","tier":"L2","promoted_at":"2026-01-05T00:00:00Z"},
              {"project":"prj_other","tier":"L0","promoted_at":"2026-03-01T00:00:00Z"}
            ]
            """;

        TrustRules.TierFor(history, "prj_core").Should().Be("L2");
        TrustRules.TierFor(history, "prj_other").Should().Be("L0");
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("")]
    [InlineData("{}")]
    public void No_history_in_the_project_means_L0(string history) =>
        TrustRules.TierFor(history, "prj_core").Should().Be("L0");
}
