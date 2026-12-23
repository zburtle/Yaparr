using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Yaparr.AppCore;
using Yaparr.Chat;
using Yaparr.Chat.Files;
using Yaparr.Identity;

namespace Yaparr.Desktop;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>Stable colours and initials for people and rooms, so the same name always looks the same.</summary>
/// <summary>The profile pictures people chose, as brushes for the round avatars. Without one, an avatar is its coloured initial.</summary>
public static class AvatarPictures
{
    /// <summary>Gives the picture file of a person (their account id), or null; set by the window.</summary>
    public static Func<string, byte[]?>? Source { get; set; }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<byte[], IBrush> Brushes = new();

    /// <summary>The picture of a person as a brush, or null when they have none (or it cannot be read).</summary>
    public static IBrush? For(string? account)
    {
        if (account == null || Source?.Invoke(account) is not { } bytes) return null;
        if (Brushes.TryGetValue(bytes, out var known)) return known;
        try
        {
            var brush = new ImageBrush(new Avalonia.Media.Imaging.Bitmap(new MemoryStream(bytes))) { Stretch = Stretch.UniformToFill };
            Brushes.Add(bytes, brush);
            return brush;
        }
        catch (Exception) { return null; }
    }

    public static bool Has(string? account) => For(account) != null;
}

public static class Avatars
{
    private static readonly IBrush[] Palette =
    {
        new SolidColorBrush(Color.Parse("#4F6BED")), new SolidColorBrush(Color.Parse("#E5484D")),
        new SolidColorBrush(Color.Parse("#12A594")), new SolidColorBrush(Color.Parse("#F76B15")),
        new SolidColorBrush(Color.Parse("#8E4EC6")), new SolidColorBrush(Color.Parse("#0091FF")),
        new SolidColorBrush(Color.Parse("#E93D82")), new SolidColorBrush(Color.Parse("#46A758")),
    };

    public static IBrush BrushFor(string name)
    {
        uint hash = 2166136261;
        foreach (var c in name) hash = (hash ^ c) * 16777619;
        return Palette[hash % Palette.Length];
    }

    public static string Initial(string name)
    {
        foreach (var c in name) if (char.IsLetterOrDigit(c)) return char.ToUpperInvariant(c).ToString();
        return "?";
    }
}

public sealed class MessageVm : Observable
{
    private DeliveryStatus? _delivery;

    private byte[]? _image;
    private AttachmentState? _state;
    private long _received;
    private bool _isMine;

    public MessageVm(DateTimeOffset time, string sender, string text, bool isCatchUp = false, bool isSystem = false, bool isMine = false, string? id = null, Attachment? attachment = null)
    {
        Time = time; Sender = sender; Text = text; IsCatchUp = isCatchUp; IsSystem = isSystem; _isMine = isMine; Id = id; Attachment = attachment;
    }

    public Attachment? Attachment { get; }
    public ChatMessage? Source { get; init; }

    /// <summary>The timer this message carries, if any (see <see cref="Disappearing"/>).</summary>
    public TimeSpan? DisappearAfter { get; init; }
    public bool IsDisappearing => DisappearAfter != null;

    /// <summary>What the message shows about its timer. It says "disappearing", never "deleted for everyone": a modified app or a screenshot can keep it.</summary>
    public string DisappearingText => DisappearAfter is { } span ? "⏱ " + Disappearing.Describe(span) : "";
    public string DisappearingTip => "Disappearing message: apps that follow the rules remove it " + (DisappearAfter is { } s ? Disappearing.Describe(s).Replace("disappears ", "") : "") + ", but a changed app or a screenshot can keep it.";

    /// <summary>What a marker row at the top of the list shows (see <see cref="MarkerRow"/>).</summary>
    public enum MarkerKind { None, Loading, End }

    /// <summary>Not a message: a spinner while earlier messages are being got, or the words "End Of Messages", as the first row of the list.</summary>
    public static MessageVm MarkerRow(MarkerKind kind) => new(DateTimeOffset.FromUnixTimeSeconds(0), "", "") { Marked = kind };

    public MarkerKind Marked { get; private init; }
    public bool IsMarker => Marked != MarkerKind.None;
    public bool IsLoadingMarker => Marked == MarkerKind.Loading;
    public bool IsEndMarker => Marked == MarkerKind.End;

    // ---- reactions ----

    private string? _reactionSignature;

    /// <summary>The emoji on this message, with how many put them there; the last one, when there are any, is the button to add another.</summary>
    public System.Collections.ObjectModel.ObservableCollection<ReactionChipVm> Reactions { get; } = new();

    public bool HasReactions => Reactions.Count > 0;

    /// <summary>A message that is not a notice can be reacted to (it has a key to point at).</summary>
    public bool CanReact => Key != null && !IsSystem;

    /// <summary>The bubble sits against its own side; the reactions and the buttons fill the room between it and the other side.</summary>
    public Avalonia.Controls.Dock BubbleDock => OnRight ? Avalonia.Controls.Dock.Right : Avalonia.Controls.Dock.Left;

    /// <summary>
    /// Compact messages (Settings, Appearance): no bubbles, every message on the left under its sender's name (yours too), the time beside the name.
    /// One setting for the whole window; <see cref="Relayout"/> brings a message already on screen into line after it changes.
    /// </summary>
    public static bool Compact { get; set; }

    private bool OnRight => IsMine && !Compact;

    /// <summary>The layout setting changed: everything that depends on it is worked out again.</summary>
    public void Relayout()
    {
        foreach (var name in new[] { nameof(BubbleDock), nameof(ReactionFlow), nameof(ReactionAlign), nameof(ShowSender), nameof(ShowBubbleTime), nameof(ShowHeaderTime) })
            Raise(name);
    }

    /// <summary>The time under the words; in the compact layout it sits beside the name instead, where there is a name.</summary>
    public bool ShowBubbleTime => !(Compact && ShowSender);

    /// <summary>The time beside the name, in the compact layout.</summary>
    public bool ShowHeaderTime => Compact;

    /// <summary>Beside a bubble on the right, what is next to it starts at its right edge and grows toward the left.</summary>
    public Avalonia.Media.FlowDirection ReactionFlow => OnRight ? Avalonia.Media.FlowDirection.RightToLeft : Avalonia.Media.FlowDirection.LeftToRight;

    /// <summary>The reactions are wrapped onto every line they need, not kept to one row with the rest counted by "+N".</summary>
    public bool ReactionsExpanded { get; set; }

    /// <summary>Which side the reactions sit on: the bubble's.</summary>
    public HorizontalAlignment ReactionAlign => OnRight ? HorizontalAlignment.Right : HorizontalAlignment.Left;

