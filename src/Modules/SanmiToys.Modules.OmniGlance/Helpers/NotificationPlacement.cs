using System;
using System.Windows;
using SanmiToys.Modules.OmniGlance.Models;

namespace SanmiToys.Modules.OmniGlance.Helpers;

internal static class NotificationPlacement
{
    // 座標とサイズは DIP。ウィンドウの透明な影を除いた本体を作業領域の端に揃える。
    internal static (double Left, double Top) Calculate(
        IslandPositionSlot slot, Rect workArea, double width, double height, double shadow, double gap)
    {
        double inset = gap - shadow;
        double left = workArea.Left + inset;
        double top = workArea.Top + inset;
        double right = Math.Max(left, workArea.Right - width - inset);
        double bottom = Math.Max(top, workArea.Bottom - height - inset);

        double x = slot switch
        {
            IslandPositionSlot.StartStart or IslandPositionSlot.StartCenter or IslandPositionSlot.StartEnd => left,
            IslandPositionSlot.CenterStart or IslandPositionSlot.CenterEnd => (left + right) / 2,
            _ => right
        };
        double y = slot switch
        {
            IslandPositionSlot.StartStart or IslandPositionSlot.CenterStart or IslandPositionSlot.EndStart => top,
            IslandPositionSlot.StartCenter or IslandPositionSlot.EndCenter => (top + bottom) / 2,
            _ => bottom
        };
        return (x, y);
    }
}
