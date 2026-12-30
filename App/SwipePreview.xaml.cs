using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace MyDouyin;

// Keep each name with its avatar and each action with its label on narrow players.
public sealed partial class CaptionFlow : Panel
{
    protected override Windows.Foundation.Size MeasureOverride(Windows.Foundation.Size size) => LayoutRows(size.Width,false);
    protected override Windows.Foundation.Size ArrangeOverride(Windows.Foundation.Size size)
    {
        LayoutRows(size.Width,true);
        return size;
    }

    Windows.Foundation.Size LayoutRows(double width,bool arrange)
    {
        double x=0,y=0,height=0,widest=0;
        foreach (var child in Children)
        {
            if (child.Visibility==Visibility.Collapsed) continue;
            if (!arrange) child.Measure(new(width,double.PositiveInfinity));
            var size=child.DesiredSize;
            if (x>0 && x+size.Width>width)
            {
                x=0;
                y+=height;
                height=0;
            }
            if (arrange) child.Arrange(new(x,y,size.Width,size.Height));
            x+=size.Width;
            widest=Math.Max(widest,x);
            height=Math.Max(height,size.Height);
        }
        return new(widest,y+height);
    }
}

// All three positions use the same compiled page. Only the active one is interactive.
public sealed partial class SwipePreview : UserControl
{
    public SwipePreview()
    {
        InitializeComponent();
        const double idleOpacity = .8;
        foreach (var button in new[] { CaptionToggle, CaptionMix, CaptionRecommend })
        {
            button.Opacity = idleOpacity;
            button.PointerEntered += static (sender, _) => ((Button)sender).Opacity = 1;
            button.PointerExited += static (sender, _) => ((Button)sender).Opacity = idleOpacity;
        }
        CreatorScroll.SizeChanged += (_,e) =>
        {
            if (e.NewSize.Width != e.PreviousSize.Width) FitCreators();
        };
    }

    private Button? creatorToggle;
    private bool creatorsExpanded;

    internal void FinishCreators()
    {
        creatorsExpanded=false;
        creatorToggle ??= new Button { Margin=new(0,8,0,0), Padding=new(8,4,8,4) };
        creatorToggle.Click-=ToggleCreators;
        creatorToggle.Click+=ToggleCreators;
        CreatorList.Children.Add(creatorToggle);
        FitCreators();
    }

    private void ToggleCreators(object sender,RoutedEventArgs e)
    {
        creatorsExpanded=!creatorsExpanded;
        CreatorScroll.ChangeView(null,0,null,true);
        FitCreators();
    }

    private void FitCreators()
    {
        var width=CreatorScroll.ActualWidth;
        var parts=CreatorList.Children;
        if (width<=0 || creatorToggle==null || parts.Count<2) return;
        // Measure full chips before reserving space for the overflow action.
        var limit=new Windows.Foundation.Size(width,double.PositiveInfinity);
        double total=0;
        for (int i=0;i<parts.Count-1;i++)
        {
            parts[i].Visibility=Visibility.Visible;
            parts[i].Measure(limit);
            total+=parts[i].DesiredSize.Width;
        }
        if (total<=width)
        {
            creatorsExpanded=false;
            creatorToggle.Visibility=Visibility.Collapsed;
            return;
        }
        creatorToggle.Visibility=Visibility.Visible;
        creatorToggle.Content=creatorsExpanded ? "收起" : "… 展开";
        if (creatorsExpanded) return;
        creatorToggle.Measure(limit);
        double used=creatorToggle.DesiredSize.Width;
        for (int i=0;i<parts.Count-1;i++)
        {
            used+=parts[i].DesiredSize.Width;
            if (used>width) parts[i].Visibility=Visibility.Collapsed;
        }
    }
    internal PreviewCover? Blur;
    internal Video? Item { get; private set; }
    internal BitmapImage? Poster { get; private set; }
    internal PlayerView? PreviewPlayer { get; private set; }

    internal const int CaptionLineLimit = 4;
    bool canFoldCaption, captionExpanded;

    void ToggleGiftBar(object sender, RoutedEventArgs args)
    {
        if (GiftList.Items.Count==0) return;
        bool open=ReferenceEquals(sender,ShowGiftBar);
        GiftBar.Visibility=open ? Visibility.Visible : Visibility.Collapsed;
        ShowGiftBar.Visibility=open ? Visibility.Collapsed : Visibility.Visible;
    }

