using Avalonia.Threading;
using Yaparr.AppCore;
using Yaparr.Chat;
using Yaparr.Identity;

namespace Yaparr.AndroidApp;

// Calling a person from a direct chat (see DirectCalls in AppCore). A call is a small group chat made for it: the caller makes the room, joins its voice and sends an invitation that says it
// is a call in the direct chat; the other side rings, and answering joins the room and its voice. Both leave the room when the call is over, so nothing is left in the lists.
public sealed partial class Session
{
    private sealed class DirectCall
    {
        public required Chat Room { get; init; }
        public required string RoomId { get; init; }
        public required PeerId Person { get; init; }
        public required string Name { get; init; }
        public required bool Outgoing { get; init; }
        public long StartedAt = Environment.TickCount64;
        public bool Answered;
        public long AloneSince;
    }

    private DirectCall? _directCall;
    private (Chat Chat, RoomInvite Ring, DateTimeOffset Until)? _pendingRing;

    /// <summary>The call that is ringing now and has not been answered or ended, if any (what the screen shows when it opens while one rings).</summary>
    public (Chat Chat, RoomInvite Ring)? PendingRing =>
        _pendingRing is { } p && p.Until > DateTimeOffset.UtcNow ? (p.Chat, p.Ring) : null;

    /// <summary>The screen's ring ran out.</summary>
    public void StopRingingFor(string roomId) => StopRinging(roomId);

    private void StopRinging(string? roomId = null)
    {
        if (roomId != null && _pendingRing?.Ring.RoomId != roomId) return;
        _pendingRing = null;
        if (OperatingSystem.IsAndroidVersionAtLeast(26)) Notifier.CancelRing(Android.App.Application.Context);
    }
    private DispatcherTimer? _callTimer;

    /// <summary>Someone is calling: the direct chat with them and the invitation (ring until <see cref="CallRingEnded"/>).</summary>
    public event Action<Chat, RoomInvite>? IncomingCall;

    /// <summary>The ringing for the call in the room with this id is over: the caller hung up, or it was answered or declined here.</summary>
    public event Action<string>? CallRingEnded;

    /// <summary>The room of the call you are in or are making, or null.</summary>
    public Chat? CallRoom => _directCall?.Room;

    /// <summary>Whether a call is on (made or answered), so another cannot start.</summary>
    public bool InDirectCall => _directCall != null;

