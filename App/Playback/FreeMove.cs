using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;

namespace MyDouyin;

public sealed partial class PlayerView
{
    internal event Action<FrameworkElement,Point>? VideoMenuRequested;
    private bool freeMove;
    internal bool FreeMoveActive => freeMove;
    private uint? panPointer;
    private Point lastPan;

    private void VideoRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (e.PointerDeviceType != PointerDeviceType.Mouse && suppressVideoTap) return;
        if(current is not {Local:false,Live:null}) return;
        tapAt=0;
        e.Handled=true;
        VideoMenuRequested?.Invoke(Gestures,e.GetPosition(Gestures));
    }

    private void ExitMove(object sender,RoutedEventArgs e) => SetFreeMove(false);

    private void SetFreeMove(bool enabled)
    {
        CancelVideoDrag();
        if(enabled && listening) { listening=false; ApplyListening(); UpdateButtons(); }
        freeMove=enabled;
        panPointer=null;
        Gestures.ReleasePointerCaptures();
        Gestures.ManipulationMode=enabled
            ? ManipulationModes.TranslateX | ManipulationModes.TranslateY | ManipulationModes.Scale
            : ManipulationModes.None;
        Zoom.TranslateX=Zoom.TranslateY=0;
        wheelDelta=0;
        tapAt=0;
        ApplyScale();
        if (!enabled) hovering=false;
        ShowChrome();
    }

    // The surface scales around its centre. Keep the point under the cursor or pinch centre fixed.
    private void TransformPicture(Point focus,double factor,double dx,double dy)
    {
        if(!double.IsFinite(factor) || factor<=0) return;
        double scale=Math.Clamp(Zoom.ScaleX*factor,.25,8);
        double ratio=scale/Zoom.ScaleX;
        double w=Surface.ActualWidth, h=Surface.ActualHeight;
        double x=focus.X-w/2, y=focus.Y-h/2;
        double limitX=w*.45, limitY=h*.45;
        if (videoAspect>0 && mode==0)
        {
            limitX+=Math.Min(w,h*videoAspect)*scale*.45;
            limitY+=Math.Min(h,w/videoAspect)*scale*.45;
        }
        else if (mode!=0)
        {
            limitX*=1+scale;
            limitY*=1+scale;
        }
        Zoom.TranslateX=Math.Clamp(x+(Zoom.TranslateX+dx-x)*ratio,-limitX,limitX);
        Zoom.TranslateY=Math.Clamp(y+(Zoom.TranslateY+dy-y)*ratio,-limitY,limitY);
        Zoom.ScaleX=Zoom.ScaleY=scale;
        tapAt=0;
        ShowChrome();
    }

    private void PanPressed(object sender,PointerRoutedEventArgs e)
    {
        if(!freeMove) { PressVideo(e); return; }
        suppressVideoTap=false;
        if(e.Pointer.PointerDeviceType!=PointerDeviceType.Mouse) return;
        var p=e.GetCurrentPoint(Gestures);
        if(!p.Properties.IsLeftButtonPressed || !Gestures.CapturePointer(e.Pointer)) return;
        panPointer=e.Pointer.PointerId;
        lastPan=p.Position;
        e.Handled=true;
    }

    private void PanMoved(object sender,PointerRoutedEventArgs e)
    {
        if(!freeMove) { DragVideo(e); return; }
        if(panPointer!=e.Pointer.PointerId) return;
        var p=e.GetCurrentPoint(Gestures).Position;
        TransformPicture(p,1,p.X-lastPan.X,p.Y-lastPan.Y);
        lastPan=p;
        e.Handled=true;
    }

    private void PanReleased(object sender,PointerRoutedEventArgs e)
    {
        if(!freeMove) { ReleaseVideo(e); return; }
        if(panPointer!=e.Pointer.PointerId) return;
        panPointer=null;
        Gestures.ReleasePointerCapture(e.Pointer);
        e.Handled=true;
    }

    private void PanLost(object sender,PointerRoutedEventArgs e)
    {
        if(videoPointer==e.Pointer.PointerId) CancelVideoDrag();
        if(panPointer==e.Pointer.PointerId) panPointer=null;
    }

    private void PanDelta(object sender,ManipulationDeltaRoutedEventArgs e)
    {
        if(!freeMove || e.PointerDeviceType==PointerDeviceType.Mouse) return;
        var d=e.Delta;
        TransformPicture(e.Position,d.Scale,d.Translation.X,d.Translation.Y);
        e.Handled=true;
    }
}
