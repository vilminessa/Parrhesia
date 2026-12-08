using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Parrhesia.App.Themes;
using Parrhesia.App.Views.Mixer;
using Parrhesia.Audio.Effects;
using Parrhesia.Core.Graph;

namespace Parrhesia.App.Views.Effects;

/// <summary>
/// Окно настроек эффектора пульта (ПКМ по чипу в продвинутом режиме).
/// K-волна: оболочка; К-UI: ползунки из FxParamCatalog с живой
/// синхронизацией из графа (NodeChanged) и подписями значений.
/// Одно окно на (пульт, эффектор); повторный ПКМ активирует уже открытое.
/// </summary>
internal sealed class EffectSettingsWindow : Window
{
    private static readonly Dictionary<(Guid Node, string Fx), EffectSettingsWindow> OpenWindows = [];

    private readonly Guid _nodeId;
    private readonly string _fxId;
    private readonly CheckBox _enabled;
    private readonly List<(FxParamDescriptor Descriptor, Slider Slider, TextBlock Value)> _rows = [];
    private bool _syncing;

    /// <summary>Открыть (или активировать) окно настроек эффектора пульта.</summary>
    public static void Show(Window? owner, AudioNode node, string fxId)
    {
        var key = (node.Id, fxId);
        if (OpenWindows.TryGetValue(key, out var existing))
        {
            existing.SyncFromGraph();
            existing.Show();
            existing.Activate();
            return;
        }

        var window = new EffectSettingsWindow(node, fxId);
        if (owner is { IsLoaded: true })
        {
            window.Owner = owner;
        }

        OpenWindows[key] = window;
        window.Closed += (_, _) => OpenWindows.Remove(key);
        window.Show();
        window.Activate();
    }

    private EffectSettingsWindow(AudioNode node, string fxId)
    {
        _nodeId = node.Id;
        _fxId = fxId;

        Title = $"{FxInfo.Title(fxId)} — {node.Name}";
        Width = 460;
        Height = 520;
        MinWidth = 360;
        MinHeight = 320;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        Background = BrushOf("Brush.Elevated", "#FF1B1F26");
        Foreground = BrushOf("Brush.Text", "#FFE6E9EF");

        _enabled = new CheckBox
        {
            Content = "Включено",
            IsChecked = IsFxOn(),
            Margin = new Thickness(0, 0, 0, 12),
        };
        _enabled.Checked += (_, _) => ApplyEnabled(true);
        _enabled.Unchecked += (_, _) => ApplyEnabled(false);

        var title = new TextBlock
        {
            Text = FxInfo.Title(fxId),
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrushOf("Brush.Text", "#FFE6E9EF"),
            Margin = new Thickness(0, 0, 0, 4),
        };

        var strip = new TextBlock
        {
            Text = $"Пульт «{node.Name}»",
            FontSize = 11,
            Foreground = BrushOf("Brush.TextFaint", "#FF5C6472"),
            Margin = new Thickness(0, 0, 0, 14),
        };

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false,
            Content = BuildParams(),
        };

        var root = new Grid { Margin = new Thickness(18) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        Grid.SetRow(title, 0);
        Grid.SetRow(strip, 1);
        Grid.SetRow(_enabled, 2);
        Grid.SetRow(scroll, 3);
        root.Children.Add(title);
        root.Children.Add(strip);
        root.Children.Add(_enabled);
        root.Children.Add(scroll);
        Content = root;

        // Живая синхронизация только на время жизни окна: правки из пульта,
        // undo и загрузки профиля обновляют ползунки, отписка — при Closed.
        AppServices.Graph.Changed += OnGraphChanged;
        Closed += (_, _) => AppServices.Graph.Changed -= OnGraphChanged;

        SyncFromGraph();
    }

