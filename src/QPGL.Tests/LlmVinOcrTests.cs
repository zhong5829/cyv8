using QPGL.Infrastructure.Vin;
using SkiaSharp;

namespace QPGL.Tests;

/// <summary>
/// VIN 图片 OCR 辅助逻辑（2026-12-07）：
/// 本地 RapidOcrNet（PP-OCRv5 mobile ONNX）引擎端到端（合成图+真实照片回归）、
/// 车架号格式合法性校验（17 位、不含 I/O/Q）、OCR 文本提取（误识纠正/多段取长）、图片格式校验。
/// </summary>
public class LlmVinOcrTests
{
    // ---------- 本地 RapidOcrNet 引擎（合成图端到端：模型加载/解码/识别/提取全链路） ----------

    [Fact]
    public void LocalVinOcr_SyntheticImage_ExtractsVin()
    {
        // 白底黑字大号 VIN（模拟清晰拍摄/截图的理想情形），用 SkiaSharp 生成
        using var bmp = new SKBitmap(720, 180, SKColorType.Bgra8888, SKAlphaType.Opaque);
        bmp.Erase(SKColors.White);
        using (var canvas = new SKCanvas(bmp))
        using (var typeface = SKTypeface.FromFamilyName("Consolas"))
        using (var font = new SKFont(typeface, 40))
        using (var paint = new SKPaint { Color = SKColors.Black, IsAntialias = true })
        {
            canvas.DrawText("VIN: LGBH12E04AY139094", 20, 110, font, paint);
        }
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Jpeg, 90);
        var bytes = data.ToArray();

