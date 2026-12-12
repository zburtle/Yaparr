using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics.Drawables;
using Android.OS;
using Yaparr.AppCore;

namespace Yaparr.AndroidApp;

/// <summary>
/// The notifications for messages that arrive while the app is not on the screen (see <see cref="NotificationPolicy"/> for which). Each chat has one,
/// which says how many new messages it has and shows the latest few once the phone is unlocked; on the lock screen it says only who and where, never the
/// words. Opening the chat, or the app, takes it away. A tap opens that chat.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("android26.0")]
internal static class Notifier
{
    private const string ChannelId = "messages";
    private const int MaxLines = 5;

    /// <summary>The key of the text typed into a notification's Reply box, in the intent the receiver gets.</summary>
    internal const string ReplyKey = "reply";
    internal const string ExtraTitle = "yaparr.title", ExtraChannel = "yaparr.channel";

    private static readonly Dictionary<string, List<string>> s_lines = new();
    private static readonly HashSet<int> s_shown = new();

    /// <summary>Whether Android lets the app show notifications (Android 13 and newer ask the person; the person can also turn them off for the app).</summary>
    public static bool Allowed(Context context)
    {
        var manager = (NotificationManager?)context.GetSystemService(Context.NotificationService);
        if (manager == null || !manager.AreNotificationsEnabled()) return false;
        return !OperatingSystem.IsAndroidVersionAtLeast(33) || context.CheckSelfPermission("android.permission.POST_NOTIFICATIONS") == Permission.Granted;
    }

    // A number that is the same for the same chat in every run of the app (a string's hash code is not).
    private static int IdOf(string chatKey)
    {
        uint hash = 2166136261;
        foreach (char c in chatKey) hash = (hash ^ c) * 16777619;
        return 5000 + (int)(hash & 0x3FFFFFFF);
    }

    private static NotificationManager? Manager(Context context)
    {
        var manager = (NotificationManager?)context.GetSystemService(Context.NotificationService);
        if (manager != null && manager.GetNotificationChannel(ChannelId) == null)
            manager.CreateNotificationChannel(new NotificationChannel(ChannelId, "Messages", NotificationImportance.High) { Description = "Direct messages, mentions, replies and rooms set to notify for every message." });
        return manager;
    }

    // A room with a sound of its own (see OwnSound) has a channel of its own; every other chat uses "Messages".
    private static string ChannelFor(NotificationManager manager, string chatKey) =>
        manager.GetNotificationChannel("room_" + chatKey) != null ? "room_" + chatKey : ChannelId;

    /// <summary>
    /// Gives a room a notification channel of its own, if it has none, and opens Android's settings for it, where its sound, vibration and the rest are chosen. It starts
    /// like "Messages" does.
    /// </summary>
    public static void OwnSound(Context context, string chatKey, string title)
    {
        if (Manager(context) is not { } manager) return;
        var id = "room_" + chatKey;
        if (manager.GetNotificationChannel(id) == null)
            manager.CreateNotificationChannel(new NotificationChannel(id, title, NotificationImportance.High) { Description = "Messages of this room." });
        context.StartActivity(new Intent(Android.Provider.Settings.ActionChannelNotificationSettings)
            .PutExtra(Android.Provider.Settings.ExtraAppPackage, context.PackageName)
            .PutExtra(Android.Provider.Settings.ExtraChannelId, id)
            .AddFlags(ActivityFlags.NewTask));
    }

    /// <summary>The room was left: its channel goes.</summary>
    public static void ForgetSound(Context context, string chatKey) =>
        ((NotificationManager?)context.GetSystemService(Context.NotificationService))?.DeleteNotificationChannel("room_" + chatKey);

    private static int ShareIdOf(string shareId) => IdOf("share:" + shareId);

