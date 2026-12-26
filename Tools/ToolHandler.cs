using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;

namespace Hartsy.Extensions.LLMAssistant.Tools;

/// <summary>Per-call context passed to a <see cref="ToolHandler"/>. A struct-shaped context lets
/// us add new fields (eg <c>ThreadId</c>, <c>ModelId</c>, future audit fields) without churning
/// every tool's signature each time.</summary>
public class ToolExecutionContext
{
    /// <summary>Arguments the LLM emitted in the tool call.</summary>
    public JObject Args = [];

    /// <summary>Calling user session. Always set by the executor; tools should not assume it's null-safe.</summary>
    public Session Session;

    /// <summary>The assistant that invoked this tool. Tools that read per-assistant config
    /// (eg <c>generate_image</c>'s default preset) should use this to resolve config.</summary>
    public string AssistantId;

    /// <summary>The chat thread id, if the call originated from a chat WS request. Lets tools
    /// attach side-effects to a thread (eg orphan-file GC keys off thread membership).</summary>
    public string ThreadId;

    /// <summary>The id of the tool being called (what the model named, which for a tool from a source is not the handler's id).</summary>
    public string ToolId;

    /// <summary>The model's id for this call (the tool call's id), when a model made it; null for a call the user ran themselves.</summary>
    public string CallId;

    /// <summary>The tool's definition as the user sees it, so a handler that serves many tools can tell which one this is.</summary>
    public JObject ToolDef;

    /// <summary>The model id this LLM call is using. Lets tools tune their output for the model
    /// (eg shorter completions for context-limited models).</summary>
    public string ModelId;

    /// <summary>The effective approval mode of the model turn. Null for a manual call.</summary>
    public string ApprovalMode;

    /// <summary>The workspace scope confirmed for this tool call, when applicable.</summary>
    public string ExpectedScope;

    /// <summary>Cancellation token. Linked to the WebSocket lifecycle by the chat endpoint —
    /// honoring it is required for cancellation to actually work end-to-end.</summary>
    public System.Threading.CancellationToken Ct;

    /// <summary>Where a tool that runs for a while can send what it prints as it goes (the stream name, <c>stdout</c> or <c>stderr</c>, and a line of text), for a live view.
    /// Null when nothing is watching; the final result carries the output either way.</summary>
    public Action<string, string> Output;
}

/// <summary>What a tool call can do, which approval modes use to decide whether to ask first.</summary>
public enum ToolRisk
{
    /// <summary>Only reads or looks things up; changes nothing the user would want to review.</summary>
    Read,
    /// <summary>Changes something: writes a file, saves settings or memory, spends resources, drives a device.</summary>
    Write,
    /// <summary>Runs a command on the host.</summary>
    Exec,
    /// <summary>Sends an arbitrary request to another server.</summary>
    Network,
}

/// <summary>Abstract base class for tool handlers. Each concrete handler implements a single tool's execution logic.</summary>
public abstract class ToolHandler
{
    /// <summary>Unique identifier used to look up this handler via ToolRegistryService.</summary>
    public abstract string HandlerId { get; }

    /// <summary>What a call to this handler can do. Approval modes ask before anything but <see cref="ToolRisk.Read"/>, and plan mode
    /// allows only that, so a handler that does not say is treated as a change.</summary>
    public virtual ToolRisk Risk => ToolRisk.Write;

    /// <summary>What a call to the tool described by <paramref name="toolDef"/> can do. Defaults to <see cref="Risk"/>; a handler that serves many tools
    /// with different effects (an MCP server's) overrides it.</summary>
    public virtual ToolRisk RiskFor(JObject toolDef) => Risk;

    /// <summary>What this particular call can do, from its arguments. Defaults to <see cref="RiskFor"/>; a handler whose effect depends on what is asked for (a listing that can also return the contents of the user's
    /// files) overrides it, so only the riskier form is asked about.</summary>
    public virtual ToolRisk RiskForCall(JObject toolDef, JObject args) => RiskFor(toolDef);

    /// <summary>Checks arguments without side effects after pre-hooks and before approval; null means this handler has no objection.</summary>
    public virtual string ValidateCall(JObject toolDef, JObject args) => null;

    /// <summary>How long a call to the tool described by <paramref name="toolDef"/> may run before it is cancelled.</summary>
    public virtual TimeSpan TimeoutFor(JObject toolDef) => TimeSpan.FromSeconds(60);

    /// <summary>Executes the tool with the given context and returns a JSON result.</summary>
    /// <returns>A JObject with at minimum a "success" boolean; may include additional result fields.</returns>
    public abstract Task<JObject> Execute(ToolExecutionContext ctx);

    /// <summary>Optionally enriches the tool definition with per-user/per-assistant context
    /// before it's shown to the LLM (eg <c>generate_image</c> injecting the user's available
    /// presets into its description). Default returns the definition unchanged.
    /// <para>Implementations must clone — do not mutate the input.</para></summary>
    /// <param name="toolDef">The stored tool definition (do not mutate).</param>
    /// <param name="session">Current user session.</param>
    /// <param name="assistantId">The assistant about to run this tool, if known. Tools that
    /// read per-assistant config should use this so per-character defaults take precedence.</param>
    public virtual JObject EnrichForUser(JObject toolDef, Session session, string assistantId = null) => toolDef;

    /// <summary>Enrich with the turn's settings, including any unsaved assistant. Existing handlers can keep using EnrichForUser.</summary>
    public virtual JObject EnrichForTurn(JObject toolDef, Session session, string assistantId, JObject settings)
        => EnrichForUser(toolDef, session, assistantId);
}
