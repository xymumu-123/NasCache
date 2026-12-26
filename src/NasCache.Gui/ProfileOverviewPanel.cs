using System.Drawing.Drawing2D;
using NasCache.Core;

namespace NasCache.Gui;

/// <summary>
/// 访问画像概览面板：顶部 KPI 卡片，下方三段（块利用率与分布、读取请求直方图与读取模式、块大小建议）。
/// 全部用 GDI+ / TextRenderer 自绘，不引入额外依赖。
/// 所有行高、坐标、条宽与间距均按当前 DPI 系数与实测字高计算，兼容 100%–200%+ 缩放。
/// </summary>
public sealed class ProfileOverviewPanel : Control
{
    private static readonly Color CText = Color.FromArgb(31, 35, 41);
    private static readonly Color CMuted = Color.FromArgb(107, 114, 128);
    private static readonly Color CAccent = Color.FromArgb(31, 111, 181);
    private static readonly Color CBorder = Color.FromArgb(216, 221, 228);
    private static readonly Color CCardBg = Color.FromArgb(247, 249, 252);
    private static readonly Color CCardBorder = Color.FromArgb(228, 232, 238);
    private static readonly Color CTrack = Color.FromArgb(233, 237, 242);
    private static readonly Color CBarNormal = Color.FromArgb(158, 194, 232);
    private static readonly Color CRed = Color.FromArgb(214, 84, 84);
    private static readonly Color COrange = Color.FromArgb(224, 148, 42);
    private static readonly Color CBlue = Color.FromArgb(74, 134, 209);
    private static readonly Color CGreen = Color.FromArgb(64, 158, 106);

    private static readonly string[] DistLabels = { "<25%", "25~50%", "50~80%", "≥80%" };
    private static readonly Color[] DistColors = { CRed, COrange, CBlue, CGreen };
    private static readonly string[] BucketLabels = { "≤4K", "4-16K", "16-64K", "64-256K", "256K-1M", ">1M" };

    private readonly Font _fontTiny = new("Microsoft YaHei UI", 7.5F);
    private readonly Font _fontTinyBold = new("Microsoft YaHei UI", 7.5F, FontStyle.Bold);
    private readonly Font _fontSmall = new("Microsoft YaHei UI", 8.25F);
    private readonly Font _fontSmallBold = new("Microsoft YaHei UI", 8.25F, FontStyle.Bold);
    private readonly Font _fontNormal = new("Microsoft YaHei UI", 9F);
    private readonly Font _fontNormalBold = new("Microsoft YaHei UI", 9F, FontStyle.Bold);
    private readonly Font _fontKpi = new("Microsoft YaHei UI", 10F, FontStyle.Bold);
    private readonly Font _fontBig = new("Microsoft YaHei UI", 17F, FontStyle.Bold);

    private ProfileDimensionView? _view;
    private string _scopeLabel = "";
    private string _placeholder = "挂载并产生真实读取后，这里显示读取参数、块缓存利用率与块大小建议。";

    /// <summary>测试用 DPI 几何系数覆盖；为空时按当前控件 DeviceDpi 计算。</summary>
    internal float? DpiScaleOverride { get; set; }

    private float DpiScale => DpiScaleOverride ?? Math.Max(1f, DeviceDpi / 96f);