    /// <summary>Someone started sharing their screen in the voice channel this phone is in, while the app is not on the screen. A tap opens the room, where it can be watched.</summary>
    public static void Sharing(Context context, string chatKey, string shareId, string roomTitle, string who)
    {
        if (!Allowed(context) || Manager(context) is not { } manager) return;
        int id = ShareIdOf(shareId);
        var open = PendingIntent.GetActivity(context, id, OpenChat(context, chatKey), PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent)!;
        manager.Notify(id, new Notification.Builder(context, ChannelFor(manager, chatKey))
            .SetSmallIcon(Icon.CreateWithResource(context, context.ApplicationInfo!.Icon)!)
            .SetContentTitle(roomTitle)
            .SetContentText(who + " is sharing their screen. Tap to watch.")
            .SetAutoCancel(true)
            .SetContentIntent(open)
            .SetVisibility(NotificationVisibility.Private)
            .Build()!);
    }

    /// <summary>The share ended: its notification goes.</summary>
    public static void SharingEnded(Context context, string shareId) =>
        ((NotificationManager?)context.GetSystemService(Context.NotificationService))?.Cancel(ShareIdOf(shareId));

    /// <summary>Shows (or updates) the notification of a chat for a new message.</summary>
    public static void Message(Context context, string chatKey, string chatTitle, string sender, string body, bool isDirect, string? channel = null)
    {
        if (!Allowed(context) || Manager(context) is not { } manager) return;
        int id = IdOf(chatKey);
        List<string> lines;
        lock (s_lines)
        {
            if (!s_lines.TryGetValue(chatKey, out lines!)) s_lines[chatKey] = lines = new List<string>();
            lines.Add(isDirect ? body : sender + ": " + body);
            while (lines.Count > MaxLines) lines.RemoveAt(0);
            s_shown.Add(id);
        }

        int count;
        string[] latest;
        lock (s_lines) { count = lines.Count; latest = lines.ToArray(); }
        string where = NotificationPolicy.LockScreenText(sender, chatTitle, isDirect);
        string summary = count == 1 ? "New message" : count + " new messages";

        var open = PendingIntent.GetActivity(context, id, OpenChat(context, chatKey), PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent)!;
        var icon = Icon.CreateWithResource(context, context.ApplicationInfo!.Icon)!;

        // What shows on the lock screen: who and where, not the words.
        var channelId = ChannelFor(manager, chatKey);
        var publicVersion = new Notification.Builder(context, channelId)
            .SetSmallIcon(icon)
            .SetContentTitle(where)
            .SetContentText(summary)
            .Build()!;

        var builder = new Notification.Builder(context, channelId)
            .SetSmallIcon(icon)
            .SetContentTitle(chatTitle)
            .SetContentText(latest[^1])
            .SetStyle(new Notification.BigTextStyle().BigText(string.Join("\n", latest))!.SetSummaryText(summary))
            .SetCategory(Notification.CategoryMessage)
            .SetAutoCancel(true)
            .SetContentIntent(open)
            .SetOnlyAlertOnce(false)
            .SetVisibility(NotificationVisibility.Private)
            .SetPublicVersion(publicVersion)
            .AddAction(ReplyAction(context, id, chatKey, chatTitle, channel));
        manager.Notify(id, builder.Build()!);
    }

    // A box to type a reply into, in the notification itself. Android asks for the phone to be unlocked first when it is locked. The receiver gets which chat, its title (to say
    // what happened) and the channel the message came in (a reply answers there).
    private static Notification.Action ReplyAction(Context context, int id, string chatKey, string chatTitle, string? channel)
    {
        var intent = new Intent(context, typeof(NotificationReplyReceiver))
            .PutExtra(ChatInbox.ExtraChat, chatKey).PutExtra(ExtraTitle, chatTitle).PutExtra(ExtraChannel, channel ?? "");
        // Mutable, because Android fills in what was typed (before Android 12 a pending intent is mutable unless it says otherwise); explicit (a receiver of ours), as a mutable one has to be.
        var pending = PendingIntent.GetBroadcast(context, id, intent, (OperatingSystem.IsAndroidVersionAtLeast(31) ? PendingIntentFlags.Mutable : 0) | PendingIntentFlags.UpdateCurrent)!;
        var input = new RemoteInput.Builder(ReplyKey).SetLabel("Reply").Build()!;
        return new Notification.Action.Builder(Icon.CreateWithResource(context, context.ApplicationInfo!.Icon)!, "Reply", pending)
            .AddRemoteInput(input).SetAllowGeneratedReplies(false).Build()!;
    }

