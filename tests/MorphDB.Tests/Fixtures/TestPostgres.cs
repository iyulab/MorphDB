using DotNet.Testcontainers.Builders;
using Npgsql;
using Testcontainers.PostgreSql;

namespace MorphDB.Tests.Fixtures;

/// <summary>
/// Builds the PostgreSQL containers the suite runs against. Every one is initialised by the
/// repository's <c>scripts/init.sql</c> — the script the compose files mount — so the code under test
/// connects as the role a deployment uses: <c>NOSUPERUSER NOBYPASSRLS</c>, owner of the database.
/// Connecting as the image's bootstrap superuser instead would hide any path that only works with
/// superuser rights, and MorphDB refuses such a role at start-up anyway.
/// </summary>
public static class TestPostgres
{
    /// <summary>The service role <c>scripts/init.sql</c> creates.</summary>
    public const string ServiceRole = "morph";

    private const string ServicePassword = "morph";

    /// <summary>
    /// The image the suite runs against: the oldest PostgreSQL the README supports, unless
    /// <c>MORPHDB_TEST_POSTGRES_IMAGE</c> names another — CI runs the suite again on the newest major,
    /// so both ends of the supported range are tested.
    /// </summary>
    public static string Image { get; } =
        Environment.GetEnvironmentVariable("MORPHDB_TEST_POSTGRES_IMAGE") is { Length: > 0 } image
            ? image
            : "postgres:15-alpine";

    public static PostgreSqlContainer Create(string database) =>
        new PostgreSqlBuilder(Image)
            .WithDatabase(database)
            .WithUsername("test")
            .WithPassword("test")
            // The cluster lives in memory: it is thrown away with the container, and a machine whose Docker
            // disk is full can still run the tests.
            .WithEnvironment("PGDATA", "/pgdata/data")
            .WithTmpfsMount("/pgdata")
            // Not UTC, so a value read in the server's zone instead of in UTC is found out wherever it is read.
            .WithCommand("-c", "timezone=Asia/Seoul")
            .WithResourceMapping(
                FilePath.Of(Path.Combine(AppContext.BaseDirectory, "init.sql")),
                DirectoryPath.Of("/docker-entrypoint-initdb.d/"))
            .Build();

    /// <summary>The connection string for the service role.</summary>
    public static string ServiceConnectionString(PostgreSqlContainer container) =>
        new NpgsqlConnectionStringBuilder(container.GetConnectionString())
        {
            Username = ServiceRole,
            Password = ServicePassword,
            // A server error carries its detail (a deadlock names the statements involved) so a failure that
            // shows up once in a full run can be read from its log instead of guessed at.
            IncludeErrorDetail = true,
        }.ConnectionString;
}
