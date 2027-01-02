using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;

namespace MyDouyin;

public sealed partial class MainWindow
{
    async Task CheckReplyAccess(Video video)
    {
        // The same local clip keeps playing. Only the test worker supplies comments.
        video.Local=false;
        try
        {
            ShowThread();
            await Measurement.Until(()=>Thread.Items.Count==3 && !commentLoading,"Reply fixture");
            var roots=await activeComments!.Rows;
            Root.UpdateLayout();
            Button Toggle(int index)
            {
                var body=(StackPanel)((ContentControl)Thread.Items[index]).Content;
                var bar=(Grid)body.Children.Last();
                return bar.Children.OfType<Button>().Single(b=>b.Visibility==Visibility.Visible);
            }
            async Task Expand(int index)
            {
                // Only the first two roots are built eagerly. Let the ListView
                // realize later rows before invoking the actual button.
                var slot=(ContentControl)Thread.Items[index];
                Thread.ScrollIntoView(slot);
                await Measurement.Until(()=>slot.IsLoaded && slot.Content!=null,"Realized reply row");
                var button=Toggle(index);
                if (AutomationProperties.GetName(button)!="展开1条回复")
                    throw new Exception("Unexpected reply count");
                ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
            }
            for(int i=0;i<2;i++)
            {
                await Expand(i);
                await Measurement.Until(()=>AutomationProperties.GetName(Toggle(i))=="收起回复","Missing replies");
            }
            Notice.IsOpen=false;
            await Expand(2);
            await Measurement.Until(()=>Notice.IsOpen || authActive || waitingForCommentPanel,"No challenge action");
            if (authActive || waitingForCommentPanel || Notice.ActionButton is not Button { Content:"去验证" } ||
                pendingReplyLoads!=0 || roots[0].ThreadState?.Items.Single().ID!="one" ||
                roots[1].ThreadState?.Items.Single().ID!="two")
                throw new Exception("Challenge opened a modal or removed previously loaded replies");
            Measurement.Mark("replyAccess",3);
        }
        finally
        {
            Notice.IsOpen=false;
            EndThread();
            video.Local=true;
        }
    }

    async Task CheckHdrPlayback()
    {
        static string Clip(string name) => Path.Combine(AppContext.BaseDirectory,$"test-{name}.mp4");
        static string Address(string name) => new Uri(Clip(name)).AbsoluteUri;
        foreach (var (name,width,height,label) in new[] {
            ("pq",3840,2160,"4K HDR10"), ("hlg",720,1280,"720P HLG"), ("sdr10",1920,1080,"")
        })
        {
            var video=new Video { ID=Clip(name), Local=true, PlayURL=Address(name), W=width, H=height };
            // Some services repeat the sole track as a manual tier.
            if (name=="hlg") video.Qualities=[new(){Name="720P",URL=video.PlayURL}];
            items.Clear();
            items.Add(new Card { Video=video });
            OpenVideo(video,0);
            await player!.CheckSingleTier(width,height,label,Snapshot);
        }

        var multi=new Video {
            ID=Clip("pq"), Local=true, PlayURL=Address("sdr10"), W=1920, H=1080,
            Qualities=[new(){Name="4K",URL=Address("pq")},new(){Name="1080P",URL=Address("sdr10")}]
        };
        items.Clear();
        items.Add(new Card { Video=multi });
        OpenVideo(multi,0);
        await player!.CheckSwitchableTiers();
        Measurement.Mark("qualityTracks",5);
    }
}

public sealed partial class PlayerView
{
    internal async Task CheckSingleTier(int width,int height,string expected,Func<string,UIElement?,Task> snapshot)
    {
        await Measurement.Until(()=>ready && FrameWidth==width && FrameHeight==height,"Video dimensions");
        if (mpvSelected!=UseMpv) throw new Exception("Selected playback engine fell back");
        if (expected=="")
        {
            await Task.Delay(180);
            if (Definition.Visibility!=Visibility.Collapsed || DefinitionText.Text.Contains("HDR") ||
                DefinitionText.Text.Contains("HLG")) throw new Exception("10-bit SDR labeled HDR");
            return;
        }
        await Measurement.Until(()=>DefinitionText.Text==expected,"HDR label "+expected);
        Pause(true);
        UpdateLayout();
        var entries=QualityItems().ToList();
        var info=await ReadMediaInfo();
        if (Definition.Visibility!=Visibility.Visible || Definition.ActualWidth<=0 ||
            entries.Count!=1 || entries[0].IsEnabled || entries[0].Text!=expected ||
            !info.Rows.Contains(("播放","清晰度",expected)))
            throw new Exception("Single-tier menu or information mismatch");
        if (width==3840) await snapshot("hdr-single",Chrome);
        Width=400;
        UpdateLayout();
        if (Definition.Visibility!=Visibility.Visible || DefinitionText.ActualWidth<=0 ||
            DefinitionText.IsTextTrimmed) throw new Exception("Compact HDR label missing");
        if (width==3840) await snapshot("hdr-compact",Chrome);
        ClearValue(WidthProperty);
        UpdateLayout();
    }

    internal async Task CheckSwitchableTiers()
    {
        await Measurement.Until(()=>ready && FrameWidth==1920,"Default SDR tier");
        SelectResolution("最高");
        await Measurement.Until(()=>ready && FrameWidth==3840 && DefinitionText.Text=="最高(4K HDR10)","Highest HDR tier");
        if (!QualityItems().Any(e=>e.Text=="4K HDR10" && e.IsEnabled))
            throw new Exception("HDR suppressed other resolutions");
        SelectResolution("1080P");
        await Measurement.Until(()=>ready && FrameWidth==1920,"Switch back to SDR");
        await Task.Delay(180);
        if (DefinitionText.Text!="1080P" || QualityItems().Any(e=>e.Text.StartsWith("1080P HDR")))
            throw new Exception("Previous source range leaked");
    }
}