    /// <summary>A reply typed into the notification was sent: it is added to what the notification shows, and the box stops waiting.</summary>
    public static void Replied(Context context, string chatKey, string chatTitle, string text)
    {
        if (Manager(context) is not { } manager) return;
        int id = IdOf(chatKey);
        lock (s_lines)
        {
            if (!s_lines.TryGetValue(chatKey, out var lines)) s_lines[chatKey] = lines = new List<string>();
            lines.Add("You: " + NotificationPolicy.Body(text, false, false));
            while (lines.Count > MaxLines) lines.RemoveAt(0);
        }
        Update(context, manager, id, chatKey, chatTitle, "Sent");
    }

    /// <summary>A reply could not be sent (Yaparr is not connected, say): the notification says so, and the box stops waiting.</summary>
    public static void ReplyFailed(Context context, string chatKey, string chatTitle, string reason)
    {
        if (Manager(context) is not { } manager) return;
        Update(context, manager, IdOf(chatKey), chatKey, chatTitle, reason);
    }

    // The same notification again, quietly, with a line of what happened to the reply.
    private static void Update(Context context, NotificationManager manager, int id, string chatKey, string chatTitle, string note)
    {
        string[] latest;
        lock (s_lines) latest = s_lines.TryGetValue(chatKey, out var lines) ? lines.ToArray() : Array.Empty<string>();
        var open = PendingIntent.GetActivity(context, id, OpenChat(context, chatKey), PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent)!;
        var icon = Icon.CreateWithResource(context, context.ApplicationInfo!.Icon)!;
        var channelId = ChannelFor(manager, chatKey);
        var publicVersion = new Notification.Builder(context, channelId).SetSmallIcon(icon).SetContentTitle("Yaparr").SetContentText(note).Build()!;
        manager.Notify(id, new Notification.Builder(context, channelId)
            .SetSmallIcon(icon)
            .SetContentTitle(chatTitle)
            .SetContentText(note)
            .SetStyle(new Notification.BigTextStyle().BigText(string.Join("\n", latest.Append(note)))!)
            .SetCategory(Notification.CategoryMessage)
            .SetAutoCancel(true)
            .SetContentIntent(open)
            .SetOnlyAlertOnce(true)
            .SetVisibility(NotificationVisibility.Private)
            .SetPublicVersion(publicVersion)
            .Build()!);
    }

