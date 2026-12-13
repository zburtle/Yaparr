using System.Security.Cryptography;
using Avalonia.Interactivity;
using Yaparr.AppCore;
using Yaparr.Chat;
using Yaparr.Identity;

namespace Yaparr.Desktop;

// Using one account on several devices. A new device is linked with a code made on one you already use; after
// that your name, blocks and rooms follow you from device to device.
public partial class MainWindow
{
    private PeerIdentity? _identity;
    private IReadOnlyList<AccountEntry> _linkedEntries = Array.Empty<AccountEntry>();

    // First start on a computer with no profile: offer to join an account that already exists.
    private async Task OfferLinkAsync()
    {
        // Anything but the three ways of bringing an account back makes a new one, so "Learn more" opens the guide and asks again instead of ending the question.
        // A new account is what most people want, so it comes first; each choice says what it does on its own button.
        string? start;
        while ((start = await Dialogs.CardChoiceAsync(this, "Welcome to Yaparr", "How do you want to start?",
            [
                ("Start fresh", "Make a new account. You can link your other devices to it later."),
                ("Link this device", "Use an account you already have on another computer or phone."),
                ("Restore a backup", "Bring an account back from a backup file."),
                ("Restore from Yaparr Cloud", "Bring an account back from Yaparr Cloud."),
            ],
            "Learn more")) == "Learn more")
            await OpenGuideAsync("accounts");
        if (start == "Restore a backup") { await RestoreBackupAsync(); return; }
        if (start == "Restore from Yaparr Cloud") { await RestoreFromServerAsync(); return; }
        if (start != "Link this device") return;

        var how = await Dialogs.ChoiceAsync(this, "Link this device",
            "On your other device, open Settings, Devices, Link another device. It shows a code that works once; this computer then finds that device and becomes another device of the account. " +
            "A link file made by an older version still works too.",
            "Type a code", "Open an older link file…", "Cancel");
        if (how == "Type a code") { await LinkWithCodeAsync(); return; }
        if (how != "Open an older link file…") return;

        var clipboard = await Dialogs.ClipboardTextAsync(this);
        var initial = clipboard != null && clipboard.StartsWith("YLNK1.", StringComparison.Ordinal) ? clipboard : "";
        string? code = null;
        while (true)
        {
            code ??= await AskForLinkCodeAsync(initial);
            if (string.IsNullOrWhiteSpace(code)) return;
            // A link file (and a QR code) carries its own passphrase; an older code or a pasted one still asks for it.
            bool carried = LinkQr.TryParse(code, out var carriedCode, out var carriedPassphrase);
            string? passphrase;
            if (carried) { code = carriedCode; passphrase = carriedPassphrase; }
            else passphrase = await PromptDialog.AskAsync(this, "Type the passphrase that came with it (like K7QD-M3XF-9PLR-2WTE-HV8N):");
            if (string.IsNullOrWhiteSpace(passphrase)) return;
            try
            {
                var linked = await Task.Run(() => DeviceLink.Open(code, passphrase));
                _data.SaveIdentity(linked.Identity);
                linked.Identity.Dispose();
                _settings.DisplayName = linked.DisplayName;
                _data.SaveSettings(_settings);
                _linkedEntries = linked.Entries;
                _log.Write("linked this device to an existing account");
                return;
            }
            catch (CryptographicException ex)
            {
                // A wrong passphrase: keep the code and ask for the passphrase again. (A file that carried its own is damaged: start again.)
                await Dialogs.MessageAsync(this, "Yaparr", ex.Message);
                if (carried) code = null;
            }
            catch (Exception ex) when (ex is FormatException or InvalidOperationException)
            {
                await Dialogs.MessageAsync(this, "Yaparr", ex.Message);
                initial = code;
                code = null;
            }
        }
    }

    // The settings of the throwaway node that meets the device that made a code: the network settings of this computer, and nothing else.
    private ChatNodeOptions MeetingOptions(PeerIdentity meeting)
    {
        var traversal = TraversalOptions.Load(Path.Combine(_data.Directory, "network.json"));
        return new ChatNodeOptions
        {
            Identity = meeting,
            DisplayName = "linking",
            Traversal = traversal,
            EnableLocalDiscovery = traversal.LocalDiscovery,
            Dht = new Yaparr.Discovery.Dht.DhtOptions { NodeCachePath = Path.Combine(_data.Directory, "dht-nodes.txt") },
            MeasureUpload = false,
            FindOwnDevices = false,
            Log = _log.Write,
        };
    }

