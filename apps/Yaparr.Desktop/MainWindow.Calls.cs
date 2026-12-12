using Avalonia.Interactivity;
using Avalonia.Threading;
using Yaparr.AppCore;
using Yaparr.Chat;
using Yaparr.Identity;

namespace Yaparr.Desktop;

// Calling a person from a direct chat (see DirectCalls in AppCore). A call is a small group chat made for it: the caller makes the room, joins its voice and sends an invitation that says it is
// a call in the direct chat; the other side rings, and answering joins the room and its voice. Both leave the room when the call is over, so nothing is left in the lists.
public partial class MainWindow
{
    private sealed class DirectCallState
    {
        public required ConversationVm Conv { get; init; }
        public required ChatRoom Room { get; init; }
        public required string RoomId { get; init; }
        public required PeerId Person { get; init; }
        public required string Name { get; init; }
        public required bool Outgoing { get; init; }
        public long StartedAt = Environment.TickCount64;
        public long LastRingBackAt;
        public bool Answered;
        public long AloneSince;
    }

    private DirectCallState? _dcall;
    private DispatcherTimer? _callTimer;
    private IncomingCallDialog? _ringing;
    private string? _ringingRoomId;

    private void CallDirect_Click(object? sender, RoutedEventArgs e)
    {
        if (_selected is not { IsDirect: true, IsNotes: false, PeerId: { } peer } conv) return;
        _ = StartCallAsync(new PeerId(peer), conv.Name);
    }

    private async Task StartCallAsync(PeerId person, string display)
    {
        if (_node is not { } node) return;
        if (person.Value == node.AccountId.Value) { StatusText.Text = "That is you."; return; }
        if (node.IsBlocked(person)) { StatusText.Text = $"You have blocked {display}."; return; }
        if (_dcall != null || _ringing != null) { StatusText.Text = "Finish the call you are in first."; return; }

        var name = DirectCalls.RoomName(display);
        var key = RoomKey.Generate(node.AccountId);
        GroupChats.Mark(_settings, key.RoomId);
        try { await JoinKeyedRoomAsync(name, key, persist: false, created: true, group: true, call: true); }
        catch (Exception ex) when (ex is InvalidOperationException or IOException) { StatusText.Text = "Couldn't start the call: " + ex.Message; return; }
        if (FindRoom(key) is not { } conv || _roomConversations.FirstOrDefault(kv => kv.Value == conv).Key is not { } room)
        {
            StatusText.Text = "Couldn't start the call.";
            return;
        }
        _dcall = new DirectCallState { Conv = conv, Room = room, RoomId = key.RoomId, Person = person, Name = display, Outgoing = true };
        SelectConversation(conv);
        JoinVoiceIn(conv, room, RoomChannels.DefaultVoice);
        if (_voiceConv != conv) { await EndCallAsync("Couldn't start the call."); return; }

        var invite = new RoomInvite(key.ToString(), name, Group: true, Call: true);
        if (!await SendInviteAsync(person, display, invite)) { await EndCallAsync($"Couldn't reach {display}."); return; }
        StatusText.Text = $"Calling {display}…";
        StartCallTimer();
    }

    private void StartCallTimer()
    {
        _callTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _callTimer.Tick -= CallTick;
        _callTimer.Tick += CallTick;
        _callTimer.Start();
    }

    // Once a second while a call is on: the caller waits for an answer (and gives up after a while), and either side ends it when the other has gone.
    private async void CallTick(object? sender, EventArgs e)
    {
        if (_dcall is not { } call) { _callTimer?.Stop(); return; }
        long now = Environment.TickCount64;
        // You left voice yourself: that ends the call.
        if (_voiceConv != call.Conv)
        {
            await EndCallAsync(call.Answered || !call.Outgoing ? "The call ended." : $"Stopped calling {call.Name}.", cancel: !call.Answered && call.Outgoing);
            return;
        }
        bool otherHere = call.Room.VoiceParticipants.Any(p => !p.IsSelf);
        if (otherHere) { call.Answered = true; call.AloneSince = 0; }
        else if (call.Answered)
        {
            if (call.AloneSince == 0) call.AloneSince = now;
            else if (now - call.AloneSince > DirectCalls.LeftAloneFor.TotalMilliseconds) await EndCallAsync("The call ended.");
            return;
        }
        if (call.Outgoing && !call.Answered)
        {
            if (now - call.StartedAt > DirectCalls.RingFor.TotalMilliseconds) { await EndCallAsync($"No answer from {call.Name}.", cancel: true); return; }
            if (now - call.LastRingBackAt > 3000) { call.LastRingBackAt = now; _sounds.RingBack(); }
        }
    }

