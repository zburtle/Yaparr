using System.Collections.Concurrent;
using Yaparr.Identity;
using Yaparr.Transport;

namespace Yaparr.Chat;

/// <summary>What one of your devices can order another of your devices to do in the call it is in.</summary>
public enum CallCommand
{
    Mute,
    Deafen,
    Leave,
    /// <summary>Hold push-to-talk (the value true) or let go of it (false). See <see cref="RemoteTalk"/>.</summary>
    Talk,
    /// <summary>Set how loud one person is made for the device in the call.</summary>
    Volume,
    /// <summary>Silence one person for the device in the call (true), or not (false), without telling them.</summary>
    LocalMute,
    /// <summary>Play a sound of the room's soundboard in the call.</summary>
    Sound,
    /// <summary>Move the call to another voice channel of the room.</summary>
    Channel,
}

/// <summary>How an order for the call on another of your devices ended.</summary>
public enum CallControlResult
{
    /// <summary>The other device did it.</summary>
    Done,
    /// <summary>The person turned off taking orders from their other devices, on that device.</summary>
    NotAllowed,
    /// <summary>No device of yours is in a call in this room (or that device just left it).</summary>
    NotInCall,
    /// <summary>The device that holds the call is not connected right now. Nothing was sent, and nothing is kept to send later.</summary>
    Unreachable,
    /// <summary>The device that holds the call is an older version that does not take orders.</summary>
    NeedsUpdate,
    /// <summary>The device is not set to push-to-talk, so holding it would do nothing.</summary>
    NotPushToTalk,
    /// <summary>The person, sound or channel is not there (a person who has left, a sound still being fetched or deleted, a channel that is gone or is not a voice channel).</summary>
    NotFound,
    /// <summary>The device did not answer in time. It may or may not have done it: the call's state, when it arrives, says.</summary>
    TimedOut,
}

// Companion mode, stage 2 (docs/companion-mode.md): a device of yours that is not in the call (a phone) mutes, deafens or takes the call out of voice on the one that is (the
// computer). Orders go only between devices of one account (the connection's certificate says which), are answered, and are never kept to be sent later: one that arrives
// ten seconds late is worse than one that was refused. What the call looks like afterwards is not in the answer: the device's own signed voice state says it, to everyone.
public sealed partial class ChatNode
{
    /// <summary>How many orders one of your devices may give in five seconds.</summary>
    internal const int CommandsPerWindow = 20;

    /// <summary>How many times a device may say that it holds push-to-talk in five seconds (it says so twice a second).</summary>
    internal const int TalkPerWindow = 40;

    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(5);

    private volatile bool _allowRemoteVoiceControl = true;

    /// <summary>
    /// Whether this device does what another of the person's devices orders for its call (mute, deafen, leave). On by default: every linked device already holds the account key,
    /// and can join the call itself. A person who does not want it turns it off; the other device is then told so.
    /// </summary>
    public bool AllowRemoteVoiceControl
    {
        get => _allowRemoteVoiceControl;
        set => _allowRemoteVoiceControl = value;
    }

    private long _commandNumber;
    private readonly ConcurrentDictionary<string, (PeerId Device, TaskCompletionSource<string> Answer)> _pendingCommands = new();

    // ---- the device that holds the call ---------------------------------------------------------

