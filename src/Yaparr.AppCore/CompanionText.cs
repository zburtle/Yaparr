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
}
