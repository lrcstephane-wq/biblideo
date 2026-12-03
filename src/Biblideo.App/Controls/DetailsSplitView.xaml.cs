using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;

namespace Biblideo.App.Controls;

public partial class DetailsSplitView : UserControl
{
    private const double SplitterWidth = 12;
    private double _preferredWidth = 480;

    public static readonly DependencyProperty ListContentProperty = DependencyProperty.Register(
        nameof(ListContent), typeof(UIElement), typeof(DetailsSplitView));

    public static readonly DependencyProperty DetailsContentProperty = DependencyProperty.Register(
        nameof(DetailsContent), typeof(UIElement), typeof(DetailsSplitView));

    public UIElement ListContent
    {
        get => (UIElement)GetValue(ListContentProperty);
        set => SetValue(ListContentProperty, value);
    }

    public UIElement DetailsContent
    {
        get => (UIElement)GetValue(DetailsContentProperty);
        set => SetValue(DetailsContentProperty, value);
    }

    public DetailsSplitView() => InitializeComponent();

    internal void Open(ListBox list, object item)
    {
        if (DetailsPresenter.Visibility == Visibility.Visible) return;
        DetailsPresenter.Visibility = Visibility.Visible;
        Splitter.Visibility = Visibility.Visible;
        ResizeDetails();
        Dispatcher.InvokeAsync(() =>
        {
            if (ReferenceEquals(list.SelectedItem, item)) list.ScrollIntoView(item);
        }, DispatcherPriority.Loaded);
    }

    internal void Close()
    {
        DetailsPresenter.Visibility = Visibility.Collapsed;
        Splitter.Visibility = Visibility.Collapsed;
        DetailsColumn.MinWidth = 0;
        DetailsColumn.Width = new GridLength(0);
    }

    private void SplitView_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged && DetailsPresenter.Visibility == Visibility.Visible) ResizeDetails();
    }

    private void ResizeDetails()
    {
        var listWidth = Math.Min(540, ActualWidth * 0.6);
        var maxWidth = Math.Max(0, Math.Min(740, ActualWidth - listWidth - SplitterWidth));
        var minWidth = Math.Min(345, maxWidth);
        DetailsColumn.MinWidth = minWidth;
        DetailsColumn.MaxWidth = maxWidth;
        DetailsColumn.Width = new GridLength(Math.Clamp(_preferredWidth, minWidth, maxWidth));
    }

    private void Splitter_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (!e.Canceled && e.HorizontalChange != 0) _preferredWidth = DetailsColumn.Width.Value;
    }

    private void Splitter_KeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Left or Key.Right) _preferredWidth = DetailsColumn.Width.Value;
    }
}