    /// <summary>Shows what the message's reactions come to now. Nothing changes on screen when they are as they were.</summary>
    public void SetReactions(IReadOnlyList<ReactionSummary> reactions, PeerId me, Func<PeerId, string> nameOf)
    {
        var signature = string.Join("|", reactions.Select(r => r.Emoji + ":" + string.Join(",", r.Accounts.Select(a => a.Value)))) + "/" + me.Value;
        if (signature == _reactionSignature) return;
        _reactionSignature = signature;
        if (Poll != null)
        {
            // The votes are shown in the poll itself; only the other reactions are chips.
            SetPoll(reactions, me, nameOf);
            reactions = reactions.Where(r => !Yaparr.Chat.Poll.Keycaps.Contains(r.Emoji)).ToList();
        }
        Reactions.Clear();
        foreach (var r in reactions)
        {
            var names = r.Accounts.Select(nameOf).OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase).ToList();
            var who = names.Count <= 8 ? string.Join(", ", names) : string.Join(", ", names.Take(8)) + " and " + (names.Count - 8) + " more";
            Reactions.Add(new ReactionChipVm(this, r.Emoji, r.Count, r.Accounts.Contains(me), who + "\n" + (r.Custom != null ? ":" + r.Custom.Name + ":" : EmojiData.Find(r.Emoji)?.Name ?? ""), r.Custom));
        }
        if (reactions.Count > 0) Reactions.Add(ReactionChipVm.More(this));
        Raise(nameof(HasReactions));
    }

    /// <summary>The picture of a custom emoji used as a reaction on this message arrived: those chips are drawn again.</summary>
    public void RaiseReactionPictures(string hash)
    {
        foreach (var chip in Reactions.Where(c => c.Custom?.Hash == hash).ToList()) chip.RaisePicture();
    }

    /// <summary>The card the sender attached for a link in the words, shown below them.</summary>
    public LinkPreview? Card { get; init; }
    public bool HasPreview => Card != null;
    public string PreviewTitle => Card?.Title is { Length: > 0 } t ? t : Card?.Host ?? "";
    public string PreviewDescription => Card?.Description ?? "";
    public bool HasPreviewDescription => PreviewDescription.Length > 0;
    public string PreviewHost => Card?.Host ?? "";
    public bool HasPreviewImage => PreviewImage != null;

    private Bitmap? _previewImage;
    private bool _previewImageTried;

    /// <summary>The small picture of the card, once it has been read from the message.</summary>
    public Bitmap? PreviewImage
    {
        get
        {
            if (_previewImageTried || Card?.Thumbnail is not { Length: > 0 } bytes) return _previewImage;
            _previewImageTried = true;
            try { _previewImage = new Bitmap(new MemoryStream(bytes)); } catch (Exception) { }
            return _previewImage;
        }
    }

    /// <summary>The text channel of a room message; null for direct messages and notices.</summary>
    public string? Channel { get; init; }
    public bool HasAttachment => Attachment != null;
    public bool HasText => Text.Length > 0;
    /// <summary>The words are shown as they are unless the message asks a poll (that is shown as its question and answers).</summary>
    public bool HasPlainText => HasText && Poll == null && !HasActivity;

    // ---- long messages ----

    /// <summary>How many lines a long message shows until "Show more" is clicked.</summary>
    public const int FoldLines = 15;

    /// <summary>Words longer than this (or of more lines than <see cref="FoldLines"/>) are folded: about what fills that many lines of a bubble.</summary>
    public const int FoldChars = 1500;

    /// <summary>The words are long enough to be folded to <see cref="FoldLines"/> lines, with "Show more" under them.</summary>
    public bool IsLong => HasPlainText && !IsBigEmoji && (Text.Count(c => c == '\n') >= FoldLines || Text.Length > FoldChars);

    private bool _expanded;

    /// <summary>A long message was opened out with "Show more" (until "Show less", or until the app is closed).</summary>
    public bool Expanded
    {
        get => _expanded;
        set { if (_expanded == value) return; _expanded = value; Raise(); Raise(nameof(BodyMaxLines)); Raise(nameof(ShowMoreText)); }
    }

    /// <summary>The most lines the words show: all of them (0) unless the message is long and folded.</summary>
    public int BodyMaxLines => IsLong && !_expanded ? FoldLines : 0;

    public string ShowMoreText => _expanded ? "Show less" : "Show more";

    /// <summary>A message of nothing but one to three emoji (standard or custom), shown large.</summary>
    public bool IsBigEmoji => !IsSystem && Attachment == null && File == null
        && (EmojiTyping.IsOnlyEmoji(Text) || Emoji is { Count: > 0 } && CustomEmojiRules.IsOnlyEmoji(Text, Emoji.Select(e => e.Name).ToList()));

    // ---- custom emoji ----

    /// <summary>The custom emoji the words use, as the message described them (their pictures are fetched as the message arrives).</summary>
    public IReadOnlyList<CustomEmoji>? Emoji { get; init; }

    /// <summary>The pictures of the custom emoji that are on this computer now, by name; the rest show as their :name: until they arrive.</summary>
    public IReadOnlyDictionary<string, Avalonia.Media.IImage>? EmojiImages
    {
        get
        {
            if (Emoji == null) return null;
            var images = new Dictionary<string, Avalonia.Media.IImage>();
            foreach (var e in Emoji)
                if (EmojiPictures.For(e) is { } image) images[e.Name] = image;
            return images;
        }
    }

    /// <summary>A picture of an emoji arrived: the words are drawn again with it.</summary>
    public void RaiseEmoji() => Raise(nameof(EmojiImages));
    public byte[]? Image => _image;
    public byte[]? Thumbnail => Attachment?.Thumbnail;
    public int PixelWidth => Attachment?.Width ?? 0;
    public int PixelHeight => Attachment?.Height ?? 0;
    public bool IsFetching => _image == null && _state == AttachmentState.Fetching;
    public double ProgressPercent => Attachment is { Size: > 0 } a ? Math.Min(100, _received * 100.0 / a.Size) : 0;
    public bool NeedsAction => _image == null && _state is AttachmentState.NeedsConfirmation or AttachmentState.Unavailable;
    public string ActionText => _state == AttachmentState.NeedsConfirmation
        ? $"Download · {FormatSize(Attachment?.Size ?? 0)}"
        : "Not available yet · Try again";

    public void SetImage(byte[] data) { _image = data; _state = AttachmentState.Ready; RaiseAttachment(); }

    public void Apply(AttachmentUpdate update)
    {
        if (_image != null) return;
        _state = update.State;
        _received = update.Received;
        RaiseAttachment();
    }

    private void RaiseAttachment()
    {
        Raise(nameof(Image)); Raise(nameof(IsFetching)); Raise(nameof(ProgressPercent)); Raise(nameof(NeedsAction)); Raise(nameof(ActionText));
    }

    public static string FormatSize(long bytes) => bytes >= 1 << 20 ? $"{bytes / 1048576.0:0.#} MB" : $"{Math.Max(1, bytes / 1024)} KB";

    // ---- a file offered in the message (see docs/file-sharing.md) ----

    private FileProgress? _fileProgress;
    private string? _filePath;

    /// <summary>The file this message offers, if it does. Nothing of it is on this computer until the person chooses Download.</summary>
    public FileOffer? File { get; init; }
    public bool HasFile => File != null;
    public string FileName => File?.Name ?? "";

    /// <summary>The activity of a plugin (a game of chess) this message starts, or null.</summary>
    public Activity? Activity { get; init; }

    /// <summary>The room it is played in, and the plugin that plays it: both set when this device has the plugin (otherwise the words are shown).</summary>
    public Yaparr.Chat.IActivityHost? ActivityHost { get; set; }
    public IActivityPlugin? ActivityPlugin { get; set; }

    /// <summary>The cells this person has chosen so far in the activity (kept on this device only).</summary>
    public List<string> ActivitySelection { get; } = new();

    private ActivityView? _activityView;

    /// <summary>What the plugin draws for this person now, or null when the activity cannot be played here.</summary>
    public ActivityView? ActivityView { get => _activityView; set { _activityView = value; Raise(); Raise(nameof(HasActivity)); Raise(nameof(HasPlainText)); } }

    public bool HasActivity => _activityView != null;

    /// <summary>The poll this message asks, or null.</summary>
    public Yaparr.Chat.Poll? Poll { get; init; }
    public bool HasPoll => Poll != null;
    public string PollQuestion => Poll?.Question ?? "";
    public System.Collections.ObjectModel.ObservableCollection<PollOptionVm> PollOptions { get; } = new();
    private string _pollHint = "";
    public string PollHint { get => _pollHint; private set { if (_pollHint == value) return; _pollHint = value; Raise(); } }

    /// <summary>The poll as the votes stand: each answer with how many chose it, and which are yours.</summary>
    public void SetPoll(IReadOnlyList<ReactionSummary> reactions, PeerId me, Func<PeerId, string> nameOf)
    {
        if (Poll == null) return;
        var result = Poll.Tally(reactions);
        PollOptions.Clear();
        foreach (var o in result.Options)
        {
            var names = o.Accounts.Select(nameOf).OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase).ToList();
            var who = names.Count == 0 ? "No votes yet" : names.Count <= 8 ? string.Join(", ", names) : string.Join(", ", names.Take(8)) + " and " + (names.Count - 8) + " more";
            PollOptions.Add(new PollOptionVm(this, o.Index, o.Text, o.Count, result.Voters == 0 ? 0 : 100.0 * o.Count / result.Voters, o.Accounts.Contains(me), who));
        }
        PollHint = (Poll.Multiple ? "Choose any number" : "Choose one") + " · " + (result.Voters == 1 ? "1 person has voted" : result.Voters + " people have voted");
    }

    /// <summary>The room this message invites to (it came in a direct chat), or null.</summary>
    public Yaparr.Chat.RoomInvite? Invite { get; init; }
    public bool HasInvite => Invite != null;
    /// <summary>What the invitation says: who invited whom to what.</summary>
    public string InviteText => Invite == null ? "" : Invite.Group
        ? IsMine ? $"You added them to a group chat: \"{Invite.Name}\"" : $"{Sender} added you to a group chat: \"{Invite.Name}\""
        : IsMine ? $"You invited them to \"{Invite.Name}\"" : $"{Sender} invited you to \"{Invite.Name}\"";
    /// <summary>Only an invitation someone else sent can be accepted.</summary>
    public bool CanJoinInvite => Invite != null && !IsMine;

    /// <summary>The friend request or answer this message is (it came in a direct chat), or null.</summary>
    public Yaparr.Chat.FriendMessage? Friend { get; init; }
    public bool HasFriend => Friend != null;
    /// <summary>What it says: who asked whom, or who said yes.</summary>
    public string FriendText => Friend == null ? "" : Yaparr.AppCore.Friends.Say(Friend.Kind, IsMine, Sender);
    private bool _friendOpen;
    /// <summary>A request from someone else that has not been answered: it has Accept and Decline.</summary>
    public bool FriendOpen
    {
        get => _friendOpen;
        set { if (_friendOpen == value) return; _friendOpen = value; Raise(); }
    }

    /// <summary>Where the file is on this computer (the original that was sent, or where the download was saved), once it is here.</summary>
    public string? FilePath => _filePath;

    /// <summary>What the person sees under the file's name.</summary>
    public string FileStatusText =>
        _fileProgress is { State: not (FileState.Canceled or FileState.Completed) } p ? FileTexts.Status(p)
        : _filePath != null ? FileTexts.Size(File?.Size ?? 0) + (IsMine ? " · shared from this computer" : " · saved")
        : _fileProgress is { State: FileState.Canceled } ? FileTexts.Size(File?.Size ?? 0) + " · canceled"
        : FileTexts.Size(File?.Size ?? 0);

    private bool FileBusy => _fileProgress is { State: FileState.Downloading or FileState.Waiting or FileState.Paused };
    public bool FileShowsProgress => FileBusy;
    public double FilePercent => _fileProgress is { } p ? FileTexts.Percent(p) : 0;
    public bool FileCanDownload => HasFile && _filePath == null && !FileBusy;
    public bool FileCanPause => _fileProgress is { State: FileState.Downloading or FileState.Waiting };
    public bool FileCanResume => _fileProgress is { State: FileState.Paused };
    public bool FileCanCancel => FileBusy;
    public bool FileCanOpen => _filePath != null;

    /// <summary>Shows how the file stands now: how a download is going, and where the file is once it is on this computer.</summary>
    public void SetFile(FileProgress? progress, string? path)
    {
        _fileProgress = progress;
        _filePath = path;
        foreach (var name in new[] { nameof(FileStatusText), nameof(FileShowsProgress), nameof(FilePercent), nameof(FileCanDownload), nameof(FileCanPause), nameof(FileCanResume), nameof(FileCanCancel), nameof(FileCanOpen), nameof(FilePath) })
            Raise(name);
    }

    public DateTimeOffset Time { get; }
    public string Sender { get; }

    /// <summary>Asks whether an account has said it uses Yaparr Cloud (set once by the window): the cloud shows next to the name.</summary>
    public static Func<string, bool>? CloudCheck { get; set; }

    public bool UsesCloud => Account is { Length: > 0 } a && CloudCheck?.Invoke(a) == true;

    public void RaiseCloud() => Raise(nameof(UsesCloud));
    private string _text = "";
    public string Text { get => _text; private set => _text = value; }

    /// <summary>The author has changed the words since they were first sent: "(edited)" shows next to the time.</summary>
    public bool IsEdited { get; init; }
    private bool _edited;
    public bool ShowEdited => IsEdited || _edited;

    /// <summary>Shows the words an edit changed this message to.</summary>
    public void ApplyEdit(string text)
    {
        Text = text;
        _edited = true;
        foreach (var name in new[] { nameof(Text), nameof(HasText), nameof(HasPlainText), nameof(IsBigEmoji), nameof(Preview), nameof(Display), nameof(ShowEdited), nameof(MentionMarks), nameof(IsLong), nameof(BodyMaxLines) })
            Raise(name);
    }
    public bool IsCatchUp { get; }
    public bool IsSystem { get; }
    public bool IsMine => _isMine;
    public string? Id { get; }

    /// <summary>
    /// A message shows as yours once it is known to come from one of your own devices. That can be learned after the message arrived
    /// (the proof that a device is yours travels with its presence, not with its messages), so it is set later.
    /// </summary>
    public void ClaimAsMine()
    {
        if (_isMine) return;
        _isMine = true;
        foreach (var name in new[] { nameof(IsMine), nameof(ReactionAlign), nameof(BubbleDock), nameof(ReactionFlow), nameof(ShowSender), nameof(ShowBubbleTime), nameof(IsOther), nameof(Kind), nameof(Status), nameof(HasStatus), nameof(IsFailed), nameof(CanRetry), nameof(TimeText), nameof(Display), nameof(Highlight) })
            Raise(name);
    }

    /// <summary>What names this message, for a reply to point at (<see cref="ChatMessage.Key"/>). Null for notices.</summary>
    public string? Key { get; init; }

    /// <summary>The key of the message this one answers, if it answers one.</summary>
    public string? ReplyKey { get; init; }

    /// <summary>The people this message names.</summary>
    public IReadOnlyList<Mention> Mentions { get; init; } = Array.Empty<Mention>();

    /// <summary>It names you.</summary>
    public bool MentionsMe { get; init; }

    private IReadOnlyList<string>? _marks;

    /// <summary>The words to stand out in the text: @ and the name, for each person named.</summary>
    public IReadOnlyList<string> MentionMarks => _marks ??= Mentions.Select(m => m.Tag).ToList();

    private string _quoteSender = "", _quoteText = "";
    private bool _replyToMe;

    public bool HasQuote => ReplyKey != null;
    public string QuoteSender { get => _quoteSender; private set { _quoteSender = value; Raise(); } }
    public string QuoteText { get => _quoteText; private set { _quoteText = value; Raise(); } }

    /// <summary>It answers a message of yours.</summary>
    public bool ReplyToMe { get => _replyToMe; private set { if (_replyToMe == value) return; _replyToMe = value; Raise(); Raise(nameof(Highlight)); } }

    /// <summary>Worth a second look: it names you or answers you (not something you wrote yourself).</summary>
    public bool Highlight => !IsMine && (MentionsMe || ReplyToMe);

    /// <summary>Fills in what the reply quotes, once the message it answers is known.</summary>
    public void SetQuote(string sender, string text, bool answersMe)
    {
        QuoteSender = sender;
        QuoteText = text;
        ReplyToMe = answersMe;
    }

    /// <summary>A short form to show in a quote or above the composer.</summary>
    public string Preview
    {
        get
        {
            if (Friend != null) return FriendText;
            if (File != null) return "📄 " + File.Name;
            if (Attachment != null) return HasText ? "📷 " + Flatten(Text) : "📷 Picture";
            return Flatten(Text);
        }
    }

    private static string Flatten(string text)
    {
        var flat = string.Join(' ', text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)).Trim();
        return flat.Length <= 140 ? flat : flat[..140] + "…";
    }

    private string _deliveryDetail = "";

    /// <summary>Who has the message and who is still to get it, for the tooltip on the status line.</summary>
    public string DeliveryDetail
    {
        get => _deliveryDetail;
        set { if (_deliveryDetail == value) return; _deliveryDetail = value; Raise(); }
    }

    /// <summary>Everyone the message was sent to and whether they have confirmed it, as last known. Empty for others' messages and ones nothing was kept of.</summary>
    public IReadOnlyList<DeliveryRecipient> Recipients { get; set; } = Array.Empty<DeliveryRecipient>();

    public DeliveryStatus? Delivery
    {
        get => _delivery;
        set { _delivery = value; Raise(); Raise(nameof(Display)); Raise(nameof(Kind)); Raise(nameof(CanRetry)); Raise(nameof(Status)); Raise(nameof(HasStatus)); Raise(nameof(IsFailed)); }
    }

    public bool CanRetry => IsMine && Id != null && Delivery is { Final: false, State: DeliveryState.NotDelivered or DeliveryState.PartlyDelivered };

    private string Suffix => !IsMine || Delivery is not { } d ? "" : d.State switch
    {
        DeliveryState.Sending => "   …",
        DeliveryState.Delivered => "   ✓",
        DeliveryState.PartlyDelivered => $"   ✓ {d.Delivered} of {d.Total}{(d.Final ? "" : " · right-click to retry")}",
        DeliveryState.NotDelivered when d.Total == 0 => "   (nobody was online to receive it)",
        DeliveryState.NotDelivered => $"   ⚠ not delivered{(d.Final ? "" : " · right-click to retry")}",
        DeliveryState.Queued => "   (nobody online yet; it will be handed over when someone connects)",
        _ => "",
    };

    public string TimeText => Time.LocalDateTime.ToString("HH:mm");

    /// <summary>The author's post-quantum key was known and the message was not signed with it.</summary>
    public bool Unverified => Source?.Unverified == true;

    public string FullTime => Time.LocalDateTime.ToString("dddd, MMMM d, yyyy  HH:mm:ss");

    private bool _showDay;

    /// <summary>True when this is the first message of its day, so a date line is shown above it.</summary>
    public bool ShowDay
    {
        get => _showDay;
        set { if (_showDay != value) { _showDay = value; Raise(); } }
    }

    public string DayLabel => ListTime.DayLabel(Time, DateTimeOffset.Now);

    private bool _continuesRun;

    /// <summary>True when the same person sent the message just before, a few minutes earlier at most: their name and picture are not shown again.</summary>
    public bool ContinuesRun
    {
        get => _continuesRun;
        set { if (_continuesRun != value) { _continuesRun = value; Raise(); Raise(nameof(ShowSender)); Raise(nameof(ShowBubbleTime)); } }
    }

    /// <summary>How far apart two messages of one person can be and still be shown as one run.</summary>
    public static readonly TimeSpan RunGap = TimeSpan.FromMinutes(5);

    /// <summary>Whether <paramref name="next"/> goes on the run of <paramref name="previous"/>: same sender, both plain messages, close in time.</summary>
    public static bool Continues(MessageVm previous, MessageVm next) =>
        !previous.IsMarker && !previous.IsSystem && !next.IsSystem && previous.IsMine == next.IsMine
        && (previous.Account ?? previous.Sender) == (next.Account ?? next.Sender)
        && next.Time >= previous.Time && next.Time - previous.Time <= RunGap;

    private bool _showNewLine;

    /// <summary>True for the first message that was unread when the chat was opened: a "New messages" line goes above it.</summary>
    public bool ShowNewLine
    {
        get => _showNewLine;
        set { if (_showNewLine != value) { _showNewLine = value; Raise(); } }
    }

    public bool ShowSender => (Compact || !IsMine) && !IsSystem && !_continuesRun;
    public bool IsOther => !IsMine && !IsSystem;
    public IBrush SenderBrush => Avatars.BrushFor(Sender);

    /// <summary>The account that wrote the message, to find their picture.</summary>
    public string? Account { get; init; }

    public IBrush SenderAvatar => AvatarPictures.For(Account) ?? Avatars.BrushFor(Sender);
    public string SenderInitial => AvatarPictures.Has(Account) ? "" : Avatars.Initial(Sender);
    public void AvatarChanged() { Raise(nameof(SenderAvatar)); Raise(nameof(SenderInitial)); }

    private bool _seenByThem;

    /// <summary>The newest of my messages the other person of a direct chat has read (read receipts): "Read" goes under it.</summary>
    public bool SeenByThem
    {
        get => _seenByThem;
        set { if (_seenByThem == value) return; _seenByThem = value; Raise(); Raise(nameof(Status)); Raise(nameof(HasStatus)); }
    }

    /// <summary>Delivery line under one of my messages; empty once it is simply delivered.</summary>
    public string Status => !IsMine ? "" : _seenByThem && Delivery is null or { State: DeliveryState.Delivered or DeliveryState.PartlyDelivered } ? "Read" : Delivery is not { } d ? "" : d.State switch
    {
        DeliveryState.Sending => "Sending…",
        DeliveryState.Delivered => "Delivered",
        DeliveryState.PartlyDelivered => $"Delivered to {d.Delivered} of {d.Total}{(d.Final ? "" : " · right-click to retry")}",
        DeliveryState.NotDelivered when d.Total == 0 => "Nobody was online to receive it",
        DeliveryState.NotDelivered => $"Not delivered{(d.Final ? "" : " · right-click to retry")}",
        DeliveryState.Queued => "Waiting for someone to come online",
        _ => "",
    };
    public bool HasStatus => Status.Length > 0;
    public bool IsFailed => IsMine && Delivery is { State: DeliveryState.NotDelivered, Total: > 0 };

    public string Display => IsSystem ? Text : $"{Time.LocalDateTime:HH:mm}  {Sender}: {Text}{Suffix}";
    public string Kind => IsSystem ? "system" : IsCatchUp ? "missed" : CanRetry && Delivery is { Total: > 0 } ? "failed" : IsMine ? "mine" : "normal";

    public static MessageVm System(string text) => new(DateTimeOffset.Now, "", text, isSystem: true);
}

