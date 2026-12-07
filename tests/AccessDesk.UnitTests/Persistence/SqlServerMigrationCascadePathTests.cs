using System.Text.RegularExpressions;
using AccessDesk.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AccessDesk.UnitTests.Persistence;

/// <summary>
/// The one schema claim this suite could not make without a server, and the defect that proved it.
/// <para>
/// SQL Server refuses a foreign key whose parent can already reach the child through a cascading
/// delete: <c>Introducing FOREIGN KEY constraint ... on table ... may cause cycles or multiple
/// cascade paths</c> (error 1785). The gated SQL Server tests only learn that when a server
/// exists, so a schema no fresh database could build reached main. This check compiles the whole
/// migration history to the DDL a deployment runs, replays it statement by statement, and fails on
/// any statement that leaves a table with a second cascade path.
/// </para>
/// <para>
/// It needs no connection. The SQL Server provider generates the script from the migrations and
/// the model, and the connection string below is never opened. That is why it runs in the unit
/// tier: a schema check that only runs where a server happens to be is how this got through.
/// </para>
/// </summary>
public class SqlServerMigrationCascadePathTests
{
    /// <summary>Never opened: the script is generated from metadata, not from a database.</summary>
    private const string UnusedConnection =
        "Server=127.0.0.1,1;Database=AccessDeskSchemaCheck;User Id=schema;Password=not-used;" +
        "TrustServerCertificate=True;Connect Timeout=1";

    /// <summary>
    /// The cascading foreign keys the migration history is supposed to leave behind. An entry here
    /// is a decision about what a delete removes, and a cascade is a promise that nothing is left
    /// behind and that the engine will accept the graph, so adding one needs a reason in the
    /// commit. Removing one is how a multiple-path defect is fixed.
    /// </summary>
    private static readonly string[] ExpectedCascades =
    {
        "FK_AccessReviewItems_AccessReviews_AccessReviewId: AccessReviewItems -> AccessReviews",
        "FK_AspNetRoleClaims_AspNetRoles_RoleId: AspNetRoleClaims -> AspNetRoles",
        "FK_AspNetUserClaims_AspNetUsers_UserId: AspNetUserClaims -> AspNetUsers",
        "FK_AspNetUserLogins_AspNetUsers_UserId: AspNetUserLogins -> AspNetUsers",
        "FK_AspNetUserRoles_AspNetRoles_RoleId: AspNetUserRoles -> AspNetRoles",
        "FK_AspNetUserRoles_AspNetUsers_UserId: AspNetUserRoles -> AspNetUsers",
        "FK_AspNetUserTokens_AspNetUsers_UserId: AspNetUserTokens -> AspNetUsers",
        "FK_Notifications_AspNetUsers_RecipientId: Notifications -> AspNetUsers",
        "FK_OutboxDeliveryReceipts_OutboxMessages_OutboxMessageId: OutboxDeliveryReceipts -> OutboxMessages",
        // A provisioning link describes one person in one target, so it has no meaning without
        // either of them and both deletes take it with them. Neither row is deleted by the
        // product (a leaver deactivates, an application is soft deleted), so this graph is what a
        // hard delete would need rather than a path the product runs.
        "FK_ProvisionedIdentities_AspNetUsers_UserId: ProvisionedIdentities -> AspNetUsers",
        "FK_ProvisionedIdentities_ProvisioningTargets_ProvisioningTargetId: ProvisionedIdentities -> ProvisioningTargets",
        "FK_RefreshTokens_UserSessions_SessionId: RefreshTokens -> UserSessions",
        "FK_UserSessions_AspNetUsers_UserId: UserSessions -> AspNetUsers",
    };

    private static readonly Regex CreateTable = new(
        @"CREATE TABLE \[(?<child>[^\]]+)\]", RegexOptions.Compiled);

    private static readonly Regex AlterTableAddConstraint = new(
        @"ALTER TABLE \[(?<child>[^\]]+)\] ADD CONSTRAINT", RegexOptions.Compiled);

    private static readonly Regex DropConstraint = new(
        @"ALTER TABLE \[[^\]]+\] DROP CONSTRAINT \[(?<name>[^\]]+)\]", RegexOptions.Compiled);

    private static readonly Regex DropTable = new(
        @"^\s*DROP TABLE \[(?<table>[^\]]+)\]", RegexOptions.Compiled);

    private static readonly Regex ForeignKeyPattern = new(
        @"CONSTRAINT \[(?<name>[^\]]+)\] FOREIGN KEY \((?<columns>[^)]*)\) REFERENCES " +
        @"\[(?<parent>[^\]]+)\] \((?<pcolumns>[^)]*)\)" +
        @"(?: ON DELETE (?<ondelete>CASCADE|NO ACTION|SET NULL|SET DEFAULT))?",
        RegexOptions.Compiled);