    public ProfileOverviewPanel()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Color.White;
        AutoSize = true;
        MinimumSize = Size.Empty;
        Height = DpiScalePixel(248);
    }

    private int DpiScalePixel(float px) => Math.Max(1, (int)Math.Round(px * DpiScale));

    public void ShowPlaceholder(string message)
    {
        _view = null;
        _scopeLabel = "";
        _placeholder = message;
        Invalidate();
        Parent?.PerformLayout();
    }

    public void ShowData(ProfileDimensionView view, string scopeLabel)
    {
        _view = view;
        _scopeLabel = scopeLabel;
        Invalidate();
        Parent?.PerformLayout();
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        var w = proposedSize.Width > 0 ? proposedSize.Width : (Width > 0 ? Width : DpiScalePixel(855));
        if (IsHandleCreated)
        {
            try
            {
                using var g = CreateGraphics();
                if (_view == null)
                {
                    var msgH = MeasureWrappedH(g, _placeholder, _fontNormal, Math.Max(40, w - DpiScalePixel(44)));
                    return new Size(w, Math.Max(DpiScalePixel(96), msgH + DpiScalePixel(36)));
                }
                return new Size(w, ComputeLayout(g, w).TotalHeight);
            }
            catch
            {
                // 句柄尚未完全就绪时退回到估算值
            }
        }
        return new Size(w, _view == null ? DpiScalePixel(104) : EstimatePreferredHeight());
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _fontTiny.Dispose();
            _fontTinyBold.Dispose();
            _fontSmall.Dispose();
            _fontSmallBold.Dispose();
            _fontNormal.Dispose();
            _fontNormalBold.Dispose();
            _fontKpi.Dispose();
            _fontBig.Dispose();
        }
        base.Dispose(disposing);
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        Invalidate();
        PerformLayout();
        Parent?.PerformLayout();
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        Invalidate();
        Parent?.PerformLayout();
    }

    private static int MeasureH(Graphics g, string text, Font font)
    {
        return TextRenderer.MeasureText(g, text, font, new Size(int.MaxValue, int.MaxValue),
            TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Height;
    }

    private static int MeasureW(Graphics g, string text, Font font)
    {
        return TextRenderer.MeasureText(g, text, font, new Size(int.MaxValue, int.MaxValue),
            TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width;
    }

    private static Size MeasureSize(Graphics g, string text, Font font)
    {
        return TextRenderer.MeasureText(g, text, font, new Size(int.MaxValue, int.MaxValue),
            TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
    }

    private static int MeasureWrappedH(Graphics g, string text, Font font, int maxWidth)
    {
        if (string.IsNullOrEmpty(text)) return MeasureH(g, "国Ag", font);
        var size = TextRenderer.MeasureText(g, text, font, new Size(Math.Max(10, maxWidth), int.MaxValue),
            TextFormatFlags.WordBreak | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        return size.Height;
    }

    private sealed record LayoutInfo(
        int Pad,
        int InnerW,
        int KpiTop,
        int KpiH,
        int KpiLabelBoxH,
        int KpiValBoxH,
        int ContentTop,
        int ColGap,
        int Col1W,
        int Col2W,
        int Col3W,
        int HeaderH,
        int BigRowH,
        int TickLabelH,
        int GaugeBarH,
        int SmallRowH,
        int DistBarH,
        int LegendRowH,
        int CountBandH,
        int BarsAreaH,
        int BucketLabelBoxH,
        int ModeBarH,
        int AdviceHeadBoxH,
        int AdviceTitleRowH,
        int AdviceChipH,
        int TotalHeight);

    private LayoutInfo ComputeLayout(Graphics g, int totalWidth)
    {
        int S(int v) => DpiScalePixel(v);
        var pad = S(10);

        var tinyH = MeasureH(g, "国Ag", _fontTiny);
        var tinyBoldH = MeasureH(g, "国Ag", _fontTinyBold);
        var smallH = MeasureH(g, "国Ag", _fontSmall);
        var smallBoldH = MeasureH(g, "国Ag", _fontSmallBold);
        var normalBoldH = MeasureH(g, "国Ag", _fontNormalBold);
        var kpiTextH = MeasureH(g, "国Ag", _fontKpi);
        var bigH = MeasureH(g, "100.0%", _fontBig);

        // KPI 卡片：标题、数值各给实测字高 + 余量，垂直间距按 DPI 缩放
        int kpiLabelBoxH = smallH + S(3);
        int kpiValBoxH = kpiTextH + S(4);
        int kpiH = S(8) + kpiLabelBoxH + S(2) + kpiValBoxH + S(8);
        int kpiTop = pad;
        int contentTop = kpiTop + kpiH + S(10);

        int innerW = Math.Max(60, totalWidth - pad * 2);
        int colGap = S(14);
        int col1W = (int)Math.Round(innerW * 0.33);
        int col2W = (int)Math.Round(innerW * 0.35);

        int headerH = Math.Max(smallBoldH, tinyH) + S(5);
        int smallRowH = smallH + S(4);
        int tickLabelH = tinyH + S(2);
        int gaugeBarH = S(14);
        int bigRowH = Math.Max(bigH + S(6), tickLabelH + S(3) + gaugeBarH + S(2));

        int distBarH = S(14);
        int legendRowH = smallH + S(5);

        int col1Bottom = contentTop
            + headerH
            + bigRowH
            + S(5) + smallRowH
            + S(10) + headerH
            + S(2) + distBarH
            + S(8) + legendRowH * 2;

        int countBandH = tinyH + S(2);
        int barsAreaH = S(36);
        int bucketLabelBoxH = tinyH + S(3);
        int modeBarH = S(10);
        int capY = contentTop + headerH + countBandH + S(4) + barsAreaH + S(3) + bucketLabelBoxH + S(5);
        int modeHeaderY = capY + smallRowH + S(10);
        int modeBarY = modeHeaderY + headerH + S(3);
        int col2Bottom = modeBarY + modeBarH;

        int adviceTitleRowH = Math.Max(smallBoldH, tinyBoldH) + S(11);
        int adviceHeadBoxH = normalBoldH + S(5);
        int adviceChipH = tinyBoldH + S(8);
        int col3W = Math.Max(40, innerW - col1W - col2W - colGap * 2);
        string msg = _view?.Advice.Message ?? "挂载并产生真实读取后显示块大小建议。";
        int msgW = Math.Max(20, col3W - S(28));
        int msgH = MeasureWrappedH(g, msg, _fontSmall, msgW);
        int adviceNeededH = adviceTitleRowH + adviceHeadBoxH + S(5) + msgH + S(12);

        int contentBottom = Math.Max(col1Bottom, Math.Max(col2Bottom, contentTop + adviceNeededH));
        int totalHeight = contentBottom + pad + S(4);

        return new LayoutInfo(pad, innerW, kpiTop, kpiH, kpiLabelBoxH, kpiValBoxH, contentTop,
            colGap, col1W, col2W, col3W, headerH, bigRowH, tickLabelH, gaugeBarH, smallRowH,
            distBarH, legendRowH, countBandH, barsAreaH, bucketLabelBoxH, modeBarH, adviceHeadBoxH,
            adviceTitleRowH, adviceChipH, totalHeight);
    }

    private int EstimatePreferredHeight()
    {
        var pad = DpiScalePixel(10);
        var kpiH = DpiScalePixel(64);
        return pad + kpiH + DpiScalePixel(10) + DpiScalePixel(160) + pad;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.White);

        var width = ClientSize.Width;
        var height = ClientSize.Height;
        if (width < 40 || height < 20) return;

        using (var border = new Pen(CBorder))
            g.DrawRectangle(border, 0, 0, width - 1, height - 1);

        var pad = (int)Math.Round(10 * DpiScale);
        var view = _view;
        if (view == null)
        {
            var rect = new Rectangle(pad + pad / 2, pad, width - pad * 3, height - pad * 2);
            TextRenderer.DrawText(g, _placeholder, _fontNormal, rect, CMuted,
                TextFormatFlags.WordBreak | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            return;
        }

        var l = ComputeLayout(g, width);
        var innerW = l.InnerW;
        var col1W = l.Col1W;
        var col2W = l.Col2W;

        // ---------- 顶部 KPI 卡片 ----------
        double[] weights = { 0.21, 0.11, 0.12, 0.28, 0.28 };
        int kpiGap = Math.Max(1, (int)Math.Round(8 * DpiScale));
        var cards = new (string Label, string Value)[]
        {
            (string.IsNullOrEmpty(_scopeLabel) ? "范围" : _scopeLabel, $"文件 {view.MatchingFiles}/{view.TotalFiles}"),
            ("块记录", view.MatchingBlocks.ToString("N0")),
            ("打开次数", view.OpenCount.ToString("N0")),
            ("读取", $"{view.ReadOps:N0} 次 · {CacheStatsSnapshot.FormatSize(view.ReadBytes)}"),
            ("最后读取", BlockSizeAdvisor.FormatTime(view.LastReadSec)),
        };
        int cardAvail = Math.Max(0, innerW - kpiGap * 4);
        int cardX = l.Pad;
        for (var i = 0; i < cards.Length; i++)
        {
            var w = i == cards.Length - 1
                ? l.Pad + innerW - cardX
                : (int)Math.Round(cardAvail * weights[i]);
            w = Math.Max(1, w);
            var x = cardX;
            cardX += w + kpiGap;
            var card = new Rectangle(x, l.KpiTop, w, l.KpiH);
            FillRounded(g, card, 4 * DpiScale, CCardBg);
            DrawRounded(g, card, 4 * DpiScale, CCardBorder);

            var labelY = l.KpiTop + DpiScalePixel(8);
            TextRenderer.DrawText(g, cards[i].Label, _fontSmall,
                new Rectangle(x + DpiScalePixel(8), labelY, Math.Max(4, w - DpiScalePixel(16)), l.KpiLabelBoxH), CMuted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            var valueY = labelY + l.KpiLabelBoxH + DpiScalePixel(2);
            TextRenderer.DrawText(g, cards[i].Value, _fontKpi,
                new Rectangle(x + DpiScalePixel(8), valueY, Math.Max(4, w - DpiScalePixel(16)), l.KpiValBoxH), CText,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        }

        // ---------- 下方三栏 ----------
        var contentH = Math.Max(20, height - l.ContentTop - l.Pad);
        var x1 = l.Pad;
        var x2 = x1 + col1W + l.ColGap;
        var x3 = x2 + col2W + l.ColGap;
        var actualCol3W = Math.Max(20, x1 + innerW - x3);

        using (var divider = new Pen(Color.FromArgb(236, 239, 243)))
        {
            var d1 = x1 + col1W + l.ColGap / 2;
            var d2 = x2 + col2W + l.ColGap / 2;
            g.DrawLine(divider, d1, l.ContentTop + 2, d1, l.ContentTop + contentH - 2);
            g.DrawLine(divider, d2, l.ContentTop + 2, d2, l.ContentTop + contentH - 2);
        }

        var threshold = view.Advice.UtilizationThreshold > 0 && view.Advice.UtilizationThreshold < 1
            ? view.Advice.UtilizationThreshold : 0.30;
        DrawUtilizationSection(g, view.Utilization, threshold, x1, l.ContentTop, col1W, l, contentH);
        DrawRequestSection(g, view.Utilization, view.Advice, x2, l.ContentTop, col2W, l);
        DrawAdviceSection(g, view.Advice, threshold, new Rectangle(x3, l.ContentTop, actualCol3W, contentH), l);
    }

    private void DrawUtilizationSection(Graphics g, UtilizationStats util, double threshold, int x, int y, int width,
        LayoutInfo l, int contentH)
    {
        var hasSamples = util.SampleBlocks > 0;
        DrawSectionHeader(g, "块缓存利用率", "按块字节加权", x, y, width, l.HeaderH);

        var gaugeTop = y + l.HeaderH;
        var gaugeColor = hasSamples ? GaugeColor(util.WeightedUtilization, threshold) : Color.FromArgb(160, 166, 176);
        var pct = hasSamples ? util.WeightedUtilization.ToString("P1") : "—";
        var pctColW = Math.Min((int)(width * 0.48), Math.Max(DpiScalePixel(88), MeasureW(g, "100.0%", _fontBig) + DpiScalePixel(6)));
        var pctRect = new Rectangle(x, gaugeTop, pctColW, l.BigRowH);
        TextRenderer.DrawText(g, pct, _fontBig, pctRect, gaugeColor,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);

        var barX = x + pctColW + DpiScalePixel(6);
        var barW = Math.Max(4, x + width - barX);
        var barGroupH = l.TickLabelH + DpiScalePixel(3) + l.GaugeBarH;
        var barGroupY = gaugeTop + Math.Max(0, (l.BigRowH - barGroupH) / 2);
        var barY = barGroupY + l.TickLabelH + DpiScalePixel(3);
        var bar = new Rectangle(barX, barY, barW, l.GaugeBarH);
        FillRounded(g, bar, 4 * DpiScale, CTrack);

        if (hasSamples && util.WeightedUtilization > 0)
        {
            var ratio = Math.Clamp(util.WeightedUtilization, 0, 1);
            var fillW = (int)Math.Round(barW * ratio);
            if (fillW < 3) fillW = 3;
            using var clip = RoundedRect(bar, 4 * DpiScale);
            var state = g.Save();
            g.SetClip(clip);
            using var fill = new SolidBrush(gaugeColor);
            g.FillRectangle(fill, barX, barY, fillW, l.GaugeBarH);
            g.Restore(state);
        }

        var tickX = barX + (int)Math.Round(barW * Math.Clamp(threshold, 0, 1));
        using (var tick = new Pen(Color.FromArgb(88, 98, 110), Math.Max(1F, 1.4F * DpiScale)))
            g.DrawLine(tick, tickX, barY - DpiScalePixel(2), tickX, barY + l.GaugeBarH + DpiScalePixel(2));
        var tickText = $"阈值 {threshold:P0}";
        var tickTextX = Math.Min(tickX + DpiScalePixel(3), x + width - DpiScalePixel(58));
        tickTextX = Math.Max(x, tickTextX);
        TextRenderer.DrawText(g, tickText, _fontTiny,
            new Rectangle(tickTextX, barGroupY, Math.Max(10, x + width - tickTextX), l.TickLabelH), CMuted,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);

        var caption = hasSamples
            ? $"有效覆盖 {CacheStatsSnapshot.FormatSize(util.UsefulBytes)} / 样本 {util.SampleBlocks:N0} 块 · {CacheStatsSnapshot.FormatSize(util.SampleBytes)}"
            : "暂无块样本：整文件缓存的小文件不参与块利用率";
        var captionY = gaugeTop + l.BigRowH + DpiScalePixel(5);
        TextRenderer.DrawText(g, caption, _fontSmall, new Rectangle(x, captionY, width, l.SmallRowH), CMuted,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);

        var distHeaderY = captionY + l.SmallRowH + DpiScalePixel(10);
        var total = 0;
        foreach (var c in util.UtilizationDistribution) total += c;
        DrawSectionHeader(g, "利用率分布", $"共 {total:N0} 块", x, distHeaderY, width, l.HeaderH);

        var distBar = new Rectangle(x, distHeaderY + l.HeaderH + DpiScalePixel(2), width, l.DistBarH);
        FillRounded(g, distBar, 3 * DpiScale, CTrack);
        if (total > 0)
        {
            using var clip = RoundedRect(distBar, 3 * DpiScale);
            var state = g.Save();
            g.SetClip(clip);
            var pos = x;
            var acc = 0.0;
            for (var i = 0; i < 4; i++)
            {
                var count = i < util.UtilizationDistribution.Length ? util.UtilizationDistribution[i] : 0;
                acc += (double)count / total;
                var end = i == 3 ? x + width : x + (int)Math.Round(width * acc);
                var segW = end - pos;
                if (count > 0 && segW > 0)
                {
                    using var brush = new SolidBrush(DistColors[i]);
                    g.FillRectangle(brush, pos, distBar.Y, segW, distBar.Height);
                }
                pos = end;
            }
            g.Restore(state);
        }

        var legendY = distBar.Bottom + DpiScalePixel(8);
        var colW = width / 2;
        var swatchSize = Math.Max(6, DpiScalePixel(8));
        for (var i = 0; i < 4; i++)
        {
            var count = i < util.UtilizationDistribution.Length ? util.UtilizationDistribution[i] : 0;
            var colIndex = i % 2;
            var lx = x + colIndex * colW;
            var ly = legendY + (i / 2) * l.LegendRowH;
            var swatchY = ly + Math.Max(0, (l.LegendRowH - swatchSize) / 2);
            using (var swatch = new SolidBrush(DistColors[i]))
                g.FillRectangle(swatch, lx, swatchY, swatchSize, swatchSize);
            var text = total > 0
                ? $"{DistLabels[i]} {count:N0} ({count * 100.0 / total:0.#}%)"
                : $"{DistLabels[i]} 0";
            var textX = lx + swatchSize + DpiScalePixel(5);
            var cellRight = colIndex == 0 ? x + colW - DpiScalePixel(4) : x + width;
            TextRenderer.DrawText(g, text, _fontSmall, new Rectangle(textX, ly, Math.Max(8, cellRight - textX), l.LegendRowH),
                total > 0 ? CText : CMuted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        }
    }

    private void DrawRequestSection(Graphics g, UtilizationStats util, BlockSizeAdvice advice, int x, int y, int width, LayoutInfo l)
    {
        long total = 0, max = 0;
        foreach (var c in util.RequestHistogram)
        {
            total += c;
            if (c > max) max = c;
        }

        DrawSectionHeader(g, "读取请求分布", $"共 {total:N0} 次", x, y, width, l.HeaderH);

        var barsTop = y + l.HeaderH + l.CountBandH + DpiScalePixel(4);
        var barsBottom = barsTop + l.BarsAreaH;
        var labelsY = barsBottom + DpiScalePixel(3);
        var commonBucket = CommonBucketOf(util.RequestHistogram, total);

        for (var i = 0; i < 6; i++)
        {
            var slotLeft = x + (int)Math.Round(width * i / 6.0);
            var slotRight = x + (int)Math.Round(width * (i + 1) / 6.0);
            var slotW = Math.Max(4, slotRight - slotLeft);
            var centerX = slotLeft + slotW / 2;
            var count = i < util.RequestHistogram.Length ? util.RequestHistogram[i] : 0;
            var isCommon = total > 0 && i == commonBucket;
            if (total > 0)
            {
                var bh = 0;
                if (count > 0 && max > 0)
                {
                    bh = (int)Math.Round(l.BarsAreaH * (double)count / max);
                    if (bh < 2) bh = 2;
                }
                var barW = Math.Clamp((int)Math.Round(slotW * 0.42), DpiScalePixel(6), DpiScalePixel(26));
                barW = Math.Min(barW, Math.Max(2, slotW - 2));
                if (bh > 0)
                {
                    var barRect = new RectangleF(centerX - barW / 2F, barsBottom - bh, barW, bh);
                    FillRounded(g, barRect, 2 * DpiScale, isCommon ? CAccent : CBarNormal);
                }
                TextRenderer.DrawText(g, count.ToString("N0"), isCommon ? _fontTinyBold : _fontTiny,
                    new Rectangle(slotLeft, barsBottom - bh - l.CountBandH - DpiScalePixel(1), slotW, l.CountBandH), isCommon ? CAccent : CMuted,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            }

            TextRenderer.DrawText(g, BucketLabels[i], isCommon ? _fontTinyBold : _fontTiny,
                new Rectangle(slotLeft, labelsY, slotW, l.BucketLabelBoxH), isCommon ? CAccent : CMuted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
        }

        if (total == 0)
        {
            TextRenderer.DrawText(g, "暂无读取样本", _fontSmall,
                new Rectangle(x, barsTop, width, barsBottom - barsTop), CMuted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }

        var cap = total > 0
            ? $"常见请求 {CacheStatsSnapshot.FormatSize(advice.CommonRequestBytes)} · 平均请求 {CacheStatsSnapshot.FormatSize(util.AverageRequestBytes)}"
            : "暂无读取样本";
        var capY = labelsY + l.BucketLabelBoxH + DpiScalePixel(5);
        TextRenderer.DrawText(g, cap, _fontSmall, new Rectangle(x, capY, width, l.SmallRowH), CMuted,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);

        var modeHeaderY = capY + l.SmallRowH + DpiScalePixel(10);
        DrawSectionHeader(g, "读取模式", $"顺序 {util.SequentialOps:N0} · 随机 {util.RandomOps:N0}", x, modeHeaderY, width, l.HeaderH);
        var modeBar = new Rectangle(x, modeHeaderY + l.HeaderH + DpiScalePixel(3), width, l.ModeBarH);
        FillRounded(g, modeBar, 4 * DpiScale, CTrack);
        var modeTotal = util.SequentialOps + util.RandomOps;
        if (modeTotal > 0)
        {
            using var clip = RoundedRect(modeBar, 4 * DpiScale);
            var state = g.Save();
            g.SetClip(clip);
            var seqW = (int)Math.Round(width * (double)util.SequentialOps / modeTotal);
            using var seqBrush = new SolidBrush(CBlue);
            g.FillRectangle(seqBrush, x, modeBar.Y, seqW, modeBar.Height);
            using var rndBrush = new SolidBrush(Color.FromArgb(198, 205, 214));
            g.FillRectangle(rndBrush, x + seqW, modeBar.Y, width - seqW, modeBar.Height);
            g.Restore(state);
        }
    }

    private void DrawAdviceSection(Graphics g, BlockSizeAdvice advice, double threshold, Rectangle card, LayoutInfo l)
    {
        var (accent, bg, chip) = AdviceStyle(advice, threshold);
        FillRounded(g, card, 5 * DpiScale, bg);
        DrawRounded(g, card, 5 * DpiScale, Color.FromArgb(226, 230, 236));
        FillRounded(g, new RectangleF(card.X + 1, card.Y + 1, Math.Max(2, DpiScalePixel(4)), Math.Max(1, card.Height - 2)), 2 * DpiScale, accent);

        var chipSize = MeasureSize(g, chip, _fontTinyBold);
        var chipW = chipSize.Width + DpiScalePixel(18);
        var chipH = l.AdviceChipH;
        var padLeft = card.X + DpiScalePixel(14);
        var chipX = Math.Max(padLeft + DpiScalePixel(20), card.Right - DpiScalePixel(10) - chipW);
        var chipY = card.Y + DpiScalePixel(7);
        FillRounded(g, new Rectangle(chipX, chipY, chipW, chipH), chipH / 2f, accent);
        TextRenderer.DrawText(g, chip, _fontTinyBold, new Rectangle(chipX, chipY, chipW, chipH), Color.White,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);

        TextRenderer.DrawText(g, "块大小建议", _fontSmallBold,
            new Rectangle(padLeft, card.Y + DpiScalePixel(7), Math.Max(10, chipX - DpiScalePixel(6) - padLeft), Math.Max(10, chipH)), CText,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);

        var headY = card.Y + l.AdviceTitleRowH;
        var head = advice.SuggestedBlockSizeKb is { } suggested
            ? $"当前 {advice.CurrentBlockSizeKb} KB  →  建议 {suggested} KB"
            : $"当前块大小 {advice.CurrentBlockSizeKb} KB";
        TextRenderer.DrawText(g, head, _fontNormalBold, new Rectangle(padLeft, headY, Math.Max(10, card.Right - DpiScalePixel(12) - padLeft), l.AdviceHeadBoxH), CText,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);

        var msgY = headY + l.AdviceHeadBoxH + DpiScalePixel(5);
        var msgRect = new Rectangle(padLeft, msgY, Math.Max(10, card.Right - DpiScalePixel(14) - padLeft), Math.Max(10, card.Bottom - DpiScalePixel(10) - msgY));
        TextRenderer.DrawText(g, advice.Message, _fontSmall, msgRect, Color.FromArgb(58, 64, 74),
            TextFormatFlags.WordBreak | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
    }

    private void DrawSectionHeader(Graphics g, string title, string right, int x, int y, int width, int headerH)
    {
        var rightW = MeasureW(g, right, _fontTiny);
        int rightRectW;
        if (rightW + DpiScalePixel(12) <= width / 2)
        {
            // 常规宽度：左半标题、右半说明，各占一半互不重叠
            rightRectW = Math.Max(8, width - width / 2);
        }
        else
        {
            // 右侧文字较宽时（如高分屏“顺序 … · 随机 …”），按实测宽度分配，左侧自动省略号截断
            rightRectW = Math.Min(Math.Max(8, width - DpiScalePixel(60)), rightW + DpiScalePixel(6));
        }
        var rightX = x + width - rightRectW;
        var titleW = Math.Max(8, rightX - x - DpiScalePixel(4));

        TextRenderer.DrawText(g, title, _fontSmallBold, new Rectangle(x, y, titleW, headerH), CText,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        TextRenderer.DrawText(g, right, _fontTiny, new Rectangle(rightX, y, rightRectW, headerH), CMuted,
            TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
    }

    private static (Color Accent, Color Bg, string Chip) AdviceStyle(BlockSizeAdvice advice, double threshold)
    {
        if (!advice.HasEnoughSamples)
            return (Color.FromArgb(122, 130, 145), Color.FromArgb(246, 247, 249), "样本不足");
        if (advice.SuggestedBlockSizeKb.HasValue)
            return (Color.FromArgb(200, 104, 16), Color.FromArgb(255, 247, 235), "建议调小");
        var u = advice.WeightedUtilization;
        if (u < threshold)
            return (Color.FromArgb(90, 116, 150), Color.FromArgb(243, 247, 251), "暂不调整");
        if (u < 0.60)
            return (Color.FromArgb(184, 128, 20), Color.FromArgb(255, 250, 240), "可继续观察");
        if (u < 0.80)
            return (Color.FromArgb(47, 143, 91), Color.FromArgb(241, 249, 244), "基本合适");
        return (Color.FromArgb(47, 143, 91), Color.FromArgb(241, 249, 244), "合适");
    }

    private static Color GaugeColor(double utilization, double threshold)
    {
        if (utilization < threshold) return CRed;
        if (utilization < 0.60) return COrange;
        if (utilization < 0.80) return CBlue;
        return CGreen;
    }

    private static int CommonBucketOf(long[] histogram, long total)
    {
        if (total <= 0) return -1;
        long cumulative = 0;
        for (var i = 0; i < ProfileHistogram.BucketCount; i++)
        {
            cumulative += i < histogram.Length ? histogram[i] : 0;
            if (cumulative * 2 >= total) return i;
        }
        return ProfileHistogram.BucketCount - 1;
    }

    private static GraphicsPath RoundedRect(RectangleF rect, float radius)
    {
        var path = new GraphicsPath();
        if (radius <= 0 || rect.Width <= 0 || rect.Height <= 0)
        {
            path.AddRectangle(rect);
            return path;
        }
        var d = Math.Min(radius * 2, Math.Min(rect.Width, rect.Height));
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static void FillRounded(Graphics g, RectangleF rect, float radius, Color color)
    {
        using var path = RoundedRect(rect, radius);
        using var brush = new SolidBrush(color);
        g.FillPath(brush, path);
    }

    private static void DrawRounded(Graphics g, RectangleF rect, float radius, Color color)
    {
        using var path = RoundedRect(rect, radius);
        using var pen = new Pen(color);
        g.DrawPath(pen, path);
    }
}
