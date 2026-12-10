using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;

namespace Yaparr.Desktop;

// A picture that is pasted, dragged in or picked with +, or a file picked with +, waits above the message box until Send is pressed, so
// one added by mistake is not already in the chat.
public partial class MainWindow
{
    // A picture is held as its bytes (Bytes); a file stays where it is on this computer (FilePath).
    private sealed record Waiting(string FileName, byte[]? Bytes = null, string? FilePath = null);

    // One waiting picture or file for each chat (and channel), kept like the words typed there.
    private readonly Dictionary<(ConversationVm, string), Waiting> _waiting = new();

    // Where the paste under way goes: the chat that was on show when the keys were pressed, even if getting the picture takes a while.
    private (ConversationVm, string)? _pasteTarget;

    private void HoldPicture(byte[] bytes, string fileName)
    {
        if (_pasteTarget is { } target) HoldPicture(target, bytes, fileName);
    }

    private void HoldPicture((ConversationVm, string) target, byte[] bytes, string fileName)
    {
        try
        {
            using var check = Bitmap.DecodeToHeight(new MemoryStream(bytes), 32);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            StatusText.Text = "That picture could not be read.";
            return;
        }
        Hold(target, new Waiting(fileName, Bytes: bytes));
    }

    private void HoldFile((ConversationVm, string) target, string path) => Hold(target, new Waiting(Path.GetFileName(path), FilePath: path));

    private void Hold((ConversationVm, string) target, Waiting what)
    {
        _waiting[target] = what;
        ShowWaiting();
        InputBox.Focus();   // so Enter sends it
    }

    private async Task HoldFileAsync(IStorageFile file, (ConversationVm, string) target)
    {
        try
        {
            await using var stream = await file.OpenReadAsync();
            var bytes = await ReadLimitedAsync(stream, 40 * 1024 * 1024);
            if (bytes == null) { StatusText.Text = "That file is too big to send as a picture."; return; }
            HoldPicture(target, bytes, file.Name);
        }
        catch (IOException ex) { StatusText.Text = ex.Message; }
        catch (UnauthorizedAccessException ex) { StatusText.Text = ex.Message; }
    }

    private void ShowWaiting()
    {
        var old = PastePreview.Source as Bitmap;
        var shown = _selected is { } chat && _waiting.TryGetValue((chat, DraftChannel(chat)), out var held) ? held : null;
        PastePreview.Source = shown?.Bytes is { } bytes ? Bitmap.DecodeToHeight(new MemoryStream(bytes), 240) : null;
        PastePreview.IsVisible = shown?.Bytes != null;
        PasteFile.IsVisible = shown?.FilePath != null;
        PasteFileName.Text = shown?.FilePath != null ? shown.FileName : "";
        PasteBar.IsVisible = shown != null;
        old?.Dispose();
    }

    private bool DropWaiting()
    {
        if (_selected is not { } chat || !_waiting.Remove((chat, DraftChannel(chat)))) return false;
        ShowWaiting();
        return true;
    }

    private void CancelPaste_Click(object? sender, RoutedEventArgs e) { DropWaiting(); InputBox.Focus(); }

    // Sends the waiting picture or file, with what is in the box under it. False when nothing is waiting, so the words are sent as usual.
    private async Task<bool> SendWaitingAsync()
    {
        if (_selected is not { } chat) return false;
        var key = (chat, DraftChannel(chat));
        if (!_waiting.Remove(key, out var held)) return false;
        ShowWaiting();   // gone at once, so a second Enter does not send it twice
        var typed = InputBox.Text;
        var caption = typed?.Trim() ?? "";
        bool sent = held.Bytes is { } bytes
            ? await SendPictureToAsync(chat, bytes, held.FileName, caption, _replyTo)
            : await SendFileOfferAsync(chat, held.FilePath!, caption);
        if (!sent)
        {
            _waiting.TryAdd(key, held);   // not sent: it waits again
            ShowWaiting();
        }
        else if (_selected == chat && InputBox.Text == typed)
        {
            InputBox.Text = "";
            if (held.Bytes != null) ClearReply();   // a file offer does not carry the reply, so that stays for the next message
        }
        return true;
    }
}
