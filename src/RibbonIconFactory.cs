using System.Windows;
using System.Windows.Media;

namespace CadTranslate;

/// <summary>
/// 纯矢量 WPF DrawingImage 图标工厂，在 100% / 150% / 200% / 4K 高分屏下均保持锐利清晰。
/// 支持按当前语言方向动态绘制语言徽章图标（如 中→英、英→中、中→俄）。
/// </summary>
public static class RibbonIconFactory
{
    private const double CanvasSize = 32;
    private static readonly Brush BrandBlue = FrozenBrush("#1677FF");
    private static readonly Brush BrandBlueSoft = FrozenBrush("#EAF3FF");
    private static readonly Brush Emerald = FrozenBrush("#059669");
    private static readonly Brush EmeraldSoft = FrozenBrush("#ECFDF5");
    private static readonly Brush Navy = FrozenBrush("#1E3A5F");
    private static readonly Brush Slate = FrozenBrush("#475569");
    private static readonly Brush DangerRed = FrozenBrush("#DC2626");
    private static readonly Brush DangerSoft = FrozenBrush("#FEF2F2");
    private static readonly Brush Surface = FrozenBrush("#FFFFFF");
    private static readonly Brush BorderStroke = FrozenBrush("#E2E8F0");

    public static ImageSource Create(string name) => name switch
    {
        "translate" => BuildVector(DrawTranslate),
        "note" => BuildVector(DrawNote),
        "table" => BuildVector(DrawTable),
        "batch" => BuildVector(DrawBatch),
        "layer" => BuildVector(DrawLayer),
        "qa" => BuildVector(DrawQa),
        "history" => BuildVector(DrawHistory),
        "scale" => BuildVector(DrawScale),
        "cancel" => BuildVector(DrawCancel),
        "settings" => BuildVector(DrawSettings),
        "glossary" => BuildVector(DrawGlossary),
        "tm" => BuildVector(DrawTranslationMemory),
        "log" => BuildVector(DrawLog),
        "about" => BuildVector(DrawAbout),
        _ => BuildVector(_ => { })
    };

    public static ImageSource CreateLanguageBadge(string sourceLang, string targetLang)
    {
        var srcChar = LanguagePairs.ShortName(sourceLang);
        var dstChar = LanguagePairs.ShortName(targetLang);
        return BuildVector(ctx => DrawLanguagePair(ctx, srcChar, dstChar));
    }

    public static ImageSource CreateStandardBadge(string? drawingStandard)
    {
        var std = DrawingStandards.Normalize(drawingStandard);
        return BuildVector(ctx => DrawStandardBadge(ctx, std));
    }

    private static ImageSource BuildVector(Action<DrawingContext> draw)
    {
        var group = new DrawingGroup();
        using (var context = group.Open())
        {
            var cardPen = FrozenPen(BorderStroke, 0.9);
            context.DrawRoundedRectangle(Surface, cardPen, new Rect(1, 1, CanvasSize - 2, CanvasSize - 2), 7, 7);
            draw(context);
        }
        group.Freeze();
        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }

    private static void DrawLanguagePair(DrawingContext context, string srcChar, string dstChar)
    {
        context.DrawRoundedRectangle(BrandBlueSoft, FrozenPen(BrandBlue, 1.7), new Rect(4.2, 4.8, 12.2, 12.0), 3.0, 3.0);
        context.DrawRoundedRectangle(EmeraldSoft, FrozenPen(Emerald, 1.7), new Rect(15.6, 15.2, 12.2, 12.0), 3.0, 3.0);

        context.DrawText(Text(srcChar, 8.6, BrandBlue, FontWeights.Bold), new Point(6.0, 4.9));
        context.DrawText(Text(dstChar, 8.6, Emerald, FontWeights.Bold), new Point(17.4, 15.3));

        var arrowPen = FrozenPen(Navy, 1.6);
        // 右上角向右转折箭头
        context.DrawLine(arrowPen, new Point(19.0, 8.0), new Point(24.5, 8.0));
        context.DrawLine(arrowPen, new Point(24.5, 8.0), new Point(24.5, 12.2));
        context.DrawLine(arrowPen, new Point(22.5, 10.4), new Point(24.5, 12.4));
        context.DrawLine(arrowPen, new Point(26.4, 10.4), new Point(24.5, 12.4));
        // 左下角回返提示线
        context.DrawLine(FrozenPen(Slate, 1.4), new Point(12.5, 24.0), new Point(7.5, 24.0));
        context.DrawLine(FrozenPen(Slate, 1.4), new Point(7.5, 24.0), new Point(7.5, 20.0));
    }

