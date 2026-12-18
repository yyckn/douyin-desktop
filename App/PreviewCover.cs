using Microsoft.Graphics.Canvas.Effects;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace MyDouyin;

public sealed partial class PreviewCover : Grid
{
    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(
        nameof(Source),typeof(BitmapImage),typeof(PreviewCover),new PropertyMetadata(null,
            (sender,args)=>((PreviewCover)sender).SetImage((BitmapImage?)args.NewValue)));
    public BitmapImage? Source
    {
        get => (BitmapImage?)GetValue(SourceProperty);
        set => SetValue(SourceProperty,value);
    }

    private readonly ImageBrush fill=new(){Stretch=Stretch.UniformToFill};
    private readonly ImageBrush fit=new(){Stretch=Stretch.Uniform};
    private readonly Border blur=new();
    private SpriteVisual? layer;
    private static CompositionEffectFactory? factory, backdropFactory;
    private readonly bool backdrop;

    public PreviewCover() : this(false) { }

    internal PreviewCover(bool backdrop)
    {
        this.backdrop=backdrop;
        IsHitTestVisible=false;
        Background=fill;
        Children.Add(blur);
        // A black 80% overlay leaves 20% of the blurred poster visible.
        Children.Add(new Border{Background=new SolidColorBrush(Windows.UI.Color.FromArgb(backdrop?(byte)204:(byte)68,0,0,0))});
        if(!backdrop) Children.Add(new Border{Background=fit});
        Loaded+=(_,_)=>UpdateBlur();
        Unloaded+=(_,_)=>ReleaseBlur();
        SizeChanged+=(_,_)=>UpdateBlur();
        (backdrop?fill:fit).ImageOpened+=(_,_)=>UpdateBlur();
    }

    private void SetImage(BitmapImage? source)
    {
        if(!backdrop) fit.ImageSource=source;
        fill.ImageSource=backdrop?source:null;
        UpdateBlur();
    }

    private void UpdateBlur()
    {
        var image=Source;
        if(!IsLoaded || ActualWidth<1 || ActualHeight<1 || image==null || image.PixelHeight<1 ||
            !backdrop && Math.Abs(image.PixelWidth*ActualHeight/image.PixelHeight-ActualWidth)<1)
        {
            ReleaseBlur();
            return;
        }
        if(layer==null)
        {
            var compositor=ElementCompositionPreview.GetElementVisual(blur).Compositor;
            ref var effect=ref (backdrop ? ref backdropFactory : ref factory);
            effect??=compositor.CreateEffectFactory(new GaussianBlurEffect
            {
                Source=new CompositionEffectSourceParameter("cover"), BlurAmount=backdrop?60:14,
                BorderMode=EffectBorderMode.Hard, Optimization=EffectOptimization.Speed
            });
            var brush=effect.CreateBrush();
            brush.SetSourceParameter("cover",compositor.CreateBackdropBrush());
            layer=compositor.CreateSpriteVisual();
            layer.RelativeSizeAdjustment=System.Numerics.Vector2.One;
            layer.Brush=brush;
            ElementCompositionPreview.SetElementChildVisual(blur,layer);
        }
        if(!backdrop) fill.ImageSource=image;
    }

    private void ReleaseBlur()
    {
        if(!backdrop) fill.ImageSource=null;
        if(layer==null) return;
        ElementCompositionPreview.SetElementChildVisual(blur,null);
        layer.Brush?.Dispose();
        layer.Dispose();
        layer=null;
    }
}
