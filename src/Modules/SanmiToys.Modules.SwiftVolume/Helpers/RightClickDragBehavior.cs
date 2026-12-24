using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using MouseButtonEventArgs = System.Windows.Input.MouseButtonEventArgs;
using System.Windows.Controls.Primitives;
using Point = System.Windows.Point;

namespace SanmiToys.Modules.SwiftVolume.Helpers;

public static class RightClickDragBehavior
{
    public static readonly DependencyProperty EnableRightClickDragProperty =
        DependencyProperty.RegisterAttached(
            "EnableRightClickDrag",
            typeof(bool),
            typeof(RightClickDragBehavior),
            new PropertyMetadata(false, OnEnableRightClickDragChanged));

    public static bool GetEnableRightClickDrag(DependencyObject obj)
    {
        return (bool)obj.GetValue(EnableRightClickDragProperty);
    }

    public static void SetEnableRightClickDrag(DependencyObject obj, bool value)
    {
        obj.SetValue(EnableRightClickDragProperty, value);
    }

    private static void OnEnableRightClickDragChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is Slider slider)
        {
            if ((bool)e.NewValue)
            {
                slider.PreviewMouseRightButtonDown += Slider_PreviewMouseRightButtonDown;
                slider.PreviewMouseMove += Slider_PreviewMouseMove;
                slider.PreviewMouseRightButtonUp += Slider_PreviewMouseRightButtonUp;
            }
            else
            {
                slider.PreviewMouseRightButtonDown -= Slider_PreviewMouseRightButtonDown;
                slider.PreviewMouseMove -= Slider_PreviewMouseMove;
                slider.PreviewMouseRightButtonUp -= Slider_PreviewMouseRightButtonUp;
            }
        }
    }

    private static bool _isRightDragging = false;

    private static void Slider_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is Slider slider)
        {
            _isRightDragging = true;
            slider.CaptureMouse();
            UpdateValueToMousePosition(slider, e.GetPosition(slider));
            e.Handled = true;
        }
    }

    private static void Slider_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_isRightDragging && sender is Slider slider && slider.IsMouseCaptured)
        {
            UpdateValueToMousePosition(slider, e.GetPosition(slider));
            e.Handled = true;
        }
    }

    private static void Slider_PreviewMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isRightDragging && sender is Slider slider)
        {
            _isRightDragging = false;
            slider.ReleaseMouseCapture();
            e.Handled = true;
        }
    }

    private static void UpdateValueToMousePosition(Slider slider, Point mousePosition)
    {
        if (slider.Template?.FindName("PART_Track", slider) is not Track track ||
            track.ActualWidth <= 0 || track.ActualHeight <= 0) return;

        var trackPoint = slider.TranslatePoint(mousePosition, track);
        double rawValue = track.ValueFromPoint(trackPoint);
        if (!double.IsFinite(rawValue)) return;

        // 5刻み(5の倍数)に丸める
        double roundedValue = Math.Round(rawValue / 5.0) * 5.0;
        roundedValue = Math.Clamp(roundedValue, slider.Minimum, slider.Maximum);

        slider.Value = roundedValue;
    }
}
