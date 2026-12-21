using System;
using System.Windows;
using SanmiToys.Core.Helpers;
using SanmiToys.Modules.SwiftVolume.Core;

namespace SanmiToys.Modules.SwiftVolume.Helpers;

public static class WindowPlacementHelper
{
    internal static (double Left, double Top) CalculateClickPosition(
        System.Windows.Point click, Rect workArea, double width, double height, double gap = 10, double padding = 8)
    {
        double left = click.X + gap;
        if (left + width > workArea.Right - padding)
            left = click.X - width - gap;

        double top = click.Y + gap;
        if (top + height > workArea.Bottom - padding)
            top = click.Y - height - gap;

        return ScreenWorkAreaHelper.ClampToWorkArea(left, top, width, height, workArea, padding);
    }

    public static void ForceForeground(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;

        uint foreThread = SwiftVolumeNativeMethods.GetWindowThreadProcessId(SwiftVolumeNativeMethods.GetForegroundWindow(), out _);
        uint appThread = SwiftVolumeNativeMethods.GetCurrentThreadId();
        bool needsAttach = foreThread != appThread && foreThread != 0;

        try
        {
            if (needsAttach)
            {
                SwiftVolumeNativeMethods.AttachThreadInput(foreThread, appThread, true);
            }

            bool sfwResult = SwiftVolumeNativeMethods.SetForegroundWindow(hwnd);
            if (!sfwResult)
            {
                SwiftVolumeNativeMethods.SwitchToThisWindow(hwnd, true);
            }

            SwiftVolumeNativeMethods.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                SwiftVolumeNativeMethods.SWP_NOMOVE | SwiftVolumeNativeMethods.SWP_NOSIZE | SwiftVolumeNativeMethods.SWP_SHOWWINDOW);
        }
        catch { }
        finally
        {
            if (needsAttach)
            {
                SwiftVolumeNativeMethods.AttachThreadInput(foreThread, appThread, false);
            }
        }
    }
}
