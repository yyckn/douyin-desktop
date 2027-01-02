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
        // The clip is local; all RPCs go to Fixture.go.txt, not a real account.
        var original=video.ID;
        bool accountBefore=signedIn;
        int generation=authGeneration;
        video.Local=false;
        Notice.IsOpen=false;
        void CheckNoPrompt()
        {
            if (authActive || authGeneration!=generation || Notice.IsOpen || signedIn!=accountBefore ||
                AccountOverlay.Visibility==Visibility.Visible || pendingReplyLoads!=0 ||
                CommentProgress.Visibility!=Visibility.Collapsed)
                throw new Exception("A read opened an account UI, changed login, or left a spinner");
        }
        static void Invoke(Button button) =>
            ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
        StackPanel Body(int i) => (StackPanel)((ContentControl)Thread.Items[i]).Content;
        Button Find(int i,string title) => ((Grid)Body(i).Children.Last()).Children.OfType<Button>()
            .Single(b=>b.Visibility==Visibility.Visible && AutomationProperties.GetName(b)==title);
        async Task Click(int i,string title)
        {
            var slot=(ContentControl)Thread.Items[i];
            Thread.ScrollIntoView(slot);
            await Measurement.Until(()=>slot.IsLoaded && slot.Content!=null,"Realized reply row");
            Invoke(Find(i,title));
        }
        async Task<Button> FooterRetry()
        {
            await Measurement.Until(()=>!commentLoading && Thread.Footer is StackPanel,"Inline root failure");
            var panel=(StackPanel)Thread.Footer;
            if (!panel.Children.OfType<TextBlock>().Single().Text.Contains("游客"))
                throw new Exception("Guest status missing");
            CheckNoPrompt();
            return panel.Children.OfType<Button>().Single();
        }
        try
        {
            ShowThread();
            await Measurement.Until(()=>Thread.Items.Count==4 && !commentLoading,"Reply fixture");
            var roots=await activeComments!.Rows;
            Root.UpdateLayout();
            for(int i=0;i<2;i++)
            {
                await Click(i,"展开1条回复");
                await Measurement.Until(()=>roots[i].ThreadState?.Expanded==true && pendingReplyLoads==0,"Missing replies");
            }
            await Click(2,"展开1条回复");
            await Measurement.Until(()=>roots[2].ThreadState?.ReadError!=null && pendingReplyLoads==0,"Inline reply error");
            if (roots[0].ThreadState?.Items.Single().ID!="one" ||
                roots[1].ThreadState?.Items.Single().ID!="two" || !Find(2,"重试").IsEnabled)
                throw new Exception("First reply restriction destroyed earlier threads");
            CheckNoPrompt();
            Measurement.Mark("replyAccess",3);

            // A blocked next page must not erase or duplicate the first page.
            await Click(3,"展开2条回复");
            await Measurement.Until(()=>roots[3].ThreadState?.NextPage==1 && pendingReplyLoads==0,"Partial reply thread");
            await Click(3,"展开1条回复");
            await Measurement.Until(()=>roots[3].ThreadState?.ReadError!=null && pendingReplyLoads==0,"Restricted continuation");
            if (roots[3].ThreadState is not {NextPage:1,Items:[{ID:"kept"}]} ||
                !Find(3,"收起回复").IsEnabled || !Find(3,"重试").IsEnabled)
                throw new Exception("Reply pagination lost its cursor or rows");
            CheckNoPrompt();
            await Snapshot("guest-replies",Aside);
            EndThread();

            // Failed speculative reads are observed once and not replayed by
            // the foreground pane. Neither closing nor reopening is a retry.
            video.ID="guest-limited";
            var lead=QueueComments(video,1);
            try { await lead.Rows; throw new Exception("Expected a guest restriction"); }
            catch (ApiException ex) when (ex.GuestRestricted && !ex.Verify && !ex.NeedLogin) { }
            AdvanceComments(video,selected);
            ShowThread();
            await FooterRetry();
            EndThread();
            ShowThread();
            var retry=await FooterRetry();
            if (commentPage!=0 || Thread.Items.Count!=0)
                throw new Exception("Automatic retry on open");
            await Snapshot("guest-comments",Aside);
            Invoke(retry);
            await Measurement.Until(()=>Thread.Items.Count==1 && !commentLoading,"Manual retry");
            LoadNextCommentPage();
            await FooterRetry();
            if (commentPage!=1 || Thread.Items.Count!=1 || !commentIds.Contains("recovered"))
                throw new Exception("Guest restriction lost an existing page");
            await Snapshot("guest-page",Aside);
            // The same fixture must still route a publish challenge to the
            // interactive flow, but never actually open a web page in tests.
            try
            {
                await Api.Call<Comment>("PublishComment",new {video.ID,text="offline fixture"});
                throw new Exception("Lost publish verification");
            }
            catch (ApiException ex) when (ex.Verify && !ex.GuestRestricted) { }
            CheckNoPrompt();
            Measurement.Mark("guestRestrictions",5);
        }
        finally
        {
            Notice.IsOpen=false;
            EndThread();
            video.ID=original;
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
