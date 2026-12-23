using Hartsy.Extensions.LLMAssistant.Backends;
using Hartsy.Extensions.LLMAssistant.LLMs;
using Hartsy.Extensions.LLMAssistant.WebAPI;
using HartsyInference.Engine.Requests;
using Newtonsoft.Json.Linq;
using Xunit;
using LocalSettings = Hartsy.Extensions.LLMAssistant.Backends.HartsyLocalLLMProvider.HartsyLocalLLMProviderSettings;

namespace Hartsy.Extensions.LLMAssistant.Tests;

/// <summary>Pins that the request's sampling defaults have one source, <see cref="ExtendedLLMInput"/>'s <c>Default*</c> constants: the
/// field initializers, the chat endpoints' parameter resolution and the local engine's fallbacks must all agree with them.</summary>
public class SamplingDefaultsTests
{
    [Fact]
    public void ExtendedLLMInputFieldsStartAtTheSharedDefaults()
    {
        ExtendedLLMInput input = new();

        Assert.Equal(ExtendedLLMInput.DefaultTemperature, input.Temperature);
        Assert.Equal(ExtendedLLMInput.DefaultMaxTokens, input.MaxTokens);
        Assert.Equal(ExtendedLLMInput.DefaultTopP, input.TopP);
    }

    [Fact]
    public void ChatEndpointsResolvesMissingParametersToTheSharedDefaults()
    {
        ExtendedLLMInput input = new();

        ChatEndpoints.ApplyParameters(input, null, -1, -1);

        Assert.Equal(ExtendedLLMInput.DefaultTemperature, input.Temperature);
        Assert.Equal(ExtendedLLMInput.DefaultMaxTokens, input.MaxTokens);
        Assert.Equal(ExtendedLLMInput.DefaultTopP, input.TopP);
    }

    [Fact]
    public void LocalEngineFallsBackToTheSharedDefaultsForUnsetSampling()
    {
        // Zero means "not set" for both: the engine must not run with no nucleus cutoff or a zero-token budget.
        ExtendedLLMInput input = new() { MaxTokens = 0, TopP = 0 };

        TextRequest request = HartsyLocalLLMProvider.BuildRequestCore(input, [], null, "cpu", new LocalSettings());

        Assert.Equal(ExtendedLLMInput.DefaultMaxTokens, request.MaxTokens);
        Assert.Equal(ExtendedLLMInput.DefaultTopP, request.TopP);
    }

    [Fact]
    public void LocalEnginePassesAnExplicitTopPThrough()
    {
        ExtendedLLMInput input = new() { TopP = 0.5 };

        TextRequest request = HartsyLocalLLMProvider.BuildRequestCore(input, [], null, "cpu", new LocalSettings());

        Assert.Equal(0.5, request.TopP);
    }

    [Fact]
    public void RequestTopPIsValidatedAndOverridesTheConfiguredValue()
    {
        JObject settings = new() { ["topP"] = 0.9 };
        foreach (JToken invalid in new JToken[] { new JValue(-0.1), new JValue(0.0), new JValue(1.1), new JValue("0.5"), JValue.CreateNull() })
        {
            double? topP = ChatEndpoints.ReadTopP(new JObject { ["topP"] = invalid });
            Assert.Null(topP);
            ExtendedLLMInput fallback = new();
            ChatEndpoints.ApplyParameters(fallback, settings, -1, -1, topP: topP);
            Assert.Equal(0.9, fallback.TopP);
        }
        foreach (double value in new[] { 0.05, 0.4, 1.0 })
        {
            double? topP = ChatEndpoints.ReadTopP(new JObject { ["topP"] = value });
            ExtendedLLMInput input = new();
            ChatEndpoints.ApplyParameters(input, settings, -1, -1, topP: topP);
            Assert.Equal(value, input.TopP);
        }
        Assert.Null(ChatEndpoints.ReadTopP(new JObject()));
    }
}