    void GiftPanelLoaded(object sender, RoutedEventArgs args)
    {
        var panel=(ItemsStackPanel)sender;
        DependencyObject? parent=panel;
        while (parent!=null && parent is not ScrollViewer)
            parent=VisualTreeHelper.GetParent(parent);
        if (parent is not ScrollViewer scroll) return;

        // Reserve the overlay scrollbar track only while the gifts overflow.
        void UpdateGap(DependencyObject source, DependencyProperty property)
        {
            double gap=scroll.ComputedHorizontalScrollBarVisibility==Visibility.Visible ? 16 : 3;
            if (panel.Margin.Bottom!=gap) panel.Margin=new(0,0,0,gap);
        }
        var visibility=ScrollViewer.ComputedHorizontalScrollBarVisibilityProperty;
        long token=scroll.RegisterPropertyChangedCallback(visibility,UpdateGap);
        void Detach(object sender, RoutedEventArgs args)
        {
            panel.Unloaded-=Detach;
            scroll.UnregisterPropertyChangedCallback(visibility,token);
        }
        panel.Unloaded+=Detach;
        UpdateGap(scroll,visibility);
    }

    void CaptionScrollSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (args.NewSize.Width != args.PreviousSize.Width) UpdateCaptionLimit();
    }

    internal void UpdateCaptionLimit()
    {
        double width = CaptionScroll.ActualWidth;
        if (width <= 0) return;
        // Measure only through the first overflowing line, with the same runs,
        // hyperlinks and fixed line height as the displayed caption.
        Description.MaxLines = CaptionLineLimit + 1;
        Description.Measure(new Windows.Foundation.Size(width, double.PositiveInfinity));
        canFoldCaption = Description.DesiredSize.Height > (CaptionLineLimit + .5) * Description.LineHeight;
        CaptionToggle.Visibility = canFoldCaption ? Visibility.Visible : Visibility.Collapsed;
        SetCaptionExpanded(canFoldCaption && captionExpanded);
    }

    internal void ToggleCaption() => SetCaptionExpanded(!captionExpanded);

    internal void SetCaptionExpanded(bool expanded)
    {
        Description.MaxLines = !canFoldCaption ? CaptionLineLimit : expanded ? 0 : 2;
        if (captionExpanded == expanded) return;
        captionExpanded = expanded;
        CaptionToggleIcon.Glyph = expanded ? "\uE70D" : "\uE70E";
        CaptionToggleText.Text = expanded ? "收起简介" : "展开全部简介";
        CaptionScroll.ChangeView(null, 0, null, true);
    }

    internal PlayerView Prepare(Video item, BitmapImage? cover, double offset)
    {
        Item=item;
        Poster=cover;
        Placement.Y=offset;
        if(PreviewPlayer==null)
        {
            PreviewPlayer=new PlayerView(previewOnly:true);
            PlayerSlot.Content=PreviewPlayer;
            Stage.CornerRadius=new(0);
            VideoArea.Margin=new(0);
            AuthorButton.Foreground=new SolidColorBrush(Microsoft.UI.Colors.White);
            Rail.Margin=new(0);
            foreach(var (element,host) in new (FrameworkElement,Grid)[]{
                (Caption,PreviewPlayer.CaptionHost),(Rail,PreviewPlayer.RailHost),(PlaybackHeader,PreviewPlayer.BackHost)})
            {
                ((Panel)element.Parent).Children.Remove(element);
                Grid.SetRow(element,0);
                Grid.SetColumn(element,0);
                host.Children.Add(element);
            }
        }
        Watch.Visibility=Visibility.Visible;
        return PreviewPlayer;
    }

    internal void Clear()
    {
        Visibility=Visibility.Collapsed;
        Item=null;
        Poster=null;
        Thread.Items.Clear();
        Thread.Header=Thread.Footer=null;
        PreviewPlayer?.ClearPreview();
        RailPicture.ProfilePicture=SideAvatar.ProfilePicture=null;
        Description.Blocks.Clear();
        CreatorList.Children.Clear();
        CreatorList.Tag=null;
        if(Blur!=null) Blur.Source=null;
    }
}

public sealed partial class MainWindow
{
    // Route input from the active page only. Neighboring controls have no handlers
    // that can start network requests, change tabs or act on the playing video.
    void ConnectActivePage()
    {
        Watch.SizeChanged+=WatchLayoutChanged;
        ReturnButton.Click+=Act;
        ReturnButton.SizeChanged+=(_,_)=>SizePlaybackTitle();
        OpenSearch.Click+=ExpandSearch;
        AuthorButton.Click+=Act;
        ActivePage.CaptionToggle.Click+=(_,_)=>ActivePage.ToggleCaption();
        CaptionMix.Click+=OpenCaptionMix;
        ActivePage.CaptionRecommend.Click+=Act;
        Follow.Click+=Act;
        Prev.Click+=Act;
        Next.Click+=Act;
        AvatarButton.Click+=Act;
        FollowPlus.Click+=Act;
        Like.Click+=Act;
        Discuss.Click+=Act;
        Save.Click+=Act;
        Share.Click+=Act;
        DownloadButton.Click+=Act;
        Options.Click+=Act;
        Aside.SizeChanged+=AsideSizeChanged;
        SideTabs.SelectionChanged+=SideTabChanged;
        ActivePage.LiveChat.SizeChanged+=(_,_)=>{
            var chat=ActivePage.LiveChat;
            if(followLive && chat.Visibility==Visibility.Visible && current?.Live!=null)
                chat.ChangeView(null,chat.ScrollableHeight,null,true);
        };
        ActivePage.LiveReadOnly.Click+=(_,_)=>{
            if(livePreviewOnly && current is { Live:not null } v) SetLivePreview(v,false);
            else if(!signedIn) ShowLogin(false);
        };
        CloseAside.Click+=Act;
        SideProfile.Click+=OpenSideProfile;
        ActivePage.SideFollow.Click+=Act;
        ReplyTo.Click+=CancelReply;
        Attachment.Click+=RemovePicture;
        Input.KeyDown+=InputKey;
        Input.DragOver+=DragPicture;
        Input.Drop+=DropPicture;
        Input.Paste+=PastePicture;
        Picture.Click+=Act;
        Smiles.Click+=Act;
        Bullet.Click+=BulletChanged;
        Send.Click+=SendClicked;
        foreach(Button action in ActionGroup.Children)
            ((Grid)action.Content).SizeChanged+=RailFaceSized;
        ((Grid)Options.Content).SizeChanged+=RailFaceSized;
    }

