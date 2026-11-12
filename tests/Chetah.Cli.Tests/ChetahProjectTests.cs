using Chetah.Cli.Services;
using Chetah.CodeGen;

namespace Chetah.Cli.Tests;

[Collection(CurrentDirectoryCollection.Name)]
public sealed class ChetahProjectTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("chetah-cli-project-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void Init_writes_config_and_a_parseable_starter_schema()
    {
        var created = ChetahProject.Init(_root, new ChetahConfig(), force: false);

        Assert.Equal(
            [Path.Combine(_root, "chetah.json"), Path.Combine(_root, "chetah-schema.json")],
            created);
        Assert.Null(SchemaParser.Parse(File.ReadAllText(created[1])).Error);

        var project = ChetahProject.Load(Path.Combine(_root, "chetah.json"));
        Assert.True(project.Exists);
        Assert.Equal("split", project.Get("generate.layout"));
    }

    [Fact]
    public void Init_refuses_to_overwrite_without_force_and_keeps_an_existing_schema()
    {
        File.WriteAllText(Path.Combine(_root, "chetah-schema.json"), "{ \"tables\": { } }");
        ChetahProject.Init(_root, new ChetahConfig(), force: false);

        var refusal = Assert.Throws<ChetahException>(() => ChetahProject.Init(_root, new ChetahConfig(), force: false));
        Assert.Equal(ExitCodes.Usage, refusal.ExitCode);

        var created = ChetahProject.Init(_root, new ChetahConfig(), force: true);
        Assert.Single(created);
        Assert.Equal("{ \"tables\": { } }", File.ReadAllText(Path.Combine(_root, "chetah-schema.json")));
    }

    [Theory]
    [InlineData("""{ "schema": "s.json", "bogus": 1 }""")]
    [InlineData("""{ "generate": { "layout": "tree" } }""")]
    [InlineData("""{ "generate": { "namespace": "My.class" } }""")]
    [InlineData("""{ "connectionEnv": "A=B" }""")]
    [InlineData("not json")]
    public void Load_rejects_an_invalid_config_as_a_usage_error(string json)
    {
        var path = Path.Combine(_root, "chetah.json");
        File.WriteAllText(path, json);

        var error = Assert.Throws<ChetahException>(() => ChetahProject.Load(path));
        Assert.Equal(ExitCodes.Usage, error.ExitCode);
        Assert.Contains(path, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Load_with_an_explicit_missing_path_is_an_error()
    {
        Assert.Throws<ChetahException>(() => ChetahProject.Load(Path.Combine(_root, "missing.json")));
    }

    [Fact]
    public void Configured_paths_resolve_against_the_config_directory_and_overrides_against_the_current_one()
    {
        var path = Path.Combine(_root, "chetah.json");
        File.WriteAllText(path, """{ "schema": "db/schema.json", "migrations": "db/migrations", "generate": { "out": "src/Gen" } }""");
        var project = ChetahProject.Load(path);

        Assert.Equal(Path.Combine(_root, "db", "schema.json"), project.SchemaPath());
        Assert.Equal(Path.Combine(_root, "db", "migrations"), project.MigrationsDirectory(project.SchemaPath()));
        Assert.Equal(Path.Combine(_root, "src", "Gen"), project.OutputDirectory());
        Assert.Equal(Path.GetFullPath("other.json"), project.SchemaPath("other.json"));
    }

    [Fact]
    public void Without_a_config_migrations_default_to_beside_the_schema_like_chetah_db()
    {
        var project = ChetahProject.Load(null);
        var schema = Path.Combine(_root, "nested", "schema.json");

        Assert.False(project.Exists);
        Assert.Equal(Path.Combine(_root, "nested", "migrations"), project.MigrationsDirectory(schema));
    }

    [Fact]
    public void Set_validates_before_assigning_and_save_round_trips()
    {
        var path = Path.Combine(_root, "chetah.json");
        File.WriteAllText(path, "{}");
        var project = ChetahProject.Load(path);

        Assert.Throws<ChetahException>(() => project.Set("generate.layout", "tree"));
        Assert.Throws<ChetahException>(() => project.Set("nope", "x"));
        Assert.Equal("split", project.Get("generate.layout"));

        project.Set("generate.layout", "SINGLE");
        project.Save();

        Assert.Equal("single", ChetahProject.Load(path).Get("generate.layout"));
    }

    [Fact]
    public void Connection_string_comes_from_the_configured_variable_and_never_from_the_file()
    {
        var path = Path.Combine(_root, "chetah.json");
        var variable = "CHETAH_TEST_CONN_" + Guid.NewGuid().ToString("N");
        File.WriteAllText(path, $$"""{ "connectionEnv": "{{variable}}" }""");
        var project = ChetahProject.Load(path);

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
}
