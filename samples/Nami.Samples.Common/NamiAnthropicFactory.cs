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
                    MaxContentBytes = NamiSampleOptions.DefaultMaxAttributeBytes
                }
            }
        };

    public static IChatClient CreateChatClient(
        AnthropicClient rootClient,
        string model,
        string conversationId)
    {
        var scopedClient = rootClient.WithOptions(options => options with
        {
            OpenTelemetryRequest = new OpenTelemetryRequestOptions { ConversationId = conversationId }
        });

        return scopedClient
            .AsIChatClient(model, thinkingMode: AnthropicThinkingMode.Adaptive)
            .AsBuilder()
            .ConfigureOptions(options => options.Reasoning = new ReasoningOptions { Effort = ReasoningEffort.Medium })
            .Build();
    }
}
