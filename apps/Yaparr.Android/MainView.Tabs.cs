using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Yaparr.AppCore;
using Yaparr.Chat;

namespace Yaparr.AndroidApp;

// The bar along the bottom: Chats, Friends, Voice and You. It is on those four screens (not in a chat or a form), and while you are in a voice call a bar
// above it says so, whichever of the four you look at.
public partial class MainView
{
    private DispatcherTimer? _tabTimer;
    private string? _friendsShown, _voiceShown;
    private bool _addAsFriend;

    // The tab that goes with a screen, or none (the bar is hidden).
    private string? TabOf(Control screen) =>
        screen == ListPanel ? "chats" : screen == FriendsPanel ? "friends" : screen == VoiceTabPanel ? "voice" : screen == SettingsPanel ? "you" : null;

    // Called with every change of screen: shows or hides the bar, marks the tab, and keeps the list of the Friends and Voice tabs up to date while they are on show.
    private void UpdateTabs(Control screen)
    {
        var tab = TabOf(screen);
        TabArea.IsVisible = tab != null;
        MarkTab(TabChatsIcon, TabChatsLabel, tab == "chats");
        MarkTab(TabFriendsIcon, TabFriendsLabel, tab == "friends");
        MarkTab(TabVoiceIcon, TabVoiceLabel, tab == "voice");
        MarkTab(null, TabYouLabel, tab == "you");
        if (tab == null) { _tabTimer?.Stop(); return; }
        RefreshTabs();
        if (_tabTimer == null)
        {
            _tabTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _tabTimer.Tick += (_, _) => RefreshTabs();
        }
        _tabTimer.Start();
    }

    private static void MarkTab(Avalonia.Controls.Shapes.Path? icon, TextBlock label, bool on)
    {
        var brush = Yaparr.AndroidApp.Theme.Brush(on ? "Accent" : "Muted");
        if (icon != null) icon.Stroke = brush;
        label.Foreground = brush;
        label.FontWeight = on ? FontWeight.SemiBold : FontWeight.Normal;
    }

    private void RefreshTabs()
    {
        if (_session is not { } session) return;
        int waiting = session.FriendRequests;
        TabFriendsBadge.IsVisible = waiting > 0;
        TabFriendsBadgeText.Text = waiting > 9 ? "9+" : waiting.ToString();
        TabChatsDot.IsVisible = session.AnythingUnread;
        // The call bar.
        var calling = session.VoiceChat;
        CallBar.IsVisible = calling != null;
        if (calling != null)
        {
            CallBarText.Text = $"In voice  ·  {calling.CallTitle}  ·  {calling.Title}";
            CallBarMute.Content = session.MuteTileState().Muted ? "Unmute" : "Mute";
        }
        if (FriendsPanel.IsVisible) RefreshFriendRows();
        if (VoiceTabPanel.IsVisible) RefreshVoiceRows();
    }

    private void TabClicked(object? sender, RoutedEventArgs e)
    {
        if (_session == null || (sender as Control)?.Tag is not string tab) return;
        switch (tab)
        {
            case "chats": ShowOnly(ListPanel); break;
            case "friends": ShowOnly(FriendsPanel); break;
            case "voice": ShowOnly(VoiceTabPanel); break;
            case "you":
                if (!SettingsPanel.IsVisible) SettingsClicked(sender, e);
                break;
        }
    }

    private void CallBarMuteClicked(object? sender, RoutedEventArgs e)
    {
        _session?.ToggleMute();
        RefreshTabs();
    }