public sealed record PeerVm(string Id, string Name, bool Online, DateTimeOffset LastSeen, bool IsRelayed = false, PeerLink Link = PeerLink.Offline, bool Blocked = false, RoomRole Role = RoomRole.Member, bool BannedHere = false, bool KnownCloud = false, PersonSecurity Security = PersonSecurity.Unknown, UserStatus? Status = null, UserProfile? Profile = null)
{
    /// <summary>Their custom status as one line ("🌴 On holiday · Do Not Disturb"), or nothing when they show none.</summary>
    public string StatusLine => Status == null ? "" : ProfileText.StatusLine(Status);
    public bool HasStatusLine => StatusLine.Length > 0;
    public string Bio => Profile?.Bio ?? "";
    public bool HasBio => Bio.Length > 0;
    public string LinkLines => Profile == null ? "" : string.Join("\n", Profile.Links);
    public bool HasLinks => LinkLines.Length > 0;

    public bool HasSecurity => Security != PersonSecurity.Unknown;
    public string? SecurityTitle => PersonSecurityText.Title(Security);
    public string? SecurityDetail => PersonSecurityText.Detail(Security);

    /// <summary>Whether this person has said they use Yaparr Cloud (a small cloud shows next to their name): now, or the last time they were connected.</summary>
    public bool UsesCloud => KnownCloud || MessageVm.CloudCheck?.Invoke(Id) == true;

    /// <summary>Whether you use Yaparr Cloud yourself (set once by the window), for the tooltip.</summary>
    public static Func<bool>? IUseCloud { get; set; }

    public string Display => BannedHere ? Name + "  (banned)" : Role switch { RoomRole.Owner => Name + "  (owner)", RoomRole.Admin => Name + "  (admin)", _ => Name };
    public string Initial => AvatarPictures.Has(Id) ? "" : Avatars.Initial(Name);
    public IBrush Avatar => AvatarPictures.For(Id) ?? Avatars.BrushFor(Name);
    public bool Warn => Link is PeerLink.NotResponding or PeerLink.Reconnecting;

    public string StateText => BannedHere ? "banned from this room" : Blocked ? "blocked" : PeerStatus.Text(Link, Online, IsRelayed, UsesCloud);

    // The tooltip: a title, what it means, when they were last seen (when away), and the id.
    public string TipTitle => BannedHere ? "Banned from this room" : Blocked ? "Blocked" : PeerStatus.Title(Link, Online, IsRelayed, UsesCloud);
    public string TipDetail => BannedHere ? "They can't take part in this room." : Blocked ? "You see nothing from them. Right-click to unblock." : PeerStatus.Detail(Link, Online, IsRelayed, UsesCloud, IUseCloud?.Invoke() == true);
    public bool HasTipSeen => !Blocked && !BannedHere && PeerStatus.HasSeen(Link, Online);
    public string TipSeen => PeerStatus.Seen(LastSeen);
    public string IdLines => PeerStatus.IdLines(Id);
}

/// <summary>One answer of a poll in a message: its words, how many chose it, the share of the people who voted, and whether you did.</summary>
public sealed class PollOptionVm
{
    public PollOptionVm(MessageVm owner, int index, string text, int count, double percent, bool mine, string who)
    {
        Owner = owner; Index = index; Text = text; Count = count; Percent = percent; Mine = mine; Tooltip = who;
    }

    public MessageVm Owner { get; }
    public int Index { get; }
    public string Text { get; }
    public int Count { get; }
    public double Percent { get; }
    public bool Mine { get; }
    public string Tooltip { get; }
    public string Label => Mine ? "✓ " + Text : Text;
    public Avalonia.Media.FontWeight LabelWeight => Mine ? Avalonia.Media.FontWeight.SemiBold : Avalonia.Media.FontWeight.Normal;
    public string CountText => Count == 0 ? "" : Count.ToString();
}

