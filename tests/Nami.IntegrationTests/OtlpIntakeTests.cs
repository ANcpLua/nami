using System.Text;
using Grpc.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Nami.Collector.Ingestion;
using Nami.Grpc;
using Nami.Hosting;
using Nami.Tests.Infrastructure;
using OpenTelemetry.Proto.Collector.Logs.V1;

namespace Nami.IntegrationTests;

/// <summary>What one export costs its sender when something in it is not as nami expects.</summary>
[TestClass]
[TestCategory("Integration")]
public sealed class OtlpIntakeTests(TestContext context)
{
    private static readonly ulong s_sent = TestData.Nanos(TestData.s_now.AddSeconds(-1));

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    [DataRow(CollectorHost.JsonTransport)]
    [DataRow(CollectorHost.ProtobufTransport)]
    [DataRow(CollectorHost.GrpcTransport)]
    public async Task Export_WithAProjectIdThatHasNoValue_IsStored(string transport)
    {
        var directory = context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory");
        await using var host = await CollectorHost.StartAsync(Path.Combine(directory, transport + ".duckdb"),
            context.CancellationToken, clock: new FakeTimeProvider(TestData.s_now));

        await SendAsync(Signals.Traces, OtlpData.Traces(s_sent));
        await SendAsync(Signals.Logs, OtlpData.Logs(s_sent));
        await SendAsync(Signals.Metrics, OtlpData.Metrics(s_sent));

        var stored = await host.Store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        Assert.AreEqual((1, 1, 1), (stored.Spans.Count, stored.Logs.Count, stored.Metrics.Count));

        Task SendAsync(string signal, string export)
        {
            const string sent = """{"key":"nami.project.id","value":{"stringValue":"default"}}""";
            Assert.Contains(sent, export);
            return host.SendAsync(transport, signal, export.Replace(sent, """{"key":"nami.project.id"}""", StringComparison.Ordinal),
                context.CancellationToken);
        }
    }

    /// <summary>A negative bound, which no configuration allows, stands for a defect of the converter that nobody knows yet.</summary>
    [TestMethod]
    public async Task Export_ThatConvertingDiesOf_IsRefusedForGood_ByHttpAndGrpc()
    {
        var intake = new OtlpIntake(store: null!, new FakeTimeProvider(TestData.s_now),
            Options.Create(new IngestLimits { MaxAttributesPerRecord = -1 }));
        var export = OtlpData.Logs(s_sent);
        await using var services = new ServiceCollection().AddLogging().AddSingleton(Options.Create(new IngestLimits())).BuildServiceProvider();
        using var body = new MemoryStream(Encoding.UTF8.GetBytes(export), false);
        var http = new DefaultHttpContext { RequestServices = services };
        http.Request.ContentType = OtlpPayloadParser.JsonContentType;
        http.Request.Body = body;

        var answer = await CollectorEndpointExtensions.IngestOtlpLogsAsync(http, intake, context.CancellationToken);
        await answer.ExecuteAsync(http);
        var refused = await Assert.ThrowsExactlyAsync<RpcException>(() => GrpcExport.ExecuteAsync(
            () => intake.AcceptAsync(ExportLogsServiceRequest.Parser.ParseJson(TestData.ProtobufJson(export)), null, context.CancellationToken),
            "logs", context.CancellationToken));

        Assert.AreEqual(StatusCodes.Status400BadRequest, http.Response.StatusCode);
        Assert.AreEqual(StatusCode.InvalidArgument, refused.StatusCode);
    }
}
