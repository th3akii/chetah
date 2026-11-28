using System.Text.Json;
using System.Text.Json.Serialization;
using Chetah.Cli.Generation;

namespace Chetah.Cli.Services;

/// <summary>The contents of <c>chetah/chetah.json</c>. Paths are relative to the file's directory.
/// The connection string itself is never stored: only the name of the environment variable holding
/// it, so the file can be committed.</summary>
internal sealed class ChetahConfig
{
    public const string DefaultConnectionEnv = "CHETAH_CONNECTION_STRING";

    public const string Postgres = "postgres";

    public const string Sqlite = "sqlite";

    /// <summary>Relative path of the bundled configuration schema, for editor completion.</summary>
    [JsonPropertyName("$schema")]
    public string? SchemaUrl { get; set; }

    /// <summary><c>postgres</c> or <c>sqlite</c>; null infers the provider from the connection string.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Provider { get; set; }

    public string Schema { get; set; } = "schema.json";

    public string Migrations { get; set; } = "migrations";

    public string ConnectionEnv { get; set; } = DefaultConnectionEnv;

    public GenerateConfig Generate { get; set; } = new();

    /// <summary>Present only so a connection string in the file is reported instead of ignored.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Connection { get; set; }
}

internal sealed class GenerateConfig
{
    public string Out { get; set; } = "Generated";

    public string Namespace { get; set; } = "Chetah.Generated";

    public string Layout { get; set; } = "split";
}

/// <summary>The files <c>chetah init</c> wrote. The bundled JSON Schemas are refreshed on every run,
/// so <see cref="Created"/> always contains them.</summary>
internal sealed record InitResult(string ConfigPath, IReadOnlyList<string> Created);

/// <summary>A project: <c>chetah/chetah.json</c> plus the directory its paths are relative to. Every
/// front end resolves paths, the connection string and generator settings through this one type, so
/// the CLI and the TUI cannot disagree about where the schema or the migrations are.</summary>
internal sealed class ChetahProject
{
    public const string FileName = "chetah.json";

    /// <summary>The project folder that holds <c>chetah.json</c> and the bundled JSON Schemas.</summary>
    public const string FolderName = "chetah";

    /// <summary>The provider's schema-language JSON Schema in a project, written by <c>init</c>:
    /// <c>schemas/postgres.schema.json</c> or <c>schemas/sqlite.schema.json</c>, embedded from the tool.</summary>
    public const string SchemaSchemaFileName = "chetah.schema.json";

    /// <summary>JSON Schema of <c>chetah.json</c>, written by <c>init</c>.</summary>
    public const string ConfigSchemaFileName = "chetah.config.schema.json";

    /// <summary>The settable keys, in display order. <c>config get/set</c> and the TUI editor use them.</summary>
    public static readonly IReadOnlyList<string> Keys =
    [
        "provider",
        "schema",
        "migrations",
        "connectionEnv",
        "generate.out",
        "generate.namespace",
        "generate.layout",
    ];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    private ChetahProject(string configPath, ChetahConfig config, bool exists)
    {
        ConfigPath = configPath;
        Config = config;
        Exists = exists;
    }

    /// <summary>Absolute path of <c>chetah.json</c>, whether or not it exists.</summary>
    public string ConfigPath { get; }

    /// <summary>The directory holding <c>chetah.json</c>; configured paths are relative to it.</summary>
    public string Directory => Path.GetDirectoryName(ConfigPath)!;

    /// <summary>The directory holding the project folder: <c>.env</c> is read from here.</summary>
    public string Root =>
        Path.GetFileName(Directory) == FolderName ? Path.GetDirectoryName(Directory)! : Directory;

    public ChetahConfig Config { get; }

    /// <summary>False when no <c>chetah.json</c> was found: the defaults apply and migrations live
    /// beside the schema file.</summary>
    public bool Exists { get; private set; }

