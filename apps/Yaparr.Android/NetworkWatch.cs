using Android.Content;
using Android.Net;

namespace Yaparr.AndroidApp;

/// <summary>
/// Tells the node at once when the phone's network changes (Wi-Fi to mobile data and back, a new Wi-Fi, a VPN): it asks Android for the default
/// network's changes. .NET's own event for this (NetworkChange.NetworkAddressChanged) listens to the kernel, which Android 11 and later do not let
/// an app do, so without this a switch was only noticed once the connections went silent, half a minute later.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("android24.0")]
internal sealed class NetworkWatch : ConnectivityManager.NetworkCallback
{
    private readonly ConnectivityManager _manager;
    private readonly Action _changed;
    private long _network = -1;
    private string? _addresses;

    private NetworkWatch(ConnectivityManager manager, Action changed) { _manager = manager; _changed = changed; }

    /// <summary>Starts watching; null when Android is too old or will not say (the node then has only .NET's event and its own timeouts).</summary>
    public static NetworkWatch? Start(Context context, Action changed)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(24)) return null;
        try
        {
            if (context.GetSystemService(Context.ConnectivityService) is not ConnectivityManager manager) return null;
            var watch = new NetworkWatch(manager, changed);
            manager.RegisterDefaultNetworkCallback(watch);
            return watch;
        }
        catch (Exception ex)
        {
            Android.Util.Log.Warn("Yaparr", "could not watch the network: " + ex.Message);
            return null;
        }
    }

    private void Changed(string what)
    {
        Android.Util.Log.Info("Yaparr", "network changed (" + what + ")");
        _changed();
    }

    public void Stop()
    {
        try { _manager.UnregisterNetworkCallback(this); } catch (Java.Lang.IllegalArgumentException) { }
    }

    // Android names the network in use when the watch starts; that is not a change. After it, another network, or new addresses on the same one, is.
    public override void OnAvailable(Network network)
    {
        long handle = network.NetworkHandle;
        long before = Interlocked.Exchange(ref _network, handle);
        if (before != -1 && before != handle) Changed("another network");
    }

    public override void OnLinkPropertiesChanged(Network network, LinkProperties linkProperties)
    {
        var addresses = string.Join(",", linkProperties.LinkAddresses.Select(a => a.ToString()).Order());
        var before = Interlocked.Exchange(ref _addresses, addresses);
        if (before != null && before != addresses && network.NetworkHandle == Interlocked.Read(ref _network)) Changed("new addresses");
    }

    // No network at all: the connections are already lost, and the next OnAvailable is a change.
    public override void OnLost(Network network)
    {
        Interlocked.CompareExchange(ref _network, 0, network.NetworkHandle);
        Interlocked.Exchange(ref _addresses, null);
    }
}
