using Yaparr.Chat;

namespace Yaparr.AppCore;

/// <summary>The line a phone shows above the people in a call that another of the person's devices holds (companion mode, <c>docs/companion-mode.md</c>).</summary>
public static class CompanionText
{
    /// <summary>What to say about <paramref name="call"/>; empty when there is none, and nothing to say.</summary>
    public static string Of(OtherDeviceCall? call) => call switch
    {
        null => "",
        { Live: true } => "In the call on your other device",
        { CanMirror: true } => "In the call on your other device · finding out who is speaking…",
        _ => "In the call on your other device · who is speaking can't be shown (it is out of reach, or needs updating)",
    };

    /// <summary>What to tell the person when an order for the call on their other device did not go through; empty when it did.</summary>
    public static string Of(CallControlResult result) => result switch
    {
        CallControlResult.Done => "",
        CallControlResult.NotAllowed => "Your other device is set not to take orders for its call. Turn on \"Let my other devices mute, deafen and end my call\" in its voice settings.",
        CallControlResult.NotInCall => "Your other device is not in a call any more.",
        CallControlResult.Unreachable => "Your other device is out of reach right now, so nothing was sent.",
        CallControlResult.NotPushToTalk => "Hold to talk works when your other device is set to push to talk (Settings > Voice there).",
        CallControlResult.NotFound => "That is not there any more (the person left, the sound is still being fetched or was removed, or the channel is gone).",
        CallControlResult.NeedsUpdate => "Your other device needs a newer Yaparr to be controlled from here.",
        _ => "Your other device did not answer. Look at the call to see whether it happened.",
    };

    /// <summary>
    /// What to say under the hold-to-talk button: why it will do nothing, or that the connection may make it late; empty when there is nothing to say (or nothing is known yet:
    /// whether the other device is set to push-to-talk arrives with who is speaking).
    /// </summary>
    public static string TalkHint(OtherDeviceCall? call) => call switch
    {
        null or { CanControl: false } or { Live: false } => "",
        { PushToTalk: false } => "Hold to talk works when your other device is set to push to talk (Settings > Voice there).",
        { Relayed: true } => "Connected through another device, so your voice may start a moment late.",
        _ => "",
    };
}