    /// <summary>Секция параметров: строка на дескриптор каталога либо подсказка.</summary>
    private FrameworkElement BuildParams()
    {
        var descriptors = FxParamCatalog.ForFx(_fxId).ToList();
        var panel = new StackPanel();

        if (descriptors.Count == 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = _fxId == FxInfo.Denoise
                    ? "DSP денойзера появится в следующей под-волне"
                    : "У этого эффектора пока нет параметров",
                FontSize = 12,
                Foreground = BrushOf("Brush.TextDim", "#FF8B93A1"),
                TextWrapping = TextWrapping.Wrap,
            });
        }
        else
        {
            foreach (var descriptor in descriptors)
            {
                panel.Children.Add(BuildParamRow(descriptor));
            }
        }

        var section = new Border
        {
            Background = BrushOf("Brush.Panel", "#FF14171C"),
            BorderBrush = BrushOf("Brush.Stroke", "#FF262B33"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(14, 12, 14, 12),
            Child = panel,
        };

        if (Application.Current?.TryFindResource("Radius.M") is CornerRadius radius)
        {
            AdaptiveCorner.SetRadius(section, radius);
        }

        return section;
    }

    /// <summary>Строка параметра: подпись, ползунок, текущее значение.</summary>
    private FrameworkElement BuildParamRow(FxParamDescriptor descriptor)
    {
        var grid = new Grid { Margin = new Thickness(0, 2, 0, 2) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });

        var label = new TextBlock
        {
            Text = descriptor.Label,
            FontSize = 11,
            Foreground = BrushOf("Brush.TextDim", "#FF8B93A1"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = descriptor.Label,
            Margin = new Thickness(0, 0, 8, 0),
        };

        var value = FxParamCatalog.Get(AppServices.Graph.FindNode(_nodeId)?.FxParams, descriptor.Key);
        var valueText = new TextBlock
        {
            Text = FxValueFormat.Value(descriptor, value),
            FontSize = 11,
            Foreground = BrushOf("Brush.Text", "#FFE6E9EF"),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
        };

        var slider = new Slider
        {
            Minimum = FxValueFormat.ToSlider(descriptor, descriptor.Min),
            Maximum = FxValueFormat.ToSlider(descriptor, descriptor.Max),
            Value = FxValueFormat.ToSlider(descriptor, value),
            VerticalAlignment = VerticalAlignment.Center,
        };

        if (slider.Maximum <= slider.Minimum)
        {
            slider.IsEnabled = false;
        }

        slider.ValueChanged += (_, e) =>
        {
            if (_syncing)
            {
                return;
            }

            var newValue = FxValueFormat.FromSlider(descriptor, e.NewValue);
            valueText.Text = FxValueFormat.Value(descriptor, newValue);
            if (AppServices.Graph.FindNode(_nodeId) is null)
            {
                return;
            }

            // Источник истины — граф: NodeChanged обновит чип и автосейв.
            AppServices.Graph.SetNodeFxParam(_nodeId, descriptor.Key, newValue);
        };

        Grid.SetColumn(label, 0);
        Grid.SetColumn(slider, 1);
        Grid.SetColumn(valueText, 2);
        grid.Children.Add(label);
        grid.Children.Add(slider);
        grid.Children.Add(valueText);

        _rows.Add((descriptor, slider, valueText));
        return grid;
    }

    private bool IsFxOn()
    {
        var node = AppServices.Graph.FindNode(_nodeId);
        return node is not null
            && node.FxEnabled.TryGetValue(_fxId, out var on)
            && on;
    }

    private void ApplyEnabled(bool enabled)
    {
        if (_syncing)
        {
            return;
        }

        // Источник истины — граф: NodeChanged обновит чип на пульте.
        AppServices.Graph.SetNodeFx(_nodeId, _fxId, enabled);
    }

    /// <summary>Граф изменился: обновляем зеркало «Включено» и ползунки из модели.</summary>
    private void OnGraphChanged(object? sender, GraphChange change)
    {
        if (change.Kind == GraphChangeKind.NodeRemoved && change.Node?.Id == _nodeId)
        {
            Close();
            return;
        }

        if (change.Kind == GraphChangeKind.Reset ||
            (change.Kind == GraphChangeKind.NodeChanged && change.Node?.Id == _nodeId))
        {
            SyncFromGraph();
        }
    }

    /// <summary>Синхронизация окна из модели без обратной записи (под <see cref="_syncing"/>).</summary>
    private void SyncFromGraph()
    {
        _syncing = true;
        try
        {
            _enabled.IsChecked = IsFxOn();
            var node = AppServices.Graph.FindNode(_nodeId);
            foreach (var (descriptor, slider, valueText) in _rows)
            {
                var value = FxParamCatalog.Get(node?.FxParams, descriptor.Key);
                valueText.Text = FxValueFormat.Value(descriptor, value);

                // Ручку под курсором не трогаем: эхо собственной правки не должно
                // дёргать ползунок из-под мыши во время перетаскивания.
                var position = FxValueFormat.ToSlider(descriptor, value);
                if (!slider.IsMouseCaptureWithin && Math.Abs(slider.Value - position) > 1e-5)
                {
                    slider.Value = position;
                }
            }
        }
        finally
        {
            _syncing = false;
        }
    }

    private static Brush BrushOf(string key, string fallback) =>
        Application.Current?.TryFindResource(key) as Brush ?? new SolidColorBrush(Color.FromRgb(
            Convert.ToByte(fallback.Substring(1, 2), 16),
            Convert.ToByte(fallback.Substring(3, 2), 16),
            Convert.ToByte(fallback.Substring(5, 2), 16)));
}
