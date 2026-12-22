using Hartsy.Extensions.LLMAssistant.LLMs;
using Hartsy.Extensions.LLMAssistant.Services.Usage;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;

namespace Hartsy.Extensions.LLMAssistant.Services.Schedules;

/// <summary>Per-invocation output limit and daily model cost limit. Persist a reservation before sending a request.
/// A backend without usage reports (or a crash) leaves the reservation in place, independent of chat retention.</summary>
internal sealed class TaskBudget(User user, string id, JObject policy)
{
    /// <summary>These tools can dispatch additional model requests outside the turn runner's accounting.</summary>
    internal static bool NestedModel(string handler) => handler is ToolConstants.CaptionImage or ToolConstants.BatchCaptionFolder or ToolConstants.FuseImageDescriptions;

    private long _remaining = policy.Value<long?>("maxTokens") ?? long.MaxValue;
    private decimal _reserved;
    private int _requested;
    private ModelPrice _price;
    private string _day;

    /// <summary>Allow for UTF-8 tokenization and chat framing when exact token counts are unavailable.</summary>
    internal static int OutputAllowance(long remaining, int requested, long inputChars, ModelPrice price, decimal available)
    {
        long result = Math.Min(remaining, requested);
        if (price is not null)
        {
            decimal left = available - price.Cost(inputChars * 4 + 256, 0);
            if (left < 0)
            {
                return 0;
            }
            if (price.Output > 0)
            {
                result = (long)Math.Min(result, decimal.Floor(left * 1_000_000m / price.Output));
            }
        }
        return (int)Math.Max(0, result);
    }

    public void Reserve(ExtendedLLMInput input)
    {
        if (policy["maxTokens"] is null && policy["maxCostPerDay"] is null)
        {
            return;
        }
        _day = DateTime.UtcNow.ToString("yyyy-MM-dd");
        long chars = input.SentChars();
        decimal available = 0;
        if (policy["maxCostPerDay"] is not null)
        {
            _price = UsageService.SettingsFor(user).PriceFor(input.Model) ?? throw new InvalidOperationException("Set the model price before using a daily cost limit.");
            JObject schedule = ScheduleStore.Get(user, id) ?? throw new OperationCanceledException();
            available = policy.Value<decimal>("maxCostPerDay") - (schedule.Value<string>("costDay") == _day ? schedule.Value<decimal>("dailyCost") : 0);
        }
        _requested = OutputAllowance(_remaining, input.MaxTokens, chars, _price, available);
        if (_requested < 1)
        {
            throw new InvalidOperationException("The task's token or daily model cost limit would be exceeded.");
        }
        input.MaxTokens = _requested;
        _remaining -= _requested;
        if (_price is not null)
        {
            _reserved = _price.Cost(chars * 4 + 256, _requested);
            ScheduleStore.Mutate(user, id, s =>
            {
                s["dailyCost"] = (s.Value<string>("costDay") == _day ? s.Value<decimal>("dailyCost") : 0) + _reserved;
                s["costDay"] = _day;
                return true;
            });
        }
    }

    public void Settle(long prompt, long completion)
    {
        if (_requested == 0 || prompt <= 0 || completion < 0)
        {
            return;
        }
        _remaining += _requested - completion;
        _requested = 0;
        if (_price is not null)
        {
            ScheduleStore.Mutate(user, id, s =>
            {
                if (s.Value<string>("costDay") != _day)
                {
                    return false;
                }
                s["dailyCost"] = Math.Max(0, s.Value<decimal>("dailyCost") - _reserved + _price.Cost(prompt, completion));
                return true;
            });
        }
    }
}
