using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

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
            EndThread();

            // Root counters can lag behind the reply API, in either direction.
            video.ID="guest-thread";
            ShowThread();
            await Measurement.Until(()=>Thread.Items.Count==3 && !commentLoading,"Guest thread fixture");
            var threads=await activeComments!.Rows;
            await Click(0,"展开5条回复");
            await Measurement.Until(()=>threads[0].ThreadState?.Items.Count==8 && pendingReplyLoads==0,"Truncated guest thread");
            if (threads[0].Replies!=8 || threads[0].ThreadState!.NextPage!=-1 ||
                threads[0].ThreadState!.Items.Any(r=>r.ParentID!="count" || r.Author=="" || r.Text=="") ||
                threads[0].ThreadState!.Items.Count(r=>r.ReplyTo!="")!=4)
                throw new Exception("Reply count or parent mismatch");
            CheckNoPrompt();
            await Snapshot("guest-expanded",Aside);
            var viewer = commentScroll;
            if (viewer==null || !ReferenceEquals(viewer,FindScrollViewer(Thread)))
                throw new Exception("Reopened comments did not rebind the scroll viewer");
            Measurement.Mark("guestScrollRange",viewer.ScrollableHeight);
            if (viewer.ScrollableHeight>1)
            {
                viewer.ChangeView(null,viewer.ScrollableHeight,null,true);
                await Measurement.Until(()=>viewer.VerticalOffset>0,"Cannot reach later replies");
                await Snapshot("guest-bottom",Aside);
            }
            Measurement.Mark("guestScrollOffset",viewer.VerticalOffset);
            await Click(0,"收起回复");
            await Measurement.Until(()=>threads[0].ThreadState?.Expanded==false,"Collapse");
            await Click(0,"展开8条回复");
            await Measurement.Until(()=>threads[0].ThreadState?.Expanded==true,"Cache");
            if (threads[0].ThreadState!.Items.Count!=8 || pendingReplyLoads!=0)
                throw new Exception("Cached guest replies re-requested");
            await Click(0,"收起回复");
            await Click(1,"展开1条回复");
            await Measurement.Until(()=>threads[1].ThreadState?.NextPage==1 && pendingReplyLoads==0,"Cursor lost");
            await Click(1,"展开更多回复");
            await Measurement.Until(()=>threads[1].ThreadState?.NextPage==-1 && pendingReplyLoads==0,"Missing continuation");
            if (threads[1].ThreadState!.Items.Count!=2 || threads[1].Replies!=2)
                throw new Exception("Duplicate replies or outdated total");
            await Click(2,"展开2条回复");
            await Measurement.Until(()=>threads[2].ThreadState?.ReadError=="暂时没有收到回复数据" && pendingReplyLoads==0,"Misreported empty response");
            CheckNoPrompt();
            Measurement.Mark("guestThreadRows",threads[0].ThreadState!.Items.Count);
            EndThread();

            // A long first page must cause a real ViewChanged -> next page
            // after reopening. Never call LoadNextCommentPage from this test.
            video.ID="guest-scroll";
            ShowThread();
            await Measurement.Until(()=>Thread.Items.Count>=24 && !commentLoading &&
                commentScroll is {ScrollableHeight: > 100},"Reopened comment list");
            var scroller=commentScroll!;
            if (commentIds.Contains("next")) throw new Exception("Fetched page two before scrolling");
            scroller.ChangeView(null,scroller.ScrollableHeight,null,true);
            await Measurement.Until(()=>commentIds.Contains("next") && !commentLoading,"Missing automatic comment page");
            if (Thread.Items.Count!=25 || scroller.VerticalOffset<=0)
                throw new Exception("Automatic pagination after reopening lost rows");
            Measurement.Mark("guestScrolledRows",Thread.Items.Count);
            CheckNoPrompt();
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
            EndThread();
            if (commentScroll!=null) throw new Exception("Scroll listener outlived the pane");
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
            ("pq",3840,2160,"HDR10"), ("hlg",720,1280,"HLG"), ("hlg1080",1080,1920,"HLG"),
            ("hlg4k",2160,3840,"HLG"), ("sdr10",1920,1080,"")
        })
        {
            var video=new Video { ID=Clip(name), Local=true, PlayURL=Address(name), W=width, H=height };
            // Some services repeat the sole track as a manual tier.
            if (name=="hlg") video.Qualities=[new(){Name="720P",URL=video.PlayURL}];
            if (name=="hlg4k") video.Qualities=[new(){Name="4K",URL=video.PlayURL,DynamicRange="HLG"}];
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
        Measurement.Mark("qualityTracks",7);
        await player!.CheckHdrVariants(multi);
        Measurement.Mark("hdrVariants",1);
        await player!.CheckBufferedHdr();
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
        string button=$"{Resolution.FromSize(width,height)} HDR";
        string menu=$"{button} ({expected})";
        await Measurement.Until(()=>DefinitionText.Text==button,"HDR label "+button);
        Pause(true);
        UpdateLayout();
        var entries=QualityItems().ToList();
        var info=await ReadMediaInfo();
        if (Definition.Visibility!=Visibility.Visible || Definition.ActualWidth<=0 ||
            entries.Count!=1 || entries[0].IsEnabled || entries[0].Text!=menu ||
            !info.Rows.Contains(("播放","清晰度",button)) || !info.Rows.Contains(("播放","片源动态范围",expected)))
            throw new Exception("Single-tier menu or information mismatch");
        File.AppendAllText("trace.txt",$"source={expected} button={DefinitionText.Text} menu={entries[0].Text} output={outputPeak} error={colorError}\n");
        if (mpvSelected)
        {
            if (display?.Hdr==1 && (outputPeak!=display.Value.Target || colorError!=0))
                throw new Exception("HDR monitor did not get FP16 output");
            if (display?.Hdr!=1 && outputPeak!=0) throw new Exception("HDR sent to SDR display");
            Measurement.Mark($"outputNits{expected}_{width}",outputPeak);
            var original=mpv;
            HdrPlayback=HdrPolicy.ToneMap;
            await Measurement.Until(()=>outputPeak==0 && outputPending==0,"Switch to SDR while paused");
            HdrPlayback=HdrPolicy.Auto;
            await Measurement.Until(()=>outputPeak==(display?.Target ?? 0) && outputPending==0,"Restore HDR while paused");
            if (mpv!=original || !paused || DefinitionText.Text!=button) throw new Exception("Output toggle reopened the decoder or lost source label");
        }
        string shot=expected=="HLG" ? "hlg-"+width : "hdr";
        if (Measurement.Shots)
        {
            ShowChrome();
            await snapshot(shot+"-single",Chrome);
            var popup=new MenuFlyout();
            popup.Items.Add(entries[0]);
            try
            {
                popup.ShowAt(Definition);
                await Measurement.Until(()=>entries[0].IsLoaded,"HDR quality menu");
                DependencyObject? node=entries[0];
                while (node!=null && node is not MenuFlyoutPresenter) node=VisualTreeHelper.GetParent(node);
                if (node is not UIElement presenter) throw new Exception("HDR menu presenter");
                await snapshot(shot+"-menu",presenter);
            }
            finally { popup.Hide(); }
        }
        ShowChrome();
        Width=400;
        UpdateLayout();
        if (Definition.Visibility!=Visibility.Visible || DefinitionText.ActualWidth<=0 ||
            DefinitionText.IsTextTrimmed) throw new Exception("Compact HDR label missing");
        await snapshot(shot+"-compact",Chrome);
        ClearValue(WidthProperty);
        UpdateLayout();
    }

    internal async Task CheckSwitchableTiers()
    {
        await Measurement.Until(()=>ready && FrameWidth==1920,"Default SDR tier");
        SelectResolution("最高");
        await Measurement.Until(()=>ready && FrameWidth==3840 && DefinitionText.Text=="4K HDR","Highest HDR tier");
        if (!QualityItems().Any(e=>e.Text=="4K HDR (HDR10)" && e.IsEnabled))
            throw new Exception("HDR suppressed other resolutions");
        SelectResolution("1080P");
        await Measurement.Until(()=>ready && FrameWidth==1920,"Switch back to SDR");
        await Task.Delay(180);
        if (DefinitionText.Text!="1080P" || QualityItems().Any(e=>e.Text.StartsWith("1080P HDR")))
            throw new Exception("Previous source range leaked");
    }

    internal async Task CheckBufferedHdr()
    {
        if (!UseMpv || !MpvBridge.Available) return;
        const string root="http://127.0.0.1:1/fixture/";
        foreach (var (path,backup) in new[]{("capped",""),("suffix",""),("sequential","capped"),("sequential","")})
        {
            string address=root+path;
            string expected=backup=="" ? address : root+backup;
            string[] alternatives=backup=="" ? [] : [expected];
            var video=new Video {ID=path, PlayURL=address, W=2160,H=3840, Duration=5_000_000_000,
                Qualities=[new(){URL=address,Name="4K",DynamicRange="HLG",BackupURLs=alternatives}]};
            Play(video,preference:"最高",startPosition:.783);
            await Measurement.Until(()=>ready && PositionSeconds>1.15,$"Buffered HDR {path} -> {backup}");
            Pause(true);
            if (!mpvSelected || DefinitionText.Text!="4K HDR" || sourceRange!="HLG" ||
                activeAddress!=expected || mpvSize!=(2160,3840) || bufferRoute==null ||
                outputPeak!=(display?.Target ?? 0) || earlyEnds!=0)
                throw new Exception($"Buffer recovery changed source or decoder: {path} -> {backup}");
            if (path=="sequential" && (sourceAttempt!=2 || (backup=="" && bufferedFraction!=1)))
                throw new Exception("Unseekable stream was restarted or discarded");
            File.AppendAllText("trace.txt",$"buffered={path} mirror={backup} attempts={sourceAttempt} position={PositionSeconds:0.000} output={outputPeak}\n");
        }
        Measurement.Mark("bufferedHdr",4);
    }

    internal async Task CheckHdrVariants(Video multi)
    {
        if (MediaInfo.MpvRange(new(){Transfer=2,Bt2020=1,DolbyProfile=8})!="Dolby Vision" ||
            HdrLabel("1080P","Dolby Vision",false)!="1080P HDR (Dolby Vision)" ||
            HdrLabel("1080P","Dolby Vision",true)!="1080P HDR")
            throw new Exception("Dolby Vision label");
        var hdr=new MpvBridge.DisplayInfo{Hdr=1,MaxNits=600};
        var pq=new MpvBridge.Snapshot{Renderer=MpvBridge.HdrRenderer.GpuNext,Transfer=2};
        if (OutputTarget(HdrPolicy.Auto,hdr,pq)!=600 || OutputTarget(HdrPolicy.Auto,null,pq)!=0 ||
            OutputTarget(HdrPolicy.ToneMap,hdr,pq)!=0 ||
            OutputTarget(HdrPolicy.Auto,hdr,new(){Renderer=MpvBridge.HdrRenderer.GpuNext,Transfer=1})!=0 ||
            OutputTarget(HdrPolicy.Auto,hdr,new(){Renderer=MpvBridge.HdrRenderer.None,Transfer=3})!=0 ||
            OutputTarget(HdrPolicy.Auto,hdr,new(){Renderer=MpvBridge.HdrRenderer.GpuScaled,Transfer=3})!=600 ||
            OutputTarget(HdrPolicy.Auto,new(){Hdr=1},pq)!=1000)
            throw new Exception("Unsafe display output");
        if (!Starved(new(){Frames=2,CacheKnown=1,Cache=0},4094,true) ||
            Starved(new(){Frames=2,CacheKnown=1,Cache=0},0,true) ||
            Starved(new(){Frames=80,CacheKnown=1,Cache=1},4094,true) ||
            Starved(new(){Frames=1,CacheKnown=1,Cache=2},1900,false) ||
            !Starved(new(){Seeking=1},2000,true)) throw new Exception("Stall classification");

        // Same-sized sources are distinct even before decoding. The active
        // clip is a real PQ track, the second variant tests routing only.
        var same=new Video{ID=multi.ID,Local=true,PlayURL=multi.PlayURL,W=3840,H=2160,
            Qualities=[new(){Name="4K",URL=multi.PlayURL},
                       new(){Name="4K",URL=multi.Qualities[0].URL,DynamicRange="HDR10"}]};
        foreach(var mode in new[]{"智能","最高","4K"})
            if (Resolution.Source(same,mode)!=multi.Qualities[0].URL ||
                Resolution.Source(same,mode,HdrPolicy.PreferSdr)!=multi.PlayURL)
                throw new Exception("Warm paths do not match variant policy");
        Play(same,preference:"最高",startPosition:.783);
        await Measurement.Until(()=>ready && FrameWidth==3840 && DefinitionText.Text=="4K HDR","Warm resume");
        await Measurement.Until(()=>PositionSeconds>=.78 && PositionSeconds<2,"Resume time");
        var labels=QualityItems().Select(x=>x.Text).ToArray();
        if (!labels.Contains("4K HDR (HDR10)") || !labels.Contains("4K") || FixedHdr)
            throw new Exception("Merged HDR and SDR variants");
        UpdateResolutionLabel(3840,2160,null);
        if (DefinitionText.Text!="4K HDR") throw new Exception("Forgot range on same URL");
        if (mpvSelected)
        {
            FallbackMpv(-106);
            await Measurement.Until(()=>ready && !mpvSelected && FrameWidth==3840,"Windows fallback");
            UpdateResolutionLabel(3840,2160,"SDR");
            if (DefinitionText.Text!="4K HDR") throw new Exception("Lost range on engine change");
        }
        SelectResolution("4K",2);
        await Measurement.Until(()=>ready && FrameWidth==1920,"Explicit SDR variant");
        if (DefinitionText.Text.Contains("HDR") || outputPeak!=0 || mpvSelected!=UseMpv)
            throw new Exception("HDR or decoder fallback leaked to SDR");
    }
}
