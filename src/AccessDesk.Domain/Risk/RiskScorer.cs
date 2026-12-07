using AccessDesk.Domain.Enums;

namespace AccessDesk.Domain.Risk;

/// <summary>
/// How badly an entitlement conflicts with another one the same person holds. Distinct from the
/// rule's own blocking flag: a blocking rule refuses the grant outright, while this describes the
/// exposure of a grant that is already held.
/// </summary>
public enum SodSeverity
{
    /// <summary>No active separation-of-duties rule involves this grant.</summary>
    None,

    /// <summary>A rule matches but is advisory, so the grant was flagged rather than refused.</summary>
    Advisory,

    /// <summary>A blocking rule matches: the person holds two entitlements that must not combine.</summary>
    Blocking
}

/// <summary>Where a score lands, for sorting and for colour. The thresholds are in <see cref="RiskScorer"/>.</summary>
public enum RiskBand
{
    Low,
    Moderate,
    High,
    Critical
}

/// <summary>
/// The facts a risk score is computed from. Every field here is either stored on the grant, on
/// the person, on the application, or derived by one query, so the same inputs always produce the
/// same score and a reader can check the arithmetic.
/// </summary>
public sealed record RiskInputs(
    AccessLevel PrivilegeLevel,
    SodSeverity SodSeverity,
    int? DaysToExpiry,
    int? DaysSinceLastActivity,
    TrustBoundary UserBoundary,
    TrustBoundary ApplicationBoundary);

/// <summary>
/// One weighted input, as the score used it.
///
/// <see cref="Points"/> is what this factor contributed to the total, and it is the number the UI
/// shows. <see cref="Normalized"/> and <see cref="Weight"/> are what produced it, and
/// <see cref="Explanation"/> says the same thing in words. A factor is never omitted: a zero
/// contribution is shown as a zero, because "this input was considered and did not add risk" is
/// information a reviewer needs.
/// </summary>
public sealed record RiskFactor(
    string Key,
    string Label,
    int Weight,
    string Input,
    decimal Normalized,
    int Points,
    string Explanation);

/// <summary>
/// A score and its audit trail. <see cref="Score"/> is exactly the sum of the factor points, so
/// every number the interface shows adds up to the number it is explaining.
/// </summary>
public sealed record RiskAssessment(int Score, RiskBand Band, IReadOnlyList<RiskFactor> Factors)
{
    /// <summary>The sum of the factor points. Equal to <see cref="Score"/> by construction.</summary>
    public int PointsFromFactors => Factors.Sum(f => f.Points);

    /// <summary>The factor that contributed the most, which is what a reviewer should read first.</summary>
    public RiskFactor? DominantFactor =>
        Factors.Count == 0 ? null : Factors.MaxBy(f => f.Points);
}

/// <summary>
/// Turns the facts about an entitlement into a number a security administrator can act on, and
/// into the reasons for that number.
///
/// The weights are whole points and they sum to <see cref="TotalWeight"/>, so the score is an
/// integer out of 100 and each factor's contribution can be read off and added up. Rounding is
/// applied per factor with midpoint-away-from-zero, which means the total is never recomputed
/// from the unrounded values: the score <em>is</em> the sum of the shown points, and a test pins
/// that.
///
/// The five inputs are the ones that decide whether a standing entitlement is excessive:
/// how much power it carries, whether it combines with something it should not, how long it
/// stands before it lapses, whether the holder uses it at all, and whether it leaves the
/// organisation's own boundary. Nothing here reads a clock: the caller supplies the day counts,
/// so a score is reproducible from the inputs recorded beside it.
/// </summary>
public static class RiskScorer
{
    public const string PrivilegeKey = "privilege";
    public const string SodKey = "sod";
    public const string ExpiryKey = "expiry";
    public const string DormancyKey = "dormancy";
    public const string BoundaryKey = "boundary";

    public const int PrivilegeWeight = 30;
    public const int SodWeight = 25;
    public const int ExpiryWeight = 15;
    public const int DormancyWeight = 20;
    public const int BoundaryWeight = 10;

    public const int TotalWeight = PrivilegeWeight + SodWeight + ExpiryWeight + DormancyWeight + BoundaryWeight;

    /// <summary>The horizon over which a grant stops looking long-lived. A year is the outer bound the product allows.</summary>
    public const int ExpiryHorizonDays = 365;

    /// <summary>A person who has not been seen for this long is treated as fully dormant.</summary>
    public const int DormancyHorizonDays = 90;

    public const int CriticalThreshold = 70;
    public const int HighThreshold = 45;
    public const int ModerateThreshold = 25;

    public static RiskAssessment Score(RiskInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);

        var factors = new List<RiskFactor>(5)
        {
            Privilege(inputs.PrivilegeLevel),
            Sod(inputs.SodSeverity),
            Expiry(inputs.DaysToExpiry),
            Dormancy(inputs.DaysSinceLastActivity),
            Boundary(inputs.UserBoundary, inputs.ApplicationBoundary)
        };

