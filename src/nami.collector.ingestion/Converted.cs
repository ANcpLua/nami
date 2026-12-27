namespace Nami.Collector.Ingestion;

/// <summary>Why nami does not keep a part of an export. The sender reads the reason in the partial success.</summary>
internal sealed record Rejection(string Reason);

/// <summary>What converting a part of an export comes to: the part as nami keeps it, or why nami does not.</summary>
internal readonly union Converted<T>(T, Rejection) where T : class
{
    internal bool IsKept([NotNullWhen(true)] out T? kept, [NotNullWhen(false)] out Rejection? rejection)
    {
        kept = this switch { T value => value, Rejection or null => null };
        rejection = this switch { Rejection why => why, T or null => null };
        return kept is not null;
    }
}
