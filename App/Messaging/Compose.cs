using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media.Imaging;
using MyDouyin.Messaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI.Core;
using static MyDouyin.Messaging.Presentation;

namespace MyDouyin;

public sealed partial class MessagesView
{
    private sealed record Pending(string Name, string Path = "", byte[]? Data = null, string StickerId = "");
    private readonly Dictionary<string, Pending> _attachments = [];
    private readonly Dictionary<string, string> _drafts = [];
    private readonly List<StickerChoice> _available = [];
    private readonly SemaphoreSlim _thumbnailSlots = new(3);
    private long _next;
    private int _stickerRequest;
    private bool _composing;

    private void DraftChanged(object sender, TextChangedEventArgs e)
    {
        if (Send != null) UpdateTools();
    }

    private void UpdateAttachment()
    {
        var item = _current == null ? null : _attachments.GetValueOrDefault(_current.ID);
        Attachment.Visibility = Show(item != null);
        AttachmentName.Text = item?.Name ?? "";
        UpdateTools();
    }

    private void ClearAttachment(object sender, RoutedEventArgs e)
    {
        if (_current != null) _attachments.Remove(_current.ID);
        UpdateAttachment();
    }

    private void Stage(string recipient, Pending pending, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || _current?.ID != recipient || _sending) return;
        _attachments[recipient] = pending;
        UpdateAttachment();
    }

    private async void ChooseFile(object sender, RoutedEventArgs e)
    {
        if (_current == null) return;
        var recipient = _current.ID;
        var ct = Lifetime;
        try
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.Main));
            if (await picker.PickSingleFileAsync() is { } file)
                Stage(recipient, new Pending(file.Name, file.Path), ct);
        }
        catch (Exception ex) { if (!ct.IsCancellationRequested) Error(ex, "选择文件失败"); }
    }

    private static bool CanAttach(DataPackageView data) =>
        data.Contains(StandardDataFormats.StorageItems) || data.Contains(StandardDataFormats.Bitmap);

    private void DragComposer(object sender, DragEventArgs e)
    {
        e.AcceptedOperation = CanAttach(e.DataView) ? DataPackageOperation.Copy : DataPackageOperation.None;
        e.Handled = true;
    }

    private async void DropFile(object sender, DragEventArgs e)
    {
        e.Handled = true;
        var deferral = e.GetDeferral();
        try { await Prepare(e.DataView); }
        finally { deferral.Complete(); }
    }

    private async void DraftPaste(object sender, TextControlPasteEventArgs e)
    {
        try
        {
            var data = Clipboard.GetContent();
            if (!CanAttach(data)) return;
            e.Handled = true;
            await Prepare(data);
        }
        catch (Exception ex) { Error(ex, "无法使用剪贴板"); }
    }

    private async Task Prepare(DataPackageView data)
    {
        if (_current == null) return;
        var recipient = _current.ID;
        var ct = Lifetime;
        try
        {
            if (data.Contains(StandardDataFormats.StorageItems))
            {
                var files = await data.GetStorageItemsAsync();
                if (files.Count != 1 || files[0] is not StorageFile file) throw new ApiException("请每次添加一个文件");
                Stage(recipient, new Pending(file.Name, file.Path), ct);
            }
            else if (data.Contains(StandardDataFormats.Bitmap))
            {
                using var source = await (await data.GetBitmapAsync()).OpenReadAsync();
                var decoder = await BitmapDecoder.CreateAsync(source);
                if ((long)decoder.PixelWidth * decoder.PixelHeight > 32000000) throw new ApiException("图片分辨率过高，请先裁剪");
                using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight);
                using var stream = new InMemoryRandomAccessStream();
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
                encoder.SetSoftwareBitmap(bitmap);
                await encoder.FlushAsync();
                if (stream.Size > 16 << 20) throw new ApiException("剪贴板图片不能超过 16 MB");
                var bytes = new byte[(int)stream.Size];
                stream.Seek(0);
                await stream.AsStreamForRead().ReadExactlyAsync(bytes, ct);
                Stage(recipient, new Pending("剪贴板图片.png", Data: bytes), ct);
            }
        }
        catch (Exception ex) { if (!ct.IsCancellationRequested) Error(ex, "无法添加附件"); }
    }

    internal const string DefaultSendKey = "Ctrl+Enter";
    internal string SendKey
    {
        get;
        set
        {
            field = value;
            Draft.PlaceholderText = $"输入后按下 {value} 发送私信";
        }
    } = DefaultSendKey;

    private void DraftKeyDown(object sender, KeyRoutedEventArgs e)
    {
        // Handle Enter before the multiline TextBox consumes it. Leave IME confirmation and line breaks alone.
        if (e.Handled || e.Key != VirtualKey.Enter || _composing) return;
        static bool Down(VirtualKey key) => InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);
        if (Down(VirtualKey.LeftWindows) || Down(VirtualKey.RightWindows)) return;
        var chord = MainWindow.Chord(e.Key);
        if (chord != SendKey)
        {
            // The multiline editor handles Enter and Shift+Enter, but not Ctrl+Enter.
            if (SendKey == "Enter" && chord == "Ctrl+Enter" && !Draft.IsReadOnly)
            {
                e.Handled = true;
                int start = Draft.SelectionStart;
                Draft.SelectedText = "\r";
                Draft.Select(start + 1, 0);
            }
            return;
        }
        e.Handled = true;
        if (!e.KeyStatus.WasKeyDown) _ = SendAsync();
    }

    private void SendClick(object sender, RoutedEventArgs e) => _ = SendAsync();

    // Send exactly one item per explicit gesture. A failed or unconfirmed send
    // stays in the composer and is never retried by the refresh timer.
    private async Task SendAsync()
    {
        if (_sending || _current is not { } chat || !Send.IsEnabled) return;
        var id = chat.ID;
        var text = Draft.Text.Trim();
        var file = _attachments.GetValueOrDefault(id);
        if (file == null && text == "") return;
        var ct = Lifetime;
        _sending = true;
        Alert.IsOpen = false;
        UpdateTools();
        try
        {
            var sent = file == null
                ? await Api.Call<ChatMessage>("SendDirectMessage", new { id, text }, ct)
                : await Api.Call<ChatMessage>("SendAttachment", new { id, file.Path, file.Data, file.StickerId }, ct);
            if (ct.IsCancellationRequested) return;
            sent.Mine = true;
            if (sent.Time == default) sent.Time = DateTimeOffset.Now;
            if (sent.Text == "") sent.Text = file?.Name ?? text;
            if (file == null) _drafts.Remove(id);
            else _attachments.Remove(id);
            var current = _inbox.FirstOrDefault(c => c.ID == id) ?? chat;
            (current.Msgs ??= []).Add(sent);
            _inbox.Remove(current);
            _inbox.Insert(0, current);
            if (_current?.ID == id)
            {
                if (file == null) Draft.Text = "";
                // Force a ListView refresh when reusing the same inbox snapshot.
                Thread.ItemsSource = null;
                SetCurrent(current);
            }
            FilterInbox();
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested) Error(ex, "发送未确认，请检查会话后再操作");
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                _sending = false;
                UpdateTools();
            }
        }
    }

    internal Action<Paragraph,string,double>? FormatText { get; init; }
    internal Func<Task<DyEmoji[]>>? SmileCatalog { get; init; }
    internal Func<string,BitmapImage?>? SmileImage { get; init; }

    private void MessageTextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        var block = (RichTextBlock)sender;
        block.Blocks.Clear();
        var value = args.NewValue switch
        {
            Conversation chat => chat.Summary,
            ChatMessage m when block.Tag as string == "share" && m.Share.ID != "" => m.Share.Label,
            ChatMessage m when block.Tag == null && m.Body == Visibility.Visible => m.Summary,
            _ => ""
        };
        if (value.Length == 0) return;
        var paragraph = new Paragraph();
        block.Blocks.Add(paragraph);
        if (FormatText != null) FormatText(paragraph, value, args.NewValue is Conversation ? 15 : 19);
        else paragraph.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text=value });
    }

    private void PickerOpened(object sender, object e)
    {
        if (StickerFilter.SelectedIndex < 0) StickerFilter.SelectedIndex = 0;
        else if (Choices.ItemsSource == null) _ = FillStickers(false);
    }
    private void SelectStickerTab(object sender, SelectionChangedEventArgs e)
    {
        if (Picker?.IsOpen == true && StickerFilter.SelectedIndex >= 0) _ = FillStickers(false);
    }
    private void LoadStickers(object sender, RoutedEventArgs e) => _ = FillStickers(true);

    private async Task FillStickers(bool append)
    {
        var request = ++_stickerRequest;
        int tab = StickerFilter.SelectedIndex;
        MoreStickers.Visibility = Visibility.Collapsed;
        StickerState.Text = "";
        if (!append) { Choices.ItemsSource = null; _available.Clear(); _next = 0; }
        var ct = Lifetime;
        if (tab == 0)
        {
            if (SmileCatalog != null && SmileImage != null)
            {
                var catalog = await SmileCatalog();
                if (ct.IsCancellationRequested || request != _stickerRequest) return;
                if (catalog.Length > 0)
                {
                    Choices.ItemsSource = catalog.Select(v => new StickerChoice { Name=v.Name, Smile=SmileImage }).ToArray();
                    return;
                }
            }
            string[] emojis = ["😊","😂","🥰","😍","😁","😎","🤭","😭","🥺","🤔","😅","😴","👍","👏","🙏","🤝","💪","🎉","❤️","🌹","✨","🔥","🍻","🎁"];
            Choices.ItemsSource = emojis.Select(v => new StickerChoice { Name = v }).ToArray();
            return;
        }
        StickerState.Text = "正在加载…";
        try
        {
            var page = await Api.Call<StickerPage>("DMStickers", new { tab, cursor = _next }, ct);
            if (ct.IsCancellationRequested || request != _stickerRequest) return;
            if (page.Items != null) _available.AddRange(page.Items);
            Choices.ItemsSource = _available.ToArray();
            _next = page.Next;
            MoreStickers.Visibility = Show(_next != 0);
            StickerState.Text = _available.Count == 0 ? "暂无表情" : "选中后点击发送附件";
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested && request == _stickerRequest)
            {
                StickerState.Text = ex.Message;
                if (ex is ApiException { Verify: true }) { Picker.Hide(); Error(ex); }
            }
        }
    }

    private void ChooseSticker(object sender, ItemClickEventArgs e)
    {
        if (_current is not { } chat || e.ClickedItem is not StickerChoice choice) return;
        Picker.Hide();
        if (choice.ID == "")
        {
            int at = Draft.SelectionStart;
            Draft.SelectedText = choice.Name;
            Draft.Select(at + choice.Name.Length, 0);
        }
        else Stage(chat.ID, new Pending("表情  " + choice.Name, StickerId: choice.ID), Lifetime);
        Draft.Focus(FocusState.Programmatic);
    }

    private async Task<BitmapImage?> LoadPicture(ChatMessage m, bool full, CancellationToken ct)
    {
        if (m.Picture is not { } p) return Thumb(m.Sticker?.URLs?.FirstOrDefault(), full ? 768 : 240);
        var data = await Api.Call<byte[]>("DMPicture", new { id = p.ID, full }, ct);
        ct.ThrowIfCancellationRequested();
        using var stream = new InMemoryRandomAccessStream();
        await stream.AsStreamForWrite().WriteAsync(data, ct);
        stream.Seek(0);
        var bitmap = new BitmapImage { DecodePixelWidth = full ? 0 : 400 };
        await bitmap.SetSourceAsync(stream);
        return bitmap;
    }

    private async void PictureChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is not Image image) return;
        image.Source = null;
        if (args.NewValue is not ChatMessage m || (m.Picture == null && m.Sticker == null)) return;
        var ct = Lifetime;
        try
        {
            await _thumbnailSlots.WaitAsync(ct);
            try
            {
                if (image.DataContext != m) return;
                var source = await LoadPicture(m, false, ct);
                if (!ct.IsCancellationRequested && image.DataContext == m) image.Source = source;
            }
            finally { _thumbnailSlots.Release(); }
        }
        catch (Exception) { /* A failed thumbnail leaves the clickable image label. */ }
    }

    private async void OpenImage(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ChatMessage m }) return;
        var ct = Lifetime;
        try
        {
            var photo = await LoadPicture(m, true, ct);
            if (ct.IsCancellationRequested || photo == null || XamlRoot == null) return;
            var viewer = new ScrollViewer
            {
                ZoomMode = ZoomMode.Enabled, MaxZoomFactor = 6, MaxHeight = 540, MaxWidth = 520,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollMode = ScrollMode.Enabled,
                Content = new Image { Source = photo, MaxWidth = 510, MaxHeight = 530 }
            };
            var dialog = new ContentDialog { XamlRoot = XamlRoot, Content = viewer, CloseButtonText = "关闭" };
            await dialog.ShowAsync();
        }
        catch (Exception ex) { if (!ct.IsCancellationRequested) Error(ex, "打开图片失败"); }
    }
}
