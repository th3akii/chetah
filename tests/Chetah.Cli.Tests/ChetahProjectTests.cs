using System.Text.Json;
using Chetah.Cli.Services;
using Chetah.Schemas;

namespace Chetah.Cli.Tests;

[Collection(CurrentDirectoryCollection.Name)]
public sealed class ChetahProjectTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("chetah-cli-project-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Folder => Path.Combine(_root, ChetahProject.FolderName);

    private string ConfigPath => Path.Combine(Folder, ChetahProject.FileName);

    [Fact]
    public void Init_creates_the_project_folder_with_a_config_starter_schema_and_bundled_schemas()
    {
        var result = ChetahProject.Init(_root, new ChetahConfig(), force: false);

        Assert.Equal(ConfigPath, result.ConfigPath);
        Assert.Equal(
            [
                ConfigPath,
                Path.Combine(Folder, ChetahProject.SchemaSchemaFileName),
                Path.Combine(Folder, ChetahProject.ConfigSchemaFileName),
                Path.Combine(Folder, "schema.json"),
            ],
            result.Created);

        var config = File.ReadAllText(ConfigPath);
        Assert.Contains("\"$schema\": \"./chetah.config.schema.json\"", config);
        Assert.Contains("\"provider\": \"postgres\"", config);
        Assert.Contains("chetah-schema.json", File.ReadAllText(Path.Combine(Folder, ChetahProject.SchemaSchemaFileName)));

        var starter = File.ReadAllText(Path.Combine(Folder, "schema.json"));
        Assert.Contains("\"$schema\": \"./chetah.schema.json\"", starter);
        Assert.Null(SchemaParser.Parse(starter).Error);

        // Both bundled schemas are valid JSON Schemas themselves.
        JsonDocument.Parse(File.ReadAllText(Path.Combine(Folder, ChetahProject.SchemaSchemaFileName)));
        var configSchema = File.ReadAllText(Path.Combine(Folder, ChetahProject.ConfigSchemaFileName));
        JsonDocument.Parse(configSchema);
        Assert.Contains("\"provider\"", configSchema);

        var project = ChetahProject.Load(ConfigPath);
        Assert.True(project.Exists);
        Assert.Equal(_root, project.Root);
        Assert.Equal("split", project.Get("generate.layout"));
    }

    [Fact]
    public void Init_writes_the_provider_schema_and_config_set_provider_refreshes_it()
    {
        var result = ChetahProject.Init(_root, new ChetahConfig(), force: false, ChetahConfig.Sqlite);
        var contract = Path.Combine(Folder, ChetahProject.SchemaSchemaFileName);

        Assert.Contains("\"provider\": \"sqlite\"", File.ReadAllText(result.ConfigPath));
        Assert.Contains("Chetah schema (SQLite)", File.ReadAllText(contract));
        Assert.Contains("\"$schema\": \"./chetah.schema.json\"", File.ReadAllText(Path.Combine(Folder, "schema.json")));

        // The file is authoritative on a rerun, so the contract is refreshed for its provider.
        ChetahProject.Init(_root, new ChetahConfig(), force: false);
        Assert.Contains("Chetah schema (SQLite)", File.ReadAllText(contract));

        var project = ChetahProject.Load(result.ConfigPath);
        project.Set("provider", "postgres");
        project.Save();

        Assert.Contains("chetah-schema.json", File.ReadAllText(contract));
        Assert.DoesNotContain("sqlite-schema.json", File.ReadAllText(contract));
    }

    [Fact]
    public void Init_refreshes_the_bundled_schemas_but_keeps_the_project_files()
    {
        ChetahProject.Init(_root, new ChetahConfig(), force: false);
        var schemaPath = Path.Combine(Folder, "schema.json");
        var bundled = Path.Combine(Folder, ChetahProject.SchemaSchemaFileName);
        File.WriteAllText(ConfigPath, """{ "schema": "mine.json" }""");
        File.WriteAllText(schemaPath, "{ \"tables\": { } }");
        File.WriteAllText(bundled, "stale");

        var again = ChetahProject.Init(_root, new ChetahConfig(), force: false);

        Assert.Equal(
            [Path.Combine(Folder, ChetahProject.SchemaSchemaFileName), Path.Combine(Folder, ChetahProject.ConfigSchemaFileName)],
            again.Created);
        Assert.Equal("""{ "schema": "mine.json" }""", File.ReadAllText(ConfigPath));
        Assert.Equal("{ \"tables\": { } }", File.ReadAllText(schemaPath));
        Assert.NotEqual("stale", File.ReadAllText(bundled));
    }

    [Fact]
    public void Init_force_overwrites_chetah_json_only()
    {
        ChetahProject.Init(_root, new ChetahConfig(), force: false);
        var schemaPath = Path.Combine(Folder, "schema.json");
        File.WriteAllText(schemaPath, "{ \"tables\": { } }");
        File.WriteAllText(ConfigPath, "{}");

        var forced = ChetahProject.Init(_root, new ChetahConfig(), force: true);

        Assert.Equal(
            [
                ConfigPath,
                Path.Combine(Folder, ChetahProject.SchemaSchemaFileName),
                Path.Combine(Folder, ChetahProject.ConfigSchemaFileName),
            ],
            forced.Created);
        Assert.Contains("\"$schema\"", File.ReadAllText(ConfigPath));
        Assert.Equal("{ \"tables\": { } }", File.ReadAllText(schemaPath));
    }

    [Theory]
    [InlineData("""{ "schema": "s.json", "bogus": 1 }""")]
    [InlineData("""{ "generate": { "layout": "tree" } }""")]
    [InlineData("""{ "generate": { "namespace": "My.class" } }""")]
    [InlineData("""{ "connectionEnv": "A=B" }""")]
    [InlineData("""{ "provider": "mysql" }""")]
    [InlineData("""{ "connection": "Host=localhost" }""")]
    [InlineData("not json")]
    public void Load_rejects_an_invalid_config_as_a_usage_error(string json)
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(ConfigPath, json);

        var error = Assert.Throws<ChetahException>(() => ChetahProject.Load(ConfigPath));
        Assert.Equal(ExitCodes.Usage, error.ExitCode);
        Assert.Contains(ConfigPath, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Load_with_an_explicit_missing_path_is_an_error()
    {
        Assert.Throws<ChetahException>(() => ChetahProject.Load(Path.Combine(_root, "missing.json")));
    }

    [Fact]
    public void Discovery_finds_chetah_chetah_json_in_a_parent_and_falls_back_to_a_local_file()
    {
        using var directory = new TempCurrentDirectory();
        ChetahProject.Init(directory.Path, new ChetahConfig(), force: false);
        var nested = Path.Combine(directory.Path, "src", "deep");
        Directory.CreateDirectory(nested);

        Environment.CurrentDirectory = nested;
        var discovered = ChetahProject.Load();
        Assert.True(discovered.Exists);
        Assert.Equal(Path.GetFileName(directory.Path), Path.GetFileName(discovered.Root));
        Assert.Equal(
            File.ReadAllText(Path.Combine(directory.Path, ChetahProject.FolderName, ChetahProject.FileName)),
            File.ReadAllText(discovered.ConfigPath));

        // The pre-folder layout: a chetah.json in the current directory.
        using var flat = new TempCurrentDirectory();
        File.WriteAllText(Path.Combine(flat.Path, ChetahProject.FileName), """{ "schema": "mine.json" }""");
        var project = ChetahProject.Load();
        Assert.True(project.Exists);
        Assert.Equal("mine.json", project.Get("schema"));
        Assert.Equal(Path.GetFileName(flat.Path), Path.GetFileName(project.Directory));
    }

    [Fact]
    public void Configured_paths_resolve_against_the_config_directory_and_overrides_against_the_current_one()
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(ConfigPath, """{ "schema": "db/schema.json", "migrations": "db/migrations", "generate": { "out": "src/Gen" } }""");
        var project = ChetahProject.Load(ConfigPath);

        Assert.Equal(Path.Combine(Folder, "db", "schema.json"), project.SchemaPath());
        Assert.Equal(Path.Combine(Folder, "db", "migrations"), project.MigrationsDirectory(project.SchemaPath()));
        Assert.Equal(Path.Combine(Folder, "src", "Gen"), project.OutputDirectory());
        Assert.Equal(Path.GetFullPath("other.json"), project.SchemaPath("other.json"));
    }

    [Fact]
    public void Without_a_config_migrations_default_to_beside_the_schema()
    {
        var project = ChetahProject.Load(null);
        var schema = Path.Combine(_root, "nested", "schema.json");

        Assert.False(project.Exists);
        Assert.Equal(Path.Combine(_root, "nested", "migrations"), project.MigrationsDirectory(schema));
    }

    [Fact]
    public void Set_validates_before_assigning_and_save_round_trips()
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(ConfigPath, "{}");
        var project = ChetahProject.Load(ConfigPath);

        Assert.Throws<ChetahException>(() => project.Set("generate.layout", "tree"));
        Assert.Throws<ChetahException>(() => project.Set("provider", "mysql"));
        Assert.Throws<ChetahException>(() => project.Set("nope", "x"));
        Assert.Equal("split", project.Get("generate.layout"));

        project.Set("generate.layout", "SINGLE");
        project.Set("provider", "SQLite");
        project.Save();

        var reloaded = ChetahProject.Load(ConfigPath);
        Assert.Equal("single", reloaded.Get("generate.layout"));
        Assert.Equal("sqlite", reloaded.Get("provider"));
    }

    [Fact]
    public void Connection_string_comes_from_the_configured_variable_and_never_from_the_file()
    {
        Directory.CreateDirectory(Folder);
        var variable = "CHETAH_TEST_CONN_" + Guid.NewGuid().ToString("N");
        File.WriteAllText(ConfigPath, $$"""{ "connectionEnv": "{{variable}}" }""");
        var project = ChetahProject.Load(ConfigPath);

        var missing = Assert.Throws<ChetahException>(() => project.ConnectionString());
        Assert.Contains(variable, missing.Message, StringComparison.Ordinal);

        Environment.SetEnvironmentVariable(variable, "Host=example");
        try
        {
            Assert.Equal("Host=example", project.ConnectionString());
            Assert.Equal("Host=override", project.ConnectionString("Host=override"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Fact]
    public void Dotenv_at_the_project_root_supplies_the_connection_string_and_real_environment_variables_win()
    {
        Directory.CreateDirectory(Folder);
        var variable = "CHETAH_TEST_DOTENV_" + Guid.NewGuid().ToString("N");
        File.WriteAllText(ConfigPath, $$"""{ "connectionEnv": "{{variable}}" }""");
        File.WriteAllText(Path.Combine(_root, DotEnv.FileName), $"# local secrets\nexport {variable}='Data Source=app.db'\n");

        try
        {
            var project = ChetahProject.Load(ConfigPath);
            Assert.Equal("Data Source=app.db", project.ConnectionString());
            Assert.Equal(ChetahConfig.Sqlite, project.Provider());

            Environment.SetEnvironmentVariable(variable, "Host=localhost;Database=app");
            Assert.Equal("Host=localhost;Database=app", project.ConnectionString());
            Assert.Equal(ChetahConfig.Postgres, project.Provider());
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Fact]
    public void Provider_comes_from_the_flag_the_configuration_or_the_connection_string()
    {
        Directory.CreateDirectory(Folder);
        var variable = "CHETAH_TEST_PROVIDER_" + Guid.NewGuid().ToString("N");
        File.WriteAllText(ConfigPath, $$"""{ "connectionEnv": "{{variable}}" }""");
        var project = ChetahProject.Load(ConfigPath);

        Assert.Equal(ChetahConfig.Postgres, project.Provider(connectionString: "Host=localhost;Database=app"));
        Assert.Equal(ChetahConfig.Sqlite, project.Provider(connectionString: "Data Source=app.db"));
        Assert.Equal(ChetahConfig.Sqlite, project.Provider(connectionString: "/tmp/app.sqlite3"));
        Assert.Equal(ChetahConfig.Sqlite, project.Provider("sqlite", "Host=localhost"));

        var unknown = Assert.Throws<ChetahException>(() => project.Provider("mysql"));
        Assert.Equal(ExitCodes.Usage, unknown.ExitCode);
        Assert.Contains("postgres", unknown.Message, StringComparison.Ordinal);

        var ambiguous = Assert.Throws<ChetahException>(() => project.Provider(connectionString: "mystery"));
        Assert.Contains("provider", ambiguous.Message, StringComparison.Ordinal);
        Assert.Contains("--provider", ambiguous.Message, StringComparison.Ordinal);
    }
}
