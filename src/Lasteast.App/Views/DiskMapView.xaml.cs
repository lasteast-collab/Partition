using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Lasteast.Presentation.ViewModels;

namespace Lasteast.App.Views;

/// <summary>Interactive horizontal partition map for one disk (DataContext: DiskViewModel).</summary>
public partial class DiskMapView : UserControl
{
    public static readonly DependencyProperty SelectCommandProperty = DependencyProperty.Register(
        nameof(SelectCommand), typeof(ICommand), typeof(DiskMapView));

    public static readonly DependencyProperty MapHeightProperty = DependencyProperty.Register(
        nameof(MapHeight), typeof(double), typeof(DiskMapView), new PropertyMetadata(74.0));

    public static readonly DependencyProperty ResizeCommandProperty = DependencyProperty.Register(
        nameof(ResizeCommand), typeof(ICommand), typeof(DiskMapView));

    public DiskMapView() => InitializeComponent();

    /// <summary>Receives a <see cref="SegmentResize"/> when a partition edge has been dragged.</summary>
    public ICommand? ResizeCommand
    {
        get => (ICommand?)GetValue(ResizeCommandProperty);
        set => SetValue(ResizeCommandProperty, value);
    }

    private double _bytesPerPixel;
    private ulong _dragSize;

    private static T? Ancestor<T>(DependencyObject d) where T : DependencyObject
    {
        for (var p = VisualTreeHelper.GetParent(d); p is not null; p = VisualTreeHelper.GetParent(p))
            if (p is T t) return t;
        return null;
    }

    /// <summary>
    /// The map is proportional with a minimum block width, so pixels → bytes is taken locally: this block plus the free
    /// space right after it (the room a partition grows into).
    /// </summary>
    private void Edge_DragStarted(object sender, DragStartedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: SegmentViewModel seg } thumb) return;
        var container = Ancestor<ContentPresenter>(thumb);
        double px = container?.ActualWidth ?? 1;
        double bytes = seg.SizeBytes;
        if (container is not null && ItemsControlFromContainer(container) is { } items)
        {
            var i = items.ItemContainerGenerator.IndexFromContainer(container);
            if (i >= 0 && i + 1 < items.Items.Count && items.Items[i + 1] is SegmentViewModel { IsUnallocated: true } next
                && items.ItemContainerGenerator.ContainerFromIndex(i + 1) is FrameworkElement nc)
            {
                px += nc.ActualWidth;
                bytes += next.SizeBytes;
            }
        }
        _bytesPerPixel = bytes / Math.Max(1, px);
        _dragSize = seg.Partition?.SizeBytes ?? 0;
        seg.DragText = Lasteast.Presentation.ViewModels.Text.Size(_dragSize);
    }

    private static ItemsControl? ItemsControlFromContainer(DependencyObject c) => ItemsControl.ItemsControlFromItemContainer(c);

    private void Edge_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: SegmentViewModel seg }) return;
        _dragSize = seg.SnapDrag(e.HorizontalChange * _bytesPerPixel);
        seg.DragText = Lasteast.Presentation.ViewModels.Text.Size(_dragSize);
    }

    private void Edge_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: SegmentViewModel seg }) return;
        seg.DragText = null;
        if (e.Canceled || _dragSize == seg.Partition?.SizeBytes) return;
        var arg = new SegmentResize(seg, _dragSize);
        if (ResizeCommand?.CanExecute(arg) == true) ResizeCommand.Execute(arg);
    }

    // keyboard alternative: the Resize action in the details panel (typed size or slider)

    public ICommand? SelectCommand
    {
        get => (ICommand?)GetValue(SelectCommandProperty);
        set => SetValue(SelectCommandProperty, value);
    }

    public double MapHeight
    {
        get => (double)GetValue(MapHeightProperty);
        set => SetValue(MapHeightProperty, value);
    }
}
