using System.IO;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Core;
using Hartsy.Extensions.LLMAssistant.LLMs;
using Hartsy.Extensions.LLMAssistant.Services;
using SwarmUI.Utils;

namespace Hartsy.Extensions.LLMAssistant.Tools.BuiltIn;

/// <summary>Built-in tool: walks a folder under the user's OutputDirectory, captions every image
/// inside (using a chosen <see cref="CaptionImageTool"/> style), and writes the result as
/// <c>{name}.txt</c> next to each image. Used for LoRA-training dataset prep.</summary>
public class BatchCaptionFolderTool : ToolHandler
{
    public override string HandlerId => ToolConstants.BatchCaptionFolder;

    /// <inheritdoc/>
    public override ToolRisk Risk => ToolRisk.Write;

    /// <summary>Hard cap on how many images one invocation will process. Avoids runaway batches
    /// that could chew through quota or take hours.</summary>
    public const int MaxImagesPerRun = 200;

    private static readonly HashSet<string> ImageExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp"
    };

    public override async Task<JObject> Execute(ToolExecutionContext ctx)
    {
        JObject args = ctx.Args;
        Session session = ctx.Session;
        if (session?.User is null)
        {
            return new JObject { ["success"] = false, ["error"] = "batch_caption_folder requires an authenticated user." };
        }
        string folder = args["folder"]?.ToString();
        if (string.IsNullOrWhiteSpace(folder))
        {
            return new JObject { ["success"] = false, ["error"] = "folder is required (path relative to your Output directory)." };
        }
        string style = args["style"]?.ToString();
        if (string.IsNullOrWhiteSpace(style))
        {
            style = "lora-trigger"; // sensible default for the dataset-prep use case
        }
        if (!CaptionImageTool.StyleInstructions.ContainsKey(style))
        {
            return new JObject
            {
                ["success"] = false,
                ["error"] = $"Unknown style '{style}'. Available: {string.Join(", ", CaptionImageTool.StyleInstructions.Keys)}."
            };
        }
        string prependText = args["prependText"]?.ToString() ?? "";
        // Sandbox the folder under the user's OutputDirectory.
        string outputRoot = Path.GetFullPath(session.User.OutputDirectory);
        (string fullFolder, string consoleErr, string userErr) = WebServer.CheckFilePath(outputRoot, folder);
        if (fullFolder is null)
        {
            if (consoleErr is not null) Logs.Warning($"[LLMAssistant] batch_caption_folder rejected path: {consoleErr}");
            return new JObject { ["success"] = false, ["error"] = userErr ?? "Invalid folder." };
        }
        // A link in the output folder could lead into SwarmUI's own data, which no tool path reaches.
        if (PathSandbox.IsBlocked(PathSandbox.RealPath(Path.GetFullPath(fullFolder)), PathSandbox.BlockedPaths(outputRoot)))
        {
            return new JObject { ["success"] = false, ["error"] = "SwarmUI's data folder is not available to tools." };
        }
        if (!Directory.Exists(fullFolder))
        {
            return new JObject { ["success"] = false, ["error"] = $"Folder not found: {folder}" };
        }
        // Enumerate images. Top level only; recursion is a sharp footgun for the LLM to wield.
        List<string> images = [.. Directory.EnumerateFiles(fullFolder, "*", SearchOption.TopDirectoryOnly)
            .Where(p => ImageExts.Contains(Path.GetExtension(p)))
            .OrderBy(p => p)];
        if (images.Count == 0)
        {
            return new JObject { ["success"] = false, ["error"] = $"No supported images in {folder} (looking for {string.Join(", ", ImageExts)})." };
        }
        if (images.Count > MaxImagesPerRun)
        {
            return new JObject
            {
                ["success"] = false,
                ["error"] = $"Folder has {images.Count} images; max {MaxImagesPerRun} per run. Split it into smaller folders."
            };
        }
        string systemPrompt = CaptionImageTool.StyleInstructions[style];
        JArray writtenList = [];
        JArray failedList = [];
        foreach (string imagePath in images)
        {
            ctx.Ct.ThrowIfCancellationRequested();
            string baseName = Path.GetFileNameWithoutExtension(imagePath);
            string captionPath = Path.Combine(fullFolder, baseName + ".txt");
            try
            {
                // Either file may be a link of its own: the image is sent to a model and the caption overwrites what is there.
                List<string> blocked = PathSandbox.BlockedPaths(outputRoot);
                if (PathSandbox.IsBlocked(PathSandbox.RealPath(imagePath), blocked) || PathSandbox.IsBlocked(PathSandbox.RealPath(captionPath), blocked))
                {
                    failedList.Add(new JObject { ["image"] = Path.GetFileName(imagePath), ["error"] = "SwarmUI's data folder is not available to tools." });
                    continue;
                }
                byte[] bytes = await File.ReadAllBytesAsync(imagePath, ctx.Ct);
                string mime = ImageInputResolver.GuessMimeFromExt(imagePath);
                ExtendedLLMInput input = new()
                {
                    Model = ctx.ModelId,
                    SystemPrompt = systemPrompt,
                    RequestSession = session
                };
                input.Messages.Add(new LLMMessage { Role = LLMRoles.System, Content = systemPrompt });
                input.Messages.Add(new LLMMessage
                {
                    Role = LLMRoles.User,
                    Content = "Describe this image.",
                    Media =
                    [
                        new LLMMediaAttachment
                        {
                            Type = "base64",
                            Data = Convert.ToBase64String(bytes),
                            MediaType = mime
                        }
                    ]
                });
                string caption = (await LLMDispatcher.Generate(input, ctx.Ct))?.Trim() ?? "";
                string finalText = string.IsNullOrEmpty(prependText) ? caption : $"{prependText}{caption}";
                await File.WriteAllTextAsync(captionPath, finalText, System.Text.Encoding.UTF8, ctx.Ct);
                writtenList.Add(new JObject { ["image"] = Path.GetFileName(imagePath), ["captionFile"] = baseName + ".txt" });
            }
            catch (OperationCanceledException)
            {
                throw; // bubble up; partial results stay on disk
            }
            catch (Exception ex)
            {
                Logs.Warning($"[LLMAssistant] batch_caption_folder failed on {imagePath}: {ex.Message}");
                failedList.Add(new JObject { ["image"] = Path.GetFileName(imagePath), ["error"] = ex.Message });
            }
        }
        return new JObject
        {
            ["success"] = true,
            ["folder"] = folder,
            ["style"] = style,
            ["written"] = writtenList,
            ["failed"] = failedList,
            ["totalProcessed"] = writtenList.Count,
            ["totalFailed"] = failedList.Count
        };
    }
}
