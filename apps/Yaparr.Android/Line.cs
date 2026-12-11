using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Yaparr.Chat;

namespace Yaparr.AndroidApp;

/// <summary>One message as the list shows it.</summary>
public sealed partial class Line : Observable
{
    private IImage? _picture;
    private string _pictureStatus = "", _replyWho = "", _replyText = "";

    public Line(string id, string who, string text, DateTimeOffset when, bool mine, string? channel = null, ChatMessage? source = null)
    {
        Id = id;
        Who = who;
        Text = text;
        When = when;
        Time = when.LocalDateTime.ToString("HH:mm");
        Mine = mine;
        Channel = channel;
        Source = source;
        Attachment = source?.Attachment;
    }

    /// <summary>What a marker at the top of the list shows (see <see cref="Marker"/>).</summary>
    public enum MarkerKind { None, Loading, End }

    /// <summary>Not a message: a spinner while earlier messages are being got (<see cref="MarkerKind.Loading"/>), or the words "End Of Messages" (<see cref="MarkerKind.End"/>), as the first row of the list.</summary>
    public static Line Marker(MarkerKind kind) => new("marker:" + kind, "", "", DateTimeOffset.FromUnixTimeSeconds(0), false) { Kind = kind };

    private bool _showDay;

    /// <summary>True when this is the first message of its day, so a date line is shown above it (kept up to date by <see cref="Chat"/>).</summary>
    public bool ShowDay
    {
        get => _showDay;
        set { if (_showDay == value) return; _showDay = value; Raise(); }
    }

    /// <summary>"Today", "Yesterday" or the date, for the line above the first message of a day.</summary>
    public string DayLabel => Yaparr.AppCore.ListTime.DayLabel(When, DateTimeOffset.Now);

    public MarkerKind Kind { get; private init; }
    public bool IsMarker => Kind != MarkerKind.None;
    public bool IsLoadingMarker => Kind == MarkerKind.Loading;
    public bool IsEndMarker => Kind == MarkerKind.End;

    /// <summary>The account that wrote the message (its picture is looked up by it).</summary>
    public string? Account => Source?.From.Account.Value;

    /// <summary>Asks whether an account has said it uses Yaparr Cloud (set once by the session): the cloud shows next to the name.</summary>
    public static Func<string, bool>? CloudCheck { get; set; }

    public bool UsesCloud => Account is { Length: > 0 } a && CloudCheck?.Invoke(a) == true;

    public void RaiseCloud() => Raise(nameof(UsesCloud));

    public IBrush WhoTint => AvatarBrushes.For(Account) ?? Theme.TintFor(Who);

    public string WhoInitial => AvatarBrushes.For(Account) != null ? "" : Who.Length == 0 ? "?" : new System.Globalization.StringInfo(Who).SubstringByTextElements(0, 1).ToUpperInvariant();

    public void AvatarChanged() { Raise(nameof(WhoTint)); Raise(nameof(WhoInitial)); }

    /// <summary>The key of the message this one answers, if it answers one.</summary>
    public string? ReplyKey { get; set; }

    /// <summary>The people this message names.</summary>
    public IReadOnlyList<Mention> Mentions { get; set; } = Array.Empty<Mention>();

    /// <summary>This message names you (or everyone, from an admin).</summary>
    public bool MentionsMe { get; set; }

    public bool HasReply => ReplyKey != null;

    /// <summary>The room this message invites to (it came in a direct chat), or null.</summary>
    public Yaparr.Chat.RoomInvite? Invite { get; init; }
    public bool HasInvite => Invite != null;
    /// <summary>What the invitation says: who invited whom to what.</summary>
    public string InviteText => Invite == null ? "" : Invite.Group
        ? Mine ? $"You added them to a group chat: \"{Invite.Name}\"" : $"{Who} added you to a group chat: \"{Invite.Name}\""
        : Mine ? $"You invited them to \"{Invite.Name}\"" : $"{Who} invited you to \"{Invite.Name}\"";
    /// <summary>Only an invitation someone else sent can be accepted.</summary>
    public bool CanJoinInvite => Invite != null && !Mine;

