using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Core;
using SwarmUI.Utils;

namespace Hartsy.Extensions.LLMAssistant.Services.Context;

/// <summary>Learns how many tokens a character of a model's text takes, per user and model, from what the model reported. The estimate of a
/// conversation's size is a count of characters times this ratio, so a model whose tokenizer packs code or non-English text more densely than the
/// usual four characters a token is compacted at the right point rather than too late. Each reply that reports its prompt size and the size of what
/// it sent moves the ratio toward that observation (an exponential moving average), within a range no real tokenizer leaves.
/// <para>The ratio never goes below the usual quarter of a token per character. A low estimate is the dangerous error: it lets a request that does not
/// fit be sent, and the model's endpoint then refuses it. Learning can only raise the estimate, so an estimate that is too high trims a little
/// early and never overflows.</para></summary>
public static class TokenCalibrationService
{
    /// <summary>The ratio with no observation: four characters a token.</summary>
    public const double DefaultTokensPerChar = 0.25;

    /// <summary>The least the ratio is taken to be: the usual quarter of a token per character (see the type's note on why learning cannot go below it).</summary>
    public const double MinTokensPerChar = DefaultTokensPerChar;

    /// <summary>The most a token can be per character (a text of rare symbols can take one token each).</summary>
    public const double MaxTokensPerChar = 1.0;

    /// <summary>The share of each new observation that moves the ratio.</summary>
    public const double Weight = 0.3;

    /// <summary>The file a user's ratios are kept in (null when the user has no name to keep one under). Replaceable for tests.</summary>
    public static Func<User, string> FileFor = user =>
    {
        string key = Utilities.StrictFilenameClean(user?.UserID ?? "").Trim('.', ' ');
        return key.Length == 0 ? null : Path.Combine(Program.DataDir, "LLMAssistant", "calibration", "users", key, "tokens.json");
    };

    private static readonly object Gate = new();

    /// <summary>The tokens per character this user's model has been measured at, or <see cref="DefaultTokensPerChar"/> when none has.</summary>
    public static double RatioFor(User user, string model)
    {
        if (string.IsNullOrEmpty(model) || FileFor(user) is not { } file)
        {
            return DefaultTokensPerChar;
        }
        lock (Gate)
        {
            return Read(file).Value<double?>(model) is { } ratio ? Clamp(ratio) : DefaultTokensPerChar;
        }
    }

    /// <summary>Records one reply's measurement: <paramref name="promptTokens"/> reported for a request of <paramref name="sentChars"/> characters.
    /// Nothing is recorded when either is unknown (zero), so an estimate is never learned from a guess.</summary>
    public static void Observe(User user, string model, long promptTokens, long sentChars)
    {
        if (string.IsNullOrEmpty(model) || promptTokens <= 0 || sentChars <= 0 || FileFor(user) is not { } file)
        {
            return;
        }
        double observed = Clamp((double)promptTokens / sentChars);
        lock (Gate)
        {
            JObject ratios = Read(file);
            double previous = ratios.Value<double?>(model) is { } old ? Clamp(old) : observed;
            ratios[model] = Math.Round(Blend(previous, observed), 4);
            Write(file, ratios);
        }
    }

    /// <summary>The ratio after one more observation: the old ratio moved <see cref="Weight"/> of the way toward the observed one.</summary>
    internal static double Blend(double previous, double observed) => previous + Weight * (Clamp(observed) - previous);

    /// <summary>The ratio kept within <see cref="MinTokensPerChar"/> and <see cref="MaxTokensPerChar"/>.</summary>
    internal static double Clamp(double ratio) => double.IsNaN(ratio) ? DefaultTokensPerChar : Math.Clamp(ratio, MinTokensPerChar, MaxTokensPerChar);

    private static JObject Read(string file)
    {
        try
        {
            return File.Exists(file) && JObject.Parse(File.ReadAllText(file)) is JObject json ? json : [];
        }
        catch (Exception)
        {
            // A damaged file is not worth failing a reply over: the ratios are learned again from the next replies.
            return [];
        }
    }

    private static void Write(string file, JObject ratios)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file));
        string temp = file + ".tmp";
        File.WriteAllText(temp, JsonConvert.SerializeObject(ratios), new UTF8Encoding(false));
        File.Move(temp, file, true);
    }
}
