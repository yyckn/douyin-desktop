using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;

namespace MyDouyin;

public sealed partial class PlayerView
{
    internal Func<bool, bool>? StartSwipe { get; set; }
    internal event Action<double>? DragSwipe;
    internal event Action<double, double, bool>? EndSwipe;
    internal bool SwipeActive { get; set; }

    private uint? videoPointer;
    private Point pressPoint;
    private double lastDragY, velocityY;
    private ulong lastDragTime;
    private bool verticalDrag, suppressVideoTap, titlePress;

    private void PressVideo(PointerRoutedEventArgs e)
    {
        if (videoPointer != null || current == null) return;
        var point = e.GetCurrentPoint(null);
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse && !point.Properties.IsLeftButtonPressed) return;
        if (!Gestures.CapturePointer(e.Pointer)) return;
        var local = e.GetCurrentPoint(Stage).Position;
        titlePress = e.Pointer.PointerDeviceType == PointerDeviceType.Mouse && local.Y <= 32 && local.X >= 64;
        videoPointer = e.Pointer.PointerId;
        pressPoint = point.Position;
        lastDragTime = point.Timestamp;
        lastDragY = velocityY = 0;
        verticalDrag = suppressVideoTap = false;
    }

    private void DragVideo(PointerRoutedEventArgs e)
    {
        if (videoPointer != e.Pointer.PointerId) return;
        // The player is moving under the pointer. Measure in the stationary XAML root.
        var point = e.GetCurrentPoint(null);
        double x = point.Position.X - pressPoint.X, y = point.Position.Y - pressPoint.Y;
        if (!suppressVideoTap)
        {
            if (Math.Max(Math.Abs(x), Math.Abs(y)) < 7) return;
            suppressVideoTap = true;
            tapAt = 0;
            verticalDrag = Math.Abs(y) > Math.Abs(x) && StartSwipe?.Invoke(titlePress) == true;
        }
        if (!verticalDrag) return;
        if (point.Timestamp > lastDragTime && y != lastDragY)
        {
            double ms = (point.Timestamp - lastDragTime) / 1000d;
            var speed = (y - lastDragY) / Math.Max(1, ms);
            velocityY = ms > 90 ? 0 : .35 * velocityY + .65 * speed;
            lastDragTime = point.Timestamp;
            lastDragY = y;
        }
        DragSwipe?.Invoke(y);
        e.Handled = true;
    }

    private void ReleaseVideo(PointerRoutedEventArgs e)
    {
        if (videoPointer != e.Pointer.PointerId) return;
        DragVideo(e);
        var point = e.GetCurrentPoint(null);
        double x = point.Position.X - pressPoint.X, y = point.Position.Y - pressPoint.Y;
        bool vertical = verticalDrag;
        videoPointer = null;
        verticalDrag = false;
        Gestures.ReleasePointerCapture(e.Pointer);
        if (!suppressVideoTap) return;
        e.Handled = true;
        if (vertical)
            EndSwipe?.Invoke(y, point.Timestamp > lastDragTime + 90000 ? 0 : velocityY, false);
        else if (Album && Math.Abs(x) > Math.Max(55, Math.Abs(y)))
            Handle(x < 0 ? "forward" : "back");
    }

    internal void CancelVideoDrag()
    {
        if (videoPointer == null) return;
        bool vertical = verticalDrag;
        videoPointer = null;
        verticalDrag = false;
        Gestures.ReleasePointerCaptures();
        if (vertical) EndSwipe?.Invoke(0, 0, true);
    }
}
