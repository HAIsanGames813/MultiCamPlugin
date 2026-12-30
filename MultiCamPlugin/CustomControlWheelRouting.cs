using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace MultiCamPlugin;

internal static class CustomControlWheelRouting
{
    public static void Attach(FrameworkElement control) => control.PreviewMouseWheel += OnPreviewMouseWheel;

    private static void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || e.Delta == 0 || Keyboard.Modifiers != ModifierKeys.None || sender is not DependencyObject root) return;

        // Walk from the hovered element outward. Prefer the innermost viewer
        // that can still move in the requested direction, then the editing pane.
        ScrollViewer? target = null;
        for (DependencyObject? item = e.OriginalSource as DependencyObject; item is not null; item = ParentOf(item))
        {
            if (item is ScrollViewer viewer && CanScroll(viewer, e.Delta))
            {
                target = viewer;
                break;
            }
            if (ReferenceEquals(item, root)) break;
        }

        if (target is null)
        {
            for (var item = ParentOf(root); item is not null; item = ParentOf(item))
            {
                if (item is ScrollViewer viewer && CanScroll(viewer, e.Delta))
                {
                    target = viewer;
                    break;
                }
            }
        }

        if (target is null) return;
        e.Handled = true;
        target.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
        {
            RoutedEvent = Mouse.MouseWheelEvent,
            Source = target
        });
    }

    private static bool CanScroll(ScrollViewer viewer, int delta) => viewer.IsEnabled && viewer.ScrollableHeight > 0 &&
        (delta > 0 ? viewer.VerticalOffset > 0.01 : viewer.VerticalOffset < viewer.ScrollableHeight - 0.01);

    private static DependencyObject? ParentOf(DependencyObject item) => item switch
    {
        Visual or Visual3D => VisualTreeHelper.GetParent(item),
        FrameworkContentElement content => content.Parent,
        ContentElement content => ContentOperations.GetParent(content),
        _ => null
    };
}