    private static void DrawStandardBadge(DrawingContext context, string standard)
    {
        var (accent, soft, badgeText, subText) = standard switch
        {
            DrawingStandards.Us => (FrozenBrush("#B91C1C"), FrozenBrush("#FEF2F2"), "US", "美标"),
            DrawingStandards.Eu => (FrozenBrush("#1D4ED8"), FrozenBrush("#EFF6FF"), "EU", "欧标"),
            _ => (Emerald, EmeraldSoft, "GB", "国标")
        };

        // 顶部国标/美标/欧标工程图签徽章
        context.DrawRoundedRectangle(soft, FrozenPen(accent, 1.6), new Rect(4.0, 4.2, 24.0, 14.0), 3.2, 3.2);
        context.DrawText(Text(badgeText, 9.6, accent, FontWeights.Bold), new Point(9.2, 4.9));

        // 欧标额外点缀左下/右下金色星点，美标点缀蓝色条纹线，国标点缀规范底线
        if (standard == DrawingStandards.Eu)
        {
            var gold = FrozenBrush("#D97706");
            context.DrawEllipse(gold, null, new Point(6.8, 11.2), 1.2, 1.2);
            context.DrawEllipse(gold, null, new Point(25.2, 11.2), 1.2, 1.2);
        }
        else if (standard == DrawingStandards.Us)
        {
            context.DrawLine(FrozenPen(Navy, 1.5), new Point(6.5, 16.0), new Point(25.5, 16.0));
        }

        // 底部中文短标签
        context.DrawText(Text(subText, 7.6, Navy, FontWeights.SemiBold), new Point(8.4, 19.3));
    }

    private static void DrawTranslate(DrawingContext context)
    {
        var pen = FrozenPen(BrandBlue, 1.9);
        context.DrawRoundedRectangle(BrandBlueSoft, pen, new Rect(4.5, 5.5, 12.5, 11.5), 2.5, 2.5);
        context.DrawRoundedRectangle(Surface, FrozenPen(Navy, 1.8), new Rect(15, 15, 12.5, 11.5), 2.5, 2.5);
        context.DrawText(Text("中", 8.5, BrandBlue), new Point(6.5, 5.3));
        context.DrawText(Text("A", 9.0, Navy), new Point(18.2, 14.8));

        var arrowPen = FrozenPen(BrandBlue, 1.8);
        context.DrawLine(arrowPen, new Point(20.5, 7.5), new Point(25.5, 11.5));
        context.DrawLine(arrowPen, new Point(25.5, 11.5), new Point(21.5, 11.8));
        context.DrawLine(arrowPen, new Point(25.5, 11.5), new Point(24.8, 7.8));
    }

    private static void DrawNote(DrawingContext context)
    {
        var pen = FrozenPen(Navy, 1.7);
        context.DrawRoundedRectangle(BrandBlueSoft, null, new Rect(8, 7, 16, 4), 1.5, 1.5);
        context.DrawRoundedRectangle(null, pen, new Rect(6, 4.5, 20, 23), 2.5, 2.5);
        context.DrawLine(FrozenPen(BrandBlue, 1.8), new Point(9.5, 9), new Point(19, 9));
        context.DrawLine(pen, new Point(9.5, 14), new Point(22.5, 14));
        context.DrawLine(pen, new Point(9.5, 18.5), new Point(22.5, 18.5));
        context.DrawLine(FrozenPen(BrandBlue, 1.8), new Point(9.5, 23), new Point(18, 23));
    }

