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
    private double lastDistance, dragVelocity;
    private ulong lastDragTime;
    private bool verticalDrag, horizontalDrag, suppressVideoTap, titlePress;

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
        lastDistance = dragVelocity = 0;
        horizontalDrag = verticalDrag = suppressVideoTap = false;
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
            if (Math.Abs(y) > Math.Abs(x)) verticalDrag = StartSwipe?.Invoke(titlePress) == true;
            else horizontalDrag = BeginPhotoDrag();
        }
        if (!verticalDrag && !horizontalDrag) return;
        double distance = horizontalDrag ? x : y;
        if (point.Timestamp > lastDragTime && distance != lastDistance)
        {
            double ms = (point.Timestamp - lastDragTime) / 1000d;
            var speed = (distance - lastDistance) / Math.Max(1, ms);
            dragVelocity = ms > 90 ? 0 : .35 * dragVelocity + .65 * speed;
            lastDragTime = point.Timestamp;
            lastDistance = distance;
        }
        if (horizontalDrag) DragPhoto(x);
        else DragSwipe?.Invoke(y);
        e.Handled = true;
    }

    private void ReleaseVideo(PointerRoutedEventArgs e)
    {
        if (videoPointer != e.Pointer.PointerId) return;
        DragVideo(e);
        var point = e.GetCurrentPoint(null);
        double x = point.Position.X - pressPoint.X, y = point.Position.Y - pressPoint.Y;
        bool vertical = verticalDrag, horizontal = horizontalDrag;
        videoPointer = null;
        horizontalDrag = verticalDrag = false;
        Gestures.ReleasePointerCapture(e.Pointer);
        if (!suppressVideoTap) return;
        e.Handled = true;
        double speed = point.Timestamp > lastDragTime + 90000 ? 0 : dragVelocity;
        if (vertical) EndSwipe?.Invoke(y, speed, false);
        else if (horizontal) EndPhotoDrag(x, speed);
    }

    internal void CancelVideoDrag()
    {
        if (videoPointer == null) return;
        bool vertical = verticalDrag, horizontal = horizontalDrag;
        videoPointer = null;
        horizontalDrag = verticalDrag = false;
        Gestures.ReleasePointerCaptures();
        if (vertical) EndSwipe?.Invoke(0, 0, true);
        if (horizontal) ResetPhotoSlide();
    }
}
