using FluentAssertions;
using AccessDesk.Domain.Enums;
using AccessDesk.Domain.Risk;

namespace AccessDesk.UnitTests.Domain;

/// <summary>
/// The scorer's contract is arithmetic a reviewer can check: the score is the sum of the points
/// shown, the weights add up to 100, and every factor is present even when it contributed nothing.
/// </summary>
public class RiskScorerTests
{
    private static RiskInputs Calm() => new(
        AccessLevel.Read,
        SodSeverity.None,
        DaysToExpiry: RiskScorer.ExpiryHorizonDays,
        DaysSinceLastActivity: 0,
        TrustBoundary.Internal,
        TrustBoundary.Internal);

    private static RiskInputs Worst() => new(
        AccessLevel.Admin,
        SodSeverity.Blocking,
        DaysToExpiry: null,
        DaysSinceLastActivity: null,
        TrustBoundary.Internal,
        TrustBoundary.Public);

    [Fact]
    public void The_weights_sum_to_one_hundred()
    {
        RiskScorer.TotalWeight.Should().Be(100);
        (RiskScorer.PrivilegeWeight + RiskScorer.SodWeight + RiskScorer.ExpiryWeight
         + RiskScorer.DormancyWeight + RiskScorer.BoundaryWeight).Should().Be(RiskScorer.TotalWeight);
    }

    [Fact]
    public void The_score_is_exactly_the_sum_of_the_points_it_reports()
    {
        foreach (var inputs in new[] { Calm(), Worst() })
        {
            var assessment = RiskScorer.Score(inputs);

            assessment.Score.Should().Be(assessment.Factors.Sum(f => f.Points));
            assessment.PointsFromFactors.Should().Be(assessment.Score);
        }
    }

    [Fact]
    public void Every_factor_is_reported_even_when_it_added_nothing()
    {
        var assessment = RiskScorer.Score(Calm());

        assessment.Factors.Select(f => f.Key).Should().BeEquivalentTo(
        [
            RiskScorer.PrivilegeKey,
            RiskScorer.SodKey,
            RiskScorer.ExpiryKey,
            RiskScorer.DormancyKey,
            RiskScorer.BoundaryKey
        ], options => options.WithStrictOrdering());

        assessment.Factors.Should().OnlyContain(f => f.Weight > 0);
        assessment.Factors.Should().OnlyContain(f => f.Explanation.Length > 0);
        assessment.Factors.Should().OnlyContain(f => f.Normalized >= 0m && f.Normalized <= 1m);
    }

    [Fact]
    public void The_worst_inputs_on_every_factor_score_one_hundred()
    {
        var assessment = RiskScorer.Score(Worst());

        assessment.Score.Should().Be(100);
        assessment.Band.Should().Be(RiskBand.Critical);
        assessment.DominantFactor!.Key.Should().Be(RiskScorer.PrivilegeKey);
        assessment.Factors.Should().OnlyContain(f => f.Points == f.Weight);
    }

    [Fact]
    public void The_calm_inputs_stay_in_the_low_band()
    {
        var assessment = RiskScorer.Score(Calm());

        assessment.Score.Should().Be(0);
        assessment.Band.Should().Be(RiskBand.Low);
    }

    [Theory]
    [InlineData(0, RiskBand.Low)]
    [InlineData(24, RiskBand.Low)]
    [InlineData(25, RiskBand.Moderate)]
    [InlineData(44, RiskBand.Moderate)]
    [InlineData(45, RiskBand.High)]
    [InlineData(69, RiskBand.High)]
    [InlineData(70, RiskBand.Critical)]
    [InlineData(100, RiskBand.Critical)]
    public void The_band_boundaries_are_inclusive_at_the_bottom(int score, RiskBand band)
    {
        RiskScorer.BandFor(score).Should().Be(band);
    }

    [Fact]
    public void Privilege_is_what_moves_the_score_between_read_write_and_admin()
    {
        int ScoreFor(AccessLevel level) => RiskScorer.Score(Calm() with { PrivilegeLevel = level }).Score;

        ScoreFor(AccessLevel.Read).Should().Be(0);
        ScoreFor(AccessLevel.Write).Should().Be(18);   // 0.60 * 30
        ScoreFor(AccessLevel.Admin).Should().Be(30);   // 1.00 * 30
    }

