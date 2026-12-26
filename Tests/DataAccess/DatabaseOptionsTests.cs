using Navislamia.Configuration.Options;
using Navislamia.Game.DataAccess.Extensions;
using Npgsql;

namespace Tests.DataAccess;

[TestFixture]
public class DatabaseOptionsTests
{
    [Test]
    public void DatabaseOptions_ReturnsConnectionString_WhenOptionsAreValid()
    {
        var databaseOptions = new DatabaseOptions
        {
            DataSource = "somewhere",
            Port = 5432,
            User = "postgres",
            Password = "t0p$eCr3t!",
            InitialCatalog = "myDatabase",
            IncludeErrorDetail = true
        };

        var connectionStringBuilder = new NpgsqlConnectionStringBuilder
        {
            Host = databaseOptions.DataSource,
            Database = databaseOptions.InitialCatalog,
            Port = databaseOptions.Port,
            Username = databaseOptions.User,
            Password = databaseOptions.Password,
            SslMode = SslMode.Prefer,
            MaxPoolSize = 20,
            MaxAutoPrepare = 200,
            AutoPrepareMinUsages = 2,
            CommandTimeout = 30,
            IncludeErrorDetail = databaseOptions.IncludeErrorDetail
        };

        var expected = connectionStringBuilder.ConnectionString;

        Assert.That(expected, Is.EqualTo(databaseOptions.ConnectionString()));
    }

    [Test]
    public void Prepared_statements_can_be_turned_off()
    {
        var options = new DatabaseOptions
        {
            DataSource = "somewhere", Port = 5432, User = "postgres", Password = "x", InitialCatalog = "db", MaxAutoPrepare = 0
        };

        Assert.That(new NpgsqlConnectionStringBuilder(options.ConnectionString()).MaxAutoPrepare, Is.Zero);
    }

    [Test]
    public void DatabaseOptions_Throws_WhenNoOptionsSet()
    {
        var options = new DatabaseOptions();
        Assert.Throws<ArgumentOutOfRangeException>(() => options.ConnectionString());
    }
}