    // Ends the call here: leaves its voice and its room, and tells the other side if they have not answered yet.
    private async Task EndCallAsync(string status, bool cancel = false)
    {
        var call = _dcall;
        _dcall = null;
        _callTimer?.Stop();
        if (call == null) return;
        if (_voiceConv == call.Conv) LeaveVoiceCore();
        if (cancel) await SendCallEndAsync(call.Person, CallMessageKind.Cancel, call.RoomId);
        var back = DirectConversationOf(call.Person);
        try { await LeaveConversationAsync(call.Conv); } catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or IOException) { _log.Write("could not leave a call room: " + ex.Message); }
        if (GroupChats.Unmark(_settings, call.RoomId)) _data.SaveSettings(_settings);
        if (back != null && _selected == null) SelectConversation(back);
        StatusText.Text = status;
    }

    private ConversationVm? DirectConversationOf(PeerId person)
    {
        lock (_directConversations) return _directConversations.TryGetValue(person, out var chat) ? chat : null;
    }

    private async Task SendCallEndAsync(PeerId person, CallMessageKind kind, string roomId)
    {
        var chat = DirectConversationOf(person);
        if (chat == null) return;
        try { await chat.Send(new CallMessage(kind, roomId).ToText()); }
        catch (InvalidOperationException ex) { _log.Write("could not tell the other side the call ended: " + ex.Message); }
    }

    // ---- the other side ----

    // A call came in live: ring for it, if it is fresh and you are not already ringing for another.
    private void ReceiveRing(ConversationVm conv, MessageVm message, RoomInvite ring)
    {
        if (_node == null || conv.PeerId is not { } peer || !DirectCalls.IsRinging(message.Time, DateTimeOffset.UtcNow)) return;
        if (_ringing != null || _dcall != null) { _ = SendCallEndAsync(new PeerId(peer), CallMessageKind.Decline, ring.RoomId); return; }
        _ = RingAsync(conv, new PeerId(peer), ring);
    }

    private async Task RingAsync(ConversationVm chat, PeerId caller, RoomInvite ring)
    {
        var dialog = new IncomingCallDialog(chat.Name, _sounds.Ring);
        _ringing = dialog;
        _ringingRoomId = ring.RoomId;
        // It rings for as long as a call does, and no longer: after that it is a missed call in the chat.
        var timeout = new DispatcherTimer { Interval = DirectCalls.RingFor };
        timeout.Tick += (_, _) => { timeout.Stop(); dialog.Over(); };
        timeout.Start();
        Activate();
        var answer = await dialog.ShowAsync(this);
        timeout.Stop();
        if (ReferenceEquals(_ringing, dialog)) { _ringing = null; _ringingRoomId = null; }
        if (answer == CallAnswer.Declined) { await SendCallEndAsync(caller, CallMessageKind.Decline, ring.RoomId); return; }
        if (answer != CallAnswer.Answered || _node == null) return;

        RoomKey key;
        try { key = RoomKey.Parse(ring.Key); }
        catch (FormatException) { StatusText.Text = "That call is not valid."; return; }
        GroupChats.Mark(_settings, key.RoomId);
        _ = SendCallEndAsync(caller, CallMessageKind.Answer, ring.RoomId);   // so your other devices stop ringing
        try { await JoinKeyedRoomAsync(ring.Name, key, persist: false, group: true, call: true); }
        catch (Exception ex) when (ex is InvalidOperationException or IOException) { StatusText.Text = "Couldn't join the call: " + ex.Message; return; }
        if (FindRoom(key) is not { } conv || _roomConversations.FirstOrDefault(kv => kv.Value == conv).Key is not { } room) return;
        _dcall = new DirectCallState { Conv = conv, Room = room, RoomId = key.RoomId, Person = caller, Name = chat.Name, Outgoing = false, Answered = true };
        SelectConversation(conv);
        JoinVoiceIn(conv, room, RoomChannels.DefaultVoice);
        if (_voiceConv != conv) { await EndCallAsync("Couldn't join the call."); return; }
        StatusText.Text = $"In a call with {chat.Name}.";
        StartCallTimer();
    }

    // The caller hung up before an answer, or the person called said no.
    private void ReceiveCallEnd(ConversationVm conv, MessageVm message, CallMessage end)
    {
        if (message.IsCatchUp) return;
        // Answered or declined on another of your devices: stop ringing here.
        if (message.IsMine)
        {
            if (end.Kind != CallMessageKind.Cancel && _ringing != null && _ringingRoomId == end.RoomId) _ringing.Over();
            return;
        }
        if (end.Kind == CallMessageKind.Cancel && _ringing != null && _ringingRoomId == end.RoomId)
        {
            _ringing.Over();
            StatusText.Text = $"Missed call from {conv.Name}.";
        }
        else if (end.Kind == CallMessageKind.Decline && _dcall is { Outgoing: true, Answered: false } call && call.RoomId == end.RoomId)
            _ = EndCallAsync($"{call.Name} declined the call.");
    }
}
