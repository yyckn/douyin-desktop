using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MyDouyin;

public sealed partial class MainWindow
{
    bool blockPromptOpen;
    readonly SemaphoreSlim blockQueue=new(1,1);

    bool IsSelfAuthor(string id, string uid) => id == "self" ||
        self != null && (id.Length > 0 && id == self.ID || uid.Length > 0 && uid == self.UID);

    bool CanBlockProfile(Profile user) => page.SecUID.Length > 0 && user.ID == page.SecUID &&
        user.ID is not ("." or "..") && !IsSelfAuthor(user.ID,user.UID);

    void UpdateProfileBlock()
    {
        ProfileBlock.Visibility=Show(profile != null && CanBlockProfile(profile));
        ProfileBlock.IsEnabled=profile?.Blocked==false;
        ProfileBlockLabel.Text=profile?.Blocked==true ? "已拉黑" : "拉黑此作者";
    }

    void BlockProfile(object sender, RoutedEventArgs args)
    {
        if (profile is not { Blocked:false } target || !CanBlockProfile(target)) return;
        if (!signedIn) ShowLogin(false);
        else Run(()=>ConfirmBlockAuthor(target));
    }

    async Task ConfirmBlockAuthor(Profile target)
    {
        if (blockPromptOpen || profile!=target || !CanBlockProfile(target)) return;
        string id=target.ID;
        string operation="blockAuthor:"+id;
        if (!writing.Add(operation)) { Toast("正在处理这位作者的拉黑请求。"); return; }
        var profileKey=Api.Profile;
        var owner=account;
        string author=string.IsNullOrWhiteSpace(target.Name) ? "该作者" : "@"+target.Name.TrimStart('@');
        bool Active() => !closing && !authActive && signedIn && owner==account && profileKey==Api.Profile &&
            target.ID==id && !IsSelfAuthor(id,target.UID);
        try
        {
            var dialog=new ContentDialog
            {
                XamlRoot=Root.XamlRoot, Title="拉黑此作者？",
                Content=$"确认将 {author} 加入当前抖音账号的黑名单？",
                PrimaryButtonText="拉黑", CloseButtonText="取消", DefaultButton=ContentDialogButton.Close
            };
            var token=pageToken.Token;
            blockPromptOpen=true;
            try
            {
                var result=dialog.ShowAsync().AsTask();
                using var cancel=token.Register(()=>DispatcherQueue.TryEnqueue(()=>{if (!result.IsCompleted) dialog.Hide();}));
                if (await result!=ContentDialogResult.Primary || token.IsCancellationRequested ||
                    profile!=target || !CanBlockProfile(target) || !Active()) return;
            }
            finally { blockPromptOpen=false; }

            Toast($"正在后台拉黑 {author}…");

            await blockQueue.WaitAsync();
            string status;
            try
            {
                if (!Active()) return;
                status=await OfficialAccount.BlockAuthor(Root,profileKey,id,Active);
            }
            catch (Exception ex)
            {
                DiagnosticsLog.Log($"author.block error={ex.GetType().Name}");
                status="unknown";
            }
            finally { blockQueue.Release(); }
            if (!Active() || status=="cancelled") return;
            var outcome=status switch
            {
                "blocked" or "already" or "verify" or "login" or "failed" or "moved" or
                "noTrigger" or "noMenu" or "noConfirm" or "manual" => status,
                _ => "unknown"
            };
            DiagnosticsLog.Log($"author.block result={outcome}");
            if (status is "blocked" or "already")
            {
                if (profile?.ID==id)
                {
                    profile.Blocked=true;
                    UpdateProfileBlock();
                }
                InvalidateLists();
                Toast(status=="already" ? $"{author} 已在黑名单中。" : $"已拉黑 {author}",InfoBarSeverity.Success);
                return;
            }
            Toast(status switch
            {
                "verify" => "抖音要求安全验证，请打开作者主页完成验证后再操作。",
                "login" => "抖音登录已失效，请重新登录后再操作。",
                "failed" => $"拉黑 {author} 失败，请在抖音主页查看。",
                "moved" => "页面跳转到了其他地址，已停止操作。请核对作者主页。",
                "noTrigger" => "没有找到作者主页的「…」按钮，请打开主页手动拉黑。",
                "noMenu" => "作者菜单中没有找到「拉黑」，请打开主页核对。",
                "noConfirm" or "manual" => "未能识别抖音的拉黑确认弹窗，请打开主页核对。",
                _ => $"未能确认 {author} 的拉黑结果，请在作者主页核对。"
            },InfoBarSeverity.Warning);
            Notice.ActionButton=status=="login" ? ActionButton("去登录",()=>ShowLogin(false)) :
                ActionButton("打开作者主页",()=>{ if (Active()) ShowAccountOverlay(false,target); });
        }
        finally { writing.Remove(operation); }
    }
}
