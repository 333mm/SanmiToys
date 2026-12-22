using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Ellipse = System.Windows.Shapes.Ellipse;
using SanmiToys.Core.Interfaces;
using SanmiToys.Core.Services;
using Wpf.Ui.Controls;
using Color = System.Windows.Media.Color;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using TextBlock = System.Windows.Controls.TextBlock;
using HorizontalAlignment = System.Windows.HorizontalAlignment;

namespace SanmiToys.Host.Views;

public partial class DashboardPage : Page
{
    private const string FeaturedModuleId = "SwiftVolume";
    private record ModuleVisualInfo(SymbolRegular Icon, Color AccentColor);

    private static readonly Dictionary<string, ModuleVisualInfo> _moduleVisuals = new()
    {
        ["OmniGlance"] = new(SymbolRegular.Glance24, Color.FromRgb(0x14, 0xA0, 0x90)),
        [FeaturedModuleId] = new(SymbolRegular.Speaker224, Color.FromRgb(0x84, 0x62, 0xDF)),
        ["SnapTrans"] = new(SymbolRegular.Translate24, Color.FromRgb(0x3F, 0x85, 0xE0)),
        ["FocusDimmer"] = new(SymbolRegular.Lightbulb24, Color.FromRgb(0xB0, 0x80, 0x24)),
        ["FluidDrag"] = new(SymbolRegular.CursorHover24, Color.FromRgb(0xCC, 0x68, 0x51)),
    };

    private readonly List<IToyModule> _modules;
    private readonly Action<string> _navigateModuleAction;
    private readonly Dictionary<string, (ToggleSwitch Toggle, Action<bool> UpdateStatusUi)> _moduleEntries = new();
    private bool _isUpdatingUi = false;

    public DashboardPage(List<IToyModule> modules, Action<string> navigateModuleAction)
    {
        InitializeComponent();
        _modules = modules;
        _navigateModuleAction = navigateModuleAction;

        BuildModuleCards();

        Loaded += (s, e) =>
        {
            UpdateAllModuleStates();
        };

        SettingsService.Instance.SettingsChanged += (modId) =>
        {
            Dispatcher.InvokeAsync(() =>
            {
                if (!string.IsNullOrEmpty(modId) && _moduleEntries.TryGetValue(modId, out var entry))
                {
                    var mod = _modules.FirstOrDefault(m => m.Id == modId);
                    if (mod != null)
                    {
                        _isUpdatingUi = true;
                        try
                        {
                            entry.Toggle.IsChecked = mod.IsEnabled;
                            entry.UpdateStatusUi(mod.IsEnabled);
                        }
                        finally
                        {
                            _isUpdatingUi = false;
                        }
                        UpdateSummary();
                    }
                }
                else
                {
                    UpdateAllModuleStates();
                }
            });
        };

        LocalizationService.Instance.LanguageChanged += () =>
        {
            Dispatcher.InvokeAsync(() =>
            {
                BuildModuleCards();
                UpdateAllModuleStates();
            });
        };
    }

    public void RefreshState()
    {
        Dispatcher.InvokeAsync(UpdateAllModuleStates);
    }

    private void UpdateAllModuleStates()
    {
        _isUpdatingUi = true;
        try
        {
            foreach (var mod in _modules)
            {
                if (_moduleEntries.TryGetValue(mod.Id, out var entry))
                {
                    entry.Toggle.IsChecked = mod.IsEnabled;
                    entry.UpdateStatusUi(mod.IsEnabled);
                }
            }
        }
        finally
        {
            _isUpdatingUi = false;
        }

        UpdateSummary();
    }

    private void UpdateSummary()
    {
        int enabledCount = _modules.Count(m => m.IsEnabled);
        int totalCount = _modules.Count;

        ActiveModulesSummaryText.Text = string.Format(
            LocalizationService.Instance["Dashboard_Stats_Format"],
            enabledCount,
            totalCount);

        EnableAllBtn.Content = LocalizationService.Instance["Dashboard_EnableAll"];
        DisableAllBtn.Content = LocalizationService.Instance["Dashboard_DisableAll"];
    }