    /// <summary>
    /// One foreign key as the DDL declares it. <see cref="OnDelete"/> is the action SQL Server will
    /// enforce, with the absent clause read as <c>NO ACTION</c>, which is what SQL Server defaults
    /// to and what the EF SQL Server generator omits for a non-cascading relationship.
    /// </summary>
    private sealed record ForeignKey(string Name, string Child, string Parent, string Columns, string OnDelete)
    {
        public bool Cascades => OnDelete == "CASCADE";

        public string Edge => $"{Name}: {Child} -> {Parent}";
    }

    /// <summary>The foreign keys in force after one statement of the script has run.</summary>
    private sealed record Step(int Line, string Statement, IReadOnlyList<ForeignKey> Live);

    [Fact]
    public void Every_foreign_key_in_the_generated_script_is_read_by_this_check()
    {
        var script = GenerateScript();

        // The rest of this class trusts the parse. If the generator ever emits DDL this parse does
        // not understand, it has to fail here rather than report a clean topology it never read.
        Replay(script).Declarations.Should().Be(Regex.Matches(script, "FOREIGN KEY").Count);
    }

    [Fact]
    public void No_statement_in_the_migration_history_gives_a_table_a_second_cascade_path()
    {
        var (_, steps) = Replay(GenerateScript());

        // SQL Server validates the paths when each constraint is created, so the check runs on the
        // schema as every statement leaves it, not only on the end state. A migration that adds a
        // cascading path and removes the old one in the wrong order fails here, which is what the
        // server does.
        var violations = steps
            .SelectMany(step => MultipleCascadePaths(step.Live)
                .Select(problem => $"after line {step.Line} ({step.Statement}) {problem}"))
            .ToList();

        violations.Should().BeEmpty(
            "a fresh database runs every statement in this script, and SQL Server refuses a " +
            "foreign key that gives a table a second cascade path");
    }

    [Fact]
    public void The_cascade_topology_is_the_one_this_suite_expects()
    {
        var (_, steps) = Replay(GenerateScript());

        steps[^1].Live
            .Where(fk => fk.Cascades)
            .Select(fk => fk.Edge)
            .OrderBy(edge => edge, StringComparer.Ordinal)
            .Should()
            .Equal(ExpectedCascades);
    }

    [Fact]
    public void A_session_owns_its_refresh_tokens_and_the_user_link_is_only_a_reference()
    {
        var (_, steps) = Replay(GenerateScript());
        var live = steps[^1].Live.ToDictionary(fk => fk.Name, StringComparer.OrdinalIgnoreCase);

        // Deleting a user removes their sessions, and deleting a session removes its token family,
        // so a user delete still removes everything. The token's own UserId is a denormalised copy
        // of the session's user and must not cascade: that was the second path.
        live["FK_UserSessions_AspNetUsers_UserId"].OnDelete.Should().Be("CASCADE");
        live["FK_RefreshTokens_UserSessions_SessionId"].OnDelete.Should().Be("CASCADE");
        live["FK_RefreshTokens_AspNetUsers_UserId"].OnDelete.Should().Be("NO ACTION");
    }

    [Fact]
    public void The_model_and_the_migrations_agree_on_every_delete_behaviour()
    {
        var (_, steps) = Replay(GenerateScript());

        var fromMigrations = steps[^1].Live
            .Select(fk => $"{fk.Child}({fk.Columns}) -> {fk.Parent}: {fk.OnDelete}")
            .OrderBy(entry => entry, StringComparer.Ordinal)
            .ToList();

        // A change to the model that is not in a migration leaves the DDL above untouched, and the
        // next migration then ships whatever the model said. Comparing the two is what stops a
        // fixed migration from being undone by an unchanged configuration.
        var fromModel = ModelForeignKeys()
            .OrderBy(entry => entry, StringComparer.Ordinal)
            .ToList();

        fromModel.Should().Equal(fromMigrations,
            "the migrations are what a database is built from, so the model has to describe the " +
            "same delete behaviour or the next migration reintroduces the difference");
    }

    private static string GenerateScript()
    {
        using var context = NewContext();

        // IMigrator compiles the migration history from 0 to the latest migration into the DDL a
        // deployment runs. No connection is opened and no database is required.
        return context.GetService<IMigrator>()
            .GenerateScript(options: MigrationsSqlGenerationOptions.Default);
    }

    private static AccessDeskDbContext NewContext() =>
        new(new DbContextOptionsBuilder<AccessDeskDbContext>()
            .UseSqlServer(UnusedConnection)
            .Options);

    private static IEnumerable<string> ModelForeignKeys()
    {
        using var context = NewContext();

        foreach (var entityType in context.Model.GetEntityTypes())
        {
            var child = entityType.GetTableName();
            if (child is null)
                continue;

            foreach (var foreignKey in entityType.GetForeignKeys())
            {
                var parent = foreignKey.PrincipalEntityType.GetTableName();
                if (parent is null)
                    continue;

                var columns = string.Join(",", foreignKey.Properties.Select(p => p.GetColumnName()));
                yield return $"{child}({columns}) -> {parent}: {DdlAction(foreignKey.DeleteBehavior)}";
            }
        }
    }

