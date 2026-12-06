using System.Collections.Concurrent;
using Yaparr.Identity;
using Yaparr.Transport;

namespace Yaparr.Chat;

/// <summary>What one of your devices can order another of your devices to do in the call it is in.</summary>
public enum CallCommand { Mute, Deafen, Leave }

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
        if (!peer.AdmitCommand(CommandsPerWindow)) return;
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

    // ---- the device that gives the order --------------------------------------------------------

    /// <summary>Orders the call another of your devices holds in <paramref name="room"/>. For <see cref="CallCommand.Leave"/> <paramref name="value"/> is not used.</summary>
    internal async Task<CallControlResult> ControlOtherDeviceCallAsync(ChatRoom room, CallCommand command, bool value, CancellationToken cancel)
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
            Send(peer.Connection, new Wire
            {
                Type = Wire.VoiceCommand,
                Room = RefTo(room, peer),
                Id = id,
                Text = command switch { CallCommand.Mute => "mute", CallCommand.Deafen => "deafen", _ => "leave" },
                On = command == CallCommand.Leave ? null : value,
            });
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            limit.CancelAfter(CommandTimeout);
            string text = await answer.Task.WaitAsync(limit.Token).ConfigureAwait(false);
            return text switch
            {
                "ok" => CallControlResult.Done,
                "off" => CallControlResult.NotAllowed,
                "nocall" => CallControlResult.NotInCall,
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
}