    // A tap on the bar goes to the room of the call.
    private void CallBarPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is Avalonia.Controls.Button || _session?.VoiceChat is not { } chat) return;
        OpenChat(chat);
    }

    // ---- friends ----

    private void RefreshFriendRows()
    {
        if (_session is not { } session) return;
        var rows = new List<FriendRowVm>();
        string? last = null;
        foreach (var (id, name, state) in session.FriendList())
        {
            var online = session.Chats.FirstOrDefault(c => c.Direct is { IsNotes: false } d && d.PeerId.Value == id)?.IsOnline == true;
            var header = state == FriendStates.AskedYou ? "Requests" : state == FriendStates.Friends ? "Friends" : "Waiting for an answer";
            rows.Add(new FriendRowVm(id, name, state, online, header != last ? header : null));
            last = header;
        }
        var signature = string.Join("|", rows.Select(r => $"{r.Id}:{r.State}:{r.Online}:{r.Name}"));
        if (signature == _friendsShown) return;
        _friendsShown = signature;
        FriendsTabList.ItemsSource = rows;
        FriendsEmpty.IsVisible = rows.Count == 0;
    }

    private async void FriendRowSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (FriendsTabList.SelectedItem is not FriendRowVm row) return;
        FriendsTabList.SelectedItem = null;
        await OpenFriendChat(row.Id);
    }

    private async void FriendRowAcceptClicked(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if ((sender as Control)?.Tag is string id) await AnswerFriend(id, accept: true);
        _friendsShown = null;
        RefreshFriendRows();
    }

    private void FriendRowDeclineClicked(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if ((sender as Control)?.Tag is string id) _session?.DeclineFriend(id);
        _friendsShown = null;
        RefreshFriendRows();
    }

    private void FriendRowCancelClicked(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if ((sender as Control)?.Tag is string id && _session is { } session) _ = session.UnfriendAsync(id);
        _friendsShown = null;
        RefreshFriendRows();
    }

    // The plus on the Friends screen: someone's ID, and once the chat is open the request is sent.
    private void AddFriendClicked(object? sender, RoutedEventArgs e)
    {
        ShowAdd(AddMode.Direct);
        AddTitle.Text = "Add a friend";
        AddHint.Text = "Enter their ID. Their chat opens and they get a friend request.";
        PersonGoButton.Content = "Send a request";
        _addAsFriend = true;
    }

    // ---- voice ----

    private void RefreshVoiceRows()
    {
        if (_session is not { } session) return;
        var rows = new List<VoiceRowVm>();
        var all = session.Chats.Where(c => c.IsRoom).SelectMany(c => c.VoiceChannels.Select(v => new VoiceRowVm(c, v))).ToList();
        foreach (var (group, header) in new[] { (all.Where(r => r.Channel.HasPeople || r.Channel.InCall), "Live now"), (all.Where(r => !r.Channel.HasPeople && !r.Channel.InCall), "Quiet") })
        {
            bool first = true;
            foreach (var row in group.OrderBy(r => r.Where, StringComparer.CurrentCultureIgnoreCase))
            {
                row.Header = first ? header : null;
                first = false;
                rows.Add(row);
            }
        }
        var signature = string.Join("|", rows.Select(r => $"{r.Chat.Title}:{r.Channel.Id}:{r.Channel.MembersText}:{r.Channel.InCall}"));
        if (signature == _voiceShown) return;
        _voiceShown = signature;
        VoiceTabList.ItemsSource = rows;
        VoiceEmpty.IsVisible = rows.Count == 0;
    }

    private async void VoiceRowJoinClicked(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if ((sender as Control)?.Tag is not VoiceRowVm row) return;
        await JoinVoiceAsync(row.Chat, row.Channel.Id);
        _voiceShown = null;
        RefreshTabs();
    }

    // A tap on the row itself opens the room.
    private void VoiceRowSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (VoiceTabList.SelectedItem is not VoiceRowVm row) return;
        VoiceTabList.SelectedItem = null;
        OpenChat(row.Chat);
    }
}

/// <summary>A row of the Friends screen.</summary>
public sealed class FriendRowVm
{
    public FriendRowVm(string id, string name, string state, bool online, string? header)
    {
        Id = id; Name = name; State = state; Online = online && state == FriendStates.Friends; Header = header ?? "";
    }

    public string Id { get; }
    public string Name { get; }
    public string State { get; }
    public bool Online { get; }
    public string Header { get; }
    public bool ShowHeader => Header.Length > 0;
    public bool IsRequest => State == FriendStates.AskedYou;
    public bool IsAsked => State == FriendStates.Asked;
    public string Detail => IsRequest ? "Wants to be friends" : IsAsked ? "Waiting for an answer" : Online ? "Online" : "";
    public bool HasDetail => Detail.Length > 0;
    public IBrush Tint => AvatarBrushes.For(Id) ?? Yaparr.AndroidApp.Theme.TintFor(Name);
    public string Initial => AvatarBrushes.For(Id) != null ? "" : Name.Length == 0 ? "?" : new System.Globalization.StringInfo(Name).SubstringByTextElements(0, 1).ToUpperInvariant();
}

/// <summary>A row of the Voice screen: one voice channel of one room.</summary>
public sealed class VoiceRowVm
{
    public VoiceRowVm(Chat chat, VoiceChannelVm channel) { Chat = chat; Channel = channel; }

    public Chat Chat { get; }
    public VoiceChannelVm Channel { get; }
    public string? Header { get; set; }
    public bool ShowHeader => !string.IsNullOrEmpty(Header);
    // A room's own voice channel is shown by the room's name; another one by its name, with the room under it.
    private bool IsDefault => Channel.Id == RoomChannels.DefaultVoice;
    public string Name => IsDefault ? Chat.Title : Channel.Name;
    public string Where => Chat.Title;
    public string Detail => (IsDefault ? "" : Chat.Title + "  ·  ") + (Channel.HasPeople ? Channel.MembersText : "Empty");
    public bool CanJoin => Channel.CanJoin;
    public bool InCall => Channel.InCall;
    public IBrush Tint => Chat.Tint;
    public string Initial => Name.Length == 0 ? "?" : new System.Globalization.StringInfo(Name).SubstringByTextElements(0, 1).ToUpperInvariant();
}