        var (ok, vin, raw, err) = LocalVinOcrEngine.Recognize(bytes);
        Assert.True(ok, $"本地 OCR 未命中。raw={raw} err={err}");
        Assert.Equal("LGBH12E04AY139094", vin);
    }

    /// <summary>真实竖拍铭牌（黑底白字+旋转90°）端到端回归。照片为用户本机临时文件，
    /// 不存在时静默跳过（CI/他人机器无该文件）。</summary>
    [Fact]
    public void LocalVinOcr_RealRotatedPlate()
    {
        var path = @"e:\钟雪龙\Documents\xwechat_files\wxid_dmmtfiur2na922_c677\temp\RWTemp\2026-12\f0573ba69227c1713b5502634c62cdb5\2ce6bd48afdba28aabfe77c3d5dee2f6.jpg";
        if (!File.Exists(path)) return;   // 照片不在则跳过
        var (ok, vin, raw, err) = LocalVinOcrEngine.Recognize(File.ReadAllBytes(path));
        Assert.True(ok, $"竖拍铭牌未命中。raw={raw} err={err}");
        Assert.Equal("LVSHCAME0DF424757", vin);
    }

    /// <summary>真实挡风玻璃蚀刻 VIN（~40° 斜排、低对比）端到端回归。照片不存在时静默跳过。</summary>
    [Fact]
    public void LocalVinOcr_RealWindshieldDiagonal()
    {
        var path = @"e:\钟雪龙\Documents\xwechat_files\wxid_dmmtfiur2na922_c677\temp\RWTemp\2026-12\f0573ba69227c1713b5502634c62cdb5\f233e0fa6dbc3c246109aa354a733d8b.jpg";
        if (!File.Exists(path)) return;   // 照片不在则跳过
        var (ok, vin, raw, err) = LocalVinOcrEngine.Recognize(File.ReadAllBytes(path));
        Assert.True(ok, $"挡风玻璃斜排未命中。raw={raw} err={err}");
        Assert.Equal("LSJA24798JS070795", vin);
    }

    /// <summary>东风柳州铭牌（整幅文字旋转 90°、白字黑底、斜拍）端到端回归。照片不存在时静默跳过。</summary>
    [Fact]
    public void LocalVinOcr_RealDongfengPlate()
    {
        var path = @"e:\钟雪龙\Documents\xwechat_files\wxid_dmmtfiur2na922_c677\temp\RWTemp\2026-12\46e97557aa4603af21aac64d163c67a2\17eac3a97223304f24ec6bf8f0d9952b.jpg";
        if (!File.Exists(path)) return;
        var (ok, vin, raw, err) = LocalVinOcrEngine.Recognize(File.ReadAllBytes(path));
        Assert.True(ok, $"东风铭牌未命中。raw={raw.Replace("\n", " / ")} err={err}");
        Assert.Equal("LGG8D2D19HZ389138", vin);   // 用户确认真值（照片目测 DZ 为误读，实为 D2）
    }

    // ---------- VinValidator.IsValidVin ----------

    [Theory]
    [InlineData("LFV3A23C8K3123456", true)]     // 标准大众式 VIN
    [InlineData("LSVAA1234A1234567", true)]
    [InlineData("1HGCM82633A004352", true)]    // 本田美规
    [InlineData("WV0ZZZ1KZAW123456", true)]    // 含 0 的合法 VIN（WV0 不误伤）
    public void IsValidVin_Accepts_Valid_17Char(string vin, bool expected)
        => Assert.Equal(expected, VinValidator.IsValidVin(vin));

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(null)]
    [InlineData("LFV3A23C8K312345")]            // 16 位
    [InlineData("LFV3A23C8K31234567")]          // 18 位
    [InlineData("LFV3A23CIK3123456")]           // 含 I
    [InlineData("LFV3A23COK3123456")]           // 含 O
    [InlineData("LFV3A23CQK3123456")]           // 含 Q
    [InlineData("LFV3A23C8K312345中")]          // 含汉字
    [InlineData("不是车架号")]                   // 纯文本
    public void IsValidVin_Rejects_Invalid(string? vin)
        => Assert.False(VinValidator.IsValidVin(vin));

    // ---------- VinValidator.TryExtractVin ----------

    [Fact]
    public void TryExtractVin_Plain_Vin()
    {
        Assert.True(VinValidator.TryExtractVin("LFV3A23C8K3123456", out var vin));
        Assert.Equal("LFV3A23C8K3123456", vin);
    }

    [Fact]
    public void TryExtractVin_With_Surrounding_Text()
    {
        var text = "图片中识别到的车架号为：LFV3A23C8K3123456，请核对。";
        Assert.True(VinValidator.TryExtractVin(text, out var vin));
        Assert.Equal("LFV3A23C8K3123456", vin);
    }

    [Fact]
    public void TryExtractVin_Corrects_Common_Misreads()
    {
        // O→0、I→1、Q→0 纠正后合法才采用
        Assert.True(VinValidator.TryExtractVin("LFV3A23C8K3I23456", out var vin1));   // I→1
        Assert.Equal("LFV3A23C8K3123456", vin1);
        Assert.True(VinValidator.TryExtractVin("LFV3A23C8K3O23456", out var vin2));   // O→0
        Assert.Equal("LFV3A23C8K3023456", vin2);
    }

    [Fact]
    public void TryExtractVin_Multiple_Candidates_Takes_Longest()
    {
        var text = "短码 LFV3A23 完整码 LFV3A23C8K3123456 结束";
        Assert.True(VinValidator.TryExtractVin(text, out var vin));
        Assert.Equal("LFV3A23C8K3123456", vin);
    }

    [Fact]
    public void TryExtractVin_None_Text_Returns_False()
    {
        Assert.False(VinValidator.TryExtractVin("NONE", out _));
        Assert.False(VinValidator.TryExtractVin("", out _));
        Assert.False(VinValidator.TryExtractVin(null, out _));
        Assert.False(VinValidator.TryExtractVin("图片模糊无法识别", out _));
    }

    // ---------- VinImageSupport.ValidateImage ----------

    [Fact]
    public void ValidateImage_Rejects_Empty()
        => Assert.NotNull(VinImageSupport.ValidateImage([], "image/png"));

    [Fact]
    public void ValidateImage_Rejects_Unsupported_Mime()
        => Assert.NotNull(VinImageSupport.ValidateImage([1, 2, 3], "image/tiff"));

    [Fact]
    public void ValidateImage_Rejects_Oversize()
        => Assert.NotNull(VinImageSupport.ValidateImage(new byte[VinImageSupport.MaxImageBytes + 1], "image/png"));

    [Fact]
    public void ValidateImage_Accepts_Normal_Png()
        => Assert.Null(VinImageSupport.ValidateImage([1, 2, 3], "image/png"));
}
