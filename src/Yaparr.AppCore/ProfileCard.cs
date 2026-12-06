using Yaparr.Chat;
using Yaparr.Identity;

namespace Yaparr.AppCore;

/// <summary>
/// What the profile card of a person shows (a tap on their name beside a message): their name, status line, bio and links, as far as they have shared them and we have heard.
/// Both apps build it here, so they say the same things. A person who has shared nothing has an empty card, which says so.
/// </summary>
public sealed record ProfileCard(string Name, string Account, bool IsMe, string Status, string Bio, IReadOnlyList<string> Links)
{
    public bool HasStatus => Status.Length > 0;
    public bool HasBio => Bio.Length > 0;
    public bool HasLinks => Links.Count > 0;

    /// <summary>Whether the person has shared nothing (no status that is showing, no bio, no links).</summary>
    public bool IsEmpty => !HasStatus && !HasBio && !HasLinks;

    /// <summary>What the card says when it is empty.</summary>
    public string EmptyText => IsMe ? "You have not shared a profile. You can add a status, a bio and links in your settings." : "They have not shared a profile.";

    /// <summary>The card of an account. <paramref name="name"/> is what the message said; the status is shown only while the person is online, since it travels on their presence.</summary>
    public static ProfileCard For(ChatNode node, PeerId account, string name)
    {
        var status = node.StatusOf(account);
        var profile = node.ProfileOf(account);
        return new ProfileCard(name, account.Value, account == node.AccountId,
            status == null ? "" : ProfileText.StatusLine(status), profile?.Bio ?? "", profile?.Links ?? Array.Empty<string>());
    }
}
