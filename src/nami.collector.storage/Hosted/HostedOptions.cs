namespace Nami.Collector.Storage;

internal sealed partial class HostedOptions
{
    internal const string On = "on";

    /// <summary>Whether this copy lets strangers create projects of their own.</summary>
    internal bool IsOn => string.Equals(Mode.Trim(), On, StringComparison.OrdinalIgnoreCase);
}