    private static void DrawTable(DrawingContext context)
    {
        var pen = FrozenPen(Navy, 1.6);
        context.DrawRoundedRectangle(BrandBlueSoft, null, new Rect(5.5, 6.5, 21, 6), 2, 2);
        context.DrawRoundedRectangle(null, pen, new Rect(5.5, 6.5, 21, 19), 2.5, 2.5);
        context.DrawLine(pen, new Point(5.5, 12.5), new Point(26.5, 12.5));
        context.DrawLine(pen, new Point(5.5, 19), new Point(26.5, 19));
        context.DrawLine(pen, new Point(12.5, 6.5), new Point(12.5, 25.5));
        context.DrawLine(pen, new Point(19.5, 6.5), new Point(19.5, 25.5));
        context.DrawRoundedRectangle(BrandBlue, null, new Rect(14, 14, 4.2, 3.6), 0.8, 0.8);
    }

    private static void DrawHistory(DrawingContext context)
    {
        // 时钟圆环 + 逆时针回溯箭头 + 指针，直观传达“历史记录与单条撤销”
        var ringPen = FrozenPen(Navy, 1.8);
        var accentPen = FrozenPen(BrandBlue, 1.9);
        context.DrawEllipse(BrandBlueSoft, ringPen, new Point(16.8, 16.4), 8.6, 8.6);
        // 左侧小回溯箭头
        context.DrawLine(accentPen, new Point(6.0, 12.0), new Point(8.4, 15.8));
        context.DrawLine(accentPen, new Point(11.6, 13.4), new Point(8.4, 15.8));
        // 时针与分针
        context.DrawLine(accentPen, new Point(16.8, 16.4), new Point(16.8, 11.4));
        context.DrawLine(ringPen, new Point(16.8, 16.4), new Point(21.2, 18.6));
        context.DrawEllipse(BrandBlue, null, new Point(16.8, 16.4), 1.4, 1.4);
    }

    private static void DrawScale(DrawingContext context)
    {
        // 大 A + 纵横缩放双箭头，直观表示“字高与宽度缩放调节”
        context.DrawRoundedRectangle(BrandBlueSoft, null, new Rect(4.5, 5.5, 16, 15.5), 3, 3);
        context.DrawText(Text("A", 13.5, Navy, FontWeights.Bold), new Point(7.6, 4.6));

        // 右侧竖向字高双箭头
        var arrowPen = FrozenPen(BrandBlue, 1.7);
        context.DrawLine(arrowPen, new Point(24.5, 6.5), new Point(24.5, 19.5));
        context.DrawLine(arrowPen, new Point(22.5, 8.8), new Point(24.5, 6.5));
        context.DrawLine(arrowPen, new Point(26.5, 8.8), new Point(24.5, 6.5));
        context.DrawLine(arrowPen, new Point(22.5, 17.2), new Point(24.5, 19.5));
        context.DrawLine(arrowPen, new Point(26.5, 17.2), new Point(24.5, 19.5));

        // 底部横向缩放双箭头
        var widthPen = FrozenPen(Emerald, 1.7);
        context.DrawLine(widthPen, new Point(6.5, 25.0), new Point(21.5, 25.0));
        context.DrawLine(widthPen, new Point(8.8, 23.0), new Point(6.5, 25.0));
        context.DrawLine(widthPen, new Point(8.8, 27.0), new Point(6.5, 25.0));
        context.DrawLine(widthPen, new Point(19.2, 23.0), new Point(21.5, 25.0));
        context.DrawLine(widthPen, new Point(19.2, 27.0), new Point(21.5, 25.0));
    }

