using Aquawise.Api.Data;

namespace Aquawise.Api.Tests;

public class NamingTests
{
    [Theory]
    [InlineData("FacilityManager", "FACILITY_MANAGER")]
    [InlineData("TankLevel", "TANK_LEVEL")]
    [InlineData("PipeSection", "PIPE_SECTION")]
    [InlineData("Ok", "OK")]
    [InlineData("Admin", "ADMIN")]
    [InlineData("ForVerification", "FOR_VERIFICATION")]
    [InlineData("AiSummaryPdf", "AI_SUMMARY_PDF")]
    public void Enum_members_map_to_the_database_labels(string clr, string db) =>
        Assert.Equal(db, UpperSnakeNameTranslator.Instance.TranslateMemberName(clr));

    [Fact]
    public void Every_embedded_migration_has_a_unique_numeric_version()
    {
        var migrations = SqlMigrator.LoadEmbedded();
        Assert.Equal(["0001", "0002", "0003"], migrations.Select(m => m.Version).ToArray());
        Assert.All(migrations, m => Assert.DoesNotContain("COMMIT;", m.Sql));   // the migrator owns the transaction
    }
}