    // A one-time code typed in: this computer finds the device that made it and is given an identity of the account. True when it was linked.
    private async Task<bool> LinkWithCodeAsync()
    {
        var clipboard = await Dialogs.ClipboardTextAsync(this);
        string initial = LinkPairing.TryParseCode(clipboard, out var fromClipboard) && clipboard!.Trim().StartsWith(LinkPairing.Prefix, StringComparison.OrdinalIgnoreCase) ? fromClipboard : "";
        while (true)
        {
            var typed = await PromptDialog.AskAsync(this, "Type the code from your other device (like K7QD-M3XF-9PLR-2WTE-HV8N):", initial, title: "Link this device");
            if (string.IsNullOrWhiteSpace(typed)) return false;
            if (!LinkPairing.TryParseCode(typed, out var code))
            {
                await Dialogs.MessageAsync(this, "Link this device", "That is not a link code. It is twenty letters and digits, in groups of four.");
                initial = typed;
                continue;
            }
            try
            {
                var linked = await WaitDialog.RunAsync(this, "Link this device", "Looking for your other device. It needs to be on and connected to the internet.",
                    ct => LinkClient.LinkAsync(code, MeetingOptions, TimeSpan.FromMinutes(2), ct));
                _data.SaveIdentity(linked.Identity);
                linked.Identity.Dispose();
                _settings.DisplayName = linked.DisplayName;
                _data.SaveSettings(_settings);
                _linkedEntries = linked.Entries;
                _log.Write("linked this device to an existing account with a one-time code");
                return true;
            }
            catch (OperationCanceledException) { return false; }
            catch (Exception ex) when (ex is TimeoutException or CryptographicException or FormatException)
            {
                await Dialogs.MessageAsync(this, "Link this device", ex.Message);
                initial = typed;
            }
        }
    }

    // The code from the other device, from a link file or pasted. Null if the user backs out.
    private async Task<string?> AskForLinkCodeAsync(string initial)
    {
        var how = await Dialogs.ChoiceAsync(this, "Link this device",
            "How do you want to bring in the link code from your other device (File, Link another device)?",
            "Open a link file…", "Paste a code", "Cancel");
        if (how == "Paste a code")
            return await PromptDialog.AskAsync(this, "Paste the link code from your other device:", initial);
        if (how != "Open a link file…") return null;

        var path = await Dialogs.PickOpenAsync(this, "Open the link file", Dialogs.LinkFile, Dialogs.AllFiles);
        if (path == null) return null;
        try
        {
            if (new FileInfo(path).Length > 1_000_000) throw new IOException("That file is too big to be a link file.");
            return (await File.ReadAllTextAsync(path)).Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await Dialogs.MessageAsync(this, "Yaparr", "Couldn't read that file: " + ex.Message);
            return null;
        }
    }

    // Brings back a backup made with File, Back up profile. Only offered where there is no account yet, so nothing is replaced.
    private async Task RestoreBackupAsync()
    {
        var path = await Dialogs.PickOpenAsync(this, "Restore a backup", Dialogs.Backup, Dialogs.Zip, Dialogs.LockedBackup, Dialogs.AllFiles);
        if (path == null) return;

        string? staging = null;
        string? passphrase = null;
        bool locked = AppData.IsBackupLocked(path);
        while (staging == null)
        {
            if (locked)
            {
                passphrase = await PromptDialog.AskAsync(this, "This backup is locked. Type its passphrase:", secret: true);
                if (string.IsNullOrEmpty(passphrase)) return;
            }
            try { staging = await Task.Run(() => _data.StageProfile(path, passphrase)); }
            catch (CryptographicException ex)
            {
                // A wrong passphrase: ask again rather than making the person pick the file again.
                await Dialogs.MessageAsync(this, "Restore a backup", ex.Message);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                await Dialogs.MessageAsync(this, "Restore a backup", ex.Message);
                return;
            }
        }

        try
        {
            _data.ApplyStagedProfile(staging);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await Dialogs.MessageAsync(this, "Restore a backup", "Restoring failed: " + ex.Message);
            return;
        }
        _log.Write("restored a backup");
        await Dialogs.MessageAsync(this, "Restore a backup", "Your account is back on this computer, as another device of it. Yaparr will restart now.");
        RestartApp();
    }