    /// <summary>Loads <paramref name="configPath"/>, else the first <c>chetah/chetah.json</c> from the
    /// current directory upwards, else <c>./chetah.json</c> (projects from before the folder layout).
    /// An explicit path must exist; the discovered one may be missing.</summary>
    /// <exception cref="ChetahException">The file is missing (explicit path), unreadable or invalid.</exception>
    public static ChetahProject Load(string? configPath = null)
    {
        var path = configPath is null ? Discover() : Path.GetFullPath(configPath);
        if (System.IO.Directory.Exists(path))
            path = Path.Combine(path, FileName);

        if (!File.Exists(path))
        {
            if (configPath is not null)
                throw new ChetahException($"Configuration file not found: {path}");
            var missing = new ChetahProject(path, new ChetahConfig(), exists: false);
            DotEnv.Apply(missing.Root);
            return missing;
        }

        ChetahConfig? config;
        try
        {
            config = JsonSerializer.Deserialize<ChetahConfig>(File.ReadAllText(path), JsonOptions);
        }
        catch (JsonException exception)
        {
            throw new ChetahException($"Invalid {path}: {exception.Message}");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new ChetahException($"Could not read {path}: {exception.Message}");
        }

        if (config is null)
            throw new ChetahException($"Invalid {path}: the file is empty or null.");

        if (config.Connection is not null)
            throw new ChetahException(
                $"Invalid {path}: \"connection\" is not allowed: the connection string is never stored. "
                + "Use connectionEnv (with the value in .env or the environment), or --connection for one run.");

        config.Generate ??= new GenerateConfig();
        foreach (var key in Keys)
        {
            if (Validate(key, Get(config, key)) is { } error)
                throw new ChetahException($"Invalid {path}: {key}: {error}");
        }

        var project = new ChetahProject(path, config, exists: true);
        DotEnv.Apply(project.Root);
        return project;
    }

    /// <summary>Writes <c>chetah/chetah.json</c> when missing (or always with <paramref name="force"/>),
    /// refreshes the JSON Schemas bundled for the configured provider, and creates a starter schema when
    /// the configured one does not exist. Project files are never overwritten without
    /// <paramref name="force"/>.</summary>
    /// <param name="provider"><c>postgres</c> or <c>sqlite</c>; null keeps an existing project's
    /// provider and otherwise selects PostgreSQL.</param>
    /// <exception cref="ChetahException">A value is invalid.</exception>
    public static InitResult Init(string directory, ChetahConfig config, bool force, string? provider = null)
    {
        var project = new ChetahProject(
            Path.Combine(Path.GetFullPath(directory), FolderName, FileName), config, exists: false);

        var writingConfig = force || !File.Exists(project.ConfigPath);
        ChetahConfig? existing = null;
        if (!writingConfig)
        {
            try
            {
                existing = Load(project.ConfigPath).Config;
            }
            catch (ChetahException)
            {
                // An invalid file is reported by the validation below; init never guesses past it.
            }
        }

        if (writingConfig)
        {
            if (!string.IsNullOrEmpty(provider))
                config.Provider = provider.ToLowerInvariant();
            config.Provider ??= existing?.Provider ?? ChetahConfig.Postgres;
        }
        else
        {
            // The file is authoritative on a rerun: the bundled schema must match the provider in it.
            config.Provider = existing?.Provider ?? config.Provider ?? ChetahConfig.Postgres;
        }

        foreach (var key in Keys)
        {
            if (Validate(key, Get(config, key)) is { } error)
                throw new ChetahException($"{key}: {error}");
        }

        System.IO.Directory.CreateDirectory(project.Directory);
        var created = new List<string>();

        if (force || !File.Exists(project.ConfigPath))
        {
            config.SchemaUrl = "./" + ConfigSchemaFileName;
            project.Save();
            created.Add(project.ConfigPath);
        }

        // The bundled schemas are documentation as much as validation, so an upgraded tool refreshes
        // them in place; the project's own files are left alone.
        foreach (var (name, content) in new[]
        {
            (SchemaSchemaFileName, BundledSchemas.Schema(config.Provider)),
            (ConfigSchemaFileName, BundledSchemas.Config),
        })
        {
            var path = Path.Combine(project.Directory, name);
            File.WriteAllText(path, content);
            created.Add(path);
        }

        var schemaPath = project.SchemaPath();
        if (!File.Exists(schemaPath))
        {
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(schemaPath)!);
            File.WriteAllText(schemaPath, StarterSchema);
            created.Add(schemaPath);
        }

