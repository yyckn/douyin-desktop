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

    private (uint Id, PointInt32 Start, TitleGrip Grip)? fullscreenGrip;
    private TitleGrip? movingGrip;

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
            // The window-only fullscreen mode still uses a native title bar.
            if(movingGrip==null && e.MoveSizeOperation==MoveSizeOperation.Move &&
               current!=null && !mini && !authActive && GetAsyncKeyState(1)<0 &&
               AppWindow.Presenter is OverlappedPresenter {State:OverlappedPresenterState.Maximized})
                movingGrip=GrabTitle(e.PointerScreenPoint);
        };
        input.WindowRectChanging+=(_,e)=>
        {
            if(movingGrip is not { } grip || e.MoveSizeOperation!=MoveSizeOperation.Move ||
               AppWindow.Presenter is not OverlappedPresenter {State:OverlappedPresenterState.Restored} ||
               GetAsyncKeyState(1)>=0) return;
            // Keep the original grab point even if the pointer moved during layout.
            // Leave resizing, maximizing and Snap bounds to Windows.
            var rect=e.NewWindowRect;
            var origin=grip.Place(e.PointerScreenPoint,rect.Width);
            rect.X=origin.X;
            rect.Y=origin.Y;
            e.NewWindowRect=rect;
        };
        input.ExitedMoveSize+=(_,_)=>movingGrip=null;

        // The fullscreen presenter has no native caption. Wait for a real drag so
        // clicks, the back button and touch gestures keep their usual behaviour.
        Stage.AddHandler(UIElement.PointerPressedEvent,new PointerEventHandler((_,e)=>
        {
            fullscreenGrip=null;
            if(AppWindow.Presenter.Kind!=AppWindowPresenterKind.FullScreen || authActive ||
               player?.FreeMoveActive==true || e.Pointer.PointerDeviceType!=PointerDeviceType.Mouse) return;
            var p=e.GetCurrentPoint(Stage);
            if(p.Position.Y>32 || p.Position.X<64 || !p.Properties.IsLeftButtonPressed) return;
            // Use the press event, not a later cursor sample during a fast drag.
            var press=e.GetCurrentPoint(Root).Position;
            var scale=Root.XamlRoot.RasterizationScale;
            var pos=AppWindow.Position;
            var start=new PointInt32(pos.X+(int)Math.Round(press.X*scale),pos.Y+(int)Math.Round(press.Y*scale));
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
        RestorePresenter(dragging:true);
        LayoutPlayer();
        // Finish the presenter change before entering the modal Win32 move loop.
        DispatcherQueue.TryEnqueue(()=>ContinueTitleDrag(grip.Grip,point));
    }

    private void ContinueTitleDrag(TitleGrip grip,PointInt32 point)
    {
        if(closing || current==null || mini || authActive ||
           AppWindow.Presenter is not OverlappedPresenter {State:OverlappedPresenterState.Restored}) return;
        Root.UpdateLayout();
        if(GetCursorPos(out var latest)) point=latest;
        AppWindow.Move(grip.Place(point,AppWindow.Size.Width));
        if(GetAsyncKeyState(1)>=0) return; // Mouse released while restoring the presenter.
        // Continue the existing mouse gesture in the Windows move loop (including Snap).
        const uint WM_NCLBUTTONDOWN=0x00A1;
        const int HTCAPTION=2;
        movingGrip=grip;
        try
        {
            if(GetCursorPos(out var cursor) && (cursor.X!=point.X || cursor.Y!=point.Y))
            {
                point=cursor;
                AppWindow.Move(grip.Place(point,AppWindow.Size.Width));
            }
            SendCaptionMessage(WinRT.Interop.WindowNative.GetWindowHandle(this),WM_NCLBUTTONDOWN,
                HTCAPTION,(point.X & 0xffff) | (point.Y << 16));
        }
        finally { movingGrip=null; }
    }
}