    /// <summary>The friend request or answer this message is (it came in a direct chat), or null.</summary>
    public Yaparr.Chat.FriendMessage? Friend { get; init; }
    public bool HasFriend => Friend != null;
    /// <summary>What it says: who asked whom, or who said yes.</summary>
    public string FriendText => Friend == null ? "" : Yaparr.AppCore.Friends.Say(Friend.Kind, Mine, Who);
    private bool _friendOpen;
    /// <summary>A request from someone else that has not been answered: it has Accept and Decline.</summary>
    public bool FriendOpen
    {
        get => _friendOpen;
        set { if (_friendOpen == value) return; _friendOpen = value; Raise(); }
    }

    /// <summary>Who wrote the message this one answers; empty until that message is found.</summary>
    public string ReplyWho
    {
        get => _replyWho;
        set { if (_replyWho == value) return; _replyWho = value; Raise(); }
    }

    /// <summary>The start of the message this one answers, or that it is not on this phone.</summary>
    public string ReplyText
    {
        get => _replyText;
        set { if (_replyText == value) return; _replyText = value; Raise(); }
    }

    /// <summary>A short form of the message for the reply bar and the quote under a reply.</summary>
    /// <summary>The words without their formatting marks (and with spoilers hidden), for one-line previews.</summary>
    private string Plain => Yaparr.AppCore.MessageFormat.Plain(Text);

    public string Preview => Friend != null ? FriendText : Invite != null ? "Invitation to \"" + Invite.Name + "\"" : HasFile ? "File: " + FileName : Attachment != null ? (Text.Length == 0 ? "Picture" : "Picture: " + Plain) : Plain.Length > 120 ? Plain[..120] + "\u2026" : Plain;


    public string Id { get; }
    public string Who { get; }
    private string _text = "";
    public string Text { get => _text; private set => _text = value; }

    /// <summary>The author changed the words after sending them: "(edited)" shows by the time.</summary>
    public bool Edited { get; init; }
    private bool _editedNow;
    public bool ShowEdited => Edited || _editedNow;

    /// <summary>Shows the words an edit changed this message to.</summary>
    public void ApplyEdit(string text)
    {
        Text = text;
        _editedNow = true;
        foreach (var name in new[] { nameof(Text), nameof(HasText), nameof(HasPlainText), nameof(IsBigEmoji), nameof(Preview), nameof(PreviewText), nameof(ShowEdited) }) Raise(name);
        RaiseFold();
    }
    public DateTimeOffset When { get; }
    public string Time { get; }

    private bool _seenByThem;

    /// <summary>The newest of my messages the other person of a direct chat has read (read receipts): "Read" goes after its time.</summary>
    public bool SeenByThem
    {
        get => _seenByThem;
        set { if (_seenByThem == value) return; _seenByThem = value; Raise(); Raise(nameof(TimeLine)); }
    }

    /// <summary>The time under the words, with "Read" after it on the newest of my messages they read.</summary>
    public string TimeLine => _seenByThem ? Time + " · Read" : Time;
    public bool Mine { get; }

    /// <summary>The timer this message carries, if any (see <see cref="Disappearing"/>).</summary>
    public TimeSpan? DisappearAfter { get; init; }
    public bool IsDisappearing => DisappearAfter != null;

    /// <summary>What the message says about its timer: "disappearing", never "deleted for everyone", since a changed app or a screenshot can keep it.</summary>
    public string DisappearingText => DisappearAfter is { } span ? "⏱ " + Disappearing.Describe(span) : "";

    /// <summary>The text channel of a room message; null for a direct message.</summary>
    public string? Channel { get; }

