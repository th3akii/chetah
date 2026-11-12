using System.Text.Json;
using System.Text.Json.Serialization;
using Chetah.CodeGen;

namespace Chetah.Cli.Services;

/// <summary>The contents of <c>chetah.json</c>. Paths are relative to the file's directory. The
/// connection string itself is never stored: only the name of the environment variable holding it,
/// so the file can be committed.</summary>
internal sealed class ChetahConfig
{
    public const string DefaultConnectionEnv = "CHETAH_CONNECTION_STRING";

    public string Schema { get; set; } = "chetah-schema.json";

    public string Migrations { get; set; } = "migrations";

    public string ConnectionEnv { get; set; } = DefaultConnectionEnv;

    public GenerateConfig Generate { get; set; } = new();
}

internal sealed class GenerateConfig
{
    public string Out { get; set; } = "Generated";

    public string Namespace { get; set; } = "Chetah.Generated";

    public string Layout { get; set; } = "split";
}

/// <summary>A project: <c>chetah.json</c> plus the directory its paths are relative to. Every front
/// end resolves paths, the connection string and generator settings through this one type, so the
/// CLI and the TUI cannot disagree about where the schema or the migrations are.</summary>
internal sealed class ChetahProject
{
    public const string FileName = "chetah.json";

    /// <summary>The settable keys, in display order. <c>config get/set</c> and the TUI editor use them.</summary>
    public static readonly IReadOnlyList<string> Keys =
    [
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

    public string Directory => Path.GetDirectoryName(ConfigPath)!;

    public ChetahConfig Config { get; }

    /// <summary>False when no <c>chetah.json</c> was found: the defaults apply and the run behaves
    /// like <c>chetah-db</c> (migrations beside the schema file).</summary>
    public bool Exists { get; private set; }

    /// <summary>Loads <paramref name="configPath"/>, or <c>chetah.json</c> in the current directory.
    /// An explicit path must exist; the implicit one may be missing.</summary>
    /// <exception cref="ChetahException">The file is missing (explicit path), unreadable or invalid.</exception>
    public static ChetahProject Load(string? configPath = null)
    {
        var path = Path.GetFullPath(configPath ?? FileName);
        if (System.IO.Directory.Exists(path))
            path = Path.Combine(path, FileName);

        if (!File.Exists(path))
        {
            if (configPath is not null)
                throw new ChetahException($"Configuration file not found: {path}");
            return new ChetahProject(path, new ChetahConfig(), exists: false);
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

        config.Generate ??= new GenerateConfig();
        foreach (var key in Keys)
        {
            if (Validate(key, Get(config, key)) is { } error)
                throw new ChetahException($"Invalid {path}: {key}: {error}");
        }

        return new ChetahProject(path, config, exists: true);
    }

    /// <summary>Writes a new <c>chetah.json</c> and, when the schema file it names does not exist, a
    /// starter schema with no tables. Returns the files created.</summary>
    /// <exception cref="ChetahException">The config exists and <paramref name="force"/> is false, or a
    /// value is invalid.</exception>
    public static IReadOnlyList<string> Init(string directory, ChetahConfig config, bool force)
    {
        var project = new ChetahProject(Path.Combine(Path.GetFullPath(directory), FileName), config, exists: false);
        if (File.Exists(project.ConfigPath) && !force)
            throw new ChetahException($"{project.ConfigPath} already exists. Pass --force to overwrite it.");

        foreach (var key in Keys)
        {
            if (Validate(key, Get(config, key)) is { } error)
                throw new ChetahException($"{key}: {error}");
        }

        System.IO.Directory.CreateDirectory(project.Directory);
        project.Save();
        var created = new List<string> { project.ConfigPath };

        var schemaPath = project.SchemaPath();
        if (!File.Exists(schemaPath))
        {
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(schemaPath)!);
            File.WriteAllText(schemaPath, StarterSchema);
            created.Add(schemaPath);
        }

        return created;
    }

    /// <summary>A valid one-table schema to edit. A schema must declare at least one object, so the
    /// starter cannot be empty; the migration tool assigns the <c>"$id"</c> members.</summary>
    public const string StarterSchema = """
        {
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
            return "a value is required.";

        return key switch
        {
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
    /// <c>migrations</c> beside the schema file, as <c>chetah-db</c> does.</summary>
    public string MigrationsDirectory(string schemaPath, string? @override = null)
    {
        if (@override is not null)
            return Path.GetFullPath(@override);

        return Exists
            ? Resolve(Config.Migrations)
            : Path.Combine(Path.GetDirectoryName(schemaPath)!, "migrations");
    }

    /// <summary>The connection string: <paramref name="override"/>, else the configured environment
    /// variable.</summary>
    /// <exception cref="ChetahException">Neither is set.</exception>
    public string ConnectionString(string? @override = null)
    {
        if (!string.IsNullOrEmpty(@override))
            return @override;

        var value = Environment.GetEnvironmentVariable(Config.ConnectionEnv);
        if (string.IsNullOrEmpty(value))
            throw new ChetahException(
                $"No connection string: pass --connection or set the {Config.ConnectionEnv} environment variable.");
        return value;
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

    private string Resolve(string path) => Path.GetFullPath(Path.Combine(Directory, path));
}