    private void OnVoiceCommand(PeerState peer, ChatRoom room, Wire wire)
    {
        // A device that gives more orders than a person can has nothing answered.
        bool talking = wire.Text == "ptt";
        if (!peer.AdmitCommand(talking ? TalkPerWindow : CommandsPerWindow, talking)) return;
        string answer;
        var session = room.ActiveVoice;
        if (!_allowRemoteVoiceControl) answer = "off";
        else if (session == null) answer = "nocall";
        else
            switch (wire.Text)
            {
                case "mute" when wire.On != null:
                    session.Muted = wire.On == true;
                    room.RaiseVoiceControlled(peer.Id, CallCommand.Mute);
                    answer = "ok";
                    break;
                case "deafen" when wire.On != null:
                    session.Deafened = wire.On == true;
                    room.RaiseVoiceControlled(peer.Id, CallCommand.Deafen);
                    answer = "ok";
                    break;
                case "ptt" when wire.On != null:
                    if (session.Activation != Yaparr.Voice.VoiceActivation.PushToTalk) { session.ReleaseRemotePushToTalk(); answer = "notptt"; }
                    else
                    {
                        if (wire.On == true) session.HoldPushToTalkRemotely(); else session.ReleaseRemotePushToTalk();
                        answer = "ok";
                    }
                    break;
                case "volume" when IsOrderedPerson(wire.Arg) && wire.Num is { } percent && percent is >= 0 and <= 200:
                    session.SetVolume(new PeerId(wire.Arg!), percent / 100f);
                    room.RaiseVoiceMixChanged(new PeerId(wire.Arg!));
                    PublishCallFeed(room);   // the phone shows it at once, not at the next refresh
                    answer = "ok";
                    break;
                case "localmute" when IsOrderedPerson(wire.Arg) && wire.On != null:
                    session.SetLocalMute(new PeerId(wire.Arg!), wire.On == true);
                    room.RaiseVoiceMixChanged(new PeerId(wire.Arg!));
                    PublishCallFeed(room);
                    answer = "ok";
                    break;
                case "sound" when wire.Arg is { Length: > 0 and <= 128 }:
                    answer = room.PlaySound(wire.Arg) ? "ok" : "nofound";
                    break;
                case "channel" when wire.Arg is { Length: > 0 and <= 128 }:
                    if (FindChannel(room, wire.Arg) is not { Kind: ChannelKind.Voice }) answer = "nofound";
                    else if (session.ChannelId == wire.Arg) answer = "ok";
                    // The app joins the channel with its own microphone and speakers, so the library only says what was asked. With no app listening there is no one to do it.
                    else answer = room.RaiseVoiceSwitchRequested(peer.Id, wire.Arg) ? "ok" : "unknown";
                    break;
                case "leave":
                    // The same way as when you join on another device: the call ends here, and the app is told so that it puts its own screen in order.
                    _options.Log?.Invoke($"another of your devices ({peer.Id.Short}) took you out of voice in '{room.Name}'");
                    session.Leave();
                    room.RaiseVoiceControlled(peer.Id, CallCommand.Leave);
                    answer = "ok";
                    break;
                default:
                    answer = "unknown";
                    break;
            }
        Send(peer.Connection, new Wire { Type = Wire.VoiceAck, Id = wire.Id, Text = answer });
    }

    // A person in an order is one of the devices in the call, and not this device itself.
    private bool IsOrderedPerson(string? id) => id is { Length: <= 128 } && IsValidPeerId(id) && new PeerId(id) != Id;

    // ---- the device that gives the order --------------------------------------------------------

    /// <summary>Orders the call another of your devices holds in <paramref name="room"/>. For <see cref="CallCommand.Leave"/> <paramref name="value"/> is not used.</summary>
    internal Task<CallControlResult> ControlOtherDeviceCallAsync(ChatRoom room, CallCommand command, bool value, CancellationToken cancel, TimeSpan? timeout = null) =>
        SendOrderAsync(room, command switch { CallCommand.Mute => "mute", CallCommand.Deafen => "deafen", CallCommand.Talk => "ptt", _ => "leave" },
            command == CallCommand.Leave ? null : value, null, null, cancel, timeout);

    // The orders with a person, a sound or a channel in them: one call each, not a command and a value, so that what they are about cannot be left out.
    internal Task<CallControlResult> ControlOtherDeviceCallAsync(ChatRoom room, string text, bool? on, string? arg, int? num, CancellationToken cancel) =>
        SendOrderAsync(room, text, on, arg, num, cancel, null);

