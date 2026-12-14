using Anthropic;
using Anthropic.Core;
using Microsoft.Extensions.AI;

namespace Nami.Samples.Common;

internal static class NamiAnthropicFactory
{
    public static AnthropicClient CreateClient() =>
        new()
        {
            OpenTelemetry = new OpenTelemetryOptions
            {
                Traces = new OpenTelemetryTraces
                {
                    ContentMode = OpenTelemetryContentMode.Content,
                    MaxContentBytes = NamiSampleOptions.DefaultMaxSpanContentBytes
                }
            }
        };

    public static IChatClient CreateChatClient(
        AnthropicClient rootClient,
        NamiSampleOptions options,
        string conversationId)
    {
        var scopedClient = rootClient.WithOptions(clientOptions => clientOptions with
        {
            OpenTelemetryRequest = new OpenTelemetryRequestOptions { ConversationId = conversationId }
        });

        return scopedClient
            .AsIChatClient(options.Model)
            .AsBuilder()
            .ConfigureOptions(chatOptions =>
                chatOptions.Reasoning ??= new ReasoningOptions { Effort = ReasoningEffort.Medium })
            .Build();
    }
}