/// <summary>One emoji under a message: the emoji, how many put it there, whether you did, and who (for the tooltip). The last chip, <see cref="IsMore"/>, counts the ones that did not fit in the row ("+4") and opens the rest.</summary>
public sealed class ReactionChipVm : Observable
{
    public ReactionChipVm(MessageVm owner, string emoji, int count, bool mine, string tooltip, CustomEmoji? custom = null)
    {
        Owner = owner; Emoji = emoji; Count = count; Mine = mine; Tooltip = tooltip; Custom = custom;
    }

    /// <summary>The custom emoji this reaction is (a room's or someone's own), or null for a standard emoji.</summary>
    public CustomEmoji? Custom { get; }

    /// <summary>The picture of a custom emoji, once it is on this computer.</summary>
    public IImage? Picture => Custom == null ? null : EmojiPictures.For(Custom);
    public bool ShowPicture => Picture != null;

    /// <summary>The emoji as text: the emoji itself, or for a custom one its :name: until its picture has arrived.</summary>
    public string EmojiText => Custom != null ? ":" + Custom.Name + ":" : Emoji;
    public bool ShowEmojiText => ShowEmoji && Picture == null;

    /// <summary>The picture of this custom emoji arrived: the chip is drawn again with it.</summary>
    public void RaisePicture()
    {
        Raise(nameof(Picture));
        Raise(nameof(ShowPicture));
        Raise(nameof(ShowEmojiText));
    }

    public static ReactionChipVm More(MessageVm owner) => new(owner, "", 0, false, "Show or hide the rest of the reactions") { IsMore = true };

    public MessageVm Owner { get; }
    public string Emoji { get; }
    public int Count { get; }
    public bool Mine { get; }
    public string Tooltip { get; }
    public bool IsMore { get; private init; }
    public bool ShowCount => !IsMore;
    public bool ShowEmoji => !IsMore;

    private int _hidden;

    /// <summary>How many reactions the row left out (set by the row as it measures).</summary>
    public int Hidden
    {
        get => _hidden;
        set { if (_hidden == value) return; _hidden = value; Raise(nameof(MoreText)); }
    }

    public string MoreText => Owner.ReactionsExpanded ? "Show less" : "+" + _hidden;
    public void RaiseMoreText() => Raise(nameof(MoreText));
    public string CountText => Count.ToString();
}

public sealed class ConversationVm : Observable
{
    private readonly Dictionary<string, TimeSpan> _timers = new();

    /// <summary>Where the choice is kept so it outlives the app (the settings): reads the timer of a channel (null for a chat without channels), and saves a change. Null keeps it in memory only.</summary>
    public Func<string?, TimeSpan?>? TimerLoad { get; set; }
    public Action<string?, TimeSpan?>? TimerSave { get; set; }

    /// <summary>The timer that goes on what is written in a channel (null for a chat without channels), or null for none. Kept for each channel while the app runs.</summary>
    public TimeSpan? DisappearFor(string? channel) => TimerLoad != null ? TimerLoad(channel) : _timers.TryGetValue(channel ?? "", out var t) ? t : null;

    public void SetDisappear(string? channel, TimeSpan? timer)
    {
        if (timer is { } t) _timers[channel ?? ""] = t; else _timers.Remove(channel ?? "");
        TimerSave?.Invoke(channel, timer);
    }

    /// <summary>Counts the reactions on the messages with these keys as they stand now (the room's or the direct chat's).</summary>
    public Func<IReadOnlyCollection<string>, ReactionSet>? ReactionSource { get; set; }

    /// <summary>
    /// Reads messages from before the one with a key and an id, in a channel (null in a chat without channels): the messages, oldest first, and whether there are still
    /// earlier ones. Null where there is nothing to read back to (a chat whose history is all shown).
    /// </summary>
    public Func<string?, string, string, Task<(IReadOnlyList<MessageVm> Messages, bool HasMore)>>? EarlierSource { get; set; }

    /// <summary>
    /// Asks the other people in the conversation for the messages before the one with this key and id (in a channel), when this device holds nothing earlier; returns how
    /// many were asked. What they send is kept, and <see cref="NoteEarlierArrived"/> says so. Null where nobody can be asked (the history of a direct chat).
    /// </summary>
    public Func<string?, string, string, int>? AskOthersForEarlier { get; set; }

    /// <summary>Whether the room's start record is held (see <c>ChatRoom.StartedAt</c>), so that nothing earlier being held means the beginning, for sure. Null where there can be no such record (a direct chat).</summary>
    public Func<bool>? StartIsHeld { get; set; }

    private bool _loadingEarlier;
    private readonly HashSet<string> _atStart = new();
    private MessageVm? _marker;
    private int _waitToken;
    private readonly HashSet<string> _nothingEarlier = new();

    /// <summary>Where going back through the history is: nothing under way, earlier messages being got (a spinner is the first row of the list), or there are no more (the first row says so).</summary>
    public enum EarlierState { Idle, Loading, End }

    public EarlierState Earlier { get; private set; }

    /// <summary>How long the others are waited for after being asked for earlier messages before the list says there are no more (what comes later is still read).</summary>
    public static int WaitForOthersMs { get; set; } = 8_000;

    /// <summary>Runs something on the interface's thread (a test with no interface runs it where it is).</summary>
    internal static Action<Action> PostToInterface { get; set; } = action => Avalonia.Threading.Dispatcher.UIThread.Post(action);

    /// <summary>The messages shown, not counting the marker row at the top.</summary>
    public int ShownMessages => Messages.Count(m => !m.IsMarker);

    // Shows where going back is as the first row of the list (nothing for Idle, or when there is no message to go back from).
    private void SetEarlier(EarlierState state)
    {
        bool wanted = state != EarlierState.Idle && ShownMessages > 0;
        if (state == Earlier && wanted == (_marker != null)) return;
        Earlier = state;
        if (_marker != null) { Messages.Remove(_marker); _marker = null; }
        if (wanted)
        {
            _marker = MessageVm.MarkerRow(state == EarlierState.Loading ? MessageVm.MarkerKind.Loading : MessageVm.MarkerKind.End);
            Messages.Insert(0, _marker);
            MarkDays(0);
        }
        Raise(nameof(Earlier));
    }
    private readonly Dictionary<string, long> _askedAt = new();

    /// <summary>How long after asking the others for earlier messages they are asked again (when the list is scrolled to the top again).</summary>
    public const long AskAgainAfterMs = 60_000;

    /// <summary>
    /// Whether earlier messages of the channel on show can still be read: those this device holds, and, a minute after the others were last asked for
    /// more, those they may have.
    /// </summary>
    public bool HasEarlier
    {
        get
        {
            if (EarlierSource == null) return false;
            string channel = IsRoom ? CurrentChannel : "";
            if (_atStart.Contains(channel)) return false;   // the beginning, for sure: there is nothing to ask for, now or later
            return !_nothingEarlier.Contains(channel)
                   || AskOthersForEarlier != null && Environment.TickCount64 - _askedAt.GetValueOrDefault(channel, long.MinValue / 2) >= AskAgainAfterMs;
        }
    }

    private long _lastAskTick = long.MinValue / 2;

    /// <summary>Members answer a request for earlier messages every couple of seconds; asking again sooner would be ignored.</summary>
    public const long MinGapBetweenAsksMs = 2500;

    /// <summary>The others sent earlier messages that are kept now: reading them can go on, and when those run out they are asked again at once.</summary>
    public void NoteEarlierArrived()
    {
        _nothingEarlier.Clear();
        _askedAt.Clear();
        _waitToken++;
        if (Earlier != EarlierState.Idle && !_loadingEarlier) SetEarlier(EarlierState.Idle);   // reading goes on from what came
    }

    /// <summary>
    /// Reads the page of messages before the oldest one shown and puts it above. Returns how many were added; 0 when there is nothing earlier, a page is
    /// already being read, or the page held nothing to show.
    /// </summary>
    public async Task<int> LoadEarlierAsync()
    {
        if (!HasEarlier || _loadingEarlier) return 0;
        var oldest = Messages.FirstOrDefault(m => m.Key != null);
        if (oldest == null) return 0;
        string channel = IsRoom ? CurrentChannel : "";
        _loadingEarlier = true;
        SetEarlier(EarlierState.Loading);   // a spinner at the top while the page is read
        bool asked = false;
        var messages = (IReadOnlyList<MessageVm>)Array.Empty<MessageVm>();
        try
        {
            bool more;
            (messages, more) = await EarlierSource!(IsRoom ? CurrentChannel : null, oldest.Key!, oldest.Id ?? "");
            // The room may have been switched to another channel while the page was being read: it still belongs to the channel it was read for.
            foreach (var m in messages) Add(m);
            if (!more)
            {
                // This device has nothing earlier: the others may have, and are asked (not again for a minute, whatever the list does).
                _nothingEarlier.Add(channel);
                // The room's start record is held: this is its beginning, so nobody is asked, and the end is shown at once.
                if (StartIsHeld?.Invoke() == true) _atStart.Add(channel);
                var first = Messages.FirstOrDefault(m => m.Key != null);
                if (!_atStart.Contains(channel) && first != null && AskOthersForEarlier is { } ask && Environment.TickCount64 - _askedAt.GetValueOrDefault(channel, long.MinValue / 2) >= AskAgainAfterMs)
                {
                    long now = Environment.TickCount64;
                    _askedAt[channel] = now;
                    string? askChannel = IsRoom ? channel : null;
                    string key = first.Key!, id = first.Id ?? "";
                    long wait = Math.Max(0, MinGapBetweenAsksMs - (now - _lastAskTick));
                    _lastAskTick = now + wait;
                    if (wait == 0) asked = ask(askChannel, key, id) > 0;
                    else
                    {
                        asked = true;   // asked a moment later: whether anyone answers is not known yet
                        _ = Task.Delay((int)wait).ContinueWith(_ => ask(askChannel, key, id), TaskScheduler.Default);
                    }
                }
            }
            return messages.Count;
        }
        finally
        {
            _loadingEarlier = false;
            if (_atStart.Contains(channel)) SetEarlier(EarlierState.End);   // the beginning for sure, whether or not this last page held something
            else if (messages.Count > 0) SetEarlier(EarlierState.Idle);
            else if (_nothingEarlier.Contains(channel) && asked) WaitForOthers();   // the spinner stays while the others answer
            else if (_nothingEarlier.Contains(channel)) SetEarlier(EarlierState.End);
            else SetEarlier(EarlierState.Idle);
        }
    }

    // The others were asked: what they send is read when it arrives (NoteEarlierArrived); if nothing has by then, the list says there is no more.
    private void WaitForOthers()
    {
        int token = ++_waitToken;
        _ = Task.Delay(WaitForOthersMs).ContinueWith(_ => PostToInterface(() =>
        {
            if (token == _waitToken && Earlier == EarlierState.Loading && !_loadingEarlier) SetEarlier(EarlierState.End);
        }), TaskScheduler.Default);
    }