    private async Task<CallControlResult> SendOrderAsync(ChatRoom room, string text, bool? on, string? arg, int? num, CancellationToken cancel, TimeSpan? timeout)
    {
        var call = GetOtherDeviceCall(room);
        if (call == null) return CallControlResult.NotInCall;
        if (!_peers.TryGetValue(call.Device, out var peer) || peer.Connection.State != ConnectionState.Established) return CallControlResult.Unreachable;
        if (!peer.Controllable) return CallControlResult.NeedsUpdate;

        string id = Interlocked.Increment(ref _commandNumber).ToString();
        var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingCommands[id] = (call.Device, answer);
        try
        {
            Send(peer.Connection, new Wire { Type = Wire.VoiceCommand, Room = RefTo(room, peer), Id = id, Text = text, On = on, Arg = arg, Num = num });
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            limit.CancelAfter(timeout ?? CommandTimeout);
            string reply = await answer.Task.WaitAsync(limit.Token).ConfigureAwait(false);
            return reply switch
            {
                "ok" => CallControlResult.Done,
                "off" => CallControlResult.NotAllowed,
                "nocall" => CallControlResult.NotInCall,
                "notptt" => CallControlResult.NotPushToTalk,
                "nofound" => CallControlResult.NotFound,
                _ => CallControlResult.NeedsUpdate,
            };
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            return CallControlResult.TimedOut;
        }
        finally
        {
            _pendingCommands.TryRemove(id, out _);
        }
    }

    // Only the device the order was given to is believed about it.
    private void OnVoiceAck(PeerState peer, string id, string answer)
    {
        if (_pendingCommands.TryGetValue(id, out var pending) && pending.Device == peer.Id) pending.Answer.TrySetResult(answer);
    }

    /// <summary>Starts holding push-to-talk on the call another of your devices holds in <paramref name="room"/>; ends when disposed.</summary>
    internal RemoteTalk HoldToTalkOnOtherDevice(ChatRoom room) => new(this, room);
}

/// <summary>
/// The button for talking in the call another of your devices holds, held down. It says so every half second, and the other device lets go of the microphone by itself
/// when it has not heard for a second and a half, so a phone that drops, sleeps or crashes while the button is held cannot leave it open. Dispose when the button comes up.
/// </summary>
public sealed class RemoteTalk : IDisposable
{
    private static readonly TimeSpan Beat = TimeSpan.FromMilliseconds(500), BeatTimeout = TimeSpan.FromMilliseconds(1500);
    private const int AllowedMisses = 2;

    private readonly ChatNode _node;
    private readonly ChatRoom _room;
    private readonly CancellationTokenSource _stop = new();
    private int _ended, _misses;

    internal RemoteTalk(ChatNode node, ChatRoom room)
    {
        _node = node;
        _room = room;
        _ = RunAsync();
    }

    /// <summary>True until it ended (refused, out of reach, or no longer wanted).</summary>
    public bool Held => Volatile.Read(ref _ended) == 0;

    /// <summary>The other device did not take the hold (and why), or stopped answering, so the microphone is not open there (or will not be for long). Not raised by <see cref="Dispose"/>. May be raised on any thread.</summary>
    public event Action<CallControlResult>? Ended;

    private async Task RunAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(Beat);
            do _ = BeatAsync(true);
            while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) { }
    }

    private async Task BeatAsync(bool hold)
    {
        try
        {
            var result = await _node.ControlOtherDeviceCallAsync(_room, CallCommand.Talk, hold, _stop.Token, BeatTimeout).ConfigureAwait(false);
            if (result == CallControlResult.Done) Interlocked.Exchange(ref _misses, 0);
            else if (result == CallControlResult.TimedOut) { if (Interlocked.Increment(ref _misses) > AllowedMisses) End(result); }
            else End(result);
        }
        catch (OperationCanceledException) { }
    }

    private void End(CallControlResult why)
    {
        if (Interlocked.Exchange(ref _ended, 1) != 0) return;
        _stop.Cancel();
        Ended?.Invoke(why);
    }

    /// <summary>The button came up: stop saying it, and tell the other device to let go now (it would anyway in a moment).</summary>
    public void Dispose()
    {
        bool wasHeld = Interlocked.Exchange(ref _ended, 1) == 0;
        _stop.Cancel();
        if (wasHeld) _ = _node.ControlOtherDeviceCallAsync(_room, CallCommand.Talk, false, CancellationToken.None, BeatTimeout);
    }
}
