using System.Drawing.Drawing2D;
using NasCache.Core;

namespace NasCache.Gui;

/// <summary>
/// 访问画像概览面板：顶部 KPI 卡片，下方三段（块利用率与分布、读取请求直方图与读取模式、块大小建议）。
/// 全部用 GDI+ 自绘，不引入额外依赖。只负责展示，所有数值来自 <see cref="ProfileDimensionView"/>。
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

    public ProfileOverviewPanel()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Color.White;
        Height = 212;
        MinimumSize = new Size(0, 212);
    }

    public void ShowPlaceholder(string message)
    {
        _view = null;
        _scopeLabel = "";
        _placeholder = message;
        Invalidate();
    }

    public void ShowData(ProfileDimensionView view, string scopeLabel)
    {
        _view = view;
        _scopeLabel = scopeLabel;
        Invalidate();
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

        var pad = 10;
        var view = _view;
        if (view == null)
        {
            var rect = new Rectangle(pad + 4, pad, width - pad * 2 - 8, height - pad * 2);
            TextRenderer.DrawText(g, _placeholder, _fontNormal, rect, CMuted,
                TextFormatFlags.WordBreak | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            return;
        }

        var util = view.Utilization;
        var advice = view.Advice;
        var innerW = width - pad * 2;

        // ---------- 顶部 KPI 卡片 ----------
        const int kpiTop = 10, kpiH = 46, kpiGap = 8;
        var cardAvail = innerW - kpiGap * 4;
        double[] weights = { 0.22, 0.10, 0.12, 0.28, 0.28 };
        var cards = new (string Label, string Value)[]
        {
            (string.IsNullOrEmpty(_scopeLabel) ? "范围" : _scopeLabel, $"文件 {view.MatchingFiles}/{view.TotalFiles}"),
            ("块记录", view.MatchingBlocks.ToString("N0")),
            ("打开次数", view.OpenCount.ToString("N0")),
            ("读取", $"{view.ReadOps:N0} 次 · {CacheStatsSnapshot.FormatSize(view.ReadBytes)}"),
            ("最后读取", BlockSizeAdvisor.FormatTime(view.LastReadSec)),
        };
        var cardX = pad;
        for (var i = 0; i < cards.Length; i++)
        {
            // 按权重依次累加，避免固定等宽时“读取/最后读取”被截断。
            var w = i == cards.Length - 1
                ? pad + innerW - cardX
                : (int)Math.Round(cardAvail * weights[i]);
            var x = cardX;
            cardX += w + kpiGap;
            var card = new Rectangle(x, kpiTop, w, kpiH);
            FillRounded(g, card, 4, CCardBg);
            DrawRounded(g, card, 4, CCardBorder);
            TextRenderer.DrawText(g, cards[i].Label, _fontSmall,
                new Rectangle(x + 8, kpiTop + 5, w - 16, 15), CMuted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            TextRenderer.DrawText(g, cards[i].Value, _fontKpi,
                new Rectangle(x + 8, kpiTop + 22, w - 16, 19), CText,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }

        // ---------- 下方三栏 ----------
        var contentTop = kpiTop + kpiH + 11;
        var contentH = height - contentTop - pad;
        if (contentH < 60) return;

        const int colGap = 12;
        var col1 = (int)Math.Round(innerW * 0.32);
        var col2 = (int)Math.Round(innerW * 0.34);
        var col3 = innerW - col1 - col2 - colGap * 2;
        var x1 = pad;
        var x2 = x1 + col1 + colGap;
        var x3 = x2 + col2 + colGap;

        using (var divider = new Pen(Color.FromArgb(236, 239, 243)))
        {
            g.DrawLine(divider, x1 + col1 + colGap / 2, contentTop + 4, x1 + col1 + colGap / 2, contentTop + contentH - 4);
            g.DrawLine(divider, x2 + col2 + colGap / 2, contentTop + 4, x2 + col2 + colGap / 2, contentTop + contentH - 4);
        }

        var threshold = advice.UtilizationThreshold > 0 && advice.UtilizationThreshold < 1 ? advice.UtilizationThreshold : 0.30;
        DrawUtilizationSection(g, util, threshold, x1, contentTop, col1);
        DrawRequestSection(g, util, advice, x2, contentTop, col2);
        DrawAdviceSection(g, advice, threshold, new Rectangle(x3, contentTop, col3, contentH));
    }

    private void DrawUtilizationSection(Graphics g, UtilizationStats util, double threshold, int x, int y, int width)
    {
        var hasSamples = util.SampleBlocks > 0;
        DrawSectionHeader(g, "块缓存利用率", "按块字节加权", x, y, width);

        var rowY = y + 18;
        var gaugeColor = hasSamples ? GaugeColor(util.WeightedUtilization, threshold) : Color.FromArgb(160, 166, 176);
        var pct = hasSamples ? util.WeightedUtilization.ToString("P1") : "—";
        TextRenderer.DrawText(g, pct, _fontBig, new Rectangle(x, rowY - 1, 98, 30), gaugeColor,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);

        var barX = x + 100;
        var barW = Math.Max(20, width - 100);
        var barY = rowY + 7;
        var barH = 13;
        var bar = new Rectangle(barX, barY, barW, barH);
        FillRounded(g, bar, 4, CTrack);

        if (hasSamples && util.WeightedUtilization > 0)
        {
            var ratio = Math.Clamp(util.WeightedUtilization, 0, 1);
            var fillW = (int)Math.Round(barW * ratio);
            if (fillW < 3) fillW = 3;
            using var clip = RoundedRect(bar, 4);
            var state = g.Save();
            g.SetClip(clip);
            using var fill = new SolidBrush(gaugeColor);
            g.FillRectangle(fill, barX, barY, fillW, barH);
            g.Restore(state);
        }

        // 阈值刻度线
        var tickX = barX + (int)Math.Round(barW * Math.Clamp(threshold, 0, 1));
        using (var tick = new Pen(Color.FromArgb(88, 98, 110), 1.4F))
            g.DrawLine(tick, tickX, barY - 3, tickX, barY + barH + 3);
        var tickText = $"阈值 {threshold:P0}";
        var tickTextX = Math.Min(tickX + 3, x + width - 58);
        TextRenderer.DrawText(g, tickText, _fontTiny, new Rectangle(tickTextX, barY - 12, 58, 12), CMuted,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

        var caption = hasSamples
            ? $"有效覆盖 {CacheStatsSnapshot.FormatSize(util.UsefulBytes)} / 样本 {util.SampleBlocks:N0} 块 · {CacheStatsSnapshot.FormatSize(util.SampleBytes)}"
            : "暂无块样本：整文件缓存的小文件不参与块利用率";
        TextRenderer.DrawText(g, caption, _fontSmall, new Rectangle(x, rowY + 30, width, 16), CMuted,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        // 利用率分布
        var distY = rowY + 50;
        var total = 0;
        foreach (var c in util.UtilizationDistribution) total += c;
        DrawSectionHeader(g, "利用率分布", $"共 {total:N0} 块", x, distY, width);

        var distBar = new Rectangle(x, distY + 17, width, 14);
        FillRounded(g, distBar, 3, CTrack);
        if (total > 0)
        {
            using var clip = RoundedRect(distBar, 3);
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

        var legendY = distBar.Bottom + 6;
        var colW = width / 2;
        for (var i = 0; i < 4; i++)
        {
            var count = i < util.UtilizationDistribution.Length ? util.UtilizationDistribution[i] : 0;
            var lx = x + (i % 2) * colW;
            var ly = legendY + (i / 2) * 15;
            using (var swatch = new SolidBrush(DistColors[i]))
                g.FillRectangle(swatch, lx, ly + 4, 8, 8);
            var text = total > 0
                ? $"{DistLabels[i]}  {count:N0} ({count * 100.0 / total:0.#}%)"
                : $"{DistLabels[i]}  0";
            TextRenderer.DrawText(g, text, _fontSmall, new Rectangle(lx + 12, ly, colW - 14, 15), total > 0 ? CText : CMuted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
    }

    private void DrawRequestSection(Graphics g, UtilizationStats util, BlockSizeAdvice advice, int x, int y, int width)
    {
        long total = 0, max = 0;
        foreach (var c in util.RequestHistogram)
        {
            total += c;
            if (c > max) max = c;
        }

        DrawSectionHeader(g, "读取请求分布", $"共 {total:N0} 次", x, y, width);

        var slot = Math.Max(24, width / 6);
        var barW = Math.Clamp((int)(slot * 0.42), 10, 24);
        const int chartTopOffset = 18;
        const int countH = 11;
        var chartTop = y + chartTopOffset;
        var barsTop = chartTop + countH;
        var barsBottom = y + 58;
        var maxBarH = Math.Max(8, barsBottom - barsTop);
        var labelsY = barsBottom + 2;
        var commonBucket = CommonBucketOf(util.RequestHistogram, total);

        for (var i = 0; i < 6; i++)
        {
            var count = i < util.RequestHistogram.Length ? util.RequestHistogram[i] : 0;
            var slotX = x + i * slot;
            var centerX = slotX + slot / 2;
            var isCommon = total > 0 && i == commonBucket;
            if (total > 0)
            {
                var bh = 0;
                if (count > 0 && max > 0)
                {
                    bh = (int)Math.Round(maxBarH * (double)count / max);
                    if (bh < 2) bh = 2;
                }
                if (bh > 0)
                {
                    var barRect = new RectangleF(centerX - barW / 2F, barsBottom - bh, barW, bh);
                    FillRounded(g, barRect, 2, isCommon ? CAccent : CBarNormal);
                }
                TextRenderer.DrawText(g, count.ToString("N0"), isCommon ? _fontTinyBold : _fontTiny,
                    new Rectangle(slotX, barsBottom - bh - countH - 1, slot, countH), isCommon ? CAccent : CMuted,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }

            TextRenderer.DrawText(g, BucketLabels[i], isCommon ? _fontTinyBold : _fontTiny,
                new Rectangle(slotX, labelsY, slot, 14), isCommon ? CAccent : CMuted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.Top | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        }

        if (total == 0)
        {
            TextRenderer.DrawText(g, "暂无读取样本", _fontSmall,
                new Rectangle(x, chartTop, width, barsBottom - chartTop), CMuted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }

        var cap = total > 0
            ? $"常见请求 {CacheStatsSnapshot.FormatSize(advice.CommonRequestBytes)} · 平均请求 {CacheStatsSnapshot.FormatSize(util.AverageRequestBytes)}"
            : "暂无读取样本";
        TextRenderer.DrawText(g, cap, _fontSmall, new Rectangle(x, labelsY + 16, width, 15), CMuted,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        // 读取模式
        var modeY = labelsY + 38;
        DrawSectionHeader(g, "读取模式", $"顺序 {util.SequentialOps:N0} · 随机 {util.RandomOps:N0}", x, modeY, width);
        var modeBar = new Rectangle(x, modeY + 18, width, 9);
        FillRounded(g, modeBar, 4, CTrack);
        var modeTotal = util.SequentialOps + util.RandomOps;
        if (modeTotal > 0)
        {
            using var clip = RoundedRect(modeBar, 4);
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

    private void DrawAdviceSection(Graphics g, BlockSizeAdvice advice, double threshold, Rectangle card)
    {
        var (accent, bg, chip) = AdviceStyle(advice, threshold);
        FillRounded(g, card, 5, bg);
        DrawRounded(g, card, 5, Color.FromArgb(226, 230, 236));
        FillRounded(g, new RectangleF(card.X + 1, card.Y + 1, 4, card.Height - 2), 2, accent);

        TextRenderer.DrawText(g, "块大小建议", _fontSmallBold, new Rectangle(card.X + 13, card.Y + 8, 110, 16), CText,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

        var chipSize = TextRenderer.MeasureText(chip, _fontTinyBold, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding);
        var chipW = chipSize.Width + 16;
        var chipRect = new Rectangle(card.Right - 10 - chipW, card.Y + 7, chipW, 18);
        FillRounded(g, chipRect, 9, accent);
        TextRenderer.DrawText(g, chip, _fontTinyBold, chipRect, Color.White,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

        var head = advice.SuggestedBlockSizeKb is { } suggested
            ? $"当前 {advice.CurrentBlockSizeKb} KB  →  建议 {suggested} KB"
            : $"当前块大小 {advice.CurrentBlockSizeKb} KB";
        TextRenderer.DrawText(g, head, _fontNormalBold, new Rectangle(card.X + 13, card.Y + 30, card.Width - 24, 20), CText,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        var msgRect = new Rectangle(card.X + 13, card.Y + 52, card.Width - 24, Math.Max(10, card.Height - 58));
        TextRenderer.DrawText(g, advice.Message, _fontSmall, msgRect, Color.FromArgb(58, 64, 74),
            TextFormatFlags.WordBreak | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
    }

    private void DrawSectionHeader(Graphics g, string title, string right, int x, int y, int width)
    {
        TextRenderer.DrawText(g, title, _fontSmallBold, new Rectangle(x, y, width / 2, 16), CText,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        TextRenderer.DrawText(g, right, _fontTiny, new Rectangle(x + width / 2, y, width - width / 2, 16), CMuted,
            TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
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
