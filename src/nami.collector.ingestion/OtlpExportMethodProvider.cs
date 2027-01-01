using Google.Protobuf;
using Google.Protobuf.Reflection;
using Grpc.AspNetCore.Server.Model;

namespace Nami.Collector.Ingestion;

/// <summary>
///     Binds an OTLP export service's unary <c>Export</c> method from the generated service
///     descriptor, decoding the request the way <see cref="OtlpPayloadParser" /> decodes OTLP/HTTP
///     protobuf: within the value bounds of <see cref="IngestLimits" />, strictly, and with U+FFFD for an
///     invalid UTF-8 sequence (OTLP 1.11.1). The
///     Grpc.Tools service base binds the generated marshallers instead, and those reject such a
///     request before the service runs.
/// </summary>
internal sealed class OtlpExportMethodProvider<
    [DynamicallyAccessedMembers(
        DynamicallyAccessedMemberTypes.PublicConstructors |
        DynamicallyAccessedMemberTypes.PublicMethods |
        DynamicallyAccessedMemberTypes.NonPublicMethods)]
    TService,
    TRequest,
    TResponse>(
    ServiceDescriptor service,
    MessageParser<TRequest> parser,
    UnaryServerMethod<TService, TRequest, TResponse> export,
    IngestLimits limits)
    : IServiceMethodProvider<TService>
    where TService : class
    where TRequest : class, IMessage<TRequest>
    where TResponse : class, IMessage<TResponse>, new()
{
    private const string ExportMethodName = "Export";

    public void OnServiceMethodDiscovery(ServiceMethodProviderContext<TService> context)
    {
        var method = service.FindMethodByName(ExportMethodName)
                     ?? throw new InvalidOperationException(
                         $"{service.FullName} declares no {ExportMethodName} method.");
        if (method.IsClientStreaming || method.IsServerStreaming)
            throw new InvalidOperationException($"{service.FullName}/{method.Name} is not unary.");

        var descriptor = method.InputType;
        context.AddUnaryMethod(
            new Method<TRequest, TResponse>(
                MethodType.Unary,
                service.FullName,
                method.Name,
                Marshallers.Create<TRequest>(
                    static (message, serialization) => Serialize(message, serialization),
                    deserialization => OtlpExportMethodProvider.Decode(
                        parser, descriptor, deserialization.PayloadAsReadOnlySequence(), limits)),
                Marshallers.Create<TResponse>(
                    static (message, serialization) => Serialize(message, serialization),
                    static deserialization =>
                    {
                        var message = new TResponse();
                        message.MergeFrom(deserialization.PayloadAsReadOnlySequence());
                        return message;
                    })),
            [],
            export);
    }

    private static void Serialize(IMessage message, SerializationContext context)
    {
        context.SetPayloadLength(message.CalculateSize());
        message.WriteTo(context.GetBufferWriter());
        context.Complete();
    }
}

internal static class OtlpExportMethodProvider
{
    internal static TRequest Decode<TRequest>(
        MessageParser<TRequest> parser,
        MessageDescriptor descriptor,
        in ReadOnlySequence<byte> payload,
        IngestLimits limits)
        where TRequest : class, IMessage<TRequest>
    {
        OtlpPayloadParser.RecordGrpcReceivedBytes(payload.Length);
        try
        {
            return OtlpPayloadParser.ParseProtobuf(parser, descriptor, payload, limits);
        }
        catch (Exception refused) when (refused is InvalidProtocolBufferException or OtlpMalformedPayloadException)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument,
                "The OTLP request contains invalid protobuf."));
        }
        catch (OtlpPayloadTooLargeException refused)
        {
            // More messages or records than a request may hold: the answer of a message over the size bound,
            // and without RetryInfo, so an exporter does not send the same request again.
            throw new RpcException(new Status(StatusCode.ResourceExhausted, refused.Message));
        }
        catch (OutOfMemoryException)
        {
            throw new RpcException(new Status(StatusCode.Unavailable,
                "The collector has no memory for this OTLP request now."));
        }
    }
}
