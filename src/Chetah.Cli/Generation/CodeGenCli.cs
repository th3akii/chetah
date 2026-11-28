using Chetah.Schemas;

namespace Chetah.Cli.Generation;

/// <summary>Result of <see cref="CodeGenCli.GenerateAsync"/>: <see cref="Result"/> on success,
/// otherwise <see cref="Error"/> with exit code 1 or 2.</summary>
public sealed record GenerateOutcome(int ExitCode, string? Error, GeneratedOutputResult? Result)
{
    internal static GenerateOutcome Failed(int exitCode, string error) => new(exitCode, error, null);
}

/// <summary>Validation and execution of the code generator, shared by every command that generates
/// models (<c>chetah generate</c> and the TUI).</summary>
public static class CodeGenCli
{
    /// <summary>Validates the inputs, renders the schema and writes the files. Exit code 2 is a
    /// usage error (nothing was read), 1 a failure while reading, rendering or writing.</summary>
    public static async Task<GenerateOutcome> GenerateAsync(
        string schemaPath,
        string outputDirectory,
        string @namespace,
        GeneratedLayout layout,
        CancellationToken cancellationToken = default)
    {
        if (!IsValidNamespace(@namespace, out var namespaceError))
            return GenerateOutcome.Failed(2, $"Invalid namespace '{@namespace}': {namespaceError}");

        if (Directory.Exists(schemaPath))
            return GenerateOutcome.Failed(2, $"Schema path '{schemaPath}' is a directory, not a file.");

        if (!File.Exists(schemaPath))
            return GenerateOutcome.Failed(2, $"Schema file not found: {schemaPath}");

        if (File.Exists(outputDirectory))
            return GenerateOutcome.Failed(2, $"Output path '{outputDirectory}' is a file, not a directory.");

        string schemaJson;
        try
        {
            schemaJson = await File.ReadAllTextAsync(schemaPath, cancellationToken);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            return GenerateOutcome.Failed(1, $"Could not read schema '{schemaPath}': {failure.Message}");
        }

        var parsed = SchemaParser.Parse(schemaJson);
        if (parsed.Error is not null)
            return GenerateOutcome.Failed(1, $"Error in {schemaPath}: {parsed.Error}");

        IReadOnlyList<GeneratedFile> files;
        try
        {
            files = GeneratedSource.RenderFiles(parsed.Schema!, @namespace, layout);
        }
        catch (InvalidOperationException failure)
        {
            return GenerateOutcome.Failed(1, $"Error in {schemaPath}: {failure.Message}");
        }

        try
        {
            return new GenerateOutcome(0, null, await GeneratedOutput.WriteAsync(outputDirectory, @namespace, layout, files));
        }
        catch (Exception failure) when (failure is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return GenerateOutcome.Failed(1, $"Error: {failure.Message}");
        }
    }

    public static bool TryParseLayout(string value, out GeneratedLayout layout)
    {
        switch (value.ToLowerInvariant())
        {
            case "split":
                layout = GeneratedLayout.Split;
                return true;
            case "single":
                layout = GeneratedLayout.Single;
                return true;
            default:
                layout = GeneratedLayout.Split;
                return false;
        }
    }

    public static bool IsValidNamespace(string @namespace, out string error)
    {
        if (@namespace.Length == 0)
        {
            error = "the namespace is empty.";
            return false;
        }

        foreach (var segment in @namespace.Split('.'))
        {
            if (segment.Length == 0)
            {
                error = "a namespace segment is empty.";
                return false;
            }

            if ((!char.IsLetter(segment[0]) && segment[0] != '_')
                || !segment.All(character => char.IsLetterOrDigit(character) || character == '_'))
            {
                error = $"'{segment}' is not a valid C# identifier.";
                return false;
            }

            if (SchemaParser.IsCSharpKeyword(segment))
            {
                error = $"'{segment}' is a C# keyword.";
                return false;
            }
        }

        error = "";
        return true;
    }
}
