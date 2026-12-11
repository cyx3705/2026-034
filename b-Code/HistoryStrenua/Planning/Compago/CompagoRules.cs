using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace HistoryStrenua;

/// <summary>
/// Compago 标准件与 STEP 插入（2.1.0）的纯规则：指令校验、文件名清理与路径提取。不碰 SolidWorks、不走总线。
/// </summary>
internal static partial class CompagoRules
{
    /// <summary>由 STEP / Compago 转存的标准件放在总装目录下的这个子文件夹。</summary>
    public const string Folder = "标准件";

    private static readonly HashSet<string> DisallowedClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "ui",
        "render",
        "export",
    };

    /// <summary>
    /// 校验并规范化 Compago 生成指令文本：支持完整 <c>compago.类.方法 …</c> 或省略前缀的 <c>类.方法 …</c>，
    /// 拒绝换行、非 <c>compago</c> 域或非建模类指令（<c>ui</c>/<c>render</c>/<c>export</c>）。
    /// </summary>
    public static string NormalizeCommand(string raw)
    {
        var trimmed = (raw ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            throw new QuickArgumentException("缺参数 command=（如 compago.transmission.gear type=spur module_mm=2 teeth=24）。");
        if (trimmed.IndexOfAny(['\r', '\n', '\0']) >= 0)
            throw new QuickArgumentException("Compago 指令只能写一行，不能带换行或控制字符。");

        var split = trimmed.IndexOfAny([' ', '\t']);
        var verb = split < 0 ? trimmed : trimmed[..split];
        var rest = split < 0 ? string.Empty : trimmed[split..];

        var parts = verb.Split('.');
        if (parts.Length == 2 && parts[0].Length > 0 && parts[1].Length > 0)
        {
            verb = "compago." + verb;
            parts = verb.Split('.');
        }

        if (parts.Length < 3 || !parts[0].Equals("compago", StringComparison.OrdinalIgnoreCase))
            throw new QuickArgumentException($"command={verb} 不是合法的 Compago 指令（要写成 compago.<类>.<名> …）。");
        if (parts.Any(part => part.Length == 0 || !VerbSegment().IsMatch(part)))
            throw new QuickArgumentException($"command={verb} 的指令名格式不对。");
        if (DisallowedClasses.Contains(parts[1]))
            throw new QuickArgumentException($"strenua.compago.insert 只调用模型生成指令，不能调 {verb}。");

        var canonicalVerb = string.Join('.', parts.Select(part => part.ToLowerInvariant()));
        return canonicalVerb + rest;
    }

    /// <summary>从总线执行结果里读取 <c>step_path</c>（先读数据载荷，再兜底从回执正文行识别 .step/.stp）。</summary>
    public static string? ExtractStepPath(object? data, string? message)
    {
        if (FromData(data) is { Length: > 0 } fromData)
            return fromData;

        if (string.IsNullOrWhiteSpace(message))
            return null;
        foreach (var rawLine in message.Split('\n'))
        {
            var line = rawLine.Trim();
            if (IsStepFile(line))
                return line;
        }

        return null;
    }

    public static bool IsStepFile(string? path)
        => !string.IsNullOrWhiteSpace(path)
           && (path.EndsWith(".step", StringComparison.OrdinalIgnoreCase)
               || path.EndsWith(".stp", StringComparison.OrdinalIgnoreCase));

    /// <summary>将名称整理成可放进 Windows 文件系统的安全文件名（不带扩展名）。</summary>
    public static string SanitizeFileName(string name)
    {
        var trimmed = (name ?? string.Empty).Trim();
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(trimmed.Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c).ToArray());
        return cleaned.TrimEnd('.', ' ');
    }

    /// <summary>去掉导入标题末尾常见扩展名（.SLDPRT/.SLDASM/.STP/.STEP）。</summary>
    public static string StripExtensions(string title)
    {
        var stem = title.Trim();
        while (Path.GetExtension(stem).ToUpperInvariant() is ".SLDPRT" or ".SLDASM" or ".STP" or ".STEP")
            stem = Path.GetFileNameWithoutExtension(stem);
        return stem.Length > 0 ? stem : title;
    }

    /// <summary>从 STEP 路径提取可读基础文件名（自动去掉 Compago 末尾的 <c>-&lt;32位hex&gt;</c> 导出编号）。</summary>
    public static string CleanStepStem(string stepPath, string? customName = null)
    {
        if (!string.IsNullOrWhiteSpace(customName))
        {
            var custom = SanitizeFileName(StripExtensions(customName));
            return custom.Length > 0 ? custom : throw new QuickArgumentException($"name={customName} 不能作为文件名。");
        }

        var stem = StripExtensions(Path.GetFileName(stepPath));
        stem = TrailingGuid().Replace(stem, string.Empty);
        var clean = SanitizeFileName(stem);
        return clean.Length > 0 ? clean : "compago-part";
    }

    /// <summary>同一条规范化指令对应一个 8 位短哈希，避免同型号名但改了孔径/键槽/宽度的模型复用旧缓存。</summary>
    public static string CommandHash(string normalizedCommand)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(normalizedCommand.Trim()));
        return Convert.ToHexString(bytes[..4]).ToLowerInvariant();
    }

    /// <summary>生成缓存用的 SW 文件基名：指定了 <paramref name="customName"/> 直接用，否则拼上指令短哈希。</summary>
    public static string CachedStem(string stepPath, string? customName, string normalizedCommand)
    {
        var clean = CleanStepStem(stepPath, customName);
        if (!string.IsNullOrWhiteSpace(customName))
            return clean;
        return $"{clean}-{CommandHash(normalizedCommand)}";
    }

    private static string? FromData(object? data)
    {
        switch (data)
        {
            case null:
                return null;
            case JsonElement element when element.ValueKind == JsonValueKind.Object:
                if (element.TryGetProperty("step_path", out var snake) && snake.ValueKind == JsonValueKind.String)
                    return snake.GetString()?.Trim();
                if (element.TryGetProperty("stepPath", out var camel) && camel.ValueKind == JsonValueKind.String)
                    return camel.GetString()?.Trim();
                return null;
            case JsonObject obj:
                return (obj["step_path"] ?? obj["stepPath"])?.GetValue<string>()?.Trim();
            case IReadOnlyDictionary<string, object?> dict:
                if (dict.TryGetValue("step_path", out var dv) && dv is string ds)
                    return ds.Trim();
                if (dict.TryGetValue("stepPath", out var dc) && dc is string dcs)
                    return dcs.Trim();
                return null;
            default:
                var type = data.GetType();
                var prop = type.GetProperty("step_path", BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase);
                return prop?.GetValue(data) is string text ? text.Trim() : null;
        }
    }

    [GeneratedRegex(@"^[a-zA-Z0-9_-]+$")]
    private static partial Regex VerbSegment();

    [GeneratedRegex(@"-[0-9a-fA-F]{32}$")]
    private static partial Regex TrailingGuid();
}