    /// <summary>The message as the library has it; null for one just sent from this phone.</summary>
    public ChatMessage? Source { get; set; }

    /// <summary>The author's post-quantum key was known and the message was not signed with it.</summary>
    public bool Unverified => Source?.Unverified == true;

    /// <summary>The picture this message carries, if it carries one.</summary>
    public Attachment? Attachment { get; set; }

    /// <summary>The card the sender attached for a link in the words, shown below them.</summary>
    public LinkPreview? Card { get; set; }
    public bool HasCard => Card != null;
    public string CardHost => Card?.Host ?? "";
    public string CardTitle => Card?.Title is { Length: > 0 } t ? t : Card?.Host ?? "";
    public string CardDescription => Card?.Description ?? "";
    public bool HasCardDescription => CardDescription.Length > 0;
    public bool HasCardImage => CardImage != null;

    private IImage? _cardImage;
    private bool _cardImageTried;

    /// <summary>The small picture of the card, once it has been read from the message.</summary>
    public IImage? CardImage
    {
        get
        {
            if (_cardImageTried || Card?.Thumbnail is not { Length: > 0 } bytes) return _cardImage;
            _cardImageTried = true;
            try { using var ms = new MemoryStream(bytes); _cardImage = new Bitmap(ms); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException) { }
            return _cardImage;
        }
    }

    public bool HasAttachment => Attachment != null;

    /// <summary>Text under the picture is its caption; a message that is only a picture has none.</summary>
    public bool HasText => Text.Length > 0;

    /// <summary>The picture itself, once it is on the phone.</summary>
    public IImage? Picture
    {
        get => _picture;
        set { _picture = value; Raise(); Raise(nameof(HasPicture)); Raise(nameof(HasPictureStatus)); }
    }

    public bool HasPicture => _picture != null;

    /// <summary>The bytes of the picture when it is an animated GIF, so that it can be played (the still above is its first frame).</summary>
    public byte[]? Animation
    {
        get => _animation;
        set { _animation = value; Raise(); }
    }

    private byte[]? _animation;

    /// <summary>What is happening to a picture that is not here yet ("Loading…", "Tap to download (3 MB)").</summary>
    public string PictureStatus
    {
        get => _pictureStatus;
        set { if (_pictureStatus == value) return; _pictureStatus = value; Raise(); Raise(nameof(HasPictureStatus)); }
    }

    public bool HasPictureStatus => _picture == null && Attachment != null;

    /// <summary>The picture's tiny preview from the message, shown until the picture arrives.</summary>
    public IImage? Thumbnail
    {
        get
        {
            if (_thumbnailTried || Attachment?.Thumbnail is not { Length: > 0 } bytes) return _thumbnail;
            _thumbnailTried = true;
            try { using var ms = new MemoryStream(bytes); _thumbnail = new Bitmap(ms); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException) { }
            return _thumbnail;
        }
    }

    private IImage? _thumbnail;
    private bool _thumbnailTried;

    /// <summary>The line for the chat list: the words, or that it is a picture.</summary>
    public string PreviewText => Friend != null ? Yaparr.AppCore.Friends.Short(Friend.Kind, Mine) : Invite != null ? "Invitation to \"" + Invite.Name + "\"" : HasFile ? "File: " + FileName : Attachment == null ? Plain : Text.Length == 0 ? "Picture" : "Picture: " + Plain;

    public HorizontalAlignment Align => Mine ? HorizontalAlignment.Right : HorizontalAlignment.Left;
    public IBrush Fill => MentionsMe && !Mine ? Resource("Mention") : Resource(Mine ? "BubbleMine" : "BubbleOther");
    public IBrush Ink => Mine ? Brushes.White : Resource("Ink");

    private static IBrush Resource(string key) =>
        Avalonia.Application.Current is { } app && app.TryGetResource(key, app.ActualThemeVariant, out var value) && value is IBrush brush
            ? brush
            : Brushes.Gray;
}