    private static Intent OpenChat(Context context, string chatKey) =>
        new Intent(context, typeof(MainActivity)).SetFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop).PutExtra(ChatInbox.ExtraChat, chatKey);

    /// <summary>The chat was opened (or the app was): its notification, and what it counted, go away.</summary>
    public static void Clear(Context context, string chatKey)
    {
        int id = IdOf(chatKey);
        lock (s_lines) { s_lines.Remove(chatKey); s_shown.Remove(id); }
        ((NotificationManager?)context.GetSystemService(Context.NotificationService))?.Cancel(id);
    }

    public static void ClearAll(Context context)
    {
        int[] ids;
        lock (s_lines) { ids = s_shown.ToArray(); s_lines.Clear(); s_shown.Clear(); }
        var manager = (NotificationManager?)context.GetSystemService(Context.NotificationService);
        foreach (var id in ids) manager?.Cancel(id);
    }

    /// <summary>
    /// A push woke the phone but Android did not let the app connect from the background: all that can be said is that somebody wrote. It says nothing of who or
    /// what, and a tap opens the app, which connects and gets what was missed.
    /// </summary>
    public static void Wake(Context context)
    {
        if (!Allowed(context) || Manager(context) is not { } manager) return;
        const int id = 4998;
        var open = PendingIntent.GetActivity(context, id, new Intent(context, typeof(MainActivity)).SetFlags(ActivityFlags.SingleTop), PendingIntentFlags.Immutable)!;
        var icon = Icon.CreateWithResource(context, context.ApplicationInfo!.Icon)!;
        manager.Notify(id, new Notification.Builder(context, ChannelId)
            .SetSmallIcon(icon)
            .SetContentTitle("Yaparr")
            .SetContentText("Someone is trying to reach you. Tap to open Yaparr.")
            .SetCategory(Notification.CategoryMessage)
            .SetAutoCancel(true)
            .SetContentIntent(open)
            .SetVisibility(NotificationVisibility.Public)
            .Build()!);
    }

    private const string CallChannelId = "calls";
    private const int RingId = 4997;

    /// <summary>
    /// A call is coming in and the app is not on the screen: a notification that rings with the phone's ringtone until it is answered, ended or <paramref name="ringFor"/> has passed, and
    /// that comes up over the lock screen where Android allows it. A tap opens the app, which shows the call to answer or decline.
    /// </summary>
    public static void Ring(Context context, string chatKey, string who, TimeSpan ringFor)
    {
        if (!Allowed(context) || (NotificationManager?)context.GetSystemService(Context.NotificationService) is not { } manager) return;
        if (manager.GetNotificationChannel(CallChannelId) == null)
        {
            var channel = new NotificationChannel(CallChannelId, "Calls", NotificationImportance.High) { Description = "Someone is calling you." };
            channel.SetSound(Android.Media.RingtoneManager.GetDefaultUri(Android.Media.RingtoneType.Ringtone),
                new Android.Media.AudioAttributes.Builder()!.SetUsage(Android.Media.AudioUsageKind.NotificationRingtone)!.SetContentType(Android.Media.AudioContentType.Sonification)!.Build());
            channel.EnableVibration(true);
            channel.LockscreenVisibility = NotificationVisibility.Public;
            manager.CreateNotificationChannel(channel);
        }
        var open = PendingIntent.GetActivity(context, RingId, OpenChat(context, chatKey), PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent)!;
        var icon = Icon.CreateWithResource(context, context.ApplicationInfo!.Icon)!;
        var notification = new Notification.Builder(context, CallChannelId)
            .SetSmallIcon(icon)
            .SetContentTitle(who)
            .SetContentText("Is calling you")
            .SetCategory(Notification.CategoryCall)
            .SetOngoing(true)
            .SetOnlyAlertOnce(false)
            .SetTimeoutAfter((long)ringFor.TotalMilliseconds)
            .SetContentIntent(open)
            .SetFullScreenIntent(open, true)
            .SetVisibility(NotificationVisibility.Public)
            .Build()!;
        notification.Flags |= NotificationFlags.Insistent;   // the ringtone repeats until the notification goes
        manager.Notify(RingId, notification);
    }

    /// <summary>The call stopped ringing (answered, declined, hung up by the caller or timed out): its notification, and its ringing, go.</summary>
    public static void CancelRing(Context context) =>
        ((NotificationManager?)context.GetSystemService(Context.NotificationService))?.Cancel(RingId);

    /// <summary>A notification that is only there to show that they work: from the settings, so that the permission and the lock screen can be tried.</summary>
    public static bool Test(Context context)
    {
        if (!Allowed(context) || Manager(context) is not { } manager) return false;
        const int id = 4999;
        var open = PendingIntent.GetActivity(context, id, new Intent(context, typeof(MainActivity)).SetFlags(ActivityFlags.SingleTop), PendingIntentFlags.Immutable)!;
        var icon = Icon.CreateWithResource(context, context.ApplicationInfo!.Icon)!;
        var publicVersion = new Notification.Builder(context, ChannelId).SetSmallIcon(icon).SetContentTitle("Yaparr").SetContentText("A test notification").Build()!;
        manager.Notify(id, new Notification.Builder(context, ChannelId)
            .SetSmallIcon(icon)
            .SetContentTitle("Notifications work")
            .SetContentText("This is what a message looks like. Tap to open Yaparr.")
            .SetCategory(Notification.CategoryMessage)
            .SetAutoCancel(true)
            .SetContentIntent(open)
            .SetVisibility(NotificationVisibility.Private)
            .SetPublicVersion(publicVersion)
            .Build()!);
        return true;
    }
}
