using System;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace QPGL.Desktop.Services.PrintTemplates;

/// <summary>
/// 票面模板本地设置（单文件 printtemplates.json）：按文档类型一套默认模板（2026-12-19 用户确认：
/// 单默认模板 + 还原默认，无副本管理），每台设备独立（%LOCALAPPDATA%\QPGL\，按 Windows 用户隔离）。
/// 不接后端、不做服务端持久化；与 LabelTemplateService 同约定：原子写（tmp+Replace）、损坏回退默认、
/// 升级不覆盖用户配置。
/// </summary>
public static class PrintTemplateService
{
    private static readonly string SettingsDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "QPGL");

    private static readonly string SettingsPath = Path.Combine(SettingsDir, "printtemplates.json");

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>单文件设置模型（docType → 模板）</summary>
    private sealed class PrintTemplateSettings
    {
        public List<TicketTemplate> Templates { get; set; } = new();
    }

    private static PrintTemplateSettings Load()
    {
        if (File.Exists(SettingsPath))
        {
            var fresh = TryDeserialize<PrintTemplateSettings>(File.ReadAllText(SettingsPath));
            if (fresh != null) return fresh;
        }
        return new PrintTemplateSettings();
    }

    private static T? TryDeserialize<T>(string json) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(json, JsonOptions); }
        catch { return null; }
    }

    private static bool Save(PrintTemplateSettings settings)
    {
        try
        {
            Directory.CreateDirectory(SettingsDir);
            var tmp = SettingsPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(settings, JsonOptions));
            if (File.Exists(SettingsPath))
                File.Replace(tmp, SettingsPath, null);
            else
                File.Move(tmp, SettingsPath);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>取生效模板：已保存 → 补齐缺失标准键后返回；未保存/损坏 → 默认模板（不落盘，打印永不中断）</summary>
    public static TicketTemplate GetActive(string docType)
    {
        var saved = Load().Templates.FirstOrDefault(t => t.DocType == docType);
        if (saved is null)
            return DefaultFor(docType);
        saved.EnsureStandardKeys();
        return saved;
    }

    /// <summary>是否已有本地自定义修改（决定设置页"还原默认"按钮状态提示）</summary>
    public static bool HasCustomization(string docType) =>
        Load().Templates.Any(t => t.DocType == docType);

    /// <summary>保存（覆盖）指定文档类型的模板</summary>
    public static bool SaveTemplate(TicketTemplate tpl)
    {
        if (string.IsNullOrWhiteSpace(tpl.DocType)) return false;
        var settings = Load();
        var idx = settings.Templates.FindIndex(t => t.DocType == tpl.DocType);
        if (idx >= 0) settings.Templates[idx] = tpl.Clone();
        else settings.Templates.Add(tpl.Clone());
        return Save(settings);
    }

    /// <summary>还原默认：删除该文档类型的本地模板，此后 GetActive 返回默认值</summary>
    public static void ResetToDefault(string docType)
    {
        var settings = Load();
        var custom = settings.Templates.FirstOrDefault(t => t.DocType == docType);
        if (custom is null) return;
        settings.Templates.Remove(custom);
        Save(settings);
    }

    /// <summary>内置默认模板（一期仅 Sale）</summary>
    public static TicketTemplate DefaultFor(string docType) => docType switch
    {
        "Sale" => TicketTemplate.DefaultSaleTemplate(),
        _ => TicketTemplate.DefaultSaleTemplate(),
    };
}