    Grid Watch => ActivePage.Watch;
    Grid VideoArea => ActivePage.VideoArea;
    Grid Stage => ActivePage.Stage;
    SystemBackdropElement VideoMica => ActivePage.VideoMica;
    ContentControl PlayerSlot => ActivePage.PlayerSlot;
    StackPanel PlaybackHeader => ActivePage.PlaybackHeader;
    Button ReturnButton => ActivePage.ReturnButton;
    Button OpenSearch => ActivePage.OpenSearch;
    TextBlock OverlayListTitle => ActivePage.OverlayListTitle;
    Grid Caption => ActivePage.Caption;
    HyperlinkButton AuthorButton => ActivePage.AuthorButton;
    TextBlock Created => ActivePage.Created;
    ScrollViewer CaptionScroll => ActivePage.CaptionScroll;
    RichTextBlock Description => ActivePage.Description;
    Button CaptionMix => ActivePage.CaptionMix;
    TextBlock CaptionMixText => ActivePage.CaptionMixText;
    Button Follow => ActivePage.Follow;
    StackPanel Rail => ActivePage.Rail;
    StackPanel StepGroup => ActivePage.StepGroup;
    Button Prev => ActivePage.Prev;
    Button Next => ActivePage.Next;
    Grid RailAuthor => ActivePage.RailAuthor;
    Button AvatarButton => ActivePage.AvatarButton;
    PersonPicture RailPicture => ActivePage.RailPicture;
    Button FollowPlus => ActivePage.FollowPlus;
    StackPanel ActionGroup => ActivePage.ActionGroup;
    Button Like => ActivePage.Like;
    PathIcon LikeIcon => ActivePage.LikeIcon;
    TextBlock LikeText => ActivePage.LikeText;
    Button Discuss => ActivePage.Discuss;
    TextBlock DiscussText => ActivePage.DiscussText;
    Button Save => ActivePage.Save;
    PathIcon SaveIcon => ActivePage.SaveIcon;
    TextBlock SaveText => ActivePage.SaveText;
    Button Share => ActivePage.Share;
    TextBlock ShareText => ActivePage.ShareText;
    Button DownloadButton => ActivePage.DownloadButton;
    Button Options => ActivePage.Options;
    Border Aside => ActivePage.Aside;
    TranslateTransform DrawerOffset => ActivePage.DrawerOffset;
    Grid AsideContent => ActivePage.AsideContent;
    Border AsideBodyFill => ActivePage.AsideBodyFill;
    TabView SideTabs => ActivePage.SideTabs;
    TabViewItem MixTab => ActivePage.MixTab;
    Button CloseAside => ActivePage.CloseAside;
    ProgressBar CommentProgress => ActivePage.CommentProgress;
    ListView Thread => ActivePage.Thread;
    Grid AuthorPanel => ActivePage.AuthorPanel;
    PersonPicture SideAvatar => ActivePage.SideAvatar;
    TextBlock SideName => ActivePage.SideName;
    Button SideProfile => ActivePage.SideProfile;
    TextBlock SideStats => ActivePage.SideStats;
    ListView SideWorks => ActivePage.SideWorks;
    ListView SideMix => ActivePage.SideMix;
    ListView SideRelated => ActivePage.SideRelated;
    Grid DraftRow => ActivePage.DraftRow;
    Button ReplyTo => ActivePage.ReplyTo;
    TextBlock ReplyAuthor => ActivePage.ReplyAuthor;
    Button Attachment => ActivePage.Attachment;
    Grid Composer => ActivePage.Composer;
    TextBox Input => ActivePage.Input;
    Button Picture => ActivePage.Picture;
    Button Smiles => ActivePage.Smiles;
    ToggleButton Bullet => ActivePage.Bullet;
    Button Send => ActivePage.Send;
}
