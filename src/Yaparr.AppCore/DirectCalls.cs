using Yaparr.Chat;

namespace Yaparr.AppCore;

/// <summary>
/// Calling a person from a direct chat. A call is a group chat of two, made for the call: the caller makes the room, joins its voice and sends the person an invitation that says it is a call
/// (<see cref="RoomInvite.Call"/>) in your direct chat; the apps ring for it while it is fresh, and answering joins the room and its voice. Declining, or giving up, is one more message in the chat
/// (<see cref="CallMessage"/>). When the call is over, both leave the room, so nothing is left in the lists. Nothing here needs a server: it is the messages and rooms that exist already.
/// </summary>
public static class DirectCalls
{
    /// <summary>How long a call rings, and how old an invitation can be and still ring. A call that was rung for while the person was off shows as missed when they are next in touch.</summary>
    public static readonly TimeSpan RingFor = TimeSpan.FromSeconds(45);

    /// <summary>How long the caller stays alone in a call that was answered, after the other has left, before it ends.</summary>
    public static readonly TimeSpan LeftAloneFor = TimeSpan.FromSeconds(4);

    /// <summary>Whether an invitation to a call sent at <paramref name="sent"/> still rings at <paramref name="now"/>. A little into the future counts as now (clocks differ).</summary>
    public static bool IsRinging(DateTimeOffset sent, DateTimeOffset now) => now - sent < RingFor && sent - now < TimeSpan.FromMinutes(2);

    /// <summary>The name of the room a call is made in, which is what an older version shows as the invitation's name.</summary>
    public static string RoomName(string other) => RoomInvite.CleanName("Call with " + other);

    /// <summary>The words for a call in a chat: who rang, and whether it was missed.</summary>
    public static string Line(bool mine, string other, bool missed) =>
        mine ? (missed ? "You called. No answer." : "You called.") : (missed ? $"Missed call from {other}." : $"{other} is calling.");
}
