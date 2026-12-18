using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using System.Numerics;

namespace MyDouyin;

public sealed partial class PlayerView
{
    private bool hidingChrome;
    private int chromeRevision;

    private void AnimateChrome(bool show, bool fromHidden=false)
    {
        var revision=++chromeRevision;
        hidingChrome=!show;
        var compositor=ElementCompositionPreview.GetElementVisual(Chrome).Compositor;
        var animate=animationSettings.AnimationsEnabled && IsLoaded;
        var duration=TimeSpan.FromMilliseconds(show ? 180 : 140);
        var ease=show ? compositor.CreateCubicBezierEasingFunction(new(.16f,.8f),new(.3f,1))
                      : compositor.CreateCubicBezierEasingFunction(new(.4f,0),new(.9f,.6f));

        void Move(UIElement element, float x, float y)
        {
            ElementCompositionPreview.SetIsTranslationEnabled(element,true);
            var visual=ElementCompositionPreview.GetElementVisual(element);
            if(!animate)
            {
                visual.StopAnimation("Opacity");
                visual.StopAnimation("Translation");
                visual.Opacity=1;
                visual.Properties.InsertVector3("Translation",Vector3.Zero);
                return;
            }

            var offset=new Vector3(x,y,0);
            var move=compositor.CreateVector3KeyFrameAnimation();
            var fade=compositor.CreateScalarKeyFrameAnimation();
            if(fromHidden)
            {
                move.InsertKeyFrame(0,offset);
                fade.InsertKeyFrame(0,0);
            }
            // Without an explicit start frame Composition continues from the current
            // value, including when the pointer reverses a fade halfway through.
            move.InsertKeyFrame(1,show ? Vector3.Zero : offset,ease);
            fade.InsertKeyFrame(1,show ? 1 : 0,ease);
            move.Duration=fade.Duration=duration;
            visual.StartAnimation("Translation",move);
            visual.StartAnimation("Opacity",fade);
        }

        void FinishHide()
        {
            if(revision!=chromeRevision || !hidingChrome) return;
            hidingChrome=false;
            ChromeChanged?.Invoke(false);
            MoveNotice.Visibility=Chrome.Visibility=OverlayTools.Visibility=Preview.Visibility=
                PhotoBadge.Visibility=PhotoBar.Visibility=Visibility.Collapsed;
            if(clean) SearchVisibilityChanged?.Invoke();
            ThinProgress.Visibility=Visible(!LiveNow && !Album);
        }

        var batch=animate && !show ? compositor.CreateScopedBatch(CompositionBatchTypes.Animation) : null;
        Move(Chrome,0,12);
        Move(OverlayRail,12,0);
        Move(OverlayBack,0,-10);
        Move(OverlaySearch,0,-10);
        Move(MoveNotice,0,-10);
        Move(PhotoBadge,0,-10);
        Move(PhotoBar,0,0);
        if(batch!=null)
        {
            batch.Completed+=(_,_)=>FinishHide();
            batch.End();
        }
        else if(!show) FinishHide();
    }
}
