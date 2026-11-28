using System.Text.Json;
using Npgsql;

namespace Chetah.Packaging.Tests;

/// <summary>A separate project, created with <c>dotnet new</c>, that installs one provider package
/// with <c>dotnet add package</c> and uses the installed <c>chetah</c> tool for the whole workflow:
/// init, migrate, generate, then the generated models and the query builder at run time.</summary>
[Collection(PackagesCollection.Name)]
public sealed class ConsumerTests(PackageFeed feed)
{
    private const string Schema = """
        {
          "$schema": "./chetah.schema.json",
          "tables": {
            "users": {
              "model": "User",
              "columns": {
                "id": { "type": "bigint", "primaryKey": true, "identity": true },
                "name": { "type": "text", "nullable": false },
                "age": { "type": "integer" }
              }
            }
          }
        }
        """;

    [Fact]
    public async Task Tool_lists_the_existing_commands_and_needs_a_terminal_for_the_TUI()
    {
        var directory = feed.NewConsumer("help");

        var help = await feed.RunOkAsync(feed.Tool, directory, null, "--help");
        foreach (var command in new[] { "init", "config", "migrate", "generate" })
            Assert.Contains(command, help);

        // Without arguments and without a terminal the TUI is not started: help, exit 2.
        var (exit, output) = await feed.RunAsync(feed.Tool, directory, null);
        Assert.Equal(2, exit);
        Assert.Contains("Usage:", output);
    }

    [Fact]
    public async Task Sqlite_consumer_installs_one_package_migrates_generates_and_queries()
    {
        var directory = await NewConsumerAsync("sqlite", "Chetah.Sqlite", "SqliteDb");
        var connectionString = $"Data Source={Path.Combine(directory, "app.db")}";

        await InitAndGenerateAsync(directory, "sqlite");
        await MigrateAsync(directory, connectionString);

        var output = await feed.RunOkAsync("dotnet", directory, connectionString, "run", "--no-restore");

        Assert.Contains("schema: users", output);
        Assert.Contains("sql: SELECT", output);
        Assert.Contains("adults: Ada", output);
    }

    /// <summary>Without <c>CHETAH_CONNECTION_STRING</c> the PostgreSQL consumer still builds against the
    /// packages, opens the provider and compiles SQL; with it, it also migrates and queries a disposable
    /// database.</summary>
    [Fact]
    public async Task Postgres_consumer_installs_one_package_migrates_generates_and_queries()
    {
        var directory = await NewConsumerAsync("postgres", "Chetah.Postgres", "PostgresDb");
        await InitAndGenerateAsync(directory, "postgres");

        var root = Environment.GetEnvironmentVariable("CHETAH_CONNECTION_STRING");
        if (string.IsNullOrEmpty(root))
        {
            var offline = await feed.RunOkAsync("dotnet", directory, null, "run", "--no-restore");
            Assert.Contains("schema: users", offline);
            Assert.Contains("sql: SELECT", offline);
            return;
        }

        var database = "chetah_packaging_" + Guid.NewGuid().ToString("N");
        await ExecuteAsync(root, $"CREATE DATABASE \"{database}\"");
        try
        {
            var connectionString = new NpgsqlConnectionStringBuilder(root) { Database = database }.ConnectionString;
            await MigrateAsync(directory, connectionString);

            var output = await feed.RunOkAsync("dotnet", directory, connectionString, "run", "--no-restore");
            Assert.Contains("sql: SELECT", output);
            Assert.Contains("adults: Ada", output);
        }
        finally
        {
            await ExecuteAsync(root, $"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)");
        }
    }

    private async Task<string> NewConsumerAsync(string name, string package, string dbType)
    {
        var directory = feed.NewConsumer(name);
        await feed.RunOkAsync("dotnet", directory, null, "new", "console", "--name", "Consumer", "--output", directory);
        await feed.RunOkAsync("dotnet", directory, null, "add", "package", package, "--version", feed.Version);

        // Only the provider is referenced; Core arrives through NuGet dependency resolution.
        var project = File.ReadAllText(Path.Combine(directory, "Consumer.csproj"));
        Assert.Contains($"Include=\"{package}\"", project);
        Assert.DoesNotContain("Chetah.Core", project);
        Assert.DoesNotContain("ProjectReference", project);
        var assets = File.ReadAllText(Path.Combine(directory, "obj", "project.assets.json"));
        Assert.Contains($"\"Chetah.Core/{feed.Version}\"", assets);

        File.WriteAllText(Path.Combine(directory, "Program.cs"), $$"""
            using Chetah.CodeGen;
            using Chetah.Generated;
            using {{package}};

            var parsed = SchemaParser.Parse(File.ReadAllText(Path.Combine("chetah", "schema.json")));
            if (parsed.Schema is null)
                throw new InvalidOperationException(parsed.Error);
            Console.WriteLine($"schema: {string.Join(",", parsed.Schema.Tables.Select(table => table.Name))}");

            var connectionString = Environment.GetEnvironmentVariable("CHETAH_CONNECTION_STRING");
            var db = new {{dbType}}(connectionString ?? "Host=localhost;Database=unused", ChetahSchema.Bindings);
            var adultsQuery = db.Select<User>().Where(user => user.Age >= 18).OrderBy(user => user.Name);
            Console.WriteLine($"sql: {adultsQuery.Compile().Sql}");
            if (connectionString is null)
                return;

            await db.Insert<User>().Values(new { Name = "Ada", Age = 36 }).ExecuteAsync();
            await db.Insert<User>().Values(new { Name = "Tim", Age = 9 }).ExecuteAsync();
            var adults = await adultsQuery.ToListAsync();
            Console.WriteLine($"adults: {string.Join(",", adults.Select(user => user.Name))}");
            """);
        return directory;
    }

    private async Task InitAndGenerateAsync(string directory, string provider)
    {
        await feed.RunOkAsync(feed.Tool, directory, null, "init", "--provider", provider, "--no-input");
        File.WriteAllText(Path.Combine(directory, "chetah", "schema.json"), Schema);
        await feed.RunOkAsync(feed.Tool, directory, null, "generate", "--no-input");
        Assert.True(File.Exists(Path.Combine(directory, "chetah", "Generated", "Tables", "User.g.cs")));
    }

    /// <summary>The tool loads the provider named in chetah/chetah.json and runs the migration
    /// engine shipped inside it; the consumer installs no migration package.</summary>
    private async Task MigrateAsync(string directory, string connectionString)
    {
        var apply = await feed.RunOkAsync(feed.Tool, directory, connectionString, "migrate", "apply", "--no-input", "--json");
        using (var document = JsonDocument.Parse(apply))
        {
            Assert.True(document.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(1, document.RootElement.GetProperty("data").GetProperty("applied").GetArrayLength());
        }

        await feed.RunOkAsync(feed.Tool, directory, connectionString, "migrate", "diff", "--check", "--no-input");
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