    /// <summary>Puts an emoji on a message or takes it off: the message's key, the emoji, whether to put it on, and the message's channel.</summary>
    public Func<string, string, bool, string?, Task>? React { get; set; }

    /// <summary>Puts a custom emoji on a message, or takes it off: the key of the message, the emoji, on or off, the channel.</summary>
    public Func<string, CustomEmoji, bool, string?, Task>? ReactCustom { get; set; }

    private int _unread;
    private string _title;
    private readonly HashSet<string> _ids = new();

    private readonly Dictionary<string, DeliveryStatus> _delivery = new();
    private readonly Dictionary<string, string> _deliveryDetail = new();
    private readonly Dictionary<string, IReadOnlyList<DeliveryRecipient>> _deliveryRecipients = new();

    public ConversationVm(string title, bool isRoom, Func<string, Task<string>> send, Action<string>? retry = null)
    {
        _title = title;
        IsRoom = isRoom;
        Send = send;
        Retry = retry;
    }

    public string Title
    {
        get => _title;
        set { _title = value; Raise(); Raise(nameof(Label)); Raise(nameof(Name)); Raise(nameof(Initial)); Raise(nameof(Avatar)); }
    }
    public bool IsRoom { get; }

    /// <summary>The title without the "(direct)" decoration used in headers.</summary>
    public string Name
    {
        get
        {
            var name = _title;
            if (name.EndsWith(" (direct)")) name = name[..^" (direct)".Length];
            return name;
        }
    }
    /// <summary>What the list says under the name: what kind of conversation it is (the desktop list does not show the latest message or its time; the phone's does).</summary>
    public string Subtitle => IsRoom ? "Room" : IsNotes ? "Only you: kept on all your devices" : "Direct chat";

    private string _syncText = "";
    private bool _syncing;

    /// <summary>What a room is doing to get going ("Finding members…"); empty when it is ready.</summary>
    public string SyncText
    {
        get => _syncText;
        private set { if (_syncText == value) return; _syncText = value; Raise(); Raise(nameof(HasSyncText)); }
    }

    public bool HasSyncText => _syncText.Length > 0;

    private string _typingText = "";

    /// <summary>Who is typing here ("Ann is typing…"); empty when nobody is. Shown under the messages, at the bottom left.</summary>
    public string TypingText
    {
        get => _typingText;
        private set { if (_typingText == value) return; _typingText = value; Raise(); Raise(nameof(HasTypingText)); }
    }

    public bool HasTypingText => _typingText.Length > 0;

    /// <summary>Says who is typing now (their names); an empty list clears it.</summary>
    public void SetTyping(IReadOnlyList<string> names) => TypingText = Yaparr.AppCore.TypingText.For(names);

    /// <summary>The room is working on it, so the list shows a progress bar.</summary>
    public bool IsSyncing
    {
        get => _syncing;
        private set { if (_syncing == value) return; _syncing = value; Raise(); }
    }

    /// <summary>Where the room is in getting going; call now and then.</summary>
    public RoomSyncState UpdateSync(ChatRoom room)
    {
        var state = room.SyncState;
        SyncText = SyncStatus.RoomText(state);
        IsSyncing = SyncStatus.IsBusy(state);
        return state;
    }
    public bool IsDirect => !IsRoom;

    /// <summary>A person you can call: a direct chat that is not the notes to yourself.</summary>
    public bool CanCall => IsDirect && !IsNotes;

    private bool _isGroup;

    /// <summary>A group chat: a room listed with the direct chats and shown without channels (see <c>AppSettings.GroupChats</c>).</summary>
    public bool IsGroup
    {
        get => _isGroup;
        set
        {
            if (_isGroup == value || !IsRoom) return;
            _isGroup = value;
            Raise();
            Raise(nameof(InRoomList));
            // Its channels are not shown; the call button of a room without channels joins its voice.
            ShowChannels = _wantsChannels;
        }
    }

    /// <summary>Listed with the rooms (a room that is not a group chat), rather than with the direct chats.</summary>
    public bool InRoomList => IsRoom && !_isGroup;

    /// <summary>Full peer ID of the other person in a direct chat.</summary>
    public string? PeerId { get; init; }
    public bool HasPeerId => PeerId != null && !IsNotes;

    /// <summary>The chat with yourself ("Notes to self"): always there, listed by its newest message like any chat (pinnable and movable too), but never removed.</summary>
    public bool IsNotes { get; init; }

    /// <summary>The room's id (<c>ChatRoom.RoomId</c>), for a room.</summary>
    public string? RoomId { get; init; }

    /// <summary>What a pin of this conversation is kept under: the room's id, or the other person's id in a direct chat.</summary>
    public string? PinId => IsRoom ? RoomId : PeerId;

    private bool _isPinned;

    /// <summary>Pinned conversations stay at the top of their list, in an order the person sets.</summary>
    public bool IsPinned
    {
        get => _isPinned;
        set { if (_isPinned == value) return; _isPinned = value; Raise(); }
    }

    private bool _isOnline;

    /// <summary>A direct chat whose person is connected now (on any of their devices): a green dot on their picture in the sidebar.</summary>
    public bool IsOnline
    {
        get => _isOnline;
        set { if (_isOnline == value) return; _isOnline = value; Raise(); }
    }

    // ---- voice channel ----

    public ObservableCollection<VoiceMemberVm> VoiceMembers { get; } = new();

    /// <summary>The people in voice are listed under their channel in the room's list of channels; when that list is not showing, in a row above the messages.</summary>
    public bool ShowVoiceMembersInRow => HasVoiceMembers && _showChannels && !_channelsOpen;

    /// <summary>A room without channels has one voice channel, listed in the room list only while someone is in it.</summary>
    public bool ShowLegacyVoice => IsRoom && !_showChannels;
    public bool HasVoiceMembers => VoiceMembers.Count > 0;
    // Rooms with channels join voice by clicking a voice channel; the button is only for older rooms that have just the one.
    private string _pushToTalkHint = "";

    /// <summary>Tells the person in voice which key to hold, or nothing when push-to-talk is off.</summary>
    public string PushToTalkHint
    {
        get => _pushToTalkHint;
        set { if (_pushToTalkHint == value) return; _pushToTalkHint = value; Raise(); Raise(nameof(HasPushToTalkHint)); }
    }

    public bool HasPushToTalkHint => _pushToTalkHint.Length > 0;

    public bool CanJoinVoice => IsRoom && !_inVoice && !_showChannels;
    public bool CanUseVoiceControls => _inVoice;

    private bool _inVoice, _muted, _deafened;

    public bool InVoice
    {
        get => _inVoice;
        set { if (_inVoice == value) return; _inVoice = value; Raise(); Raise(nameof(CanJoinVoice)); Raise(nameof(CanUseVoiceControls)); Raise(nameof(CanShare)); Raise(nameof(ShareTip)); Raise(nameof(CanWatchShares)); Raise(nameof(NeedsVoiceToWatch)); }
    }

    public bool Muted
    {
        get => _muted;
        set { if (_muted == value) return; _muted = value; Raise(); Raise(nameof(MuteText)); Raise(nameof(MuteGlyph)); Raise(nameof(MuteTip)); }
    }

    public bool Deafened
    {
        get => _deafened;
        set { if (_deafened == value) return; _deafened = value; Raise(); Raise(nameof(DeafenText)); Raise(nameof(DeafenTip)); }
    }

    // ---- screen sharing ----

    public ObservableCollection<ShareVm> Shares { get; } = new();

    /// <summary>The shares of other people that have no row in the voice list to carry their Watch button (the sharer is not in the call any more but the share goes on); they are listed beside it.</summary>
    public ObservableCollection<ShareVm> UnlinkedShares { get; } = new();
    public bool HasShares => Shares.Count > 0;

    /// <summary>Shares are listed, and can be watched, only while you are in the room's voice channel.</summary>
    public bool CanWatchShares => HasShares && _inVoice;
    public bool NeedsVoiceToWatch => HasShares && !_inVoice;

    public void SharesChanged() { Raise(nameof(HasShares)); Raise(nameof(CanWatchShares)); Raise(nameof(NeedsVoiceToWatch)); Raise(nameof(ShowVoiceRow)); }

    private bool _sharing;
    public bool IsSharing
    {
        get => _sharing;
        set { if (_sharing == value) return; _sharing = value; Raise(); Raise(nameof(CanShare)); Raise(nameof(CanStopSharing)); }
    }

    /// <summary>Sharing a screen needs being in the room's voice channel, and works on Windows only for now; watching works everywhere.</summary>
    public bool CanShare => IsRoom && (_inVoice || _inVoiceElsewhere) && !_sharing && Yaparr.Screen.ScreenCapture.Supported;

    private bool _inVoiceElsewhere;

    /// <summary>Another of your devices is in this room's call and this one is not: this one can still share its screen into that call.</summary>
    public bool InVoiceElsewhere
    {
        get => _inVoiceElsewhere;
        set { if (_inVoiceElsewhere == value) return; _inVoiceElsewhere = value; Raise(); Raise(nameof(CanShare)); Raise(nameof(ShareTip)); }
    }

    /// <summary>The tip of the share button changes when screens are turned off or on (see <c>ScreenGate</c>).</summary>
    public void RefreshShareTip()
    {
        Raise(nameof(CameraTip));
        Raise(nameof(ShareTip));
        foreach (var member in VoiceMembers) member.RefreshWatchTip();
    }

    public string ShareTip => Yaparr.AppCore.ScreenGate.Instance.Reason ?? "Share";

    private bool _cameraOn;
    /// <summary>Your camera is being sent to this room's call.</summary>
    public bool CameraOn
    {
        get => _cameraOn;
        set { if (_cameraOn == value) return; _cameraOn = value; Raise(); Raise(nameof(CameraTip)); }
    }

    private bool _canShowCameras;
    /// <summary>The grid of cameras was hidden and there is a camera in the call: the button that brings it back shows.</summary>
    public bool CanShowCameras
    {
        get => _canShowCameras;
        set { if (_canShowCameras == value) return; _canShowCameras = value; Raise(); }
    }

    public string CameraTip => Yaparr.AppCore.ScreenGate.Instance.Reason ?? (_cameraOn ? "Turn off camera (right-click to blur the background)" : "Turn on camera (right-click to blur the background)");
    public bool CanStopSharing => _sharing;

    public string MuteGlyph => _muted ? "🔇" : "🎤";
    public string MuteTip => _muted ? "Unmute" : "Mute";
    public string DeafenTip => _deafened ? "Undeafen" : "Deafen";
    public string MuteText => _muted ? "🔇 Unmute" : "🎤 Mute";
    public string DeafenText => _deafened ? "🎧 Undeafen" : "🎧 Deafen";
    public void VoiceMembersChanged() { Raise(nameof(HasVoiceMembers)); Raise(nameof(ShowVoiceMembersInRow)); Raise(nameof(ShowVoiceRow)); }

    /// <summary>The row of people in voice and shared screens, shown only when there is something in it.</summary>
    public bool ShowVoiceRow => IsRoom && (ShowVoiceMembersInRow || HasShares);

