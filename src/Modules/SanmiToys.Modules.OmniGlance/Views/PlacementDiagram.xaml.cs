using System;
using System.Windows;
using System.Windows.Controls;
using SanmiToys.Modules.OmniGlance.Models;

namespace SanmiToys.Modules.OmniGlance.Views;

public enum PlacementDiagramKind
{
    Horizontal,
    Vertical,
    Box,
    Notification
}

public partial class PlacementDiagram : UserControl
{
    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(
        nameof(Kind), typeof(PlacementDiagramKind), typeof(PlacementDiagram),
        new PropertyMetadata(PlacementDiagramKind.Horizontal, OnKindChanged));

    public PlacementDiagramKind Kind
    {
        get => (PlacementDiagramKind)GetValue(KindProperty);
        set => SetValue(KindProperty, value);
    }

    public event Action<IslandPositionSlot>? SlotSelected;

    public PlacementDiagram()
    {
        InitializeComponent();
        ShowSelection(null);
    }

    public void ShowSelection(IslandPositionSlot? selected)
    {
        foreach (RadioButton button in Slots.Children)
        {
            var slot = (IslandPositionSlot)button.Tag;
            bool available = Kind switch
            {
                PlacementDiagramKind.Horizontal => slot is not (IslandPositionSlot.StartCenter or IslandPositionSlot.EndCenter),
                PlacementDiagramKind.Vertical => slot is not (IslandPositionSlot.CenterStart or IslandPositionSlot.CenterEnd),
                _ => true
            };
            button.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
            button.IsChecked = available && slot == selected;
        }
    }

    private static void OnKindChanged(DependencyObject obj, DependencyPropertyChangedEventArgs e)
    {
        var diagram = (PlacementDiagram)obj;
        if (diagram.Slots != null)
            diagram.ShowSelection(null);
    }

    private void OnSlotClicked(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is RadioButton { Tag: IslandPositionSlot selected })
            SlotSelected?.Invoke(selected);
    }
}
