using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
namespace MyDouyin;

public sealed partial class PlayerView
{
    static readonly int[] areas=[10,25,50,75,100];
    static readonly double[] factors=[.5,.75,1,1.25,1.5];
    int bulletArea=1,bulletOpacity=100,bulletSize=15,bulletMotion=2;
    bool syncBullets=true;
    Microsoft.UI.Xaml.Media.FontFamily? bulletFont;
    double bulletFactor=1;

    void SetBulletOpacity(int percent)
    {
        bulletOpacity=Math.Clamp(percent,10,100);
        foreach(var line in Comments.Children) line.Opacity=bulletOpacity/100d;
    }

    void RefreshBulletRate()
    {
        var next=factors[bulletMotion]*(syncBullets?EffectiveRate:1);
        if(next==bulletFactor)return;
        var time=frozenAt!=0?frozenAt:Now;
        for(int i=0;i<lanes.Length;i++)
        {
            var lane=lanes[i];
            if(lane.ExitAt>time)
                lanes[i]=new(time+(long)Math.Ceiling((lane.ExitAt-time)*bulletFactor/next),lane.Speed*next/bulletFactor);
        }
        bulletFactor=next;
        foreach(var controller in bulletAnimations.Values) controller.PlaybackRate=(float)next;
    }

    void OpenBulletSettings(object sender,RoutedEventArgs args)
    {
        var panel=new StackPanel{Spacing=6,Width=Math.Clamp(ActualWidth-60,180,300)};
        var flyout=new Flyout{Placement=FlyoutPlacementMode.Top,Content=new ScrollViewer{
            Content=panel,MaxHeight=Math.Max(120,ActualHeight-100),HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled}};
        void Toggle(string title,bool value,Action<bool> change)
        {
            var toggle=new ToggleSwitch{Header=title,IsOn=value,OnContent="开",OffContent="关"};
            toggle.Toggled+=(_,_)=>{change(toggle.IsOn);saveAt=Now+200;};
            panel.Children.Add(toggle);
        }
        void Range(string title,int min,int max,int value,Func<int,string> format,Action<int> change)
        {
            var text=new TextBlock{Text=title+"   "+format(value)};
            var slider=new Slider{Minimum=min,Maximum=max,StepFrequency=1,Value=value,IsThumbToolTipEnabled=false};
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(slider,title);
            slider.ValueChanged+=(_,e)=>{
                int n=(int)Math.Round(e.NewValue);
                text.Text=title+"   "+format(n);
                change(n);
                saveAt=Now+200;
            };
            panel.Children.Add(text);
            panel.Children.Add(slider);
        }
        Toggle("弹幕总开关",DanmakuEnabled,on=>{if(on!=DanmakuEnabled)Handle("danmaku");});
        Range("显示区域",0,4,bulletArea,n=>areas[n]+"%",n=>{bulletArea=n;ClearBullets();});
        Range("不透明度",10,100,bulletOpacity,n=>n+"%",SetBulletOpacity);
        Range("弹幕字号",12,36,bulletSize,n=>n.ToString(),n=>{bulletSize=n;ClearBullets();});
        string[] names=["很慢","较慢","正常","较快","很快"];
        Range("弹幕速度",0,4,bulletMotion,n=>names[n],n=>{bulletMotion=n;RefreshBulletRate();});
        const string inherited="跟随界面字体";
        var selected=bulletFont?.Source ?? inherited;
        var fonts=new ComboBox
        {
            Header="弹幕字体",HorizontalAlignment=HorizontalAlignment.Stretch,
            IsTextSearchEnabled=true,
            ItemsSource=MainWindow.InstalledFonts().Prepend(selected).Prepend(inherited).Distinct().ToArray(),
            SelectedItem=selected
        };
        fonts.SelectionChanged+=(_,_)=>{
            if(fonts.SelectedItem is not string name || name==(bulletFont?.Source ?? inherited))return;
            bulletFont=name==inherited ? null : new Microsoft.UI.Xaml.Media.FontFamily(name);
            ClearBullets();
            saveAt=Now+200;
        };
        panel.Children.Add(fonts);
        Toggle("弹幕速度同步播放倍速",syncBullets,on=>{syncBullets=on;RefreshBulletRate();});
        flyout.ShowAt((FrameworkElement)sender);
    }
}
