using System;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using SanmiToys.Modules.OmniGlance.Models;

namespace SanmiToys.Modules.OmniGlance.Helpers;

/// <summary>
/// タスクトレイ・設定画面・クイック並べ替えバーで共通使用するベクターアイコン描画ファクトリ。
/// </summary>
public static class OmniMetricIconFactory
{
    public const string KeyCpuUsage = "CpuUsage";
    public const string KeyCpuTemp = "CpuTemp";
    public const string KeyGpuUsage = "GpuUsage";
    public const string KeyGpuTemp = "GpuTemp";
    public const string KeyRamUsage = "RamUsage";
    public const string KeyPowerUsage = "PowerUsage";

    public static DrawingImage CreateFixedSymbolImage(string key, Color fgColor, Color accentColor)
    {
        var group = new DrawingGroup();
        using (var dc = group.Open())
        {
            DrawFixedSymbol(dc, key, fgColor, accentColor);
        }
        group.Freeze();
        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }

    public static DrawingImage CreateDeviceCategoryImage(DeviceCategory category, Color fgColor, bool isCharging)
    {
        var group = new DrawingGroup();
        using (var dc = group.Open())
        {
            DrawDeviceCategory(dc, category, fgColor, isCharging);
        }
        group.Freeze();
        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }

    public static void DrawFixedSymbol(DrawingContext dc, string key, Color fgColor, Color accentColor)
    {
        const int size = 32;
        // 32x32 キャンバス境界を確保するための透明矩形
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, size, size));

        var fgBrush = new SolidColorBrush(fgColor);
        var pen = new Pen(fgBrush, 2.0) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        var accentBrush = new SolidColorBrush(accentColor);

        switch (key)
        {
            case KeyCpuUsage:
                dc.DrawRoundedRectangle(null, pen, new Rect(6, 6, 20, 20), 3, 3);
                for (int i = 0; i < 3; i++)
                {
                    double p = 10 + i * 6;
                    dc.DrawLine(pen, new Point(p, 2), new Point(p, 5.5));
                    dc.DrawLine(pen, new Point(p, 26.5), new Point(p, 30));
                    dc.DrawLine(pen, new Point(2, p), new Point(5.5, p));
                    dc.DrawLine(pen, new Point(26.5, p), new Point(30, p));
                }
                DrawCenteredText(dc, "CPU", 8.5, fgBrush, size, 10.5);
                break;

            case KeyCpuTemp:
            {
                var cpuBrush = new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8));
                dc.DrawRoundedRectangle(null, new Pen(fgBrush, 2.0), new Rect(4, 4, 7, 17), 3.5, 3.5);
                dc.DrawEllipse(accentBrush, new Pen(fgBrush, 1.5), new Point(7.5, 24.5), 4.5, 4.5);
                dc.DrawRoundedRectangle(accentBrush, null, new Rect(6.0, 10, 3.0, 13), 1.5, 1.5);
                DrawCenteredText(dc, "CPU", 9.5, cpuBrush, 44, 5);
                DrawCenteredText(dc, "℃", 9.0, fgBrush, 44, 16);
                break;
            }

            case KeyGpuTemp:
            {
                var gpuBrush = new SolidColorBrush(Color.FromRgb(0xC0, 0x84, 0xFC));
                dc.DrawRoundedRectangle(null, new Pen(fgBrush, 2.0), new Rect(4, 4, 7, 17), 3.5, 3.5);
                dc.DrawEllipse(accentBrush, new Pen(fgBrush, 1.5), new Point(7.5, 24.5), 4.5, 4.5);
                dc.DrawRoundedRectangle(accentBrush, null, new Rect(6.0, 10, 3.0, 13), 1.5, 1.5);
                DrawCenteredText(dc, "GPU", 9.5, gpuBrush, 44, 5);
                DrawCenteredText(dc, "℃", 9.0, fgBrush, 44, 16);
                break;
            }

            case KeyGpuUsage:
                dc.DrawRoundedRectangle(null, pen, new Rect(3, 6.5, 26, 19), 3, 3);
                DrawCenteredText(dc, "GPU", 10.0, fgBrush, size, 9.5);
                break;

            case KeyPowerUsage:
            {
                var bolt = new StreamGeometry();
                using (var ctx = bolt.Open())
                {
                    ctx.BeginFigure(new Point(18, 2.5), true, true);
                    ctx.LineTo(new Point(7.5, 17.5), true, false);
                    ctx.LineTo(new Point(15.0, 17.5), true, false);
                    ctx.LineTo(new Point(12.5, 29.5), true, false);
                    ctx.LineTo(new Point(24.5, 14.0), true, false);
                    ctx.LineTo(new Point(16.8, 14.0), true, false);
                }
                dc.DrawGeometry(new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B)), new Pen(fgBrush, 1.2), bolt);
                break;
            }

            case KeyRamUsage:
                dc.DrawRoundedRectangle(null, pen, new Rect(3, 6.5, 26, 17), 2.5, 2.5);
                for (int i = 0; i < 4; i++)
                {
                    double x = 7 + i * 6;
                    dc.DrawLine(pen, new Point(x, 23.5), new Point(x, 28));
                }
                DrawCenteredText(dc, "RAM", 9.0, fgBrush, size, 9.0);
                break;
        }
    }

    public static void DrawDeviceCategory(DrawingContext dc, DeviceCategory category, Color fgColor, bool isCharging)
    {
        const int size = 32;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, size, size));

        var fgBrush = new SolidColorBrush(fgColor);
        var pen = new Pen(fgBrush, 2.0) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };

        switch (category)
        {
            case DeviceCategory.Mouse:
                dc.DrawRoundedRectangle(null, pen, new Rect(8, 3, 16, 26), 8, 8);
                dc.DrawLine(pen, new Point(16, 8), new Point(16, 14));
                break;

            case DeviceCategory.Phone:
                dc.DrawRoundedRectangle(null, pen, new Rect(7, 2.5, 18, 27), 3.5, 3.5);
                dc.DrawLine(pen, new Point(13, 6), new Point(19, 6));
                dc.DrawLine(pen, new Point(12.5, 25.5), new Point(19.5, 25.5));
                break;

            case DeviceCategory.Keyboard:
                dc.DrawRoundedRectangle(null, pen, new Rect(2.5, 7.5, 27, 17), 3, 3);
                for (int r = 0; r < 2; r++)
                {
                    for (int c = 0; c < 4; c++)
                    {
                        dc.DrawRectangle(fgBrush, null, new Rect(6.5 + c * 5.2, 11.5 + r * 4.5, 3, 2.5));
                    }
                }
                dc.DrawRectangle(fgBrush, null, new Rect(10, 20.5, 12, 2));
                break;

            case DeviceCategory.Headset:
            case DeviceCategory.Headphones:
                var arc = new StreamGeometry();
                using (var ctx = arc.Open())
                {
                    ctx.BeginFigure(new Point(6, 17), false, false);
                    ctx.ArcTo(new Point(26, 17), new Size(10, 11), 0, false, SweepDirection.Clockwise, true, false);
                }
                dc.DrawGeometry(null, pen, arc);
                dc.DrawRoundedRectangle(fgBrush, null, new Rect(4, 15, 5, 10), 2, 2);
                dc.DrawRoundedRectangle(fgBrush, null, new Rect(23, 15, 5, 10), 2, 2);
                break;

            case DeviceCategory.Earbuds:
            case DeviceCategory.EarbudLeft:
            case DeviceCategory.EarbudRight:
                dc.DrawEllipse(null, pen, new Point(10.5, 12), 4.5, 4.5);
                dc.DrawLine(pen, new Point(10.5, 16.5), new Point(10.5, 26));
                dc.DrawEllipse(null, pen, new Point(21.5, 12), 4.5, 4.5);
                dc.DrawLine(pen, new Point(21.5, 16.5), new Point(21.5, 26));
                break;

            case DeviceCategory.Controller:
                dc.DrawRoundedRectangle(null, pen, new Rect(3, 8.5, 26, 15), 7, 7);
                dc.DrawLine(pen, new Point(8.5, 16), new Point(13.5, 16));
                dc.DrawLine(pen, new Point(11, 13.5), new Point(11, 18.5));
                dc.DrawEllipse(fgBrush, null, new Point(21.5, 14), 1.6, 1.6);
                dc.DrawEllipse(fgBrush, null, new Point(19, 17), 1.6, 1.6);
                break;

            case DeviceCategory.Pen:
                dc.DrawLine(new Pen(fgBrush, 3.5) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round },
                    new Point(24, 6), new Point(9, 21));
                dc.DrawLine(pen, new Point(9, 21), new Point(5.5, 25.5));
                break;

            case DeviceCategory.Laptop:
            case DeviceCategory.Generic:
            default:
                dc.DrawRoundedRectangle(null, pen, new Rect(3, 8.5, 23, 15), 2.5, 2.5);
                dc.DrawRoundedRectangle(fgBrush, null, new Rect(26.5, 13, 2.8, 6), 1, 1);
                if (isCharging)
                {
                    var bolt = new StreamGeometry();
                    using (var ctx = bolt.Open())
                    {
                        ctx.BeginFigure(new Point(15.5, 10), true, true);
                        ctx.LineTo(new Point(11.5, 16.5), true, false);
                        ctx.LineTo(new Point(14.5, 16.5), true, false);
                        ctx.LineTo(new Point(13.0, 22), true, false);
                        ctx.LineTo(new Point(18.0, 15), true, false);
                        ctx.LineTo(new Point(15.0, 15), true, false);
                    }
                    dc.DrawGeometry(fgBrush, null, bolt);
                }
                break;
        }

        if (isCharging && category != DeviceCategory.Laptop && category != DeviceCategory.Generic)
        {
            dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E)), null, new Point(26, 6), 4, 4);
        }
    }

    private static void DrawCenteredText(DrawingContext dc, string text, double fontSize, Brush brush, double canvasWidth, double y)
    {
        var formatted = new FormattedText(
            text,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
            fontSize,
            brush,
            1.0);
        double x = (canvasWidth - formatted.Width) / 2.0;
        dc.DrawText(formatted, new Point(x, y));
    }
}
