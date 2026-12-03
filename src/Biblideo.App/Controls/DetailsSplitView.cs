using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;

namespace Biblideo.App.Controls;

public sealed class DetailsSplitView : Grid
{
    private const double SplitterWidth = 12;
    private readonly ColumnDefinition _detailsColumn = new() { Width = new GridLength(0) };
    private readonly GridSplitter _splitter;
    private double _preferredWidth = 480;

    public DetailsSplitView()
    {
        ColumnDefinitions.Add(new ColumnDefinition());
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        ColumnDefinitions.Add(_detailsColumn);

        _splitter = new GridSplitter
        {
            Width = SplitterWidth,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Stretch,
            ResizeDirection = GridResizeDirection.Columns,
            ResizeBehavior = GridResizeBehavior.PreviousAndNext,
            Visibility = Visibility.Collapsed,
            ToolTip = "Ajuster la largeur du panneau"
        };
        _splitter.SetResourceReference(StyleProperty, "DetailPaneSplitter");
        AutomationProperties.SetName(_splitter, "Largeur du panneau de détails");
        SetColumn(_splitter, 1);
        Children.Add(_splitter);
        _splitter.DragCompleted += Splitter_DragCompleted;
        _splitter.KeyUp += Splitter_KeyUp;
        SizeChanged += SplitView_SizeChanged;
    }

    internal void Open(UIElement details, ListBox list, object item)
    {
        if (details.Visibility == Visibility.Visible) return;
        details.Visibility = Visibility.Visible;
        _splitter.Visibility = Visibility.Visible;
        ResizeDetails();
        Dispatcher.InvokeAsync(() =>
        {
            if (ReferenceEquals(list.SelectedItem, item)) list.ScrollIntoView(item);
        }, DispatcherPriority.Loaded);
    }

    internal void Close(UIElement details)
    {
        details.Visibility = Visibility.Collapsed;
        _splitter.Visibility = Visibility.Collapsed;
        _detailsColumn.MinWidth = 0;
        _detailsColumn.Width = new GridLength(0);
    }

    private void SplitView_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged && _splitter.Visibility == Visibility.Visible) ResizeDetails();
    }

    private void ResizeDetails()
    {
        var listWidth = Math.Min(540, ActualWidth * 0.6);
        var maxWidth = Math.Max(0, Math.Min(740, ActualWidth - listWidth - SplitterWidth));
        var minWidth = Math.Min(345, maxWidth);
        _detailsColumn.MinWidth = minWidth;
        _detailsColumn.MaxWidth = maxWidth;
        _detailsColumn.Width = new GridLength(Math.Clamp(_preferredWidth, minWidth, maxWidth));
    }

    private void Splitter_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (!e.Canceled && e.HorizontalChange != 0) _preferredWidth = _detailsColumn.Width.Value;
    }

    private void Splitter_KeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Left or Key.Right) _preferredWidth = _detailsColumn.Width.Value;
    }
}
