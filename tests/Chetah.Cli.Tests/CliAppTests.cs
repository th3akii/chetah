using System.Text.Json;
using Chetah.Cli.Commands;
using Chetah.Cli.Services;

namespace Chetah.Cli.Tests;

[Collection(CurrentDirectoryCollection.Name)]
public sealed class CliAppTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("chetah-cli-app-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string ConfigPath => Path.Combine(_root, "chetah.json");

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
        foreach (var command in new[] { "init", "config", "diff", "apply", "repair", "generate" })
            Assert.Contains(command, run.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("\u001b[", run.Output, StringComparison.Ordinal);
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
        var run = await RunAsync("diff", "--json", "--no-such-option");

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
        Assert.Equal(2, init.Json.GetProperty("data").GetProperty("created").GetArrayLength());

        var again = await RunAsync("init", "--dir", _root, "--json");
        Assert.Equal(ExitCodes.Usage, again.ExitCode);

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
        Assert.Equal(Path.Combine(_root, "Models"), data.GetProperty("outputDirectory").GetString());
        Assert.True(File.Exists(Path.Combine(_root, "Models", "Tables", "Users.g.cs")));
    }

    [Fact]
    public async Task A_missing_connection_string_is_a_usage_error_naming_the_variable()
    {
        File.WriteAllText(ConfigPath, """{ "connectionEnv": "CHETAH_CLI_TEST_UNSET_VARIABLE" }""");
        File.WriteAllText(Path.Combine(_root, "chetah-schema.json"), MigrationServiceTests.UsersSchema);

        var run = await RunAsync("diff", "--check", "--config", ConfigPath, "--json");

        Assert.Equal(ExitCodes.Usage, run.ExitCode);
        Assert.Contains("CHETAH_CLI_TEST_UNSET_VARIABLE", run.Json.GetProperty("error").GetString(), StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task Check_then_apply_then_destructive_refusal_end_to_end()
    {
        await using var checkout = await LiveCheckout.CreateAsync(MigrationServiceTests.UsersSchema);
        string[] target = ["--schema", checkout.SchemaPath, "--connection", checkout.ConnectionString];

        var check = await RunAsync(["diff", "--check", "--json", .. target]);
        Assert.Equal(ExitCodes.ChangesPending, check.ExitCode);
        Assert.True(check.Json.GetProperty("data").GetProperty("changesPending").GetBoolean());
        Assert.DoesNotContain("\u001b[", check.Output, StringComparison.Ordinal);

        var apply = await RunAsync(["apply", .. target]);
        Assert.Equal(ExitCodes.Ok, apply.ExitCode);
        Assert.Contains("Applied", apply.Output, StringComparison.Ordinal);

        File.WriteAllText(checkout.SchemaPath, MigrationServiceTests.UsersWithoutNameSchema);
        var refused = await RunAsync(["apply", "--json", .. target]);
        Assert.Equal(ExitCodes.Failed, refused.ExitCode);
        Assert.Empty(refused.Json.GetProperty("data").GetProperty("applied").EnumerateArray());

        var allowed = await RunAsync(["apply", "--allow-destructive", "--json", .. target]);
        Assert.Equal(ExitCodes.Ok, allowed.ExitCode);
        Assert.Equal(1, allowed.Json.GetProperty("data").GetProperty("applied").GetArrayLength());
    }
}
