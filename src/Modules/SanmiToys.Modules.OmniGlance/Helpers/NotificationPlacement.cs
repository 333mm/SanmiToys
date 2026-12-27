using System;
using System.Windows;
using SanmiToys.Modules.OmniGlance.Models;

namespace SanmiToys.Modules.OmniGlance.Helpers;

internal static class NotificationPlacement
{
    // 座標とサイズは DIP。ウィンドウの透明な影を除いた本体を作業領域の端に揃える。
    internal static (double Left, double Top) Calculate(
        IslandPositionSlot slot, Rect workArea, double width, double height, double shadow, double gap,
        Rect? compactBody = null)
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
        if (compactBody is { } body && slot is IslandPositionSlot.StartEnd or IslandPositionSlot.CenterEnd or IslandPositionSlot.EndEnd)
        {
            // 影を除く通知と本体が重なる場合は、横位置を保って本体の上へ逃がす。
            var notification = new Rect(x + shadow, y + shadow, width - shadow * 2, height - shadow * 2);
            if (notification.IntersectsWith(body))
                y = Math.Max(top, body.Top - gap - height + shadow);
        }
        return (x, y);
    }
}
