using System.Text.Json;
using Chetah.Cli.Commands;
using Chetah.Cli.Services;

namespace Chetah.Cli.Tests;

[Collection(CurrentDirectoryCollection.Name)]
public sealed class CliAppTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("chetah-cli-app-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string ConfigPath => Path.Combine(_root, "chetah", "chetah.json");

    private sealed record Run(int ExitCode, string Output, string Error)
    {
        public JsonElement Json => JsonDocument.Parse(Output).RootElement;
    }

    private static async Task<Run> RunAsync(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await CliApp.RunAsync(args, output, error, interactive: false, CancellationToken.None);
        return new Run(exit, output.ToString(), error.ToString());
    }

    [Fact]
    public async Task Help_goes_to_stdout_with_exit_0_and_names_every_command()
    {
        var run = await RunAsync("--help");

        Assert.Equal(ExitCodes.Ok, run.ExitCode);
        foreach (var command in new[] { "init", "config", "migrate", "generate" })
            Assert.Contains(command, run.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("\u001b[", run.Output, StringComparison.Ordinal);

        var migrate = await RunAsync("migrate", "--help");
        Assert.Equal(ExitCodes.Ok, migrate.ExitCode);
        foreach (var command in new[] { "diff", "apply", "repair" })
            Assert.Contains(command, migrate.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task No_command_without_a_terminal_is_a_usage_error()
    {
        var run = await RunAsync();

        Assert.Equal(ExitCodes.Usage, run.ExitCode);
        Assert.Empty(run.Output);
    }

    [Fact]
    public async Task A_parse_error_under_json_is_one_envelope_on_stdout_with_exit_2()
    {
        var run = await RunAsync("migrate", "diff", "--json", "--no-such-option");

        Assert.Equal(ExitCodes.Usage, run.ExitCode);
        Assert.Empty(run.Error);
        var json = run.Json;
        Assert.False(json.GetProperty("ok").GetBoolean());
        Assert.Equal(ExitCodes.Usage, json.GetProperty("exitCode").GetInt32());
        Assert.False(string.IsNullOrEmpty(json.GetProperty("error").GetString()));
    }

    [Fact]
    public async Task Init_then_config_set_get_list_round_trip_through_json()
    {
        var init = await RunAsync("init", "--dir", _root, "--namespace", "Shop.Models", "--json");
        Assert.Equal(ExitCodes.Ok, init.ExitCode);
        Assert.Equal(4, init.Json.GetProperty("data").GetProperty("created").GetArrayLength());

        // Rerunning refreshes the bundled schemas and leaves the project's files alone.
        var again = await RunAsync("init", "--dir", _root, "--json");
        Assert.Equal(ExitCodes.Ok, again.ExitCode);
        Assert.Equal(2, again.Json.GetProperty("data").GetProperty("created").GetArrayLength());

        var set = await RunAsync("config", "set", "generate.layout", "single", "--config", ConfigPath, "--json");
        Assert.Equal(ExitCodes.Ok, set.ExitCode);

        var invalid = await RunAsync("config", "set", "generate.layout", "tree", "--config", ConfigPath);
        Assert.Equal(ExitCodes.Usage, invalid.ExitCode);
        Assert.Contains("split", invalid.Error, StringComparison.Ordinal);

        var get = await RunAsync("config", "get", "generate.namespace", "--config", ConfigPath);
        Assert.Equal(ExitCodes.Ok, get.ExitCode);
        Assert.Equal("Shop.Models", get.Output.Trim());

        var list = await RunAsync("config", "list", "--config", ConfigPath, "--json");
        var values = list.Json.GetProperty("data").GetProperty("values");
        Assert.Equal("single", values.GetProperty("generate.layout").GetString());
        Assert.Equal(ChetahConfig.DefaultConnectionEnv, values.GetProperty("connectionEnv").GetString());
    }

    [Fact]
    public async Task Generate_writes_the_models_configured_in_chetah_json()
    {
        Assert.Equal(ExitCodes.Ok, (await RunAsync("init", "--dir", _root, "--out", "Models")).ExitCode);

        var run = await RunAsync("generate", "--config", ConfigPath, "--json");

        Assert.Equal(ExitCodes.Ok, run.ExitCode);
        var data = run.Json.GetProperty("data");
        Assert.Equal(Path.Combine(_root, "chetah", "Models"), data.GetProperty("outputDirectory").GetString());
        Assert.True(File.Exists(Path.Combine(_root, "chetah", "Models", "Tables", "Users.g.cs")));
    }

    [Fact]
    public async Task A_missing_connection_string_is_a_usage_error_naming_the_variable()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
        File.WriteAllText(ConfigPath, """{ "connectionEnv": "CHETAH_CLI_TEST_UNSET_VARIABLE" }""");
        File.WriteAllText(Path.Combine(_root, "chetah", "schema.json"), MigrationServiceTests.UsersSchema);

        var run = await RunAsync("migrate", "diff", "--check", "--config", ConfigPath, "--json");

        Assert.Equal(ExitCodes.Usage, run.ExitCode);
        Assert.Contains("CHETAH_CLI_TEST_UNSET_VARIABLE", run.Json.GetProperty("error").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Bare_migrate_runs_a_diff_then_prints_the_subcommands()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
        File.WriteAllText(ConfigPath, """{ "connectionEnv": "CHETAH_CLI_TEST_UNSET_VARIABLE" }""");

        var run = await RunAsync("migrate", "--config", ConfigPath);

        Assert.Equal(ExitCodes.Usage, run.ExitCode);
        Assert.Contains("CHETAH_CLI_TEST_UNSET_VARIABLE", run.Error, StringComparison.Ordinal);
        Assert.Contains("diff", run.Error, StringComparison.Ordinal);
        Assert.Contains("repair", run.Error, StringComparison.Ordinal);

        // --json stays one object: the diff envelope, without the help text.
        var json = await RunAsync("migrate", "--config", ConfigPath, "--json");
        Assert.Equal(ExitCodes.Usage, json.ExitCode);
        Assert.False(string.IsNullOrEmpty(json.Json.GetProperty("error").GetString()));
    }

    [Fact]
    public async Task A_provider_key_and_flag_are_accepted_and_validated()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
        File.WriteAllText(ConfigPath, """{ "connectionEnv": "CHETAH_CLI_TEST_UNSET_VARIABLE" }""");

        var set = await RunAsync("config", "set", "provider", "sqlite", "--config", ConfigPath);
        Assert.Equal(ExitCodes.Ok, set.ExitCode);

        var invalid = await RunAsync("config", "set", "provider", "mysql", "--config", ConfigPath);
        Assert.Equal(ExitCodes.Usage, invalid.ExitCode);
        Assert.Contains("postgres", invalid.Error, StringComparison.Ordinal);

        var flag = await RunAsync("migrate", "diff", "--provider", "mysql", "--config", ConfigPath);
        Assert.Equal(ExitCodes.Usage, flag.ExitCode);
        Assert.Contains("postgres", flag.Error, StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task Check_then_apply_then_destructive_refusal_end_to_end()
    {
        await using var checkout = await LiveCheckout.CreateAsync(MigrationServiceTests.UsersSchema);
        string[] target = ["--schema", checkout.SchemaPath, "--connection", checkout.ConnectionString];

        var check = await RunAsync(["migrate", "diff", "--check", "--json", .. target]);
        Assert.Equal(ExitCodes.ChangesPending, check.ExitCode);
        Assert.True(check.Json.GetProperty("data").GetProperty("changesPending").GetBoolean());
        Assert.Equal("postgres", check.Json.GetProperty("data").GetProperty("provider").GetString());
        Assert.DoesNotContain("\u001b[", check.Output, StringComparison.Ordinal);

        var apply = await RunAsync(["migrate", "apply", .. target]);
        Assert.Equal(ExitCodes.Ok, apply.ExitCode);
        Assert.Contains("Applied", apply.Output, StringComparison.Ordinal);

        File.WriteAllText(checkout.SchemaPath, MigrationServiceTests.UsersWithoutNameSchema);
        var refused = await RunAsync(["migrate", "apply", "--json", .. target]);
        Assert.Equal(ExitCodes.Failed, refused.ExitCode);
        Assert.Empty(refused.Json.GetProperty("data").GetProperty("applied").EnumerateArray());

        var allowed = await RunAsync(["migrate", "apply", "--allow-destructive", "--json", .. target]);
        Assert.Equal(ExitCodes.Ok, allowed.ExitCode);
        Assert.Equal(1, allowed.Json.GetProperty("data").GetProperty("applied").GetArrayLength());
    }
}
