using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DesktopTwin.Services;

internal sealed class McpProcedureException : Exception
{
    public McpProcedureException(string code, string message)
        : base(message)
    {
        Code = code;
    }

    public string Code { get; }
}

/// <summary>
/// 把操作流程保存为 %AppData%\DesktopTwin\procedures\&lt;name&gt;.json。
/// 文件名只允许字母、数字、下划线和短横线，避免路径穿越。
/// </summary>
internal sealed class McpProcedureStore
{
    private const int MaxFileBytes = 1024 * 1024;
    private const int MaxSteps = 200;
    private static readonly Regex NamePattern = new(
        @"^[A-Za-z0-9_-]{1,64}\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    public McpProcedureStore(string? directory = null)
    {
        DirectoryPath = directory
                        ?? Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                            "DesktopTwin",
                            "procedures");
    }

    public string DirectoryPath { get; }

    public IReadOnlyList<McpProcedureSummary> List()
    {
        if (!Directory.Exists(DirectoryPath))
        {
            return Array.Empty<McpProcedureSummary>();
        }

        var summaries = new List<McpProcedureSummary>();
        foreach (var path in Directory.EnumerateFiles(DirectoryPath, "*.json"))
        {
            try
            {
                if (new FileInfo(path).Length > MaxFileBytes)
                {
                    continue;
                }

                var procedure = JsonSerializer.Deserialize<McpProcedure>(
                    File.ReadAllText(path),
                    JsonOptions);
                if (procedure is null || !NamePattern.IsMatch(procedure.Name))
                {
                    continue;
                }

                // 列表里的名称必须能按文件名重新读取，否则 procedure_get 会失败。
                if (!string.Equals(
                        procedure.Name,
                        Path.GetFileNameWithoutExtension(path),
                        StringComparison.Ordinal)
                    || procedure.Steps is null
                    || procedure.Steps.Count > MaxSteps
                    || procedure.Steps.Any(step => step is null || step.Arguments is null))
                {
                    continue;
                }

                summaries.Add(new McpProcedureSummary
                {
                    Name = procedure.Name,
                    Description = procedure.Description,
                    CreatedAt = procedure.CreatedAt,
                    UpdatedAt = procedure.UpdatedAt,
                    StepCount = procedure.Steps.Count,
                    WarningCount = procedure.Warnings?.Count ?? 0
                });
            }
            catch (Exception)
            {
                // 损坏或手改坏的文件不影响其他流程列表。
            }
        }

        return summaries
            .OrderByDescending(item => item.UpdatedAt)
            .ThenBy(item => item.Name, StringComparer.Ordinal)
            .ToList();
    }

    public McpProcedure? Load(string name)
    {
        ValidateName(name);
        var path = PathFor(name);
        if (!File.Exists(path))
        {
            return null;
        }

        var info = new FileInfo(path);
        if (info.Length > MaxFileBytes)
        {
            throw new McpProcedureException(
                "procedure_too_large",
                $"流程文件超过 {MaxFileBytes} 字节限制。");
        }

        try
        {
            var procedure = JsonSerializer.Deserialize<McpProcedure>(
                File.ReadAllText(path),
                JsonOptions);
            if (procedure is null)
            {
                throw new McpProcedureException(
                    "procedure_invalid",
                    "流程文件内容为空或格式无效。");
            }

            if (!string.Equals(procedure.Name, name, StringComparison.Ordinal))
            {
                throw new McpProcedureException(
                    "procedure_invalid",
                    "流程文件中的名称与文件名不一致。");
            }

            // 手改或损坏的文件可能包含 null 步骤/参数或超出上限的步骤数；
            // 在回放前拒绝，避免遍历时出现空引用或长时间循环。
            if (procedure.Steps is null
                || procedure.Steps.Any(step => step is null || step.Arguments is null))
            {
                throw new McpProcedureException(
                    "procedure_invalid",
                    "流程文件包含无效步骤。");
            }

            if (procedure.Warnings is null)
            {
                procedure.Warnings = new List<string>();
            }

            if (procedure.Steps.Count > MaxSteps)
            {
                throw new McpProcedureException(
                    "procedure_too_large",
                    $"流程步骤超过 {MaxSteps} 步限制。");
            }

            return procedure;
        }
        catch (JsonException exception)
        {
            throw new McpProcedureException(
                "procedure_invalid",
                "流程文件不是有效 JSON：" + exception.Message);
        }
    }

    public McpProcedure LoadOrThrow(string name) =>
        Load(name) ?? throw new McpProcedureException(
            "procedure_not_found",
            $"找不到流程：{name}");

    public void Save(McpProcedure procedure, bool overwrite = true)
    {
        ArgumentNullException.ThrowIfNull(procedure);
        ValidateName(procedure.Name);
        if (procedure.Steps.Count > MaxSteps)
        {
            throw new McpProcedureException(
                "procedure_too_large",
                $"流程最多 {MaxSteps} 步，当前 {procedure.Steps.Count} 步。");
        }

        var now = DateTimeOffset.UtcNow;
        if (procedure.CreatedAt == default)
        {
            procedure.CreatedAt = now;
        }

        procedure.UpdatedAt = now;
        Directory.CreateDirectory(DirectoryPath);
        var path = PathFor(procedure.Name);
        var json = JsonSerializer.Serialize(procedure, JsonOptions);
        if (System.Text.Encoding.UTF8.GetByteCount(json) > MaxFileBytes)
        {
            throw new McpProcedureException(
                "procedure_too_large",
                $"流程序列化后超过 {MaxFileBytes} 字节限制。");
        }

        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporary, json);
            try
            {
                File.Move(temporary, path, overwrite: overwrite);
            }
            catch (IOException) when (!overwrite && File.Exists(path))
            {
                throw new McpProcedureException(
                    "procedure_exists",
                    $"流程已存在：{procedure.Name}。传 overwrite=true 覆盖。");
            }
        }
        finally
        {
            if (File.Exists(temporary))
            {
                try
                {
                    File.Delete(temporary);
                }
                catch (Exception)
                {
                    // 临时文件清理失败不影响主文件。
                }
            }
        }
    }

    public bool Delete(string name, bool force = false)
    {
        ValidateName(name);
        var path = PathFor(name);
        if (!File.Exists(path))
        {
            return false;
        }

        if (!force)
        {
            // 与读取使用同一套校验：内容损坏、名称不一致或超限的文件不能
            // 通过普通删除悄悄清掉，需要显式 force。
            if (Load(name) is null)
            {
                return false;
            }
        }

        File.Delete(path);
        return true;
    }

    public bool Exists(string name)
    {
        ValidateName(name);
        return File.Exists(PathFor(name));
    }

    private string PathFor(string name) =>
        Path.Combine(DirectoryPath, name + ".json");

    private static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || !NamePattern.IsMatch(name))
        {
            throw new McpProcedureException(
                "invalid_procedure_name",
                "流程名称只能包含字母、数字、下划线和短横线，长度 1–64。");
        }
    }
}