    private async void LinkDevice_Click(object? sender, RoutedEventArgs e)
    {
        if (_node == null || _identity == null) return;
        if (!_identity.CanLinkDevices)
        {
            await Dialogs.MessageAsync(this, "Link another device", "This device cannot link others.");
            return;
        }
        var go = await Dialogs.ConfirmAsync(this, "Link another device",
            "This sets up another device of yours as you, with your account, your name and your rooms. Only do it for a device that is yours. " +
            "You get a code that works once: type it on the new device, or scan it with a phone. This computer has to stay on and connected until the new device has used it.",
            yes: "Continue", no: "Cancel");
        if (!go) return;

        _node.PostQuantumKeyEntries();   // made now if there is none, so the new device gets it from here
        LinkOffer offer;
        try { offer = _node.OfferLink(); }
        catch (InvalidOperationException ex)
        {
            await Dialogs.MessageAsync(this, "Link another device", ex.Message);
            return;
        }
        await LinkQrDialog.ShowAsync(this, offer);
    }

    // Removes the account from this computer and goes back to the first-start screen. The other devices of the account are not touched.
    private async void LogOut_Click(object? sender, RoutedEventArgs e)
    {
        if (_node == null) return;
        while (true)
        {
            var choice = await Dialogs.ChoiceAsync(this, "Log out",
                "Logging out removes your account from this computer: your identity key, rooms and room keys, message history, pictures and settings. " +
                "Yaparr then restarts at the first-start screen.\n\n" +
                "Your other devices are not affected and keep the account. If this is the only device with the account and you have no backup, " +
                "the account is gone for good and nobody can bring it back.\n\n" +
                "Logging out does not cancel this device's access to the account: it only removes your data from this computer.",
                "Back up first…", "Log out", "Cancel");
            if (choice == "Back up first…") { await BackupProfileAsync(); continue; }
            if (choice != "Log out") return;
            break;
        }

        try { _data.RequestLogOut(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await Dialogs.MessageAsync(this, "Log out", "Couldn't log out: " + ex.Message);
            return;
        }
        _log.Write("logging out: the profile is removed when Yaparr restarts");
        RestartApp();
    }

    // Another of your devices added or removed a room.
    private void OnSyncedRoomChanged(SyncedRoom room, bool joined)
    {
        UI(async () =>
        {
            try
            {
                if (joined)
                {
                    if (_settings.PrivateRooms.Any(r => r.Key == room.Key)) return;
                    // The room is one we are in, and another device has a newer key for it: take that.
                    if (_node != null && RoomIdOf(room.Key) is { } roomId && _roomConversations.Keys.Any(r => r.RoomId == roomId))
                    {
                        await _node.JoinRoomAsync(RoomKey.Parse(room.Key), room.Name);
                        return;
                    }
                    await JoinKeyedRoomAsync(room.Name, RoomKey.Parse(room.Key), persist: true);
                    StatusText.Text = $"Joined \"{room.Name}\" because you joined it on another device.";
                }
                // By the room, not the invite: the key may have been replaced since either of the two was saved.
                else if (_conversations.FirstOrDefault(c => c.Invite != null && RoomIdOf(c.Invite) == RoomIdOf(room.Key)) is { } conv)
                {
                    await LeaveConversationAsync(conv);
                    StatusText.Text = $"Left \"{room.Name}\" because you left it on another device.";
                }
            }
            catch (Exception ex) { _log.Write($"could not apply a room change from another device: {ex.Message}"); }
        });
    }

    // Another of your devices changed your name.
    private void OnDisplayNameChanged(string name) => UI(() =>
    {
        _settings.DisplayName = name;
        _data.SaveSettings(_settings);
        ShowOwnName(name);
        StatusText.Text = $"You are now {name}, changed on another device.";
    });

    // Rooms and blocks the account already has, from a linked device or an earlier run, join the lists kept in the settings.
    private void ReconcileFromAccount()
    {
        if (_node == null) return;
        bool changed = false;
        foreach (var room in _node.SyncedRooms)
        {
            if (_settings.PrivateRooms.Any(r => r.Key == room.Key)) continue;
            // The same room under a newer key (its owner replaced the key on another device): keep the newer one.
            var same = RoomIdOf(room.Key) is { } id ? _settings.PrivateRooms.FirstOrDefault(r => RoomIdOf(r.Key) == id) : null;
            if (same != null) { if (EpochOf(room.Key) > EpochOf(same.Key)) same.Key = room.Key; }
            else _settings.PrivateRooms.Add(new PrivateRoomSetting { Label = room.Name, Key = room.Key });
            changed = true;
        }
        foreach (var blocked in _node.BlockedPeers)
            if (_settings.BlockedPeers.All(b => b.Id != blocked.Value)) { _settings.BlockedPeers.Add(new KnownPeer { Id = blocked.Value, Name = "", LastSeen = DateTimeOffset.Now }); changed = true; }
        if (changed) _data.SaveSettings(_settings);
    }
}