    private string _membersText = "";
    public string MembersText
    {
        get => _membersText;
        set { if (_membersText == value) return; _membersText = value; Raise(); }
    }
    public string Initial => AvatarPictures.Has(PeerId) ? "" : Avatars.Initial(Name);
    public IBrush Avatar => AvatarPictures.For(PeerId) ?? Avatars.BrushFor(Name);

    /// <summary>A picture arrived or changed for the person of a direct chat.</summary>
    public void AvatarChanged() { Raise(nameof(Initial)); Raise(nameof(Avatar)); }

    public bool HasUnread => _unread > 0;
    public Func<string, Task<string>> Send { get; }
    public Action<string>? Retry { get; }

    public void ApplyDelivery(DeliveryStatus status, IReadOnlyList<DeliveryRecipient>? recipients = null)
    {
        _delivery[status.MessageId] = status;
        if (recipients is { Count: > 0 }) _deliveryRecipients[status.MessageId] = recipients;
        else _deliveryRecipients.TryGetValue(status.MessageId, out recipients);
        var detail = DescribeRecipients(recipients);
        if (detail.Length > 0) _deliveryDetail[status.MessageId] = detail;
        else _deliveryDetail.TryGetValue(status.MessageId, out detail!);
        foreach (var m in Messages.Concat(_stored.Values.SelectMany(l => l)))
            if (m.Id == status.MessageId) { m.Recipients = recipients ?? m.Recipients; m.DeliveryDetail = detail ?? ""; m.Delivery = status; }
    }

    internal static string DescribeRecipients(IReadOnlyList<DeliveryRecipient>? recipients)
    {
        if (recipients == null || recipients.Count == 0) return "";
        var got = recipients.Where(r => r.Delivered).Select(r => r.Name).ToList();
        var waiting = recipients.Where(r => !r.Delivered).Select(r => r.Name).ToList();
        var lines = new List<string>();
        // In a very large room the full list would not fit in a tooltip: say how many, and name the ones still waiting first.
        if (recipients.Count > MaxNamedRecipients) lines.Add($"Received by {got.Count} of {recipients.Count}");
        else if (got.Count > 0) lines.Add("Received by: " + string.Join(", ", got));
        if (waiting.Count > 0)
            lines.Add("Not confirmed yet: " + string.Join(", ", waiting.Take(MaxNamedRecipients))
                + (waiting.Count > MaxNamedRecipients ? $" and {waiting.Count - MaxNamedRecipients} more" : ""));
        return string.Join("\n", lines);
    }

    private const int MaxNamedRecipients = 20;

    private string? _invite;

    public string? Invite
    {
        get => _invite;
        set { if (_invite == value) return; _invite = value; Raise(); Raise(nameof(HasInvite)); }
    }

    public bool HasInvite => Invite != null;

    private bool _isOwner;

    /// <summary>You made this room, so you can replace its key.</summary>
    public bool IsOwner
    {
        get => _isOwner;
        set { if (_isOwner == value) return; _isOwner = value; Raise(); }
    }

    public ObservableCollection<MessageVm> Messages { get; } = new();

    /// <summary>Every message of the conversation, including those of channels that are not on screen.</summary>
    /// <summary>When the newest message of this room or chat was sent; the sidebar lists the most recent first, below the pinned ones.</summary>
    public DateTimeOffset LastActivity { get; private set; } = DateTimeOffset.MinValue;

    public IEnumerable<MessageVm> AllMessages => Messages.Concat(_stored.Values.SelectMany(l => l));

    public int Unread
    {
        get => _unread;
        set
        {
            _unread = value;
            if (value == 0 && _mentioned) { _mentioned = false; Raise(nameof(Mentioned)); Raise(nameof(UnreadText)); }
            Raise(); Raise(nameof(Label)); Raise(nameof(HasUnread)); Raise(nameof(UnreadText));
        }
    }

    private bool _mentioned;

    /// <summary>Something unread names you or answers you.</summary>
    public bool Mentioned
    {
        get => _mentioned;
        private set { if (_mentioned == value) return; _mentioned = value; Raise(); Raise(nameof(Label)); Raise(nameof(UnreadText)); }
    }

    /// <summary>What the badge says: the number, and an @ when you are named or answered in it.</summary>
    public string UnreadText => Unread + (Mentioned ? " @" : "");

    public string Label => Unread > 0 ? $"{Title}  ({UnreadText})" : Title;

    // A date line goes above the first message of each day, and a message that goes on the run of the one before hides the sender; only the inserted
    // message and the one after it can change.
    private void MarkDays(int index)
    {
        for (int j = index; j <= index + 1 && j < Messages.Count; j++)
        {
            var message = Messages[j];
            message.ShowDay = j == 0 || Messages[j - 1].Time.LocalDateTime.Date != message.Time.LocalDateTime.Date;
            message.ContinuesRun = j > 0 && !message.ShowDay && !message.ShowNewLine && MessageVm.Continues(Messages[j - 1], message);
        }
    }

    /// <summary>The message the "New messages" line is above, if any.</summary>
    public MessageVm? NewLine { get; private set; }

    /// <summary>
    /// Puts the "New messages" line above the first of the last <paramref name="unread"/> messages from others (what was unread when the chat or channel was
    /// opened), or takes it away for 0.
    /// </summary>
    public void MarkNewFrom(int unread)
    {
        if (NewLine is { } old)
        {
            old.ShowNewLine = false;
            int at = Messages.IndexOf(old);
            if (at >= 0) MarkDays(at);
            NewLine = null;
        }
        if (unread <= 0) return;
        MessageVm? first = null;
        for (int i = Messages.Count - 1; i >= 0 && unread > 0; i--)
        {
            var m = Messages[i];
            if (m.IsMarker || m.IsSystem || m.IsMine) continue;
            first = m;
            unread--;
        }
        if (first == null) return;
        first.ShowNewLine = true;
        NewLine = first;
        MarkDays(Messages.IndexOf(first));
    }

    /// <summary>
    /// Makes the messages match <paramref name="current"/>: those that are no longer there (deleted, or from someone banned) go, new ones come in. Lines without
    /// an id, such as notices, stay. Messages read from earlier history are not in <paramref name="current"/>, so <paramref name="stillShown"/> says which of
    /// them (by key) are still to be shown; without it only the messages of <paramref name="current"/> stay.
    /// </summary>
    public void Reload(IReadOnlyList<MessageVm> current, Func<IReadOnlyCollection<string>, ISet<string>>? stillShown = null)
    {
        var keep = current.Where(m => m.Id != null).Select(m => m.Id!).ToHashSet();
        // Every channel is looked at, not only the one on show: a message deleted in another channel must not come back when that channel is opened.
        var others = AllMessages.Where(m => m.Id != null && m.Key != null && !keep.Contains(m.Id)).Select(m => m.Key!).Distinct().ToList();
        var shown = stillShown != null && others.Count > 0 ? stillShown(others) : new HashSet<string>();
        var gone = AllMessages.Where(m => m.Id is { } id && !keep.Contains(id) && !(m.Key is { } key && shown.Contains(key))).ToList();
        RemoveFromView(gone);
        foreach (var m in current) Add(m);
        for (int i = 0; i < Messages.Count; i++) MarkDays(i);
    }

    // Takes messages off the screen and out of what each channel keeps, so that going to another channel and back does not bring them back.
    private void RemoveFromView(IReadOnlyCollection<MessageVm> gone)
    {
        if (gone.Count == 0) return;
        var set = new HashSet<MessageVm>(gone);
        for (int i = Messages.Count - 1; i >= 0; i--)
            if (set.Contains(Messages[i])) Messages.RemoveAt(i);
        foreach (var list in _stored.Values) list.RemoveAll(set.Contains);
        foreach (var m in gone)
        {
            if (m.Id != null) _ids.Remove(m.Id);
            if (m.Key != null && _byKey.TryGetValue(m.Key, out var held) && ReferenceEquals(held, m)) _byKey.Remove(m.Key);
        }
    }

    // ---- channels ----

    // Every message of a room is kept by channel; Messages holds the ones of the channel on show.
    private readonly Dictionary<string, List<MessageVm>> _stored = new();
    private bool _showChannels, _canManageChannels;

    /// <summary>The room's text channels and voice channels, as buttons.</summary>
    public ObservableCollection<ChannelVm> Channels { get; } = new();

    /// <summary>The same channels split by kind, for the groups under the room in the list.</summary>
    public ObservableCollection<ChannelVm> TextChannels { get; } = new();
    public ObservableCollection<ChannelVm> VoiceChannels { get; } = new();

    private bool _channelsOpen;

    /// <summary>Whether the room's channels are unfolded under it. Only one room is unfolded at a time: the window folds the others (see OpenOnly).</summary>
    public bool ChannelsOpen
    {
        get => _channelsOpen;
        set { if (_channelsOpen == value) return; _channelsOpen = value; Raise(); Raise(nameof(ShowChannelList)); Raise(nameof(OpenGlyph)); Raise(nameof(ShowVoiceMembersInRow)); Raise(nameof(ShowVoiceRow)); }
    }

    public bool ShowChannelList => _showChannels && _channelsOpen;
    public string OpenGlyph => _channelsOpen ? "▲" : "▼";

    /// <summary>Rooms made with an owner have channels beyond the first; older rooms show none.</summary>
    private bool _wantsChannels;

    public bool ShowChannels
    {
        get => _showChannels;
        set { _wantsChannels = value; value &= !_isGroup; if (_showChannels == value) return; _showChannels = value; Raise(); Raise(nameof(CanJoinVoice)); Raise(nameof(ShowChannelList)); Raise(nameof(ShowLegacyVoice)); Raise(nameof(ShowVoiceMembersInRow)); Raise(nameof(ShowVoiceRow)); }
    }

    public bool CanManageChannels
    {
        get => _canManageChannels;
        set { if (_canManageChannels == value) return; _canManageChannels = value; Raise(); }
    }

    public string CurrentChannel { get; private set; } = RoomChannels.DefaultText;

    /// <summary>A channel that was on show last time, to show once the room's channels are known (it may arrive after the room does).</summary>
    public string? PendingChannel { get; set; }
    public string CurrentChannelName => Channels.FirstOrDefault(c => c.IsText && c.Id == CurrentChannel)?.Name ?? "general";

    public void SelectChannel(string id)
    {
        if (!IsRoom) return;
        MarkNewFrom(0);   // the line belongs to the channel that was on show
        CurrentChannel = id;
        Messages.Clear();
        _marker = null;   // gone with the list: going back starts again in the channel
        Earlier = EarlierState.Idle;
        _waitToken++;
        if (_stored.TryGetValue(id, out var list)) foreach (var m in list) Messages.Add(m);
        for (int i = 0; i < Messages.Count; i++) MarkDays(i);
        foreach (var c in Channels) c.Selected = c.IsText && c.Id == id;
        if (Channels.FirstOrDefault(c => c.IsText && c.Id == id) is { } shown)
        {
            MarkNewFrom(shown.Unread);
            Unread = Math.Max(0, Unread - shown.Counted);
            shown.Unread = 0;
            shown.Counted = 0;
        }
        Raise(nameof(CurrentChannel));
        Raise(nameof(CurrentChannelName));
    }

