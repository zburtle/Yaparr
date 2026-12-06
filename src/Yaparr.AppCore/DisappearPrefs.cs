using Yaparr.Chat;

namespace Yaparr.AppCore;

/// <summary>
/// The timer a person chose for what they write in a channel or a chat (see <see cref="Disappearing"/>), kept in the settings so it survives a restart and is the same on
/// all their devices (see <see cref="SettingsSync"/>). A channel is named by its room's id and its own id, separated by a slash (as <see cref="ChannelPrefs"/> does); a direct
/// chat by <c>d/</c> and the other person's account.
/// </summary>
public static class DisappearPrefs
{
    /// <summary>What names a channel of a room (null or empty for a room's first channel).</summary>
    public static string RoomKey(string roomId, string? channel) => roomId + "/" + (string.IsNullOrEmpty(channel) ? RoomChannels.DefaultText : channel);

    /// <summary>What names a direct chat.</summary>
    public static string DirectKey(string account) => "d/" + account;

    /// <summary>The timer chosen, or null for none. A number that is not one of <see cref="Disappearing.Timers"/> counts as none.</summary>
    public static TimeSpan? Get(AppSettings s, string key) =>
        s.DisappearTimers.TryGetValue(key, out var seconds) ? Disappearing.FromSeconds(seconds) : null;

    /// <summary>Sets the timer (null for none). True if that changed anything.</summary>
    public static bool Set(AppSettings s, string key, TimeSpan? timer)
    {
        if (timer is { } t)
        {
            if (!Disappearing.IsAllowed(t)) return false;
            int seconds = (int)t.TotalSeconds;
            if (s.DisappearTimers.TryGetValue(key, out var had) && had == seconds) return false;
            s.DisappearTimers[key] = seconds;
            return true;
        }
        return s.DisappearTimers.Remove(key);
    }
}
