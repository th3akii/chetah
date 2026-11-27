using Chetah.Cli.Services;

namespace Chetah.Cli.Tests;

public sealed class DotEnvTests
{
    [Fact]
    public void Parse_reads_assignments_comments_export_and_quotes()
    {
        var entries = DotEnv.Parse([
            "# comment",
            "",
            "CHETAH_CONNECTION_STRING=Data Source=app.db",
            "export QUOTED=\"a b\"",
            "SINGLE='c d'",
            "  SPACED  =  value  ",
            "malformed",
        ]).ToDictionary(entry => entry.Key, entry => entry.Value);

        Assert.Equal("Data Source=app.db", entries["CHETAH_CONNECTION_STRING"]);
        Assert.Equal("a b", entries["QUOTED"]);
        Assert.Equal("c d", entries["SINGLE"]);
        Assert.Equal("value", entries["SPACED"]);
        Assert.Equal(4, entries.Count);
    }

    [Fact]
    public void Apply_ignores_a_missing_file_and_keeps_real_environment_variables()
    {
        DotEnv.Apply(Path.Combine(Path.GetTempPath(), "chetah-dotenv-" + Guid.NewGuid().ToString("N")));

        var root = Directory.CreateTempSubdirectory("chetah-dotenv-").FullName;
        var variable = "CHETAH_TEST_DOTENV_" + Guid.NewGuid().ToString("N");
        File.WriteAllText(Path.Combine(root, DotEnv.FileName), $"{variable}=from-file\n");
        try
        {
            DotEnv.Apply(root);
            Assert.Equal("from-file", Environment.GetEnvironmentVariable(variable));

            Environment.SetEnvironmentVariable(variable, "from-environment");
            DotEnv.Apply(root);
            Assert.Equal("from-environment", Environment.GetEnvironmentVariable(variable));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
            Directory.Delete(root, recursive: true);
        }
    }
}
