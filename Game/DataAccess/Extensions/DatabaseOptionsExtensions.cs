using Navislamia.Configuration.Options;
using Npgsql;

namespace Navislamia.Game.DataAccess.Extensions;

public static class DatabaseOptionsExtensions
{
    /// <summary>
    /// The connections of one database when nothing says otherwise. Five made a crowd coming in wait for each other: 464
    /// world entries per second against 701 with twenty.
    /// </summary>
    public const int DefaultMaxPoolSize = 20;

    /// <summary>
    /// The queries of the game are always the same ones, and once indexed they took longer to plan than to run. Npgsql
    /// prepares a query on its second use and keeps this many per connection: a third more characters loaded per second.
    /// </summary>
    public const int DefaultMaxAutoPrepare = 200;

    public static string ConnectionString(this DatabaseOptions options)
    {
        var connectionStringBuilder = new NpgsqlConnectionStringBuilder
        {
            Host = options.DataSource,
            Database = options.InitialCatalog,
            Port = options.Port,
            Username = options.User,
            Password = options.Password,
            SslMode = SslMode.Prefer,
            MaxPoolSize = options.MaxPoolSize ?? DefaultMaxPoolSize,
            MaxAutoPrepare = options.MaxAutoPrepare ?? DefaultMaxAutoPrepare,
            AutoPrepareMinUsages = 2,
            CommandTimeout = options.CommandTimeout,
            IncludeErrorDetail = options.IncludeErrorDetail
        };
        
        return connectionStringBuilder.ConnectionString;
    }
}