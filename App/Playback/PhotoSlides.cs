using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace MyDouyin;

public sealed partial class PlayerView
{
    // Keep the actual decoded Image in the tree. A seek never replaces the
    // visible source with an undecoded bitmap, even when scrubbing backwards.
    private sealed class PhotoFrame
    {
        internal readonly CompositeTransform Transform = new();
        // The swipe stays horizontal even when the image itself is rotated.
        internal double Offset { get => Canvas.GetLeft(View); set => Canvas.SetLeft(View, value); }
        internal readonly Image View;
        internal bool Ready, TriedFallback, Failed;
        internal readonly CancellationTokenSource Lifetime = new();

        internal PhotoFrame(Stretch stretch)
        {
            View = new Image { Stretch = stretch, RenderTransform = Transform, Opacity = 0 };
            Offset = 0;
        }
    }

    private readonly Dictionary<int, PhotoFrame> photoFrames = [];
    private int visiblePhoto = -1, pendingDirection;
    private Storyboard? photoSlide;
    private AlbumBuffer? albumBuffer;
    private int photoDirection=1;
    private long lastPhotoChange;

    internal int VisiblePhotoIndex()
    {
        // During a transition use the decoded frame closest to the viewport center.
        int index = visiblePhoto;
        double distance = Math.Abs(PhotoOffset.X);
        foreach (var (key, frame) in photoFrames)
        {
            if (!frame.Ready || frame.View.Opacity == 0) continue;
            double offset = Math.Abs(frame.Offset + PhotoOffset.X);
            if (offset >= distance) continue;
            index = key;
            distance = offset;
        }
        return index;
    }

    private int NeighborPhoto(int direction)
    {
        int count = current!.Album!.Photos.Length;
        return (photo + direction + count) % count;
    }

    private void StepPhoto(int direction)
    {
        Seek(NeighborPhoto(direction) * PhotoSeconds, direction);
    }

    private void LoadPhoto(int index)
    {
        if (photoFrames.ContainsKey(index)) return;
        var item = current!.Album!.Photos[index];
        var frame = new PhotoFrame(Still.Stretch);
        photoFrames.Add(index, frame);
        var view = frame.View;
        SizePicture(view, frame.Transform, Stage.ActualWidth, Math.Max(0, Stage.ActualHeight - DrawerInset.Y));
        view.Tag = index;
        view.ImageOpened += PhotoOpened;
        view.ImageFailed += PhotoFailed;
        PhotoStrip.Children.Add(view);
        if(albumBuffer!=null) _=DecodePhoto(albumBuffer,index,frame,item);
        else UsePhotoUrl(frame,item);
    }

    private async Task DecodePhoto(AlbumBuffer cache,int index,PhotoFrame frame,Photo item)
    {
        var token=frame.Lifetime.Token;
        try
        {
            using var image=await cache.Read(index,token);
            if(token.IsCancellationRequested)return;
            if(image!=null)
            {
                using var stream=image.AsRandomAccessStream();
                var source=new BitmapImage();
                if(Math.Max(item.W,item.H)>2560)
                {
                    if(item.W>item.H)source.DecodePixelWidth=2560;
                    else source.DecodePixelHeight=2560;
                }
                frame.View.Source=source;
                await source.SetSourceAsync(stream).AsTask(token);
                if(!token.IsCancellationRequested && source.PixelWidth>0) MarkPhotoReady(frame.View);
                return;
            }
        }
        catch(Exception) { /* Fall back to the normal URL loader if the cache or decoder fails. */ }
        if(!token.IsCancellationRequested)UsePhotoUrl(frame,item);
    }

    private void UsePhotoUrl(PhotoFrame frame,Photo item)
    {
        var view=frame.View;
        var source = Bitmap(item.URL);
        frame.TriedFallback = source == null;
        view.Source = source ?? Bitmap(item.FallbackURL);
        if (view.Source == null) frame.Failed = true;
    }

    private void PhotoOpened(object sender, RoutedEventArgs args) => MarkPhotoReady(sender);

    private void MarkPhotoReady(object sender)
    {
        if (sender is not Image { Tag: int index } view || !photoFrames.TryGetValue(index, out var frame)
            || frame.View != view || frame.Ready) return;
        frame.Ready = true;
        if (photo == index) PresentPhoto();
    }

    private void PhotoFailed(object sender, ExceptionRoutedEventArgs args)
    {
        if (sender is not Image { Tag: int index } view || !photoFrames.TryGetValue(index, out var frame)
            || frame.View != view || frame.Ready) return;
        var item = current!.Album!.Photos[index];
        if (!frame.TriedFallback && item.FallbackURL != item.URL && Bitmap(item.FallbackURL) is { } fallback)
        {
            frame.TriedFallback = true;
            view.Source = fallback;
            return;
        }
        frame.Failed = true;
        if (photo == index) Hint("图片加载失败");
    }

    private void RemovePhoto(int index)
    {
        if (!photoFrames.Remove(index, out var frame)) return;
        frame.Lifetime.Cancel();
        frame.Lifetime.Dispose();
        frame.View.ImageOpened -= PhotoOpened;
        frame.View.ImageFailed -= PhotoFailed;
        PhotoStrip.Children.Remove(frame.View);
        frame.View.Source = null;
    }