    /// <summary>
    /// The action SQL Server enforces for a model delete behaviour. The behaviours differ in what
    /// EF does to tracked entities before the database sees the delete; only these three are
    /// visible in the DDL, which is the layer this check is about.
    /// </summary>
    private static string DdlAction(DeleteBehavior behavior) => behavior switch
    {
        DeleteBehavior.Cascade => "CASCADE",
        DeleteBehavior.SetNull => "SET NULL",
        _ => "NO ACTION",
    };

    /// <summary>
    /// Replays the script and records, after every statement that changes a foreign key, the keys
    /// in force. Later definitions of a constraint replace earlier ones, and a dropped constraint
    /// stops counting, so each step is the schema as the database holds it at that point.
    /// </summary>
    private static (int Declarations, List<Step> Steps) Replay(string script)
    {
        var live = new Dictionary<string, ForeignKey>(StringComparer.OrdinalIgnoreCase);
        var steps = new List<Step>();
        var declarations = 0;
        var child = string.Empty;
        var lines = script.Split('\n');

        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index];

            var createTable = CreateTable.Match(line);
            if (createTable.Success)
                child = createTable.Groups["child"].Value;

            var addConstraint = AlterTableAddConstraint.Match(line);
            if (addConstraint.Success)
                child = addConstraint.Groups["child"].Value;

            var dropTable = DropTable.Match(line);
            if (dropTable.Success)
            {
                var dropped = dropTable.Groups["table"].Value;
                foreach (var name in live.Where(entry => entry.Value.Child == dropped)
                             .Select(entry => entry.Key).ToList())
                    live.Remove(name);

                steps.Add(new Step(index + 1, line.Trim(), live.Values.ToList()));
                continue;
            }

            var dropConstraint = DropConstraint.Match(line);
            if (dropConstraint.Success)
            {
                live.Remove(dropConstraint.Groups["name"].Value);
                steps.Add(new Step(index + 1, line.Trim(), live.Values.ToList()));
                continue;
            }

            var declared = false;
            foreach (Match match in ForeignKeyPattern.Matches(line))
            {
                declarations++;
                var foreignKey = new ForeignKey(
                    match.Groups["name"].Value,
                    child,
                    match.Groups["parent"].Value,
                    NormaliseColumns(match.Groups["columns"].Value),
                    match.Groups["ondelete"].Success ? match.Groups["ondelete"].Value : "NO ACTION");

                live[foreignKey.Name] = foreignKey;
                declared = true;
            }

            if (declared)
                steps.Add(new Step(index + 1, line.Trim(), live.Values.ToList()));
        }

        return (declarations, steps);
    }

    private static string NormaliseColumns(string columns) =>
        string.Join(",", columns.Split(',')
            .Select(column => column.Replace("[", string.Empty).Replace("]", string.Empty).Trim()));

    /// <summary>
    /// Every table reachable from <paramref name="constraints"/> by more than one cascading path,
    /// and every cascade that returns to where it started. This is the condition SQL Server
    /// enforces, stated on the graph instead of in its own words.
    /// </summary>
    private static IReadOnlyList<string> MultipleCascadePaths(IReadOnlyList<ForeignKey> constraints)
    {
        var cascades = constraints.Where(fk => fk.Cascades).ToList();
        var problems = new List<string>();

        foreach (var root in cascades.Select(fk => fk.Parent).Distinct().OrderBy(name => name, StringComparer.Ordinal))
        {
            var pathsByTarget = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var onPath = new HashSet<string>(StringComparer.Ordinal) { root };

            void Walk(string node, List<string> path)
            {
                foreach (var edge in cascades.Where(candidate => candidate.Parent == node))
                {
                    var extended = new List<string>(path) { $"{node} -> {edge.Child} ({edge.Name})" };

                    if (!pathsByTarget.TryGetValue(edge.Child, out var found))
                        pathsByTarget[edge.Child] = found = new List<string>();
                    found.Add(string.Join(" then ", extended));

                    if (onPath.Add(edge.Child))
                    {
                        Walk(edge.Child, extended);
                        onPath.Remove(edge.Child);
                    }
                }
            }

            Walk(root, new List<string>());

            foreach (var (target, paths) in pathsByTarget.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            {
                if (target == root)
                    problems.Add($"a cascade delete from {root} returns to {root}: {string.Join(" | ", paths)}");
                else if (paths.Count > 1)
                    problems.Add($"{target} has {paths.Count} cascade paths from {root}: {string.Join(" | ", paths)}");
            }
        }

        return problems;
    }
}
