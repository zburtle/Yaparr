using Android.App;
using Android.Content;
using Android.Graphics.Drawables;
using Android.Service.QuickSettings;

namespace Yaparr.AndroidApp;

/// <summary>
/// A quick-settings tile that mutes and unmutes the microphone of the call, whether it is on this phone or on another of the person's devices.
/// It is greyed out when there is no call. Tapping it does what the notification's Mute button does.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("android24.0")]
[Service(Name = "org.yaparr.android.MuteTileService", Exported = true, Label = "Mute", Permission = "android.permission.BIND_QUICK_SETTINGS_TILE")]
[IntentFilter(new[] { "android.service.quicksettings.action.QS_TILE" })]
public class MuteTileService : TileService
{
    public override void OnStartListening()
    {
        base.OnStartListening();
        Update();
    }

    public override void OnClick()
    {
        base.OnClick();
        AppHost.Session?.MuteFromNotification();
        Update();
    }

    private void Update()
    {
        var tile = QsTile;
        if (tile == null) return;
        var session = AppHost.Session;
        var (inCall, muted) = session?.MuteTileState() ?? (false, false);
        tile.State = !inCall ? TileState.Unavailable : muted ? TileState.Active : TileState.Inactive;
        tile.Label = muted && inCall ? "Muted" : "Mute";
        tile.UpdateTile();
    }

    /// <summary>Asks Android to refresh the tile (when a call starts, ends or the mute changes) if it is showing.</summary>
    internal static void Refresh(Context context)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(24)) return;
        try { RequestListeningState(context, new ComponentName(context, Java.Lang.Class.FromType(typeof(MuteTileService)))); }
        catch (Exception ex) { Android.Util.Log.Warn("Yaparr", "tile refresh: " + ex.Message); }
    }
}
