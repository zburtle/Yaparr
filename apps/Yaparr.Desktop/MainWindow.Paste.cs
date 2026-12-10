using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;

namespace Yaparr.Desktop;

// A pasted picture waits above the message box until Send is pressed, so a paste by mistake is not already in the chat.
public partial class MainWindow
{
    private sealed record PastedPicture(byte[] Bytes, string FileName);

    // One waiting picture for each chat (and channel), kept like the words typed there.
    private readonly Dictionary<(ConversationVm, string), PastedPicture> _pastedPictures = new();

    // Where the paste under way goes: the chat that was on show when the keys were pressed, even if getting the picture takes a while.
    private (ConversationVm, string)? _pasteTarget;

    private void HoldPicture(byte[] bytes, string fileName)
    {
        if (_pasteTarget is not { } target) return;
        try
        {
            using var check = Bitmap.DecodeToHeight(new MemoryStream(bytes), 32);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            StatusText.Text = "That picture could not be read.";
            return;
        }
        _pastedPictures[target] = new PastedPicture(bytes, fileName);
        ShowPastedPicture();
        InputBox.Focus();   // so Enter sends it
    }

    private async Task HoldFileAsync(IStorageFile file)
    {
        try
        {
            await using var stream = await file.OpenReadAsync();
            var bytes = await ReadLimitedAsync(stream, 40 * 1024 * 1024);
            if (bytes == null) { StatusText.Text = "That file is too big to send as a picture."; return; }
            HoldPicture(bytes, file.Name);
        }
        catch (IOException ex) { StatusText.Text = ex.Message; }
        catch (UnauthorizedAccessException ex) { StatusText.Text = ex.Message; }
    }

    private void ShowPastedPicture()
    {
        var old = PastePreview.Source as Bitmap;
        var shown = _selected is { } chat && _pastedPictures.TryGetValue((chat, DraftChannel(chat)), out var picture) ? picture : null;
        PastePreview.Source = shown == null ? null : Bitmap.DecodeToHeight(new MemoryStream(shown.Bytes), 240);
        PasteBar.IsVisible = shown != null;
        old?.Dispose();
    }

    private bool DropPastedPicture()
    {
        if (_selected is not { } chat || !_pastedPictures.Remove((chat, DraftChannel(chat)))) return false;
        ShowPastedPicture();
        return true;
    }

    private void CancelPaste_Click(object? sender, RoutedEventArgs e) { DropPastedPicture(); InputBox.Focus(); }

    // Sends the waiting picture, with what is in the box under it. False when no picture is waiting, so the words are sent as usual.
    private async Task<bool> SendPastedPictureAsync()
    {
        if (_selected is not { } chat) return false;
        var key = (chat, DraftChannel(chat));
        if (!_pastedPictures.Remove(key, out var picture)) return false;
        ShowPastedPicture();   // gone at once, so a second Enter does not send it twice
        var typed = InputBox.Text;
        if (await SendPictureToAsync(chat, picture.Bytes, picture.FileName, typed?.Trim() ?? "", _replyTo))
        {
            if (_selected == chat && InputBox.Text == typed)
            {
                InputBox.Text = "";
                ClearReply();
            }
        }
        else
        {
            _pastedPictures.TryAdd(key, picture);   // not sent: it waits again
            ShowPastedPicture();
        }
        return true;
    }
}