    /// <summary>Calls the person of a direct chat: makes the room, joins its voice and rings. Returns the room, to show. Throws if the microphone cannot be opened.</summary>
    public async Task<Chat> StartCallAsync(Chat direct, Android.Content.Context context)
    {
        if (_node is not { } node || direct.Direct is not { IsNotes: false } person) throw new InvalidOperationException("There is no one to call here.");
        if (_directCall != null) throw new InvalidOperationException("Finish the call you are in first.");
        if (node.IsBlocked(person.PeerId)) throw new InvalidOperationException("You have blocked them.");
        var name = DirectCalls.RoomName(direct.Title);
        var key = RoomKey.Generate(node.AccountId);
        GroupChats.Mark(_settings, key.RoomId);
        var room = await JoinKeyedRoomAsync(name, key, persist: false);
        room.Room?.RecordStart();
        _directCall = new DirectCall { Room = room, RoomId = key.RoomId, Person = person.PeerId, Name = direct.Title, Outgoing = true };
        try { JoinVoice(room, context); }
        catch { await EndCallAsync(null, cancel: false); throw; }
        try { await SendCallRingAsync(direct, new RoomInvite(key.ToString(), name, Group: true, Call: true)); }
        catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException)
        {
            await EndCallAsync(null, cancel: false);
            throw new InvalidOperationException("Couldn't reach them: " + ex.Message);
        }
        StartCallTimer();
        return room;
    }

    private async Task SendCallRingAsync(Chat chat, RoomInvite ring)
    {
        if (_node is not { } node || chat.Direct is not { } direct) return;
        var text = ring.ToText();
        var id = await direct.SendAsync(text);
        chat.Add(new Line(ChatMessage.KeyOf(node.Id, id), node.DisplayName, DirectCalls.Line(true, "", false), DateTimeOffset.Now, mine: true, null, OwnMessage(chat, id, text, null, null)));
        Resort(chat);
    }

    /// <summary>Answers a call: joins its room and voice. Throws if the microphone cannot be opened.</summary>
    public async Task<Chat> AnswerCallAsync(Chat direct, RoomInvite ring, Android.Content.Context context)
    {
        if (_node == null || direct.Direct is not { } person) throw new InvalidOperationException("That call is not valid.");
        if (_directCall != null) throw new InvalidOperationException("Finish the call you are in first.");
        var key = RoomKey.Parse(ring.Key);
        StopRinging(ring.RoomId);
        GroupChats.Mark(_settings, key.RoomId);
        _ = SendCallEndAsync(person.PeerId, CallMessageKind.Answer, ring.RoomId);   // so your other devices stop ringing
        var room = await JoinKeyedRoomAsync(ring.Name, key, persist: false);
        _directCall = new DirectCall { Room = room, RoomId = key.RoomId, Person = person.PeerId, Name = direct.Title, Outgoing = false, Answered = true };
        try { JoinVoice(room, context); }
        catch { await EndCallAsync(null, cancel: false); throw; }
        StartCallTimer();
        return room;
    }

    /// <summary>Says no to a call.</summary>
    public async Task DeclineCallAsync(Chat direct, RoomInvite ring)
    {
        if (direct.Direct is not { } person) return;
        StopRinging(ring.RoomId);
        await SendCallEndAsync(person.PeerId, CallMessageKind.Decline, ring.RoomId);
    }

    private async Task SendCallEndAsync(PeerId person, CallMessageKind kind, string roomId)
    {
        if (!_directs.TryGetValue(person.Value, out var chat) || chat.Direct is not { } direct) return;
        try { await direct.SendAsync(new CallMessage(kind, roomId).ToText()); }
        catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException) { NoteForReport(LogTrigger.CallFailed, "could not tell the other side the call ended: " + ex.Message); }
    }

    /// <summary>Hangs up a call you are making or are in (leaving the voice of its room is the same).</summary>
    public Task HangUpCallAsync() => EndCallAsync(null, cancel: _directCall is { Outgoing: true, Answered: false });

    private void StartCallTimer()
    {
        _callTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _callTimer.Tick -= CallTick;
        _callTimer.Tick += CallTick;
        _callTimer.Start();
    }

    private async void CallTick(object? sender, EventArgs e)
    {
        if (_directCall is not { } call) { _callTimer?.Stop(); return; }
        long now = Environment.TickCount64;
        // You left voice yourself: that ends the call.
        if (_callChat != call.Room) { await EndCallAsync(null, cancel: call.Outgoing && !call.Answered); return; }
        bool otherHere = call.Room.Room?.VoiceParticipants.Any(p => !p.IsSelf) == true;
        if (otherHere) { call.Answered = true; call.AloneSince = 0; }
        else if (call.Answered)
        {
            if (call.AloneSince == 0) call.AloneSince = now;
            else if (now - call.AloneSince > DirectCalls.LeftAloneFor.TotalMilliseconds) await EndCallAsync("The call ended.", cancel: false);
            return;
        }
        if (call.Outgoing && !call.Answered && now - call.StartedAt > DirectCalls.RingFor.TotalMilliseconds)
            await EndCallAsync($"No answer from {call.Name}.", cancel: true);
    }

    private async Task EndCallAsync(string? notice, bool cancel)
    {
        var call = _directCall;
        _directCall = null;
        _callTimer?.Stop();
        if (call == null) return;
        if (_callChat == call.Room) LeaveVoice();
        if (cancel) await SendCallEndAsync(call.Person, CallMessageKind.Cancel, call.RoomId);
        try { await LeaveAsync(call.Room); }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or IOException) { NoteForReport(LogTrigger.CallFailed, "could not leave a call room: " + ex.Message); }
        if (GroupChats.Unmark(_settings, call.RoomId)) { try { _data.SaveSettings(_settings); } catch (IOException) { } }
        CallEnded?.Invoke(call.Room, notice);
    }

    /// <summary>A call is over (hung up here, by the other side, or unanswered): the room it was in is gone, with what to tell the person, if anything.</summary>
    public event Action<Chat, string?>? CallEnded;

    // A call came in live: ring for it, if it is fresh.
    // Returns whether it rang (the call has its own notification then, so the message needs none).
    private bool ReceiveRing(Chat chat, Line line, ChatMessage m)
    {
        if (m.Ring is not { } ring || line.Mine || chat.IsRoom || m.IsCatchUp || !DirectCalls.IsRinging(m.Timestamp, DateTimeOffset.UtcNow)) return false;
        if (_directCall != null || _pendingRing != null) { _ = DeclineCallAsync(chat, ring); return true; }
        _pendingRing = (chat, ring, m.Timestamp + DirectCalls.RingFor);
        if (!AppHost.InForeground && _settings.NotifyMessages && _node is not { DoNotDisturb: true } && OperatingSystem.IsAndroidVersionAtLeast(26))
            Notifier.Ring(Android.App.Application.Context, KeyOf(chat), chat.Title, m.Timestamp + DirectCalls.RingFor - DateTimeOffset.UtcNow);
        IncomingCall?.Invoke(chat, ring);
        return true;
    }

    // The caller hung up before an answer, or the person called said no.
    private void ReceiveCallEnd(Chat chat, ChatMessage m, CallMessage end)
    {
        if (m.IsCatchUp || chat.IsRoom) return;
        // Answered or declined on another of your devices: stop ringing here.
        if (_node is { } node && node.IsMyDevice(m.From.Id))
        {
            if (end.Kind != CallMessageKind.Cancel) { StopRinging(end.RoomId); CallRingEnded?.Invoke(end.RoomId); }
            return;
        }
        if (end.Kind == CallMessageKind.Cancel) { StopRinging(end.RoomId); CallRingEnded?.Invoke(end.RoomId); }
        else if (_directCall is { Outgoing: true, Answered: false } call && call.RoomId == end.RoomId)
            _ = EndCallAsync($"{call.Name} declined the call.", cancel: false);
    }
}