    private void CachePhotos()
    {
        var photos=current!.Album!.Photos;
        int count=photos.Length;
        albumBuffer?.Focus(photo,photoDirection);
        // Bound the decoded window by pixel cost, not the size of the album.
        var keep=new HashSet<int>{photo};
        if(visiblePhoto>=0)keep.Add(visiblePhoto);
        LoadPhoto(photo);
        long budget=96L<<20;
        for(int n=1;n<count && n<=16;n++)
        {
            int delta=n%2==0 ? -n/2 : (n+1)/2;
            int index=(photo+count+delta*photoDirection)%count;
            var item=photos[index];
            budget-=item.W>0 && item.H>0 ? 4L*item.W*item.H : 8L<<20;
            if(n>2 && (budget<0 || albumBuffer==null))break;
            keep.Add(index);
            LoadPhoto(index);
        }
        foreach(int index in photoFrames.Keys.ToArray())
            if(!keep.Contains(index))RemovePhoto(index);
    }

    private void ShowPhoto(int index, int direction = 0)
    {
        if (current?.Album is not { } album || (uint)index >= album.Photos.Length) return;
        if (index == photo)
        {
            if (direction == 0)
            {
                ResetPhotoSlide();
                if (!dragging) CachePhotos();
            }
            return;
        }
        if(photo<0 && album.Photos.Length>1 && !current.Local)
        {
            try { albumBuffer=new AlbumBuffer(album.Photos); }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { }
        }
        bool rapid=photo>=0 && Now-lastPhotoChange<250;
        if(photo>=0)lastPhotoChange=Now;
        photoDirection=direction!=0 ? Math.Sign(direction) : index<photo ? -1 : 1;
        if (photoSlide != null) ResetPhotoSlide();
        CloseMotion();
        pendingDirection = !rapid && CanSlide && !freeMove && visiblePhoto == photo && photo >= 0 ? direction : 0;
        photo = index;
        PhotoIndex.Text = $"{index + 1} / {album.Photos.Length}";
        CachePhotos();
        if (photoSlide != null) return;
        if (photoFrames[index].Ready) PresentPhoto();
        else
        {
            CenterPhoto();
            if (photoFrames[index].Failed) Hint("图片加载失败");
        }
    }

    private void PresentPhoto()
    {
        if (pendingDirection != 0 && Stage.ActualWidth > 0)
        {
            PlaceNeighbor(photo, pendingDirection);
            AnimatePhoto(-pendingDirection * Stage.ActualWidth);
        }
        else ResetPhotoSlide();
    }

    private void StartVisibleMotion()
    {
        if (!dragging && !listening && !motionForSlide && photo >= 0 && visiblePhoto == photo)
            SetMotionPhoto(current!.Album!.Photos[photo]);
    }

    private void CenterPhoto()
    {
        PhotoOffset.X = 0;
        foreach (var (index, frame) in photoFrames)
        {
            frame.Offset = 0;
            frame.View.Opacity = index == visiblePhoto ? 1 : 0;
        }
    }

    private void ResetPhotoSlide()
    {
        photoSlide?.Stop();
        photoSlide = null;
        pendingDirection = 0;
        if (photoFrames.GetValueOrDefault(photo)?.Ready == true)
        {
            visiblePhoto = photo;
            Still.Source = null;
        }
        CenterPhoto();
        StartVisibleMotion();
    }

    private void ClearPhotos()
    {
        photoSlide?.Stop();
        photoSlide = null;
        pendingDirection = 0;
        visiblePhoto = -1;
        PhotoOffset.X = 0;
        foreach (int index in photoFrames.Keys.ToArray()) RemovePhoto(index);
        albumBuffer?.Dispose();
        albumBuffer=null;
        lastPhotoChange=0;
    }

    private void PlaceNeighbor(int index, int direction)
    {
        var frame = photoFrames[index];
        frame.Offset = direction * Stage.ActualWidth;
        frame.View.Opacity = 1;
    }

    private void AnimatePhoto(double target)
    {
        double distance = Math.Abs(target - PhotoOffset.X);
        if (!CanSlide || distance < 1) { ResetPhotoSlide(); return; }
        var slide = photoSlide = new Storyboard();
        var move = new DoubleAnimation
        {
            From = PhotoOffset.X, To = target,
            Duration = TimeSpan.FromMilliseconds(100 + 140 * distance / Math.Max(1, Stage.ActualWidth)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(move, PhotoOffset);
        Storyboard.SetTargetProperty(move, "X");
        slide.Children.Add(move);
        slide.Completed += (_, _) => { if (photoSlide == slide) ResetPhotoSlide(); };
        slide.Begin();
    }

    private bool BeginPhotoDrag()
    {
        if (listening || dragging || current?.Album?.Photos.Length is not > 1) return false;
        if (photoSlide != null) ResetPhotoSlide();
        if (photo < 0 || visiblePhoto != photo) return false;
        CachePhotos();
        PhotoStrip.Opacity = 1;
        return true;
    }

    private void DragPhoto(double x)
    {
        int direction = x <= 0 ? 1 : -1;
        int index = NeighborPhoto(direction);
        double width = Stage.ActualWidth;
        if (photoFrames.GetValueOrDefault(index)?.Ready == true) PlaceNeighbor(index, direction);
        else width *= .15;
        PhotoOffset.X = Math.Clamp(x, -width, width);
    }

    private void EndPhotoDrag(double x, double speed)
    {
        bool flick = Math.Abs(x) >= 18 && Math.Abs(speed) > .55 && Math.Sign(speed) == Math.Sign(x);
        if (flick || Math.Abs(x) >= Math.Clamp(Stage.ActualWidth * .19, 45, 160))
        {
            StepPhoto(x < 0 ? 1 : -1);
            ShowChrome();
        }
        else AnimatePhoto(0);
    }
}
