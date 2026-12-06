using Yaparr.AppCore;
using Yaparr.Chat;
using Yaparr.Identity;

namespace Yaparr.AndroidApp;

// Your bio, links, custom status and Do Not Disturb (all optional, and shared with the people in your rooms only once you set them), and other people's.
public sealed partial class Session
{
    /// <summary>Your profile or status changed (here or on another of your devices), or someone else's arrived: the screens that show them read them again.</summary>
    public event Action? ProfilesChanged;

    private void HookProfiles(ChatNode node)
    {
        node.ProfileChanged += _ => UI(() => ProfilesChanged?.Invoke());
        node.StatusSeen += _ => UI(() => ProfilesChanged?.Invoke());
        node.StatusChanged += () => UI(() => ProfilesChanged?.Invoke());
        node.SettingChanged += (_, _) => UI(() => ProfilesChanged?.Invoke());
    }

    /// <summary>Your bio and links as your account holds them (empty before you are connected, or when you have set none).</summary>
    public UserProfile MyProfile => _node?.MyProfile ?? new UserProfile("", Array.Empty<string>());

    /// <summary>Your custom status and Do Not Disturb (empty before you are connected, or when you have set none).</summary>
    public UserStatus MyStatus => _node?.MyStatus ?? new UserStatus();

    /// <summary>Saves your bio, links and status. Throws <see cref="ArgumentException"/> with a sentence to show when something is too long or is not a web address.</summary>
    public void SetProfileAndStatus(UserProfile profile, UserStatus status)
    {
        var node = _node ?? throw new InvalidOperationException("Not connected yet.");
        node.SetProfile(profile.Bio, profile.Links);
        node.SetStatus(status);
    }

    /// <summary>The profile card of a person (a tap on their name beside a message): what they have shared, as far as we have heard.</summary>
    public ProfileCard? CardFor(string account, string name) =>
        _node is { } node && account.Length == 64 ? ProfileCard.For(node, new PeerId(account), name) : null;

    /// <summary>Turns Do Not Disturb on or off for all your devices, leaving the rest of your status as it is.</summary>
    public void SetDoNotDisturb(bool on)
    {
        var node = _node ?? throw new InvalidOperationException("Not connected yet.");
        node.SetStatus(node.MyStatus with { Dnd = on });
    }
}
