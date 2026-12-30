using Nami.SemanticConventions;

namespace Nami.Collector.Storage;

/// <summary>
///     By what the interfaces of a program are told apart: who is at the other end, and which of its doors is used. The
///     OpenTelemetry conventions say it. A span of a protocol has the attribute they require of it, and an interface is named by
///     attributes they put on the duration metric of the same operation, which have few values by design, where a span also carries
///     a URL or the text of a statement. InterfacesStatusTests holds every key of <see cref="Protocols" /> against the registry.
///     <para>
///         The name of a span is no part of it where a protocol is known: a new version of an instrumentation may name its spans
///         otherwise, and the interface is still the same.
///     </para>
/// </summary>
internal static class InterfaceNames
{
    // The span kinds that stand at an interface; a span of kind INTERNAL (1), or of none (0), is work a program does by itself.
    internal const byte Server = 2;
    internal const byte Client = 3;
    internal const byte Producer = 4;
    internal const byte Consumer = 5;

    /// <summary>
    ///     The first that fits is the protocol of a span. HTTP comes last because it carries the others: the client of a search
    ///     engine sends the attributes of a database and of HTTP. A database is one interface, whatever is asked of it; a statement
    ///     that fails makes the request or the job fail that sent it, and those are interfaces of their own.
    /// </summary>
    internal static readonly Protocol[] Protocols =
    [
        new(Metrics.DbClientOperationDuration.Name, DbAttributes.SystemName, [Client],
            [DbAttributes.SystemName, DbAttributes.Namespace, ServerAttributes.Address, ServerAttributes.Port]),
        new(Metrics.MessagingClientOperationDuration.Name, MessagingAttributes.SystemName, [Client, Producer], Queue()),
        new(Metrics.MessagingProcessDuration.Name, MessagingAttributes.SystemName, [Consumer], Queue()),
        new(Metrics.RpcClientCallDuration.Name, RpcAttributes.SystemName, [Client],
            [RpcAttributes.SystemName, RpcAttributes.Method, ServerAttributes.Address, ServerAttributes.Port]),
        new(Metrics.RpcServerCallDuration.Name, RpcAttributes.SystemName, [Server],
            [RpcAttributes.SystemName, RpcAttributes.Method]),
        new(Metrics.HttpClientRequestDuration.Name, HttpAttributes.RequestMethod, [Client],
            [HttpAttributes.RequestMethod, UrlAttributes.Template, ServerAttributes.Address, ServerAttributes.Port]),
        new(Metrics.HttpServerRequestDuration.Name, HttpAttributes.RequestMethod, [Server],
            [HttpAttributes.RequestMethod, HttpAttributes.Route])
    ];

    /// <summary>
    ///     What names the other end of a call whose protocol nami does not know, beside the name of its span: a client written by
    ///     hand for an ERP, say. The conventions define them for every connection, whatever it speaks.
    /// </summary>
    internal static readonly string[] OtherEnd = [ServerAttributes.ServiceName, ServerAttributes.Address, ServerAttributes.Port];

    /// <summary>The attributes that tell how an operation ended on the other side, by the status code of its protocol.</summary>
    internal static readonly string[] StatusCodes =
        [HttpAttributes.ResponseStatusCode, RpcAttributes.StatusCode, DbAttributes.ResponseStatusCode];

    /// <param name="Duration">The metric of the conventions for how long an operation of the protocol takes.</param>
    /// <param name="ToldBy">The attribute the conventions require of every operation of it.</param>
    /// <param name="Kinds">The span kinds it applies to.</param>
    /// <param name="NamedBy">The attributes that name one of its interfaces.</param>
    internal sealed record Protocol(string Duration, string ToldBy, byte[] Kinds, string[] NamedBy);

    /// <summary>
    ///     The keys a span may carry a name under, today's first. The registry declares the successor of most older keys. Of some it
    ///     says in words what replaced them, because that depends on the side; the names of the other end are read from a caller, so
    ///     they are the ones for a caller (<c>net.host.name</c>, which the registry gives to <c>server.address</c>, is the caller itself).
    /// </summary>
    internal static IReadOnlyList<string> KeysOf(string key) => key switch
    {
#pragma warning disable CS0618 // Older keys, read on purpose: programs still send them.
        ServerAttributes.Address => [key, NetAttributes.PeerName],
        ServerAttributes.Port => [key, NetAttributes.PeerPort],
        ServerAttributes.ServiceName => [key, ServiceAttributes.PeerName, PeerAttributes.Service],
        RpcAttributes.StatusCode => [key, .. Conventions.OlderKeysOf(key), RpcAttributes.GrpcStatusCode],
#pragma warning restore CS0618
        _ => [key, .. Conventions.OlderKeysOf(key)]
    };

    /// <summary>
    ///     The name that speaks for this one where a span has both: the template of a destination stands for many whose names are
    ///     made at run time.
    /// </summary>
    internal static string? SpokenForBy(string key) =>
        key == MessagingAttributes.DestinationName ? MessagingAttributes.DestinationTemplate : null;

    private static string[] Queue() =>
    [
        MessagingAttributes.SystemName, MessagingAttributes.OperationName, MessagingAttributes.DestinationTemplate,
        MessagingAttributes.DestinationName, MessagingAttributes.ConsumerGroupName, MessagingAttributes.DestinationSubscriptionName
    ];
}
