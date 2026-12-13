using Android.Content;
using Android.OS;

namespace Yaparr.AndroidApp;

/// <summary>Says when battery saver is switched on or off.</summary>
internal sealed class PowerSaveWatch : BroadcastReceiver
{
    private readonly Context _context;
    private readonly PowerManager _power;
    private readonly Action<bool> _changed;

    private PowerSaveWatch(Context context, PowerManager power, Action<bool> changed) { _context = context; _power = power; _changed = changed; }

    public bool IsOn => _power.IsPowerSaveMode;

    /// <summary>Starts watching; null when Android will not say.</summary>
    public static PowerSaveWatch? Start(Context context, Action<bool> changed)
    {
        if (context.GetSystemService(Context.PowerService) is not PowerManager power) return null;
        var watch = new PowerSaveWatch(context, power, changed);
        // A broadcast only the system sends, so there is nobody else to shut out.
        context.RegisterReceiver(watch, new IntentFilter(PowerManager.ActionPowerSaveModeChanged));
        return watch;
    }

    public override void OnReceive(Context? context, Intent? intent) => _changed(IsOn);

    public void Stop()
    {
        try { _context.UnregisterReceiver(this); } catch (Java.Lang.IllegalArgumentException) { }
    }
}
