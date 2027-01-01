using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using Shouldly;
using Watchpoint.Storage.Contracts;
using Watchpoint.Storage.Postgres;
using Xunit;

namespace Watchpoint.Storage.Tests;

/// <summary>The SQL of the views for BI tools and the verifier of a password (spec RPT §7.1).</summary>
[Trait("layer", "U")]
[Trait("spec", "RPT")]
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
public sealed partial class BiAccessTextTests
{
    [Theory]
    [InlineData("bi-configuration.sql", 2)]
    [InlineData("bi-history.sql", 4)]
    [InlineData("bi-audit.sql", 1)]
    public void RPT_U_029_A_script_makes_versioned_views_only_and_names_nothing_personal(string script, int views)
    {
        var sql = Comment().Replace(PostgresBiAccess.Script(script), string.Empty);
        var statements = sql.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        statements.Length.ShouldBe(views);
        foreach (var statement in statements)
        {
            statement.ShouldMatch(@"^CREATE OR REPLACE VIEW wp_bi\.v1_\w+ WITH \(security_barrier\) AS\s+SELECT ");
        }

        // A star would take in what a later migration adds; the rest is what the history and the audit trail know of persons.
        sql.ShouldNotContain("*");
        foreach (var personal in new[] { ".personal,", ".personal ", "person_refs", "_by", "title_args", ".report", "\"owner\"", "reason", "arguments", "actor", ".body", "origin_id" })
        {
            sql.Replace("AS issued_by", string.Empty, StringComparison.Ordinal).ShouldNotContain(personal);
        }
    }

    [Fact]
    public void RPT_U_029_The_fields_that_refer_to_a_person_are_those_of_the_history() =>
        PostgresBiAccess.Script("bi-history.sql").ShouldContain($"<> ALL (ARRAY[{string.Join(", ", HistoryPersonReferences.Fields.Select(f => $"'{f}'"))}])");

    [Fact]
    public void RPT_U_029_The_verifier_is_the_one_that_postgres_makes()
    {
        // Salt and password of RFC 7677; the keys computed with another implementation.
        ScramVerifier.Of("pencil", Convert.FromBase64String("W22ZaJ0SNY7soEsUEjb6gQ=="))
            .ShouldBe("SCRAM-SHA-256$4096:W22ZaJ0SNY7soEsUEjb6gQ==$WG5d8oPm3OtcPnkdi4Uo7BkeZkBFzpcXkuLmtbsT4qY=:wfPLwcE6nTWhTAmQ7tl2KeoiWGPlZqQxSrmfPwDl2dU=");
        ScramVerifier.Of("pencil").ShouldNotBe(ScramVerifier.Of("pencil"));
        Should.Throw<ArgumentException>(() => ScramVerifier.Of("münchen"));
    }

    [GeneratedRegex("--.*$", RegexOptions.Multiline)]
    private static partial Regex Comment();
}
