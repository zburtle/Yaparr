using Android.Content;
using Android.Content.PM;
using Android.Nfc;
using Android.Nfc.CardEmulators;

namespace Yaparr.AndroidApp;

public partial class MainActivity
{
    /// <summary>Whether this phone can act as an NFC tag at all.</summary>
    public bool CanTapShare =>
        PackageManager?.HasSystemFeature(PackageManager.FeatureNfcHostCardEmulation) == true && NfcAdapter.GetDefaultAdapter(this) != null;

    /// <summary>Tap to share stopped because the app left the screen.</summary>
    public static event Action? TapShareEnded;

    /// <summary>Offers the link to a phone held against this one, until <see cref="StopTapShare"/>. False when NFC is switched off.</summary>
    public bool StartTapShare(string link)
    {
        if (NfcAdapter.GetDefaultAdapter(this) is not { IsEnabled: true } adapter) return false;
        NfcShareService.Link = link;
        // While this screen is up Yaparr answers, even if another app offers tags too.
        CardEmulation.GetInstance(adapter)?.SetPreferredService(this, TagService());
        return true;
    }

    public void StopTapShare()
    {
        if (NfcShareService.Link == null) return;
        NfcShareService.Link = null;
        if (NfcAdapter.GetDefaultAdapter(this) is { } adapter) CardEmulation.GetInstance(adapter)?.UnsetPreferredService(this);
    }

    public void OpenNfcSettings()
    {
        try { StartActivity(new Intent(Android.Provider.Settings.ActionNfcSettings)); }
        catch (ActivityNotFoundException) { }
    }

    private ComponentName TagService() => new(this, Java.Lang.Class.FromType(typeof(NfcShareService)));
}
