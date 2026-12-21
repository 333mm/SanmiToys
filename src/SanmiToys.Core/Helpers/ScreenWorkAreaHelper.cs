using System;
using System.Runtime.InteropServices;
using System.Windows;

namespace SanmiToys.Core.Helpers;

/// <summary>
/// タスクバーの配置端を表します。
/// </summary>
public enum TaskbarEdge
{
    Bottom,
    Top,
    Left,
    Right
}

/// <summary>
/// マルチモニタ環境での DPI 対応ワークエリア計算およびウィンドウ配置クランプを提供する共通ヘルパー。
/// </summary>
public static class ScreenWorkAreaHelper
{
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int MDT_EFFECTIVE_DPI = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    /// <summary>
    /// 指定された物理座標が属するモニタの物理ピクセル単位のモニタ領域・ワークエリアおよび DPI スケールを返します。
    /// PerMonitorV2 環境で <c>GetWindowRect</c> / <c>SetWindowPos</c> と組み合わせて正確な画面内クランプを行う際に使用します。
    /// </summary>
    public static (Rect MonitorPhys, Rect WorkAreaPhys, double ScaleX, double ScaleY)
        GetPhysicalMonitorInfoAtPoint(int physicalX, int physicalY)
    {
        try
        {
            IntPtr hMonitor = MonitorFromPoint(new POINT { X = physicalX, Y = physicalY }, MONITOR_DEFAULTTONEAREST);
            if (TryReadMonitorInfo(hMonitor, out var monitorPhys, out var workPhys, out double scaleX, out double scaleY))
            {
                return (monitorPhys, workPhys, scaleX, scaleY);
            }
        }
        catch
        {
            // フォールバック
        }

        return CreateFallbackPhysicalInfo();
    }

    /// <summary>
    /// 指定されたウィンドウハンドルが属するモニタの物理ピクセル単位のモニタ領域・ワークエリアおよび DPI スケールを返します。
    /// </summary>
    public static (Rect MonitorPhys, Rect WorkAreaPhys, double ScaleX, double ScaleY)
        GetPhysicalMonitorInfoForWindow(IntPtr hwnd)
    {
        try
        {
            if (hwnd != IntPtr.Zero)
            {
                IntPtr hMonitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
                if (TryReadMonitorInfo(hMonitor, out var monitorPhys, out var workPhys, out double scaleX, out double scaleY))
                {
                    return (monitorPhys, workPhys, scaleX, scaleY);
                }
            }
        }
        catch
        {
            // フォールバック
        }

        return CreateFallbackPhysicalInfo();
    }

    private static bool TryReadMonitorInfo(
        IntPtr hMonitor,
        out Rect monitorPhys,
        out Rect workPhys,
        out double scaleX,
        out double scaleY)
    {
        monitorPhys = Rect.Empty;
        workPhys = Rect.Empty;
        scaleX = 1.0;
        scaleY = 1.0;

        if (hMonitor == IntPtr.Zero)
        {
            return false;
        }

        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(hMonitor, ref info))
        {
            return false;
        }

        if (GetDpiForMonitor(hMonitor, MDT_EFFECTIVE_DPI, out uint dpiX, out uint dpiY) == 0 && dpiX > 0 && dpiY > 0)
        {
            scaleX = dpiX / 96.0;
            scaleY = dpiY / 96.0;
        }

        monitorPhys = new Rect(
            info.rcMonitor.Left,
            info.rcMonitor.Top,
            info.rcMonitor.Right - info.rcMonitor.Left,
            info.rcMonitor.Bottom - info.rcMonitor.Top);

        workPhys = new Rect(
            info.rcWork.Left,
            info.rcWork.Top,
            info.rcWork.Right - info.rcWork.Left,
            info.rcWork.Bottom - info.rcWork.Top);

