using System.Globalization;

namespace CadTranslate;

/// <summary>
/// 译文字高调节的纯计算与校验工具（三选一互斥模式，零 AutoCAD 依赖，支持单元测试）：
/// 1. 防重叠自适应（autofit，默认）：保持原字高为基准，超宽时按「翻译设置 → 排版与性能」下限自动缩宽/调字号；
/// 2. 缩放比例（scale）：倍数 0.1–2.5，默认 1（锁定原字高），写回时严格锁定字高不自动缩小；
/// 3. 文字高度（fixed）：固定数值 0–999，默认 0（锁定原字高），写回时严格锁定字高不自动缩小。
/// </summary>
public static class TextStyleAdjustCalculator
{
    public const double MinHeightScale = 0.1;
    public const double MaxHeightScale = 2.5;
    public const double DefaultHeightScale = 1.0;

    public const double MinFixedHeight = 0.0;
    public const double MaxFixedHeight = 999.0;
    public const double DefaultFixedHeight = 0.0;

    public const double MinPreviewHeight = 0.05;
    public const double MaxPreviewHeight = 9999.0;

    public static double ClampHeightScale(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value) || value <= 0) return DefaultHeightScale;
        return Math.Round(Math.Max(MinHeightScale, Math.Min(MaxHeightScale, value)), 3);
    }

    public static double ClampFixedHeight(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value) || value <= 0) return DefaultFixedHeight;
        return Math.Round(Math.Max(MinFixedHeight, Math.Min(MaxFixedHeight, value)), 3);
    }

    public static bool TryParseHeightScale(string? raw, out double scale)
    {
        scale = DefaultHeightScale;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        if (!double.TryParse(raw!.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var val) ||
            double.IsNaN(val) || double.IsInfinity(val))
        {
            return false;
        }

        if (val < MinHeightScale || val > MaxHeightScale)
        {
            return false;
        }

        scale = Math.Round(val, 3);
        return true;
    }

    public static bool TryParseFixedHeight(string? raw, out double height)
    {
        height = DefaultFixedHeight;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        if (!double.TryParse(raw!.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var val) ||
            double.IsNaN(val) || double.IsInfinity(val))
        {
            return false;
        }

        if (val < MinFixedHeight || val > MaxFixedHeight)
        {
            return false;
        }

        height = Math.Round(val, 3);
        return true;
    }

    /// <summary>
    /// 解析校对窗口中单条或批量输入的字高：
    /// - 0 表示恢复对象原字高并锁定；
    /// - 0.05–9999 表示显式锁定为该字高（兼容毫米制与米制工程图纸）。
    /// </summary>
    public static bool TryParsePreviewHeight(string? raw, out double height, out bool restoreOriginal)
    {
        height = 0;
        restoreOriginal = false;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        if (!double.TryParse(raw!.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var val) ||
            double.IsNaN(val) || double.IsInfinity(val))
        {
            return false;
        }

        if (Math.Abs(val) < 1e-9)
        {
            height = 0;
            restoreOriginal = true;
            return true;
        }

        if (val < MinPreviewHeight || val > MaxPreviewHeight)
        {
            return false;
        }

        height = Math.Round(val, 3);
        return true;
    }

    public static bool IsAutoFitMode(LayoutSettings? layout) =>
        TextHeightModes.Normalize(layout?.TranslatedHeightMode) == TextHeightModes.AutoFit;

    /// <summary>
    /// 返回是否处于“显式锁定字高”模式（缩放比例或文字高度）。
    /// 防重叠自适应模式返回 false；缩放比例与文字高度模式返回 true（即便比例为 1 或字高为 0，也代表显式锁定原字高）。
    /// </summary>
    public static bool HasCustomHeightAdjustment(LayoutSettings? layout) =>
        layout is not null && !IsAutoFitMode(layout);

    public static double ComputeTargetHeight(double originalHeight, LayoutSettings? layout) =>
        ResolveFinalHeight(originalHeight, layout, explicitHeightOverride: null, out _);

    /// <summary>
    /// 统一解析最终写回字高，并判断该字高是否应锁定（禁止防重叠自适应缩放字高）：
    /// 1. 校对窗口手动修改了单条/批量字高（explicitHeightOverride > 0）→ 始终锁定该字高；
    /// 2. “字高调节”选为文字高度（Fixed）→ 始终锁定（0 维持原字高，> 0 固定为该数值）；
    /// 3. “字高调节”选为缩放比例（Scale）→ 始终锁定为 原字高 × 比例（默认 1 即锁定原字高）；
    /// 4. “字高调节”选为防重叠自适应（AutoFit，默认）→ 不锁定（允许按排版下限自动缩宽/调字号）。
    /// </summary>
    public static double ResolveFinalHeight(
        double originalHeight,
        LayoutSettings? layout,
        double? explicitHeightOverride,
        out bool lockHeight)
    {
        var safeOriginal = originalHeight > 0.001 ? originalHeight : 2.5;
        if (explicitHeightOverride.HasValue &&
            !double.IsNaN(explicitHeightOverride.Value) &&
            !double.IsInfinity(explicitHeightOverride.Value) &&
            explicitHeightOverride.Value > 0.01)
        {
            lockHeight = true;
            return Math.Round(Math.Min(MaxPreviewHeight, explicitHeightOverride.Value), 3);
        }

        if (layout is null)
        {
            lockHeight = false;
            return safeOriginal;
        }

        var mode = TextHeightModes.Normalize(layout.TranslatedHeightMode);
        if (mode == TextHeightModes.Fixed)
        {
            lockHeight = true;
            var fixedH = ClampFixedHeight(layout.TranslatedFixedHeight);
            return fixedH > 0.0 ? fixedH : safeOriginal;
        }

        if (mode == TextHeightModes.Scale)
        {
            lockHeight = true;
            var scale = ClampHeightScale(layout.TranslatedHeightScale);
            return Math.Max(MinPreviewHeight, Math.Round(safeOriginal * scale, 3));
        }

        lockHeight = false;
        return safeOriginal;
    }

    public static string FormatSummary(LayoutSettings? layout)
    {
        if (layout is null) return "防重叠自适应（默认）";
        var mode = TextHeightModes.Normalize(layout.TranslatedHeightMode);
        if (mode == TextHeightModes.Fixed)
        {
            var fixedH = ClampFixedHeight(layout.TranslatedFixedHeight);
            return fixedH <= 0.0
                ? "文字高度 0（锁定原字高）"
                : $"文字高度 {fixedH.ToString("0.###", CultureInfo.InvariantCulture)}（锁定）";
        }

        if (mode == TextHeightModes.Scale)
        {
            var scale = ClampHeightScale(layout.TranslatedHeightScale);
            return Math.Abs(scale - 1.0) <= 0.0005
                ? "缩放比例 ×1（锁定原字高）"
                : $"缩放比例 ×{scale.ToString("0.###", CultureInfo.InvariantCulture)}（锁定）";
        }

        return "防重叠自适应（默认）";
    }

    public static string FormatAutoFitLimits(LayoutSettings? layout)
    {
        var l = layout ?? new LayoutSettings();
        var wf = Math.Max(0.50, Math.Min(1.0, l.DbTextMinimumWidthFactorScale));
        var db = Math.Max(0.48, Math.Min(1.0, l.DbTextMinimumScale));
        var tbl = Math.Max(0.45, Math.Min(1.0, l.TableMinimumTextScale));
        return $"当前自适应下限：单行宽比 ≥ {wf.ToString("0.##", CultureInfo.InvariantCulture)} · 单行字高 ≥ {db.ToString("0.##", CultureInfo.InvariantCulture)}× · 表格字高 ≥ {tbl.ToString("0.##", CultureInfo.InvariantCulture)}×";
    }

    /// <summary>
    /// 按当前视口纵横比计算定位缩放后的视口宽高（兼顾文字清晰可读与周边图纸上下文，杜绝 NaN/零宽与过度裁切）。
    /// </summary>
    public static (double Width, double Height) ComputeLocateFramedViewSize(
        double extentsWidth,
        double extentsHeight,
        double currentViewWidth,
        double currentViewHeight)
    {
        var safeW = Math.Max(0.1, double.IsNaN(extentsWidth) || double.IsInfinity(extentsWidth) ? 1.0 : extentsWidth);
        var safeH = Math.Max(0.1, double.IsNaN(extentsHeight) || double.IsInfinity(extentsHeight) ? 1.0 : extentsHeight);
        var aspect = currentViewWidth > 1e-6 && currentViewHeight > 1e-6 &&
                     !double.IsNaN(currentViewWidth) && !double.IsInfinity(currentViewWidth) &&
                     !double.IsNaN(currentViewHeight) && !double.IsInfinity(currentViewHeight)
            ? Math.Max(0.35, Math.Min(4.0, currentViewWidth / currentViewHeight))
            : 1.6;

        var paddedW = Math.Max(1.0, safeW * 3.2);
        var paddedH = Math.Max(1.0, Math.Max(safeH * 5.5, safeW * 0.45));

        var finalH = Math.Max(paddedH, paddedW / aspect);
        var finalW = Math.Max(paddedW, finalH * aspect);
        return (finalW, finalH);
    }
}
