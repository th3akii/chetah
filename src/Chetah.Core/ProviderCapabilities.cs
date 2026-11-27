namespace Chetah;

/// <summary>What a provider's SQL dialect can express, so callers can tell an unsupported feature
/// apart from a query they wrote wrong.</summary>
public sealed record ProviderCapabilities
{
    /// <summary>INSERT/UPDATE/DELETE … RETURNING.</summary>
    public bool SupportsReturning { get; init; }

    /// <summary>UPDATE … FROM additional sources.</summary>
    public bool SupportsUpdateFrom { get; init; }

    /// <summary>DELETE … USING additional sources.</summary>
    public bool SupportsDeleteUsing { get; init; }
}