    private static void DrawCancel(DrawingContext context)
    {
        var ringPen = FrozenPen(DangerRed, 1.9);
        context.DrawEllipse(DangerSoft, ringPen, new Point(16, 16), 9.5, 9.5);
        context.DrawRoundedRectangle(DangerRed, null, new Rect(12.2, 12.2, 7.6, 7.6), 1.6, 1.6);
    }

    private static void DrawSettings(DrawingContext context)
    {
        var pen = FrozenPen(Navy, 2.0);
        context.DrawEllipse(BrandBlueSoft, pen, new Point(16, 16), 4.6, 4.6);
        for (var i = 0; i < 8; i++)
        {
            var angle = i * Math.PI / 4;
            var x1 = 16 + Math.Cos(angle) * 7.2;
            var y1 = 16 + Math.Sin(angle) * 7.2;
            var x2 = 16 + Math.Cos(angle) * 10.2;
            var y2 = 16 + Math.Sin(angle) * 10.2;
            context.DrawLine(pen, new Point(x1, y1), new Point(x2, y2));
        }
        context.DrawEllipse(BrandBlue, null, new Point(16, 16), 2.1, 2.1);
    }

    private static void DrawGlossary(DrawingContext context)
    {
        var pen = FrozenPen(Navy, 1.7);
        context.DrawRoundedRectangle(BrandBlueSoft, pen, new Rect(6.5, 5, 19, 22), 2.5, 2.5);
        context.DrawLine(FrozenPen(BrandBlue, 2.2), new Point(10.5, 5), new Point(10.5, 27));
        context.DrawLine(pen, new Point(13.5, 11), new Point(22, 11));
        context.DrawLine(pen, new Point(13.5, 16), new Point(22, 16));
        context.DrawLine(pen, new Point(13.5, 21), new Point(19.5, 21));
    }

    private static void DrawLog(DrawingContext context)
    {
        var pen = FrozenPen(Slate, 1.7);
        context.DrawRoundedRectangle(null, pen, new Rect(7, 4.5, 18, 23), 2.5, 2.5);
        context.DrawLine(pen, new Point(11, 10.5), new Point(21, 10.5));
        context.DrawLine(pen, new Point(11, 15.5), new Point(21, 15.5));
        context.DrawLine(pen, new Point(11, 20.5), new Point(17, 20.5));
        context.DrawEllipse(BrandBlue, null, new Point(22.5, 22.5), 4.2, 4.2);
        var check = FrozenPen(Surface, 1.6);
        context.DrawLine(check, new Point(20.6, 22.6), new Point(22.0, 24.0));
        context.DrawLine(check, new Point(22.0, 24.0), new Point(24.5, 21.0));
    }

    private static void DrawAbout(DrawingContext context)
    {
        context.DrawEllipse(BrandBlue, null, new Point(16, 16), 10.2, 10.2);
        context.DrawEllipse(Surface, null, new Point(16, 10.8), 1.4, 1.4);
        context.DrawLine(FrozenPen(Surface, 2.4), new Point(16, 14.5), new Point(16, 21.8));
    }

    private static void DrawBatch(DrawingContext context)
    {
        // 层叠多图纸 + 右下闪电/批处理徽标
        var backPen = FrozenPen(Slate, 1.4);
        var mainPen = FrozenPen(Navy, 1.7);
        context.DrawRoundedRectangle(Surface, backPen, new Rect(9.5, 4.5, 16.5, 17.5), 2.2, 2.2);
        context.DrawRoundedRectangle(BrandBlueSoft, mainPen, new Rect(5.5, 8.0, 16.5, 18.0), 2.2, 2.2);
        context.DrawLine(FrozenPen(BrandBlue, 1.7), new Point(8.5, 12.8), new Point(18.5, 12.8));
        context.DrawLine(mainPen, new Point(8.5, 17.2), new Point(17.5, 17.2));
        context.DrawLine(mainPen, new Point(8.5, 21.4), new Point(15.0, 21.4));

        context.DrawEllipse(Emerald, null, new Point(23.2, 22.8), 4.6, 4.6);
        var checkPen = FrozenPen(Surface, 1.6);
        context.DrawLine(checkPen, new Point(21.1, 22.8), new Point(22.6, 24.4));
        context.DrawLine(checkPen, new Point(22.6, 24.4), new Point(25.4, 21.1));
    }

