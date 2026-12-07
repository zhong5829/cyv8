namespace QPGL.Infrastructure.Vin;

/// <summary>VIN 图片输入校验（静态纯函数，桌面端发送前共用）。</summary>
public static class VinImageSupport
{
    private static readonly string[] AllowedMime = ["image/png", "image/jpeg", "image/webp", "image/gif"];
    public const long MaxImageBytes = 10 * 1024 * 1024;   // 10MB

    /// <summary>图片格式校验（mime 白名单 + 大小上限）。合法返回 null，否则返回错误说明。</summary>
    public static string? ValidateImage(byte[] imageBytes, string mimeType)
    {
        if (imageBytes is null || imageBytes.Length == 0) return "图片内容为空";
        if (imageBytes.Length > MaxImageBytes) return $"图片超过大小限制（{MaxImageBytes / 1024 / 1024}MB）";
        if (!AllowedMime.Contains(mimeType)) return $"不支持的图片格式：{mimeType}（支持 png/jpeg/webp/gif）";
        return null;
    }
}

/// <summary>VIN 格式校验/文本提取（静态纯函数，本地 OCR 引擎与单元测试共用）。</summary>
public static class VinValidator
{
    /// <summary>VIN 正则（严格）：17 位，排除易混淆字母 I/O/Q（GB 16735）。
    /// 边界用前瞻后顾断言（非 \b）：中文相邻字符属 \w，\b 会失配。</summary>
    private static readonly System.Text.RegularExpressions.Regex VinPattern =
        new(@"(?<![A-Z0-9])[A-HJ-NPR-Z0-9]{17}(?![A-Z0-9])",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase
            | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>VIN 正则（宽松）：允许 O/I/Q 混入（印刷体误识），纠正后须经 IsValidVin 校验。</summary>
    private static readonly System.Text.RegularExpressions.Regex VinPatternLoose =
        new(@"(?<![A-Z0-9])[A-Z0-9]{17}(?![A-Z0-9])",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase
            | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>是否为合法 VIN（17 位且不含 I/O/Q）。</summary>
    public static bool IsValidVin(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return text.Trim().Length == 17 && VinPattern.IsMatch(text.Trim());
    }

    /// <summary>
    /// 从 OCR 识别文本中提取 VIN：严格模式直接命中；宽松模式（允许 O/I/Q 误识）纠正后校验采用；
    /// 多个候选去重（均为 17 位）取首个。未命中返回 false。
    /// </summary>
    public static bool TryExtractVin(string? text, out string vin)
    {
        vin = "";
        if (string.IsNullOrWhiteSpace(text)) return false;

        var candidates = new List<string>();
        foreach (System.Text.RegularExpressions.Match m in VinPattern.Matches(text))
            candidates.Add(NormalizeCandidate(m.Value));
        foreach (System.Text.RegularExpressions.Match m in VinPatternLoose.Matches(text))
        {
            var normalized = NormalizeCandidate(m.Value);
            if (IsValidVin(normalized)) candidates.Add(normalized);
        }

        vin = candidates.Select(NormalizeCandidate)
            .Where(IsValidVin)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault() ?? "";
        return vin.Length > 0;
    }

    /// <summary>候选段误识纠正：O/Q→0、I→1（VIN 码位不含这三字母；前缀 WV0 等真实 0 不受影响——仅当纠正后整体合法才采用）。</summary>
    private static string NormalizeCandidate(string candidate) => candidate
        .Replace('O', '0').Replace('Q', '0').Replace('I', '1');
}