    private void BuildModuleCards()
    {
        ModulesPanel.Children.Clear();
        _moduleEntries.Clear();

        foreach (var module in _modules.OrderByDescending(module => module.Id == FeaturedModuleId))
        {
            bool featured = module.Id == FeaturedModuleId;
            var visual = _moduleVisuals.TryGetValue(module.Id, out var knownVisual)
                ? knownVisual
                : new ModuleVisualInfo(SymbolRegular.AppGeneric24, Color.FromRgb(0x00, 0x78, 0xD4));

            var tile = new Border { CornerRadius = new CornerRadius(15), BorderThickness = new Thickness(1) };
            tile.SetResourceReference(Border.BackgroundProperty, "CardBackgroundFillColorDefaultBrush");
            tile.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");

            var layers = new Grid();
            tile.Child = layers;
            if (featured)
            {
                var tint = new Border { CornerRadius = new CornerRadius(14), Opacity = 0.065, IsHitTestVisible = false };
                tint.SetResourceReference(Border.BackgroundProperty, "AccentFillColorDefaultBrush");
                layers.Children.Add(tint);
            }

            var content = new Grid { Margin = new Thickness(featured ? 20 : 16) };
            layers.Children.Add(content);
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            content.ColumnDefinitions.Add(new ColumnDefinition());
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            for (int i = 0; i < 3; i++)
                content.RowDefinitions.Add(new RowDefinition { Height = i == 1 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });

            var iconPlate = new Border
            {
                Width = featured ? 46 : 36,
                Height = featured ? 46 : 36,
                CornerRadius = new CornerRadius(10),
                Margin = new Thickness(0, 0, 10, 0),
                Background = CreateFrozenStatusBrush(Color.FromArgb(0x24, visual.AccentColor.R, visual.AccentColor.G, visual.AccentColor.B)),
                Child = new SymbolIcon
                {
                    Symbol = visual.Icon,
                    FontSize = featured ? 23 : 19,
                    Foreground = CreateFrozenStatusBrush(visual.AccentColor),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            content.Children.Add(iconPlate);

            var title = new TextBlock
            {
                Text = module.Name,
                FontWeight = FontWeights.SemiBold,
                FontSize = featured ? 20 : 16,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap
            };
            title.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
            Grid.SetColumn(title, 1);
            content.Children.Add(title);

            var toggle = new ToggleSwitch
            {
                IsChecked = module.IsEnabled,
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            System.Windows.Automation.AutomationProperties.SetName(toggle, module.Name);
            Grid.SetColumn(toggle, 2);
            content.Children.Add(toggle);

            var description = new TextBlock
            {
                Text = module.Description,
                FontSize = 12.5,
                Margin = new Thickness(0, 10, 0, 12),
                TextWrapping = TextWrapping.Wrap
            };
            description.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
            Grid.SetRow(description, 1);
            Grid.SetColumnSpan(description, 3);
            content.Children.Add(description);

            var statusDot = new Ellipse { Width = 6, Height = 6, Margin = new Thickness(0, 0, 5, 0) };
            var statusText = new TextBlock { FontSize = 11, FontWeight = FontWeights.SemiBold };
            statusText.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
            var statusContent = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
            statusContent.Children.Add(statusDot);
            statusContent.Children.Add(statusText);
            var statusBadge = new Border
            {
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(8, 3, 8, 3),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left,
                Child = statusContent
            };

            string settingsLabel = LocalizationService.Instance["Dashboard_SettingsBtn"];
            var settingsButton = new Wpf.Ui.Controls.Button
            {
                Icon = new SymbolIcon { Symbol = SymbolRegular.Settings20, FontSize = 15 },
                Appearance = ControlAppearance.Transparent,
                Width = 32,
                Height = 32,
                Padding = new Thickness(0),
                ToolTip = settingsLabel,
                HorizontalAlignment = HorizontalAlignment.Right
            };
            System.Windows.Automation.AutomationProperties.SetName(settingsButton, $"{module.Name} · {settingsLabel}");
            settingsButton.Click += (_, _) => _navigateModuleAction(module.Id);

            var footer = new DockPanel { LastChildFill = true };
            DockPanel.SetDock(settingsButton, Dock.Right);
            footer.Children.Add(settingsButton);
            footer.Children.Add(statusBadge);
            Grid.SetRow(footer, 2);
            Grid.SetColumnSpan(footer, 3);
            content.Children.Add(footer);

            void SetEnabled(bool enabled)
            {
                if (_isUpdatingUi) return;
                module.IsEnabled = enabled;
                UpdateModuleCardStatus(statusBadge, statusDot, statusText, module.IsEnabled, animatePulse: enabled);
                UpdateSummary();
            }

            toggle.Checked += (_, _) => SetEnabled(true);
            toggle.Unchecked += (_, _) => SetEnabled(false);
            _moduleEntries[module.Id] = (toggle, enabled => UpdateModuleCardStatus(statusBadge, statusDot, statusText, enabled));
            UpdateModuleCardStatus(statusBadge, statusDot, statusText, module.IsEnabled);
            tile.Tag = featured;
            ModulesPanel.Children.Add(tile);
        }

        LayoutModuleTiles();
        UpdateSummary();
    }

    private void OnModulesPanelSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged) LayoutModuleTiles();
    }

    private void LayoutModuleTiles()
    {
        int columns = ModulesPanel.ActualWidth >= 560 ? 2 : 1;
        ModulesPanel.ColumnDefinitions.Clear();
        ModulesPanel.RowDefinitions.Clear();
        for (int i = 0; i < columns; i++)
            ModulesPanel.ColumnDefinitions.Add(new ColumnDefinition());

        int row = 0;
        int column = 0;
        foreach (Border tile in ModulesPanel.Children)
        {
            if (column == 0)
                ModulesPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            bool featured = tile.Tag is true;
            bool fullWidth = featured || columns == 1;
            Grid.SetRow(tile, row);
            Grid.SetColumn(tile, column);
            Grid.SetColumnSpan(tile, fullWidth ? columns : 1);
            tile.Margin = new Thickness(column == 1 ? 6 : 0, 0, !fullWidth && column == 0 ? 6 : 0, 12);
            if (fullWidth || ++column == columns)
            {
                row++;
                column = 0;
            }
        }
    }

    private static readonly SolidColorBrush ActiveBadgeBgBrush = CreateFrozenStatusBrush(Color.FromArgb(0x22, 0x10, 0xB9, 0x81));
    private static readonly SolidColorBrush ActiveBadgeBorderBrush = CreateFrozenStatusBrush(Color.FromArgb(0x44, 0x10, 0xB9, 0x81));
    private static readonly SolidColorBrush ActiveAccentBrush = CreateFrozenStatusBrush(Color.FromRgb(0x10, 0xB9, 0x81));
    private static readonly SolidColorBrush StoppedBadgeBgBrush = CreateFrozenStatusBrush(Color.FromArgb(0x18, 0x8A, 0x8A, 0x8E));
    private static readonly SolidColorBrush StoppedBadgeBorderBrush = CreateFrozenStatusBrush(Color.FromArgb(0x28, 0x8A, 0x8A, 0x8E));
    private static readonly SolidColorBrush StoppedAccentBrush = CreateFrozenStatusBrush(Color.FromRgb(0x8A, 0x8A, 0x8E));

    private static SolidColorBrush CreateFrozenStatusBrush(Color color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }

    private static void UpdateModuleCardStatus(Border badge, Ellipse dot, TextBlock text, bool isEnabled, bool animatePulse = false)
    {
        badge.BorderThickness = new Thickness(1);
        if (isEnabled)
        {
            badge.Background = ActiveBadgeBgBrush;
            badge.BorderBrush = ActiveBadgeBorderBrush;
            dot.Fill = ActiveAccentBrush;
            text.Text = LocalizationService.Instance["Dashboard_Status_Active"];
            if (animatePulse)
            {
                SanmiToys.Core.Helpers.UiAnimationHelper.AnimatePop(badge, fromScale: 0.86, durationMs: 210);
                SanmiToys.Core.Helpers.UiAnimationHelper.AnimatePop(dot, fromScale: 0.55, durationMs: 240);
            }
        }
        else
        {
            badge.Background = StoppedBadgeBgBrush;
            badge.BorderBrush = StoppedBadgeBorderBrush;
            dot.Fill = StoppedAccentBrush;
            text.Text = LocalizationService.Instance["Dashboard_Status_Stopped"];
        }
    }

    private void OnEnableAllClicked(object sender, RoutedEventArgs e)
    {
        _isUpdatingUi = true;
        try
        {
            foreach (var mod in _modules)
            {
                mod.IsEnabled = true;
                if (_moduleEntries.TryGetValue(mod.Id, out var entry))
                {
                    entry.Toggle.IsChecked = true;
                    entry.UpdateStatusUi(true);
                }
            }
        }
        finally
        {
            _isUpdatingUi = false;
        }
        UpdateSummary();
    }

    private void OnDisableAllClicked(object sender, RoutedEventArgs e)
    {
        _isUpdatingUi = true;
        try
        {
            foreach (var mod in _modules)
            {
                mod.IsEnabled = false;
                if (_moduleEntries.TryGetValue(mod.Id, out var entry))
                {
                    entry.Toggle.IsChecked = false;
                    entry.UpdateStatusUi(false);
                }
            }
        }
        finally
        {
            _isUpdatingUi = false;
        }
        UpdateSummary();
    }
}
