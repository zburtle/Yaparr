// Stand-ins for the parts of the Android app that are written for Android (apps/Yaparr.Android: the call's audio, the network and battery watches, the surface a
// video is drawn on, the activity), with the same names and members the shared screens use. They let the iPhone app compile the same screens and session; each
// does as little as it can (nothing, or "not available"). They are replaced one at a time by real ones as the iPhone app learns to do the thing.
#pragma warning disable CA1822, CA1823, IDE0060, CS0067

using Android.Content;
using Android.Views;
using Avalonia.Controls;
using Yaparr.AppCore;
using Yaparr.Chat;
using Yaparr.Screen;
using Yaparr.Voice;

namespace Yaparr.AndroidApp;

/// <summary>One screen someone shares, as the voice panel lists it.</summary>
public sealed record ShareItem(string Id, string Name, bool IsMine);

/// <summary>Where the sound of a call can go.</summary>
public enum AudioRoute { Phone, Speaker, Bluetooth, Headset }

public static class AudioRoutes
{
    public static string Label(AudioRoute route) => route switch
    {
        AudioRoute.Phone => "Phone",
        AudioRoute.Speaker => "Speaker",
        AudioRoute.Bluetooth => "Bluetooth",
        _ => "Headset",
    };
}

/// <summary>A call, with the voice session and no microphone or speakers yet.</summary>
internal sealed class VoiceCall : IDisposable
{
    public VoiceSession Session { get; }
    public event Action? Interrupted;
    public AudioRoute Route { get; private set; } = AudioRoute.Speaker;

    public VoiceCall(Context context, ChatRoom room, string channel, AppSettings settings)
    {
        Session = room.JoinVoice(channel);
        ApplySettings(settings);
    }

    public static void Apply(VoiceSession session, AppSettings settings)
    {
        session.Activation = settings.VoiceAlwaysOn ? VoiceActivation.Open : VoiceActivation.VoiceActivity;
        session.Sensitivity = Math.Clamp(settings.VoiceSensitivity, 1, 100) / 1000f;
        session.OutputGain = Math.Clamp(settings.VoiceOutputVolume, 0, 300) / 100f;
        session.AutomaticVolume = settings.VoiceAutomaticVolume;
        session.BitrateKbps = settings.VoiceBitrateKbps;
        session.LevelSpeakers = true;
    }

    public void ApplySettings(AppSettings settings) => Apply(Session, settings);
    public IReadOnlyList<AudioRoute> AvailableRoutes() => new[] { AudioRoute.Phone, AudioRoute.Speaker };
    public void Select(AudioRoute route) => Route = route;
    public void Dispose() => Session.Dispose();
}

/// <summary>Tells when the connection changes or is metered. Not watched yet.</summary>
internal sealed class NetworkWatch
{
    public static NetworkWatch? Start(Context context, Action changed, Action<bool> metered) => null;
    public static bool IsMeteredNow(Context context) => false;
    public void Stop() { }
}

/// <summary>Tells when the phone is in low-power mode. Not watched yet.</summary>
internal sealed class PowerSaveWatch
{
    public static PowerSaveWatch? Start(Context context, Action<bool> changed) => null;
    public bool IsOn => false;
    public void Stop() { }
}

/// <summary>The piece of the page a video is drawn on. There is nothing to draw on yet.</summary>
internal sealed class ScreenSurfaceHost : Control
{
    public Surface? CurrentSurface => null;
    public event Action<Surface>? SurfaceReady;
    public event Action? SurfaceLost;
}

/// <summary>Watching someone's shared screen. Not available yet.</summary>
internal sealed class ScreenWatch : IDisposable
{
    public ShareItem Share { get; } = new("", "", false);
    public bool Attached => false;
    public (long Shown, long Dropped) Stats => (0, 0);
    public void Tick(long nowMs) { }
    public void Dispose() { }
    public event Action<WatchedStream, string>? StreamChanged;
    public event Action<int, int>? PictureSize;
    public event Action<string>? Failed;
}

/// <summary>Reads a QR code with the camera. Not hooked up on the iPhone yet.</summary>
public sealed class QrScanner
{
    public Task<string?> ScanAsync() => Task.FromResult<string?>(null);
}