    private static void DrawLayer(DrawingContext context)
    {
        // 上下双语叠层菱形切片（蓝层 + 绿层）
        var topGeo = new StreamGeometry();
        using (var g = topGeo.Open())
        {
            g.BeginFigure(new Point(16, 5.5), isFilled: true, isClosed: true);
            g.LineTo(new Point(26.5, 11.2), isStroked: true, isSmoothJoin: true);
            g.LineTo(new Point(16, 16.8), isStroked: true, isSmoothJoin: true);
            g.LineTo(new Point(5.5, 11.2), isStroked: true, isSmoothJoin: true);
        }
        topGeo.Freeze();

        var botGeo = new StreamGeometry();
        using (var g = botGeo.Open())
        {
            g.BeginFigure(new Point(5.5, 17.6), isFilled: true, isClosed: true);
            g.LineTo(new Point(16, 23.2), isStroked: true, isSmoothJoin: true);
            g.LineTo(new Point(26.5, 17.6), isStroked: true, isSmoothJoin: true);
            g.LineTo(new Point(16, 12.8), isStroked: true, isSmoothJoin: true);
        }
        botGeo.Freeze();

        context.DrawGeometry(EmeraldSoft, FrozenPen(Emerald, 1.7), botGeo);
        context.DrawGeometry(BrandBlueSoft, FrozenPen(BrandBlue, 1.8), topGeo);
    }

    private static void DrawQa(DrawingContext context)
    {
        // 质检雷达圆环 + 对勾
        var ringPen = FrozenPen(Navy, 1.8);
        context.DrawEllipse(BrandBlueSoft, ringPen, new Point(14.6, 14.6), 8.2, 8.2);
        context.DrawLine(ringPen, new Point(20.6, 20.6), new Point(26.2, 26.2));
        var checkPen = FrozenPen(Emerald, 2.0);
        context.DrawLine(checkPen, new Point(11.2, 14.8), new Point(13.8, 17.4));
        context.DrawLine(checkPen, new Point(13.8, 17.4), new Point(18.4, 12.2));
    }

    private static void DrawTranslationMemory(DrawingContext context)
    {
        // 持久记忆库圆筒叠层
        var pen = FrozenPen(Navy, 1.7);
        context.DrawRoundedRectangle(BrandBlueSoft, pen, new Rect(6.5, 6.5, 19, 19), 4.0, 4.0);
        context.DrawEllipse(Surface, FrozenPen(BrandBlue, 1.7), new Point(16, 9.5), 9.2, 3.0);
        context.DrawLine(FrozenPen(BrandBlue, 1.6), new Point(9.5, 15.8), new Point(22.5, 15.8));
        context.DrawLine(FrozenPen(Emerald, 1.6), new Point(9.5, 20.5), new Point(22.5, 20.5));
    }

    private static FormattedText Text(string value, double size, Brush brush, FontWeight? weight = null)
    {
        var typeface = new Typeface(
            new FontFamily("Microsoft YaHei UI"),
            FontStyles.Normal,
            weight ?? FontWeights.SemiBold,
            FontStretches.Normal);
#if LEGACY_AUTOCAD
#pragma warning disable CS0618
        // 兼容老版 .NET Framework 4.6–4.8（矢量 DrawingGroup 内与分辨率无关）
        return new FormattedText(
            value,
            System.Globalization.CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            typeface,
            size,
            brush);
#pragma warning restore CS0618
#else
        return new FormattedText(
            value,
            System.Globalization.CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            typeface,
            size,
            brush,
            1.0);
#endif
    }

    private static SolidColorBrush FrozenBrush(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    private static Pen FrozenPen(Brush brush, double thickness)
    {
        var pen = new Pen(brush, thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        pen.Freeze();
        return pen;
    }
}
