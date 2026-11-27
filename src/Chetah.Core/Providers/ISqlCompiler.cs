namespace Chetah;

/// <summary>Turns a provider-neutral query description into this provider's statement text.</summary>
public interface ISqlCompiler
{
    CompiledQuery Compile(SelectQuery query);

    CompiledQuery Compile(InsertQuery query);

    CompiledQuery Compile(UpdateQuery query);

    CompiledQuery Compile(DeleteQuery query);

    /// <summary>The COUNT statement answering how many rows <paramref name="query"/> returns.</summary>
    CompiledQuery CompileCount(SelectQuery query);
}
