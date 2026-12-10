using Android.App;
using Android.Content;
using Android.Nfc.CardEmulators;
using Android.OS;
using Avalonia.Threading;
using Yaparr.AppCore;

namespace Yaparr.AndroidApp;

/// <summary>
/// "Tap to share": while <see cref="Link"/> is set, a phone held against this one reads it as it would read an NFC tag. The rest
/// of the time this answers that there is no tag here. Android starts this by itself when a reader comes near.
/// </summary>
[Service(Name = "org.yaparr.android.NfcShareService", Exported = true, Permission = "android.permission.BIND_NFC_SERVICE")]
[IntentFilter(new[] { "android.nfc.cardemulation.action.HOST_APDU_SERVICE" })]
[MetaData("android.nfc.cardemulation.host_apdu_service", Resource = "@xml/nfc_share")]
public class NfcShareService : HostApduService
{
    /// <summary>The link being offered, or null when the person is not sharing.</summary>
    public static string? Link { get; set; }

    /// <summary>A phone has read the link, on the UI thread.</summary>
    public static event Action? Shared;

    private NfcLinkTag? _tag;
    private string? _tagLink;
    private bool _told;

    public override byte[]? ProcessCommandApdu(byte[]? commandApdu, Bundle? extras)
    {
        if (Link is not { } link || commandApdu == null) return new byte[] { 0x6A, 0x82 };
        if (_tag == null || _tagLink != link) { _tag = new NfcLinkTag(link); _tagLink = link; _told = false; }
        var answer = _tag.Answer(commandApdu);
        if (_tag.WasRead && !_told)
        {
            _told = true;
            Dispatcher.UIThread.Post(() => Shared?.Invoke());
        }
        return answer;
    }

    // The phones moved apart: the next one to come near starts from the beginning.
    public override void OnDeactivated(DeactivationReason reason) => _tag = null;
}
