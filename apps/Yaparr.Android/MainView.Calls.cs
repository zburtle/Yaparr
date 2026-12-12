using Avalonia.Interactivity;
using Avalonia.Threading;
using Yaparr.AppCore;
using Yaparr.Chat;

namespace Yaparr.AndroidApp;

// Calling a person from a direct chat, and answering a call (see DirectCalls in AppCore and Session.Calls.cs).
public partial class MainView
{
    private Chat? _ringChat;
    private RoomInvite? _ring;
    private Android.Media.Ringtone? _ringtone;
    private DispatcherTimer? _ringTimeout;

    private void HookCalls(Session session)
    {
        void On<T>(Action<T> add, Action<T> remove, T handler) { add(handler); _unhooks.Add(() => remove(handler)); }
        On<Action<Chat, RoomInvite>>(h => session.IncomingCall += h, h => session.IncomingCall -= h, (chat, ring) => Dispatcher.UIThread.Post(() => ShowIncomingCall(chat, ring)));
        On<Action<string>>(h => session.CallRingEnded += h, h => session.CallRingEnded -= h, roomId => Dispatcher.UIThread.Post(() =>
        {
            if (_ring?.RoomId == roomId) { EndRinging(); ListStatus.Text = "Missed call"; }
        }));
        if (session.PendingRing is { } waiting) ShowIncomingCall(waiting.Chat, waiting.Ring);   // the app was opened by the ringing
        On<Action<Chat, string?>>(h => session.CallEnded += h, h => session.CallEnded -= h, (room, notice) => Dispatcher.UIThread.Post(() =>
        {
            if (_current == room) BackToList();
            if (notice != null) ListStatus.Text = notice;
        }));
    }

    // The phone icon in a direct chat's header.
    private async void CallClicked(object? sender, RoutedEventArgs e)
    {
        if (_session is not { } session || _current is not { CanCall: true } direct || MainActivity.Instance is not { } activity) return;
        if (session.InDirectCall) { ListStatus.Text = "Finish the call you are in first."; return; }
        if (!await activity.RequestMicrophoneAsync())
        {
            ShowChatNote(direct, "Calls need the microphone. Allow it for Yaparr in the phone's settings.");
            return;
        }
        try
        {
            var room = await session.StartCallAsync(direct, activity);
            OpenChat(room);
            room.Status = $"Calling {direct.Title}...";
        }
        catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException or Java.Lang.Exception)
        {
            ShowChatNote(direct, "Couldn't start the call: " + ex.Message);
        }
    }

    private void ShowIncomingCall(Chat chat, RoomInvite ring)
    {
        if (_ring != null) return;
        if (OperatingSystem.IsAndroidVersionAtLeast(26)) Notifier.CancelRing(Android.App.Application.Context);   // the screen rings now
        _ringChat = chat;
        _ring = ring;
        IncomingCallName.Text = chat.Title + " is calling";
        IncomingCallPanel.IsVisible = true;
        try
        {
            var uri = Android.Media.RingtoneManager.GetDefaultUri(Android.Media.RingtoneType.Ringtone);
            _ringtone = Android.Media.RingtoneManager.GetRingtone(Android.App.Application.Context, uri);
            _ringtone?.Play();
        }
        catch (Exception ex) when (ex is Java.Lang.Exception or InvalidOperationException) { _ringtone = null; }
        _ringTimeout ??= new DispatcherTimer { Interval = DirectCalls.RingFor };
        _ringTimeout.Tick -= RingTimedOut;
        _ringTimeout.Tick += RingTimedOut;
        _ringTimeout.Start();
    }

    private void RingTimedOut(object? sender, EventArgs e)
    {
        if (_ring == null) return;
        _session?.StopRingingFor(_ring.RoomId);
        EndRinging();
        ListStatus.Text = "Missed call";
    }

    private void EndRinging()
    {
        _ringTimeout?.Stop();
        try { _ringtone?.Stop(); } catch (Exception ex) when (ex is Java.Lang.Exception) { }
        _ringtone = null;
        IncomingCallPanel.IsVisible = false;
        _ring = null;
        _ringChat = null;
    }

    private async void AnswerCallClicked(object? sender, RoutedEventArgs e)
    {
        if (_session is not { } session || _ringChat is not { } chat || _ring is not { } ring || MainActivity.Instance is not { } activity) return;
        EndRinging();
        if (!await activity.RequestMicrophoneAsync())
        {
            ListStatus.Text = "Calls need the microphone. Allow it for Yaparr in the phone's settings.";
            await session.DeclineCallAsync(chat, ring);
            return;
        }
        try
        {
            var room = await session.AnswerCallAsync(chat, ring, activity);
            if (ChatPanel.IsVisible) BackToList();
            OpenChat(room);
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or OperationCanceledException or Java.Lang.Exception)
        {
            ListStatus.Text = "Couldn't answer the call: " + ex.Message;
        }
    }

    private async void DeclineCallClicked(object? sender, RoutedEventArgs e)
    {
        if (_session is not { } session || _ringChat is not { } chat || _ring is not { } ring) return;
        EndRinging();
        await session.DeclineCallAsync(chat, ring);
    }
}