        return true;
    }

    private static (Rect MonitorPhys, Rect WorkAreaPhys, double ScaleX, double ScaleY) CreateFallbackPhysicalInfo()
    {
        var fallbackWork = SystemParameters.WorkArea;
        var fallbackMonitor = new Rect(0, 0, SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);
        return (fallbackMonitor, fallbackWork, 1.0, 1.0);
    }

    /// <summary>
    /// 指定された物理座標が属するモニタの DIP 単位のモニタ領域・ワークエリア・DPI スケール・タスクバー端を返します。
    /// </summary>
    public static (Rect MonitorDip, Rect WorkAreaDip, double ScaleX, double ScaleY, TaskbarEdge TaskbarEdge)
        GetMonitorInfoAtPhysicalPoint(int physicalX, int physicalY)
    {
        try
        {
            IntPtr hMonitor = MonitorFromPoint(new POINT { X = physicalX, Y = physicalY }, MONITOR_DEFAULTTONEAREST);
            if (TryReadMonitorInfo(hMonitor, out var monitorPhys, out var workPhys, out double scaleX, out double scaleY))
            {
                var monitorDip = new Rect(
                    monitorPhys.Left / scaleX,
                    monitorPhys.Top / scaleY,
                    monitorPhys.Width / scaleX,
                    monitorPhys.Height / scaleY);

                var workDip = new Rect(
                    workPhys.Left / scaleX,
                    workPhys.Top / scaleY,
                    workPhys.Width / scaleX,
                    workPhys.Height / scaleY);

                var edge = DetectTaskbarEdge(monitorDip, workDip);
                return (monitorDip, workDip, scaleX, scaleY, edge);
            }
        }
        catch
        {
            // フォールバック
        }

        var fallbackWork = SystemParameters.WorkArea;
        var fallbackMonitor = new Rect(0, 0, SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);
        return (fallbackMonitor, fallbackWork, 1.0, 1.0, DetectTaskbarEdge(fallbackMonitor, fallbackWork));
    }

    /// <summary>
    /// 現在のマウスカーソル位置（DIP）と所属モニタ情報を取得します。
    /// </summary>
    public static (System.Windows.Point CursorDip, Rect MonitorDip, Rect WorkAreaDip, TaskbarEdge TaskbarEdge)
        GetMonitorInfoAtCursor()
    {
        if (GetCursorPos(out var pt))
        {
            var (mon, work, scaleX, scaleY, edge) = GetMonitorInfoAtPhysicalPoint(pt.X, pt.Y);
            return (new System.Windows.Point(pt.X / scaleX, pt.Y / scaleY), mon, work, edge);
        }

        var fallbackWork = SystemParameters.WorkArea;
        var fallbackMonitor = new Rect(0, 0, SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);
        return (
            new System.Windows.Point(fallbackWork.Right - 40, fallbackWork.Bottom - 20),
            fallbackMonitor,
            fallbackWork,
            DetectTaskbarEdge(fallbackMonitor, fallbackWork));
    }

    /// <summary>
    /// モニタ矩形とワークエリア矩形の差分からタスクバーの配置端を判定します。
    /// </summary>
    public static TaskbarEdge DetectTaskbarEdge(Rect monitor, Rect workArea)
    {
        double bottomGap = monitor.Bottom - workArea.Bottom;
        double topGap = workArea.Top - monitor.Top;
        double leftGap = workArea.Left - monitor.Left;
        double rightGap = monitor.Right - workArea.Right;

        if (bottomGap >= topGap && bottomGap >= leftGap && bottomGap >= rightGap && bottomGap > 4)
            return TaskbarEdge.Bottom;
        if (topGap >= leftGap && topGap >= rightGap && topGap > 4)
            return TaskbarEdge.Top;
        if (leftGap >= rightGap && leftGap > 4)
            return TaskbarEdge.Left;
        if (rightGap > 4)
            return TaskbarEdge.Right;

        return TaskbarEdge.Bottom;
    }

    /// <summary>
    /// 指定サイズのウィンドウ座標をワークエリア内に収まるようクランプします。
    /// </summary>
    public static (double Left, double Top) ClampToWorkArea(double left, double top, double width, double height, Rect workArea, double margin = 8.0)
    {
        double minLeft = workArea.Left + margin;
        double maxLeft = Math.Max(minLeft, workArea.Right - width - margin);
        double minTop = workArea.Top + margin;
        double maxTop = Math.Max(minTop, workArea.Bottom - height - margin);

        return (Math.Clamp(left, minLeft, maxLeft), Math.Clamp(top, minTop, maxTop));
    }
}
