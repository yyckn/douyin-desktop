using Microsoft.UI.Xaml.Controls;

namespace MyDouyin;

public sealed partial class MainWindow
{
    bool blockPromptOpen;

    async Task ConfirmBlockAuthor(Video target)
    {
        if (blockPromptOpen || current!=target || !CanBlockAuthor(target)) return;
        const string operation="blockAuthor";
        if (!writing.Add(operation)) { Toast("正在处理上一条拉黑请求，请稍候。"); return; }
        var profileKey=Api.Profile;
        var owner=account;
        string id=target.AuthorID;
        string author=string.IsNullOrWhiteSpace(target.Author) ? "该作者" : "@"+target.Author;
        bool Active() => !closing && !authActive && signedIn && owner==account && profileKey==Api.Profile &&
            target.AuthorID==id && CanBlockAuthor(target);
        try
        {
            var dialog=new ContentDialog
            {
                XamlRoot=Root.XamlRoot, Title="拉黑此作者？",
                Content=$"确认将 {author} 加入当前抖音账号的黑名单？以后可以在抖音的黑名单中解除拉黑。",
                PrimaryButtonText="拉黑", CloseButtonText="取消", DefaultButton=ContentDialogButton.Close
            };
            var token=videoToken.Token;
            var view=player;
            bool resume=view?.IsPlaying==true;
            blockPromptOpen=true;
            try
            {
                if (resume) view!.Handle("pause");
                var result=dialog.ShowAsync().AsTask();
                using var cancel=token.Register(()=>DispatcherQueue.TryEnqueue(()=>{if (!result.IsCompleted) dialog.Hide();}));
                if (await result!=ContentDialogResult.Primary || token.IsCancellationRequested ||
                    current!=target || !Active()) return;
            }
            finally
            {
                blockPromptOpen=false;
                if (resume && !token.IsCancellationRequested && !authActive && !closing && player==view)
                    view!.Handle("play");
            }

            Toast($"正在拉黑 {author}…");
            string status;
            try { status=await OfficialAccount.BlockAuthor(Root,profileKey,id,Active); }
            catch (Exception ex)
            {
                DiagnosticsLog.Log($"author.block error={ex.GetType().Name}");
                status="unknown";
            }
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