        return new InitResult(project.ConfigPath, created);
    }

    /// <summary>A valid one-table schema to edit. A schema must declare at least one object, so the
    /// starter cannot be empty; the migration tool assigns the <c>"$id"</c> members.</summary>
    public const string StarterSchema = """
        {
          "$schema": "./chetah.schema.json",
          // Declare tables here; see docs/guide/writing-a-schema.md.
          // "$id" members are assigned by the migration tool on the first diff or apply.
          "tables": {
            "users": {
              "columns": {
                "id": { "type": "bigint", "primaryKey": true, "identity": true },
                "name": { "type": "text", "nullable": false }
              }
            }
          }
        }

        """;

    public void Save()
    {
        File.WriteAllText(ConfigPath, JsonSerializer.Serialize(Config, JsonOptions) + Environment.NewLine);
        Exists = true;
    }

    public string Get(string key) => Get(Config, key);

    /// <summary>Validates and assigns one key. Does not save.</summary>
    /// <exception cref="ChetahException">Unknown key or invalid value.</exception>
    public void Set(string key, string value)
    {
        if (Validate(key, value) is { } error)
            throw new ChetahException($"{key}: {error}");

        switch (key)
        {
            case "provider":
                Config.Provider = value.Length == 0 ? null : value.ToLowerInvariant();
                RefreshSchemaContract();
                break;
            case "schema": Config.Schema = value; break;
            case "migrations": Config.Migrations = value; break;
            case "connectionEnv": Config.ConnectionEnv = value; break;
            case "generate.out": Config.Generate.Out = value; break;
            case "generate.namespace": Config.Generate.Namespace = value; break;
            case "generate.layout": Config.Generate.Layout = value.ToLowerInvariant(); break;
        }
    }

    /// <summary>Null when <paramref name="value"/> is acceptable for <paramref name="key"/>,
    /// otherwise why not. Unknown keys are reported here too.</summary>
    public static string? Validate(string key, string? value)
    {
        if (!Keys.Contains(key))
            return $"unknown key. Known keys: {string.Join(", ", Keys)}.";

        if (string.IsNullOrWhiteSpace(value))
            return key == "provider" ? null : "a value is required.";

        return key switch
        {
            "provider" when value.ToLowerInvariant() is not (ChetahConfig.Postgres or ChetahConfig.Sqlite) =>
                $"use '{ChetahConfig.Postgres}' or '{ChetahConfig.Sqlite}'.",
            "connectionEnv" when value.Contains('=') || value.Any(char.IsWhiteSpace) =>
                "an environment variable name cannot contain '=' or whitespace.",
            "generate.namespace" when !CodeGenCli.IsValidNamespace(value, out var error) => error,
            "generate.layout" when !CodeGenCli.TryParseLayout(value, out _) => "use 'split' or 'single'.",
            "schema" or "migrations" or "generate.out" when value.IndexOfAny(Path.GetInvalidPathChars()) >= 0 =>
                "the path contains invalid characters.",
            _ => null,
        };
    }

    private static string Get(ChetahConfig config, string key) => key switch
    {
        "provider" => config.Provider ?? "",
        "schema" => config.Schema,
        "migrations" => config.Migrations,
        "connectionEnv" => config.ConnectionEnv,
        "generate.out" => config.Generate.Out,
        "generate.namespace" => config.Generate.Namespace,
        "generate.layout" => config.Generate.Layout,
        _ => throw new ChetahException($"{key}: unknown key. Known keys: {string.Join(", ", Keys)}."),
    };

    /// <summary>The schema file: <paramref name="override"/> (relative to the current directory)
    /// or the configured one (relative to <c>chetah.json</c>).</summary>
    public string SchemaPath(string? @override = null) =>
        @override is not null ? Path.GetFullPath(@override) : Resolve(Config.Schema);

    /// <summary>The migrations directory. Without <c>chetah.json</c> it defaults to
    /// <c>migrations</c> beside the schema file.</summary>
    public string MigrationsDirectory(string schemaPath, string? @override = null)
    {
        if (@override is not null)
            return Path.GetFullPath(@override);

        return Exists
            ? Resolve(Config.Migrations)
            : Path.Combine(Path.GetDirectoryName(schemaPath)!, "migrations");
    }

    /// <summary>The connection string: <paramref name="override"/>, else the configured environment
    /// variable (after <c>.env</c> was loaded from the project root).</summary>
    /// <exception cref="ChetahException">Neither is set.</exception>
    public string ConnectionString(string? @override = null)
    {
        if (!string.IsNullOrEmpty(@override))
            return @override;

        var value = Environment.GetEnvironmentVariable(Config.ConnectionEnv);
        if (string.IsNullOrEmpty(value))
            throw new ChetahException(
                $"No connection string: pass --connection or set {Config.ConnectionEnv} (in .env at {Root} or the environment).");
        return value;
    }

    /// <summary>The provider from <paramref name="override"/> or the configuration, else inferred
    /// from <paramref name="connectionString"/> or the configured connection string.</summary>
    /// <exception cref="ChetahException">The value is unknown, or nothing hints at a provider.</exception>
    public string Provider(string? @override = null, string? connectionString = null)
    {
        var chosen = @override ?? Config.Provider;
        if (!string.IsNullOrEmpty(chosen))
        {
            if (Validate("provider", chosen) is { } error)
                throw new ChetahException($"provider: {error}");
            return chosen.ToLowerInvariant();
        }

        return MigrationService.InferProvider(connectionString ?? ConnectionString())
            ?? throw new ChetahException(
                "Cannot tell the database provider from the connection string. "
                + $"Set \"provider\" in {FileName} ('{ChetahConfig.Postgres}' or '{ChetahConfig.Sqlite}') or pass --provider.");
    }

    public string OutputDirectory(string? @override = null) =>
        @override is not null ? Path.GetFullPath(@override) : Resolve(Config.Generate.Out);

    public string Namespace(string? @override = null) => @override ?? Config.Generate.Namespace;

    /// <exception cref="ChetahException">The layout is not split or single.</exception>
    public GeneratedLayout Layout(string? @override = null)
    {
        var value = @override ?? Config.Generate.Layout;
        return CodeGenCli.TryParseLayout(value, out var layout)
            ? layout
            : throw new ChetahException($"Invalid layout '{value}'. Use 'split' or 'single'.");
    }

    /// <summary>Keeps <c>chetah/chetah.schema.json</c> in step with the provider when <c>init</c> wrote it.</summary>
    private void RefreshSchemaContract()
    {
        var path = Path.Combine(Directory, SchemaSchemaFileName);
        if (File.Exists(path))
            File.WriteAllText(path, BundledSchemas.Schema(Config.Provider ?? ChetahConfig.Postgres));
    }

    /// <summary>The first <c>chetah/chetah.json</c> from the current directory upwards, else
    /// <c>./chetah.json</c>.</summary>
    private static string Discover()
    {
        for (var directory = new DirectoryInfo(Environment.CurrentDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, FolderName, FileName);
            if (File.Exists(candidate))
                return candidate;
        }

        return Path.GetFullPath(FileName);
    }

    private string Resolve(string path) => Path.GetFullPath(Path.Combine(Directory, path));
}

/// <summary>The JSON Schemas <c>chetah init</c> writes: the provider's schema language from
/// <c>schemas/</c>, and the configuration schema next to this code.</summary>
internal static class BundledSchemas
{
    public static string Schema(string? provider) => Read(provider == ChetahConfig.Sqlite
        ? "Chetah.Cli.sqlite.schema.json"
        : "Chetah.Cli.postgres.schema.json");

    public static string Config => Read("Chetah.Cli.chetah.config.schema.json");

    private static string Read(string name)
    {
        using var stream = typeof(BundledSchemas).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Missing embedded resource {name}.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
