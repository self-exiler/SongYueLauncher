using System.Text.Json.Nodes;
using ComfyUiRocmLauncher.Core.Models;
using QqComfyBot.Config;

namespace ComfyUiRocmLauncher.Core.Services;

/// <summary>机器人自己的数据目录；不向 ComfyUI、源码工程或凭据文件写工作流。</summary>
public sealed class QqBotWorkspace(string directory)
{
    public string DirectoryPath { get; } = directory;
    public string OutputDirectory => Path.Combine(DirectoryPath, "output");
    public WorkflowRegistry Load() => WorkflowRegistry.Load(DirectoryPath);

    public static BotSettings RuntimeSettings(AppConfig config, string secret)
    {
        var options = config.QqBot;
        var address = options.ComfyBaseUrl.Trim();
        if (address.Length == 0) address = ArgsBuilder.DeriveBrowserUrl(config.Args, config.ExtraArgs);
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.Host.Length == 0)
            throw new InvalidOperationException("ComfyUI 地址须为不含凭据、查询和片段的 HTTP(S) 地址。");

        return new BotSettings
        {
            Production = options.Production,
            Qq = new QqSettings { AppId = options.AppId.Trim(), AppSecret = secret },
            Comfy = new ComfySettings { BaseUrl = uri.AbsoluteUri.TrimEnd('/') },
            Pipeline = new PipelineSettings { MaxWaiting = Math.Clamp(options.MaxWaiting, 0, 20), CommandPrefix = options.CommandPrefix.Trim() },
        };
    }

    public static string ReadTemplate(string path)
    {
        var info = new FileInfo(path);
        if (info.Length > 4 * 1024 * 1024) throw new InvalidOperationException("工作流文件超过 4 MB。");
        var json = File.ReadAllText(path);
        WorkflowInspector.ParseApiTemplate(json);
        return json;
    }

    public static IReadOnlyList<WorkflowPatch> DetectPatches(string template)
    {
        var detection = WorkflowInspector.Detect(template);
        var patches = new List<WorkflowPatch>();
        if (detection.PositivePath is { } positive) patches.Add(new() { Path = positive, From = "prompt" });
        if (detection.SeedPath is { } seed) patches.Add(new() { Path = seed, From = "seed" });
        if (detection.BatchPath is { } batch) patches.Add(new() { Path = batch, Value = JsonValue.Create(1) });
        return patches;
    }

    public void SaveWorkflow(string? replaceCommand, WorkflowDefinition edited, bool copyTemplate)
    {
        WorkflowRegistry.Validate(edited);
        var entries = Load().All.Where(w => !string.Equals(w.Command, replaceCommand, StringComparison.OrdinalIgnoreCase)).ToList();
        if (entries.Any(w => w.Command.Equals(edited.Command, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"工作流指令已存在：{edited.Command}");

        var created = copyTemplate ? $"workflows/{Guid.NewGuid():N}.json" : null;
        var path = created is null ? null : Path.Combine(DirectoryPath, created);
        var ownsFile = false;
        try
        {
            if (path is not null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
                ownsFile = true;
                using var writer = new StreamWriter(stream);
                writer.Write(edited.TemplateJson);
            }
            entries.Add(new WorkflowDefinition
            {
                Command = edited.Command, DisplayName = edited.DisplayName, Enabled = edited.Enabled,
                EstimatedSeconds = edited.EstimatedSeconds, TimeoutSeconds = edited.TimeoutSeconds, Patches = edited.Patches,
                TemplateRelative = created ?? edited.TemplateRelative, TemplatePath = path ?? edited.TemplatePath,
                TemplateJson = edited.TemplateJson,
            });
            WorkflowRegistry.Save(DirectoryPath, entries);
        }
        catch
        {
            if (ownsFile)
            {
                try { File.Delete(path!); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            throw;
        }
    }

    public void RemoveWorkflow(string command) => WorkflowRegistry.Save(DirectoryPath,
        Load().All.Where(w => !w.Command.Equals(command, StringComparison.OrdinalIgnoreCase)));
}