    [Fact]
    public void Separation_of_duties_is_worth_half_for_an_advisory_rule_and_all_for_a_blocking_one()
    {
        int ScoreFor(SodSeverity severity) => RiskScorer.Score(Calm() with { SodSeverity = severity }).Score;

        ScoreFor(SodSeverity.None).Should().Be(0);
        ScoreFor(SodSeverity.Advisory).Should().Be(13);  // 0.50 * 25, midpoint away from zero
        ScoreFor(SodSeverity.Blocking).Should().Be(25);
    }

    [Fact]
    public void A_grant_that_lapses_soon_carries_less_standing_exposure_than_one_that_never_lapses()
    {
        var never = RiskScorer.Score(Calm() with { DaysToExpiry = null });
        var aYear = RiskScorer.Score(Calm() with { DaysToExpiry = RiskScorer.ExpiryHorizonDays });
        var aMonth = RiskScorer.Score(Calm() with { DaysToExpiry = 30 });
        var overdue = RiskScorer.Score(Calm() with { DaysToExpiry = -3 });

        never.Score.Should().Be(15);
        aYear.Score.Should().Be(0);
        aMonth.Score.Should().Be(14);   // 1 - 30/365 = 0.9178 * 15 = 13.77 -> 14
        overdue.Score.Should().Be(15);
        never.Score.Should().BeGreaterThan(aMonth.Score);
        aMonth.Score.Should().BeGreaterThan(aYear.Score);
    }

    [Fact]
    public void Dormancy_ramps_to_full_weight_at_ninety_days()
    {
        int ScoreFor(int? idle) => RiskScorer.Score(Calm() with { DaysSinceLastActivity = idle }).Score;

        ScoreFor(0).Should().Be(0);
        ScoreFor(45).Should().Be(10);   // 45/90 = 0.5 * 20
        ScoreFor(90).Should().Be(20);
        ScoreFor(400).Should().Be(20);
        ScoreFor(null).Should().Be(20);
    }

    [Fact]
    public void Crossing_a_trust_boundary_is_worth_half_the_weight_per_step()
    {
        int ScoreFor(TrustBoundary user, TrustBoundary application) =>
            RiskScorer.Score(Calm() with { UserBoundary = user, ApplicationBoundary = application }).Score;

        ScoreFor(TrustBoundary.Internal, TrustBoundary.Internal).Should().Be(0);
        ScoreFor(TrustBoundary.Internal, TrustBoundary.Partner).Should().Be(5);
        ScoreFor(TrustBoundary.Internal, TrustBoundary.Public).Should().Be(10);
        ScoreFor(TrustBoundary.Public, TrustBoundary.Internal).Should().Be(10);
    }

    [Fact]
    public void Each_factor_says_what_input_it_read_and_what_that_input_was()
    {
        var assessment = RiskScorer.Score(new RiskInputs(
            AccessLevel.Write,
            SodSeverity.Advisory,
            DaysToExpiry: 12,
            DaysSinceLastActivity: 100,
            TrustBoundary.Internal,
            TrustBoundary.Partner));

        var byKey = assessment.Factors.ToDictionary(f => f.Key);

        byKey[RiskScorer.PrivilegeKey].Input.Should().Be("Write");
        byKey[RiskScorer.SodKey].Input.Should().Be("Advisory");
        byKey[RiskScorer.ExpiryKey].Input.Should().Be("12 day(s)");
        byKey[RiskScorer.DormancyKey].Input.Should().Be("100 day(s) idle");
        byKey[RiskScorer.BoundaryKey].Input.Should().Be("Internal to Partner (1 step(s))");

        // The explanation names the consequence, not the number: the number is already beside it.
        byKey[RiskScorer.PrivilegeKey].Explanation.Should().Contain("change data");
        byKey[RiskScorer.ExpiryKey].Explanation.Should().Contain("12 day(s)");
    }

    [Fact]
    public void The_same_inputs_always_produce_the_same_score()
    {
        var first = RiskScorer.Score(Worst());
        var second = RiskScorer.Score(Worst());

        second.Score.Should().Be(first.Score);
        second.Band.Should().Be(first.Band);
        second.Factors.Select(f => f.Points).Should().Equal(first.Factors.Select(f => f.Points));
    }
}
