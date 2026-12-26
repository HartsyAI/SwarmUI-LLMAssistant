using Hartsy.Extensions.LLMAssistant.Backends;
using Hartsy.Extensions.LLMAssistant.LLMs;
using HartsyInference.Engine.Requests;
using HartsyInference.LLM.ChatTemplates;
using Xunit;
using LocalSettings = Hartsy.Extensions.LLMAssistant.Backends.HartsyLocalLLMProvider.HartsyLocalLLMProviderSettings;

namespace Hartsy.Extensions.LLMAssistant.Tests;

/// <summary>What the local backend sends the engine for Qwen4-35B-A3B (<c>qwen4exp</c>): the model's own chat template read from its GGUF, the
/// sampling source and reasoning effort settings, and the image turn that the engine takes without tools.</summary>
public class Qwen4RequestTests
{
    private static string Qwen4Template() => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "chat_templates", "qwen4-35b-a3b.jinja"));

    private static TextRequest Build(LocalSettings settings, double temperature = 1.0, double topP = 0.9, bool? thinking = null, string effort = null)
        => HartsyLocalLLMProvider.BuildRequestCore(new ExtendedLLMInput { Model = "Qwen4-35B-A3B-Uncensored-AD-Q4_K_M.gguf", Temperature = temperature, TopP = topP, EnableThinking = thinking, ThinkingEffort = effort },
            messages: [], tools: null, deviceKey: "cuda:0", settings: settings);

    [Fact]
    public void Template_TakesReasoningAsTheField_SoStoredThinkBlocksAreSplitOut()
    {
        // It writes </think> itself, but never splits a reply's content on it: a stored <think> block would reach the model as answer text.
        Assert.True(HartsyLocalLLMProvider.TakesReasoningContent(Qwen4Template()));
    }

    [Fact]
    public void Template_OffersTools_SoTheChatShowsNoToolNotice()
    {
        Assert.True(HermesToolPrompt.TemplateOffersTools(Qwen4Template()));
    }

    [Fact]
    public void BackendSampling_IsUnchanged()
    {
        TextRequest request = Build(new LocalSettings());

        Assert.Equal(1.0, request.Temperature);
        Assert.Equal(0.9, request.TopP);
        Assert.Equal(40, request.TopK);
        Assert.Null(request.MinP);
        Assert.Equal(1.1, request.RepetitionPenalty);
        Assert.False(request.Greedy);
    }

    [Theory]
    [InlineData("model")]
    [InlineData(" Model ")]
    public void ModelSampling_LeavesEveryKnobToTheEngine(string source)
    {
        TextRequest request = Build(new LocalSettings { SamplingSource = source, TopK = 40, MinP = 0.05, RepetitionPenalty = 1.1 }, temperature: 0.6, topP: 0.5);

        Assert.Null(request.Temperature);
        Assert.Null(request.TopP);
        Assert.Null(request.TopK);
        Assert.Null(request.MinP);
        Assert.Null(request.RepetitionPenalty);
        Assert.False(request.Greedy);
    }

    [Fact]
    public void ModelSampling_KeepsTemperatureZeroGreedy()
    {
        TextRequest request = Build(new LocalSettings { SamplingSource = "model" }, temperature: 0);

        Assert.Equal(0, request.Temperature);
        Assert.True(request.Greedy);
    }

    [Theory]
    [InlineData("backend")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("modle")]
    public void AnythingButModel_KeepsTheBackendSettings(string source)
    {
        Assert.False(HartsyLocalLLMProvider.UsesModelSampling(source));
    }

    [Fact]
    public void DefaultEffort_SendsNoneAndLeavesThinkingAsTheChatSetIt()
    {
        foreach (bool? thinking in new bool?[] { null, true, false })
        {
            TextRequest request = Build(new LocalSettings(), thinking: thinking);

            Assert.Null(request.ReasoningEffort);
            Assert.Equal(thinking, request.EnableThinking);
        }
    }

    [Theory]
    [InlineData("low", EncodeOptions.LowReasoningEffort)]
    [InlineData("high", EncodeOptions.HighReasoningEffort)]
    [InlineData("MAX", EncodeOptions.MaxReasoningEffort)]
    public void AnEffort_AsksForThinkingWhenTheChatLeftItUnset(string effort, int expected)
    {
        TextRequest auto = Build(new LocalSettings { ReasoningEffort = effort });
        Assert.Equal(expected, auto.ReasoningEffort);
        Assert.True(auto.EnableThinking);

        TextRequest on = Build(new LocalSettings { ReasoningEffort = effort }, thinking: true);
        Assert.Equal(expected, on.ReasoningEffort);
        Assert.True(on.EnableThinking);
    }

    [Fact]
    public void ChatEffortOverridesBackendOnlyForItsOwnRequest()
    {
        LocalSettings settings = new() { ReasoningEffort = "low" };
        Assert.Equal(EncodeOptions.HighReasoningEffort, Build(settings, thinking: true, effort: "high").ReasoningEffort);
        Assert.Null(Build(settings, thinking: false, effort: "high").ReasoningEffort);
        Assert.Equal(EncodeOptions.LowReasoningEffort, Build(settings).ReasoningEffort);
    }

    [Fact]
    public void ThinkingOff_DropsTheEffort()
    {
        TextRequest request = Build(new LocalSettings { ReasoningEffort = "high" }, thinking: false);

        Assert.Null(request.ReasoningEffort);
        Assert.False(request.EnableThinking);
    }

    [Theory]
    [InlineData("default")]
    [InlineData("medium")]
    [InlineData("")]
    [InlineData(null)]
    public void AnUnknownEffort_IsTheModelsDefault(string effort)
    {
        Assert.Null(HartsyLocalLLMProvider.ReasoningEffortFor(effort));
    }

    [Theory]
    [InlineData("qwen4exp", 1, true)]
    [InlineData("qwen4exp", 0, false)]
    [InlineData("qwen35", 1, false)]
    [InlineData(null, 1, false)]
    public void Qwen4ImageTurns_GoWithoutTools(string family, int images, bool dropped)
    {
        Assert.Equal(dropped, HartsyLocalLLMProvider.DropsToolsForImages(family, images));
    }
}