    /// <summary>The room was opened: what is on show is read, and what waits in other channels still counts.</summary>
    public void Opened()
    {
        // What was unread here gets the "New messages" line: the channel on show of a room with channels, else the whole chat.
        MarkNewFrom(Channels.Any(c => c.IsText) ? Channels.Where(c => c.IsText && c.Id == CurrentChannel).Sum(c => c.Unread) : Unread);
        foreach (var c in Channels.Where(c => c.Id == CurrentChannel)) { c.Unread = 0; c.Counted = 0; }
        Unread = Channels.Where(c => c.IsText && c.Id != CurrentChannel).Sum(c => c.Counted);
    }

    /// <summary>Something is unread in what is on show: the channel on show of a room, or the whole chat.</summary>
    public bool HasUnreadHere => Channels.Any(c => c.IsText) ? Channels.Any(c => c.IsText && c.Id == CurrentChannel && c.Unread > 0) : Unread > 0;

    /// <summary>
    /// What is on show has been read to its end: what was unread in it no longer counts. The "New messages" line stays where it is for this visit (see <see cref="Opened"/>,
    /// which puts it there); it is gone the next time the chat is opened, because nothing is unread then.
    /// </summary>
    public void ReadToEnd()
    {
        foreach (var c in Channels.Where(c => c.Id == CurrentChannel)) { c.Unread = 0; c.Counted = 0; }
        Unread = Channels.Where(c => c.IsText && c.Id != CurrentChannel).Sum(c => c.Counted);
    }

    /// <summary>Everything here counts as read: every channel's count and the room's (or the chat's) go to nothing.</summary>
    public void MarkAllRead()
    {
        foreach (var c in Channels) { c.Unread = 0; c.Counted = 0; }
        Unread = 0;
    }

    /// <summary>Some channel or the chat itself has something unread, muted channels included.</summary>
    public bool HasAnythingUnread => Unread > 0 || Channels.Any(c => c.IsText && c.Unread > 0);

    public void NoteUnread(string? channel, bool mentioned = false)
    {
        // A muted channel shows its own count but adds nothing to the room's, unless the message names you.
        bool counts = true;
        if (channel != null && Channels.FirstOrDefault(c => c.IsText && c.Id == channel) is { } c)
        {
            c.Unread++;
            counts = !c.Muted || mentioned;
            if (counts) c.Counted++;
        }
        if (counts) Unread++;
        if (mentioned) Mentioned = true;
    }

    /// <summary>When the last message of a text channel was sent (milliseconds since 1970), 0 for none: what "most recent first" goes by.</summary>
    public long ChannelLastActivity(string channel) =>
        _stored.TryGetValue(channel, out var list) && list.Count > 0 ? list.Max(m => m.Time).ToUnixTimeMilliseconds() : 0;

    /// <summary>After a channel was muted or unmuted: what the room counts is worked out again from what each channel holds.</summary>
    public void RecountUnread()
    {
        foreach (var c in Channels.Where(c => c.IsText)) c.Counted = c.Muted ? 0 : c.Unread;
        Unread = Channels.Where(c => c.IsText && c.Id != CurrentChannel).Sum(c => c.Counted);
    }

    /// <summary>Makes the buttons match the room's channels, keeping the one on show unless it is gone.</summary>
    public void SetChannels(IReadOnlyList<ChannelInfo> infos)
    {
        var existing = Channels.ToDictionary(c => c.Id);
        for (int i = Channels.Count - 1; i >= 0; i--)
            if (infos.All(w => w.Id != Channels[i].Id)) Channels.RemoveAt(i);
        for (int i = 0; i < infos.Count; i++)
        {
            var info = infos[i];
            if (existing.TryGetValue(info.Id, out var vm) && Channels.Contains(vm))
            {
                vm.Name = info.Name;
                vm.Category = info.Category;
                int at = Channels.IndexOf(vm);
                if (at != i) Channels.Move(at, i);
            }
            else Channels.Insert(i, vm = new ChannelVm(info));
            vm.Selected = vm.IsText && vm.Id == CurrentChannel;
        }
        if (!Channels.Any(c => c.IsText && c.Id == CurrentChannel)) SelectChannel(RoomChannels.DefaultText);
        Raise(nameof(CurrentChannelName));
    }

    /// <summary>The categories of the room, each with the channels in it: folded ones keep their header only.</summary>
    public ObservableCollection<CategoryVm> CategoryGroups { get; } = new();

    public bool ShowCategories => CategoryGroups.Count > 0;

    /// <summary>What a category shows under its header.</summary>
    public sealed record CategoryLayout(string Name, bool Open, IReadOnlyList<ChannelVm> Channels);

    /// <summary>Lays the list out: the text and voice channels that are in no category, then each category with its channels (see the person's choices in <c>ChannelPrefs</c>).</summary>
    public void ApplyLayout(IReadOnlyList<ChannelVm> text, IReadOnlyList<ChannelVm> voice, IReadOnlyList<CategoryLayout> categories)
    {
        Regroup(TextChannels, text);
        Regroup(VoiceChannels, voice);
        var existing = CategoryGroups.ToDictionary(g => g.Name, StringComparer.CurrentCultureIgnoreCase);
        var wanted = new List<CategoryVm>();
        foreach (var layout in categories)
        {
            if (!existing.TryGetValue(layout.Name, out var group)) group = new CategoryVm(layout.Name);
            group.Name = layout.Name;
            group.Open = layout.Open;
            group.SetChannels(layout.Channels);
            wanted.Add(group);
        }
        if (!CategoryGroups.SequenceEqual(wanted))
        {
            CategoryGroups.Clear();
            foreach (var g in wanted) CategoryGroups.Add(g);
        }
        Raise(nameof(ShowCategories));
    }

    internal static void Regroup(ObservableCollection<ChannelVm> group, IEnumerable<ChannelVm> channels)
    {
        var wanted = channels.ToList();
        if (group.SequenceEqual(wanted)) return;
        group.Clear();
        foreach (var c in wanted) group.Add(c);
    }

    /// <summary>
    /// What a reply says when the message it answers is not in this conversation. There are two reasons and nothing here tells them apart: the message may be
    /// older than the history that is kept (a quote can only be followed while a connected member still holds the message), or it may not have arrived yet
    /// (catching up can bring a reply before the message); it is shown when it comes.
    /// </summary>
    public const string MissingQuoteText = "an earlier message (older than the history kept, or not received yet)";

    // Replies find what they answer by its key, whichever came first.
    private readonly Dictionary<string, MessageVm> _byKey = new();
    private readonly Dictionary<string, List<MessageVm>> _awaitingOriginal = new();

    /// <summary>The message with this key, if this conversation has it (in any channel).</summary>
    public MessageVm? FindByKey(string key) => _byKey.GetValueOrDefault(key);

    private void IndexForReplies(MessageVm message)
    {
        if (message.Key != null)
        {
            _byKey[message.Key] = message;
            if (_awaitingOriginal.Remove(message.Key, out var waiting))
                foreach (var reply in waiting) reply.SetQuote(message.Sender, message.Preview, message.IsMine);
        }
        if (message.ReplyKey is { } answers)
        {
            if (_byKey.TryGetValue(answers, out var original)) message.SetQuote(original.Sender, original.Preview, original.IsMine);
            else
            {
                message.SetQuote("", MissingQuoteText, false);
                if (!_awaitingOriginal.TryGetValue(answers, out var list)) _awaitingOriginal[answers] = list = new List<MessageVm>();
                list.Add(message);
            }
        }
    }

    /// <summary>Takes messages (by id) off the screen: they were deleted. They are remembered as seen, so the same ones arriving again are not shown.</summary>
    public void Drop(ISet<string> ids)
    {
        for (int i = Messages.Count - 1; i >= 0; i--)
            if (Messages[i].Id is { } id && ids.Contains(id)) Messages.RemoveAt(i);
        foreach (var list in _stored.Values) list.RemoveAll(m => m.Id is { } id && ids.Contains(id));
        for (int i = 0; i < Messages.Count; i++) MarkDays(i);
    }

    public void Add(MessageVm message)
    {
        if (message.Id != null && !_ids.Add(message.Id)) return;
        if (message.Time > LastActivity) LastActivity = message.Time;
        IndexForReplies(message);
        if (message.Id != null && _delivery.TryGetValue(message.Id, out var status))
        {
            if (_deliveryDetail.TryGetValue(message.Id, out var detail)) message.DeliveryDetail = detail;
            if (_deliveryRecipients.TryGetValue(message.Id, out var recipients)) message.Recipients = recipients;
            message.Delivery = status;
        }
        if (IsRoom && message.Channel is { } channel)
        {
            if (!_stored.TryGetValue(channel, out var list)) _stored[channel] = list = new List<MessageVm>();
            int at = list.Count;
            while (at > 0 && list[at - 1].Time > message.Time) at--;
            list.Insert(at, message);
            if (channel != CurrentChannel) return;
        }
        int i = Messages.Count;
        while (i > 0 && Messages[i - 1].Time > message.Time) i--;
        Messages.Insert(i, message);
        MarkDays(i);
        if (_theyRead != null && message.IsMine) ShowTheyRead();
    }

    private DateTimeOffset? _theyRead;
    private MessageVm? _readShownOn;

    /// <summary>How far the other person of a direct chat has read it (read receipts), or null when that is not shown: "Read" goes under the newest of my messages up to then.</summary>
    public void SetTheyRead(DateTimeOffset? upTo)
    {
        _theyRead = upTo;
        ShowTheyRead();
    }

    private void ShowTheyRead()
    {
        MessageVm? target = null;
        if (!IsRoom && _theyRead is { } upTo)
            for (int i = Messages.Count - 1; i >= 0; i--)
                if (Messages[i] is { IsMine: true, IsSystem: false } m && m.Time <= upTo) { target = m; break; }
        if (target == _readShownOn) return;
        if (_readShownOn != null) _readShownOn.SeenByThem = false;
        _readShownOn = target;
        if (target != null) target.SeenByThem = true;
    }
}

/// <summary>A screen someone is sharing in a room.</summary>
public sealed class ShareVm : Observable
{
    private bool _watching;

    public ShareVm(string id, string name, bool isMine, string sharer = "")
    {
        Id = id; Name = name; IsMine = isMine; Sharer = sharer;
    }

    public string Id { get; }

    /// <summary>The device that shares it: the person in the voice list whose row has the Watch button.</summary>
    public string Sharer { get; }
    public string Name { get; }
    public bool IsMine { get; }
    public bool CanWatch => !IsMine;

    public bool Watching
    {
        get => _watching;
        set { if (_watching == value) return; _watching = value; Raise(); Raise(nameof(ButtonText)); }
    }

    public string ButtonText => _watching ? "Stop watching" : "Watch";
}

public sealed class VoiceMemberVm : Observable
{
    private bool _speaking, _muted, _deafened, _soundboardMuted, _canKick;
    private string _name;

    /// <summary>The owner of the room can kick this person from voice (without banning them): shown in their right-click menu.</summary>
    public bool CanKick
    {
        get => _canKick;
        set { if (_canKick == value) return; _canKick = value; Raise(); }
    }

