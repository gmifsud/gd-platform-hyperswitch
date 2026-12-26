using Npgsql;

namespace Hyperswitch.Infrastructure.Postgres;

public static class Database
{
    /// <summary>The slim builder keeps the native executable small. Types that it leaves out have to be named here.</summary>
    public static NpgsqlDataSource Connect(string connectionString) =>
        new NpgsqlSlimDataSourceBuilder(connectionString).EnableJsonTypes().EnableArrays().Build();
}