        var score = factors.Sum(f => f.Points);
        return new RiskAssessment(score, BandFor(score), factors);
    }

    public static RiskBand BandFor(int score) =>
        score >= CriticalThreshold ? RiskBand.Critical
        : score >= HighThreshold ? RiskBand.High
        : score >= ModerateThreshold ? RiskBand.Moderate
        : RiskBand.Low;

    private static RiskFactor Privilege(AccessLevel level)
    {
        var normalized = level switch
        {
            AccessLevel.Admin => 1.00m,
            AccessLevel.Write => 0.60m,
            _ => 0.00m
        };

        return Factor(
            PrivilegeKey,
            "Privilege level",
            PrivilegeWeight,
            level.ToString(),
            normalized,
            level switch
            {
                AccessLevel.Admin => "Administrative access can change the application's configuration and data.",
                AccessLevel.Write => "Write access can change data the application holds.",
                _ => "Read access observes data without changing it."
            });
    }

    private static RiskFactor Sod(SodSeverity severity)
    {
        var normalized = severity switch
        {
            SodSeverity.Blocking => 1.00m,
            SodSeverity.Advisory => 0.50m,
            _ => 0.00m
        };

        return Factor(
            SodKey,
            "Separation of duties",
            SodWeight,
            severity.ToString(),
            normalized,
            severity switch
            {
                SodSeverity.Blocking => "A blocking rule matches: this grant combines with another the person holds and the pair must not meet in one person.",
                SodSeverity.Advisory => "An advisory rule matches: this grant combines with another the person holds, and the combination needs a decision.",
                _ => "No active separation-of-duties rule matches this grant."
            });
    }

    /// <summary>
    /// A grant that lapses soon carries less standing exposure than one that runs for a year or
    /// never lapses at all. This is deliberately the smallest-but-one weight: an expiring grant is
    /// still risky while it lasts.
    /// </summary>
    private static RiskFactor Expiry(int? daysToExpiry)
    {
        if (daysToExpiry is null)
        {
            return Factor(
                ExpiryKey,
                "Time to expiry",
                ExpiryWeight,
                "no expiry",
                1.00m,
                "The grant has no expiry date, so nothing ends it without a decision.");
        }

        var days = Math.Clamp(daysToExpiry.Value, 0, ExpiryHorizonDays);
        var normalized = Math.Round(1m - (decimal)days / ExpiryHorizonDays, 4);

        return Factor(
            ExpiryKey,
            "Time to expiry",
            ExpiryWeight,
            $"{daysToExpiry.Value} day(s)",
            normalized,
            daysToExpiry.Value <= 0
                ? "The grant is past its expiry and should already have lapsed."
                : $"The grant lapses in {daysToExpiry.Value} day(s), so its standing exposure is bounded.");
    }

    /// <summary>
    /// A person who has not used their account for three months still holding an entitlement is
    /// the classic case for removal. Activity is the account's last sign-in, which is a proxy:
    /// AccessDesk does not see inside the downstream application.
    /// </summary>
    private static RiskFactor Dormancy(int? daysSinceLastActivity)
    {
        if (daysSinceLastActivity is null)
        {
            return Factor(
                DormancyKey,
                "Dormancy",
                DormancyWeight,
                "never used",
                1.00m,
                "The account has never been used, so there is no evidence the access is needed.");
        }

        var days = Math.Clamp(daysSinceLastActivity.Value, 0, DormancyHorizonDays);
        var normalized = Math.Round((decimal)days / DormancyHorizonDays, 4);

        return Factor(
            DormancyKey,
            "Dormancy",
            DormancyWeight,
            $"{daysSinceLastActivity.Value} day(s) idle",
            normalized,
            daysSinceLastActivity.Value <= 0
                ? "The account was used today."
                : $"The account has not been used for {daysSinceLastActivity.Value} day(s); {DormancyHorizonDays} days is treated as fully dormant.");
    }

    /// <summary>
    /// A grant that stays inside one boundary is ordinary. One that crosses it, in either
    /// direction, moves data or authority between trust levels, and the further it crosses the
    /// worse it is: an internal person reaching a public tenant is a smaller step than a public
    /// account reaching an internal system.
    /// </summary>
    private static RiskFactor Boundary(TrustBoundary userBoundary, TrustBoundary applicationBoundary)
    {
        var gap = Math.Abs((int)userBoundary - (int)applicationBoundary);
        var normalized = Math.Round((decimal)gap / 2m, 4);

        return Factor(
            BoundaryKey,
            "Trust boundary",
            BoundaryWeight,
            gap == 0
                ? $"{userBoundary} to {applicationBoundary}"
                : $"{userBoundary} to {applicationBoundary} ({gap} step(s))",
            normalized,
            gap == 0
                ? "The person and the application sit inside the same trust boundary."
                : $"The grant crosses from {userBoundary} to {applicationBoundary}, moving access between trust levels.");
    }

    private static RiskFactor Factor(
        string key,
        string label,
        int weight,
        string input,
        decimal normalized,
        string explanation)
    {
        var clamped = Math.Clamp(normalized, 0m, 1m);
        var points = (int)Math.Round(clamped * weight, MidpointRounding.AwayFromZero);

        return new RiskFactor(key, label, weight, input, clamped, points, explanation);
    }
}
