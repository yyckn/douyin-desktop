using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using System.Runtime.InteropServices;
using Windows.Graphics;

namespace MyDouyin;

public sealed partial class MainWindow
{
    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out PointInt32 point);
    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll", EntryPoint="SendMessageW")]
    private static extern nint SendCaptionMessage(nint hwnd, uint message, nint wParam, nint lParam);

    // Non-client drag events and AppWindow bounds both use desktop pixels.
    private readonly record struct TitleGrip(double Fraction, int Inset)
    {
        internal PointInt32 Place(PointInt32 pointer, int width) =>
            new(pointer.X-(int)Math.Round(width*Fraction), pointer.Y-Inset);
    }

    private TitleGrip? nativeGrip;
    private (uint Id, PointInt32 Start, TitleGrip Grip)? fullscreenGrip;

    private TitleGrip GrabTitle(PointInt32 point)
    {
        var pos=AppWindow.Position;
        int height=(int)Math.Round((clean?32:48)*Root.XamlRoot.RasterizationScale);
        return new(Math.Clamp((point.X-pos.X)/(double)Math.Max(1,AppWindow.Size.Width),0,1),
            Math.Clamp(point.Y-pos.Y,0,height-1));
    }

    private void InitializeTitleDrag()
    {
        var input=InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
        input.EnteringMoveSize+=(_,e)=>
        {
            nativeGrip=null;
            if(e.MoveSizeOperation==MoveSizeOperation.Move && current!=null && !mini &&
               AppWindow.Presenter is OverlappedPresenter {State:OverlappedPresenterState.Maximized})
                nativeGrip=GrabTitle(e.PointerScreenPoint);
        };
        input.WindowRectChanging+=(_,e)=>
        {
            if(nativeGrip is not { } grip || e.MoveSizeOperation!=MoveSizeOperation.Move) return;
            var rect=e.NewWindowRect;
            var origin=grip.Place(e.PointerScreenPoint,rect.Width);
            rect.X=origin.X;
            rect.Y=origin.Y;
            e.NewWindowRect=rect;
        };
        input.ExitedMoveSize+=(_,_)=>nativeGrip=null;

        // The fullscreen presenter has no native caption. Wait for a real drag so
        // clicks, the back button and touch gestures keep their usual behaviour.
        Stage.AddHandler(UIElement.PointerPressedEvent,new PointerEventHandler((_,e)=>
        {
            fullscreenGrip=null;
            if(AppWindow.Presenter.Kind!=AppWindowPresenterKind.FullScreen || authActive ||
               player?.FreeMoveActive==true || e.Pointer.PointerDeviceType!=PointerDeviceType.Mouse) return;
            var p=e.GetCurrentPoint(Stage);
            if(p.Position.Y>32 || p.Position.X<64 || !p.Properties.IsLeftButtonPressed ||
               !GetCursorPos(out var start)) return;
            fullscreenGrip=(e.Pointer.PointerId,start,GrabTitle(start));
        }),true);
        PointerEventHandler clear=(_,e)=>{
            if(fullscreenGrip?.Id==e.Pointer.PointerId) fullscreenGrip=null;
        };
        Stage.AddHandler(UIElement.PointerReleasedEvent,clear,true);
        Stage.AddHandler(UIElement.PointerCanceledEvent,clear,true);
        Stage.AddHandler(UIElement.PointerCaptureLostEvent,clear,true);
        Stage.AddHandler(UIElement.PointerMovedEvent,new PointerEventHandler(DragFromFullscreen),true);
    }

    private void DragFromFullscreen(object sender,PointerRoutedEventArgs e)
    {
        if(fullscreenGrip is not { } grip || grip.Id!=e.Pointer.PointerId) return;
        if(!e.GetCurrentPoint(Stage).Properties.IsLeftButtonPressed || current==null || authActive ||
           AppWindow.Presenter.Kind!=AppWindowPresenterKind.FullScreen || !GetCursorPos(out var point))
        {
            fullscreenGrip=null;
            return;
        }
        var threshold=4*Root.XamlRoot.RasterizationScale;
        if(Math.Abs(point.X-grip.Start.X)<threshold && Math.Abs(point.Y-grip.Start.Y)<threshold) return;
        fullscreenGrip=null;
        e.Handled=true;
        ReleaseCapture();
        Present(AppWindowPresenterKind.Default);
        if(AppWindow.Presenter is OverlappedPresenter {State:OverlappedPresenterState.Maximized} restored)
            restored.Restore();
        if(GetCursorPos(out var latest)) point=latest;
        AppWindow.Move(grip.Grip.Place(point,AppWindow.Size.Width));
        if(GetAsyncKeyState(1)>=0) return; // Mouse released while restoring the presenter.
        // Continue the existing mouse gesture in the Windows move loop (including Snap).
        const uint WM_NCLBUTTONDOWN=0x00A1;
        const int HTCAPTION=2;
        SendCaptionMessage(WinRT.Interop.WindowNative.GetWindowHandle(this),WM_NCLBUTTONDOWN,
            HTCAPTION,(point.X & 0xffff) | (point.Y << 16));
    }
}