    public VoiceMemberVm(string id, string name, bool isSelf)
    {
        Id = id; _name = name; IsSelf = isSelf;
    }

    /// <summary>Asks whether the account of a device has said it uses Yaparr Cloud (set once by the window).</summary>
    public static Func<string, bool>? CloudCheck { get; set; }

    public bool UsesCloud => Id is { Length: 64 } && CloudCheck?.Invoke(Id) == true;

    public void RaiseCloud() => Raise(nameof(UsesCloud));

    public string Id { get; }
    public string Name
    {
        get => _name;
        set { if (_name == value) return; _name = value; Raise(); Raise(nameof(Initial)); Raise(nameof(Avatar)); }
    }
    public bool IsSelf { get; }
    public string Initial => AvatarPictures.Has(Account) ? "" : Avatars.Initial(Name);
    public IBrush Avatar => AvatarPictures.For(Account) ?? Avatars.BrushFor(Name);

    /// <summary>A picture arrived or changed for this person.</summary>
    public void AvatarChanged() { Raise(nameof(Initial)); Raise(nameof(Avatar)); }

    private ShareVm? _share;

    /// <summary>The screen this person is sharing that you can watch (null when they share none, it is yours, or you are not in the call): its Watch button sits on their row.</summary>
    public ShareVm? Share
    {
        get => _share;
        set
        {
            if (ReferenceEquals(_share, value)) return;
            if (_share != null) _share.PropertyChanged -= OnShareChanged;
            _share = value;
            if (_share != null) _share.PropertyChanged += OnShareChanged;
            Raise(); Raise(nameof(CanWatchShare)); Raise(nameof(WatchText)); Raise(nameof(WatchTip));
        }
    }

    private void OnShareChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShareVm.ButtonText)) Raise(nameof(WatchText));
    }

    public bool CanWatchShare => _share is { CanWatch: true };

    /// <summary>"Watch", or "Stop watching" while it is on.</summary>
    public string WatchText => _share?.ButtonText ?? "Watch";

    /// <summary>Why watching is not possible now (screens are turned off, see <c>ScreenGate</c>), or else what they are sharing: the tip of the button.</summary>
    public string? WatchTip => Yaparr.AppCore.ScreenGate.Instance.Reason ?? _share?.Name;

    /// <summary>The reason in the tip changed (see <c>ScreenGate</c>).</summary>
    public void RefreshWatchTip() => Raise(nameof(WatchTip));

    public bool Speaking
    {
        get => _speaking;
        set { if (_speaking == value) return; _speaking = value; Raise(); Raise(nameof(NameWeight)); }
    }

    public bool Muted
    {
        get => _muted;
        set { if (_muted == value) return; _muted = value; Raise(); Raise(nameof(Status)); }
    }

    public bool Deafened
    {
        get => _deafened;
        set { if (_deafened == value) return; _deafened = value; Raise(); Raise(nameof(Status)); }
    }

    private string _where = "";

    /// <summary>The voice channel they are in, shown when the room has more than one.</summary>
    public string Where
    {
        get => _where;
        set { if (_where == value) return; _where = value; Raise(); }
    }

    public bool CanMuteSoundboard => !IsSelf;

    /// <summary>The account behind this device; the volume chosen for a person is kept by account.</summary>
    private string _account = "";

    public string Account
    {
        get => _account;
        set { if (_account == value) return; _account = value; AvatarChanged(); }
    }

    public bool CanSetVolume => !IsSelf;

    private double _volume = 100;

    /// <summary>How loud this person sounds to you, in percent. Changing it (the slider) raises <see cref="VolumeEdited"/>.</summary>
    public double Volume
    {
        get => _volume;
        set
        {
            value = Math.Round(Math.Clamp(value, 0, 200));
            if (_volume == value) return;
            _volume = value;
            Raise(); Raise(nameof(VolumeText));
            VolumeEdited?.Invoke(this);
        }
    }

    public string VolumeText => $"{_volume:0}%";

    public event Action<VoiceMemberVm>? VolumeEdited;

    /// <summary>Sets the volume shown without telling anyone, for values read from the settings.</summary>
    public void ShowVolume(double percent)
    {
        percent = Math.Round(Math.Clamp(percent, 0, 200));
        if (_volume == percent) return;
        _volume = percent;
        Raise(nameof(Volume)); Raise(nameof(VolumeText));
    }

    public bool SoundboardMuted
    {
        get => _soundboardMuted;
        set { if (_soundboardMuted == value) return; _soundboardMuted = value; Raise(); Raise(nameof(SoundboardGlyph)); Raise(nameof(SoundboardTip)); Raise(nameof(SoundboardMenuText)); }
    }

    /// <summary>The right-click menu item: mutes (or brings back) every sound this person plays from the soundboard.</summary>
    public string SoundboardMenuText => _soundboardMuted ? "Unmute soundboard for this person" : "Mute soundboard for this person";

    public string SoundboardGlyph => _soundboardMuted ? "🔕" : "🔔";
    public string SoundboardTip => _soundboardMuted ? "Their soundboard sounds are muted. Click to unmute." : "Mute only their soundboard sounds";

    private bool _reconnecting;

    /// <summary>The connection to this person is lost and Yaparr is trying again.</summary>
    public bool Reconnecting
    {
        get => _reconnecting;
        set { if (_reconnecting == value) return; _reconnecting = value; Raise(); Raise(nameof(Status)); }
    }

    public string Status => (_deafened ? "🎧✕" : _muted ? "🎤✕" : "") + (_reconnecting ? (_deafened || _muted ? "  " : "") + "reconnecting…" : "");
    /// <summary>The name is bold while the person is talking: a sign that does not depend on any colour (see the voice row in the main window).</summary>
    public FontWeight NameWeight => _speaking ? FontWeight.Bold : FontWeight.Normal;
}

/// <summary>A text or voice channel of a room, shown as a button.</summary>
/// <summary>A category of a room in the list: its name as a header you can fold away, and the channels in it.</summary>
public sealed class CategoryVm : Observable
{
    private string _name;
    private bool _open = true;

    public CategoryVm(string name) => _name = name;

    public ObservableCollection<ChannelVm> Channels { get; } = new();

    public string Name
    {
        get => _name;
        set { if (_name == value) return; _name = value; Raise(); Raise(nameof(Header)); }
    }

    /// <summary>Whether the channels are listed under the header (a person's choice, the same on all their devices).</summary>
    public bool Open
    {
        get => _open;
        set { if (_open == value) return; _open = value; Raise(); Raise(nameof(Header)); }
    }

    /// <summary>Messages waiting in the channels that count (not the muted ones).</summary>
    public int Unread => Channels.Where(c => c.IsText && !c.Muted).Sum(c => c.Unread);

    /// <summary>The name with an arrow; what is waiting in it shows only while it is folded away, since it is on the channels otherwise.</summary>
    public string Header => (_open ? "▾ " : "▸ ") + _name.ToUpperInvariant() + (!_open && Unread > 0 ? $"  ({Unread})" : "");

    public void SetChannels(IReadOnlyList<ChannelVm> channels)
    {
        foreach (var c in Channels) c.PropertyChanged -= ChannelChanged;
        ConversationVm.Regroup(Channels, channels);
        foreach (var c in Channels) c.PropertyChanged += ChannelChanged;
        Raise(nameof(Header));
    }

    private void ChannelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ChannelVm.Unread) or nameof(ChannelVm.Muted)) Raise(nameof(Header));
    }
}

public sealed class ChannelVm : Observable
{
    private string _name;
    private int _unread, _people;
    private bool _selected, _mine, _pinned, _muted;
    private string _category = "";

    public ChannelVm(ChannelInfo info)
    {
        Id = info.Id; _name = info.Name; Kind = info.Kind; IsDefault = info.IsDefault; _category = info.Category;
        Members.CollectionChanged += (_, _) => Raise(nameof(HasMembers));
    }

    public bool HasMembers => Members.Count > 0;

    /// <summary>Who is in a voice channel, listed under it.</summary>
    public ObservableCollection<VoiceMemberVm> Members { get; } = new();

    public string Id { get; }
    public ChannelKind Kind { get; }
    public bool IsDefault { get; }
    public bool IsText => Kind == ChannelKind.Text;
    public bool IsVoice => Kind == ChannelKind.Voice;

    public string Name
    {
        get => _name;
        set { if (_name == value) return; _name = value; Raise(); Raise(nameof(Label)); Raise(nameof(NameText)); }
    }

    /// <summary>Messages waiting in a text channel you are not looking at.</summary>
    public int Unread
    {
        get => _unread;
        set { if (_unread == value) return; _unread = value; Raise(); Raise(nameof(Label)); Raise(nameof(NameText)); }
    }

    /// <summary>How many of those the room's own count holds: a muted channel adds to its own count but not to the room's, except for a message that names you.</summary>
    public int Counted { get; set; }

    /// <summary>Kept at the top of the room's list (your choice, the same on all your devices).</summary>
    public bool Pinned
    {
        get => _pinned;
        set { if (_pinned == value) return; _pinned = value; Raise(); Raise(nameof(Label)); Raise(nameof(NameText)); }
    }

    /// <summary>No notifications and no count in the room for this channel (your choice).</summary>
    public bool Muted
    {
        get => _muted;
        set { if (_muted == value) return; _muted = value; Raise(); Raise(nameof(Label)); Raise(nameof(NameText)); Raise(nameof(Fade)); }
    }

    /// <summary>The name of the category the admins put the channel in; empty for none.</summary>
    public string Category
    {
        get => _category;
        set { if (_category == value) return; _category = value; Raise(); }
    }

    /// <summary>A muted channel is dimmed unless it is the one on show.</summary>
    public double Fade => _muted && !_selected ? 0.55 : 1;

    /// <summary>People in a voice channel.</summary>
    public int People
    {
        get => _people;
        set { if (_people == value) return; _people = value; Raise(); Raise(nameof(Label)); Raise(nameof(NameText)); }
    }

    /// <summary>The text channel on show.</summary>
    public bool Selected
    {
        get => _selected;
        set { if (_selected == value) return; _selected = value; Raise(); Raise(nameof(Highlight)); Raise(nameof(Fade)); }
    }

    /// <summary>The voice channel you are in.</summary>
    public bool Mine
    {
        get => _mine;
        set { if (_mine == value) return; _mine = value; Raise(); Raise(nameof(Highlight)); }
    }

    public bool Highlight => _selected || _mine;

    /// <summary>The name with its count, without the marks <see cref="Label"/> puts before it: the room list draws those as icons.</summary>
    public string NameText => _name
        + (IsText ? (_unread > 0 ? (_muted ? "  •" : $"  ({_unread})") : "") : (_people > 0 ? $"  ({_people})" : ""));

    public string Label => (_pinned ? "\U0001F4CC " : "") + (IsText ? "# " : "\U0001F50A ") + _name
        + (IsText ? (_unread > 0 ? (_muted ? "  \u2022" : $"  ({_unread})") : "") : (_people > 0 ? $"  ({_people})" : ""));
}
