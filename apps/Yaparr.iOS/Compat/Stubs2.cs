// More stand-ins for what the Android app does with Android (see Stubs.cs): the activity, notifications, push, the app's own updates, the fingerprint, and what
// the session does with the camera and screen sharing. Each does nothing or says it is not available, so the shared screens run and show it.
#pragma warning disable CA1822, CA1823, IDE0060, CS0067, CS1998, CS0649, CS0169, CS0414

using Android.Content;
using Android.Views;
using Yaparr.AppCore;
using Yaparr.Chat;
using Yaparr.Screen;
using Yaparr.Updates;

namespace Android.Content
{
    public sealed class Intent { }
}

namespace Yaparr.AndroidApp
{
    /// <summary>The Android activity. On the iPhone there is one object with the same name that says "not available" to what the phone's system has to be asked for.</summary>
    internal sealed class MainActivity : Context
    {
        public static MainActivity? Instance { get; } = new();
        public static event Action? Resumed;
        public static event Action? TapShareEnded;

        public static string? DisplayNameOf(string address) => null;
        public static Stream? OpenContent(string address) => null;
        public static bool WriteReceivedFile(string address, string sourcePath) => false;

        public bool? KeyboardShown => null;
        public bool CanTapShare => false;
        public bool StartTapShare(string link) => false;
        public void StopTapShare() { }
        public void OpenNfcSettings() { }
        public void OpenBatterySettings() { }
        public void RestartApp() { }
        public bool OpenFile(string address, string fileName) => false;
        public bool ShareText(string text, string title) => false;
        public string ReceivedFilesDirectory => Path.Combine(AppData.DefaultDirectory, "received");

        public Task<bool> RequestMicrophoneAsync() => Task.FromResult(false);
        public Task<bool> RequestCameraAsync() => Task.FromResult(false);
        public Task<bool> RequestNotificationsAsync() => Task.FromResult(false);
        public Task<(int ResultCode, Intent Data)?> RequestScreenCaptureAsync() => Task.FromResult<(int, Intent)?>(null);
        public Task<string?> PickFileAsync(string mime) => Task.FromResult<string?>(null);
        public Task<(byte[] Bytes, string Name)?> PickPictureAsync() => Task.FromResult<(byte[], string)?>(null);
        public Task<(byte[] Bytes, string Name)?> PickBytesAsync(string mime, int maxBytes) => Task.FromResult<(byte[], string)?>(null);
        public Task<List<(byte[] Bytes, string Name)>> PickPicturesAsync() => Task.FromResult(new List<(byte[] Bytes, string Name)>());
        public Task<(byte[] Bytes, string Name)?> TakePhotoAsync() => Task.FromResult<(byte[], string)?>(null);
        public Task<(string Address, string Name)?> PickSaveLocationAsync(string fileName) => Task.FromResult<(string, string)?>(null);
        public Task<(string Address, string Name)?> PickSharedFileAsync() => Task.FromResult<(string, string)?>(null);
        public Task<(string Where, string Address)?> SaveToDownloadsWithAddressAsync(string path, string fileName) => Task.FromResult<(string, string)?>(null);
        public Task<string?> SaveToDownloadsAsync(string path, string fileName) => Task.FromResult<string?>(null);
        public Task<bool> SaveCopyAsync(string path, string fileName) => Task.FromResult(false);
        public Task<bool> SaveFileAsync(byte[] bytes, string fileName, string mime) => Task.FromResult(false);
    }

    internal static class NfcShareService
    {
        public static event Action? Shared;
    }

    internal static class Notifier
    {
        public static void CancelRing(Context context) { }
        public static void Clear(Context context, string chatKey) { }
        public static void ForgetSound(Context context, string chatKey) { }
        public static void Message(Context context, string chatKey, string chatTitle, string sender, string body, bool isDirect, string? channel = null) { }
        public static void OwnSound(Context context, string chatKey, string title) { }
        public static void Ring(Context context, string chatKey, string who, TimeSpan ringFor) { }
        public static bool Test(Context context) => false;
    }

    internal static class UnifiedPush
    {
        public static IReadOnlyList<(string Package, string Label)> Distributors(Context context) => Array.Empty<(string, string)>();
    }

    internal static class PushManager
    {
        public static event Action? Changed;
        public static string Status { get; private set; } = "Push notifications are not available in the iPhone app yet.";
        public static PushState State => new();
        public static void Enable(Context context, string distributor) { }
        public static void EnableFirebase(Context context) { }
        public static void Disable(Context context) { }
        public static bool TryServer(out Uri server, out string token) { server = new Uri("https://localhost/"); token = ""; return false; }
    }

    internal static class ReleaseAsset
    {
        public static void Load(Context context) { }
    }

    /// <summary>The app's own updates: the App Store (or TestFlight) does that on the iPhone.</summary>
    internal static class AppUpdater
    {
        public static event Action<string>? InstallFailed;
        public static Action<string>? Log { get; set; }
        public static bool IsStoreBuild => true;
        public static bool IsTestBuild => false;
        public static bool MayInstall => false;
        public static Task<AndroidUpdate?> CheckAsync(CancellationToken ct = default) => Task.FromResult<AndroidUpdate?>(null);
        public static Task<string> DownloadAsync(AndroidUpdate update, IProgress<double>? progress = null, CancellationToken ct = default) => throw new NotSupportedException();
        public static void Install(string path) { }
        public static Task<int?> LatestSecurityLevelAsync(CancellationToken ct = default) => Task.FromResult<int?>(null);
        public static void OpenInstallPermission() { }
    }

    /// <summary>The fingerprint or face: not hooked up on the iPhone yet.</summary>
    internal static class BiometricUnlock
    {
        public static bool Available(Context context) => false;
        public static bool IsOn(string directory) => false;
        public static void TurnOff(string directory) { }
        public static Task<string> TurnOnAsync(MainActivity activity, string directory) => Task.FromResult("Not available on the iPhone yet.");
        public static Task<string?> UnlockAsync(MainActivity activity, string directory) => Task.FromResult<string?>(null);
    }

    internal static class ScreenDecoder
    {
        public static VideoFormats DecodableFormats() => new();
    }

    public sealed partial class Session
    {
        public static bool CanShareHere => false;
        public event Action? WatchEnded;

        internal void StartCamera(Chat chat, Context context) { }
        public void StopCamera() { }
        internal void SetBlurBackground(bool on) { }
        internal void SwitchCamera(Context context) { }
        internal void StartScreenShare(Chat chat, Context context, int resultCode, Intent consent, ShareQuality quality, bool shareSound) { }
        public void StopScreenShare() { }
        internal ScreenWatch StartWatching(Chat chat, ShareItem share, Surface surface) => throw new NotSupportedException();
        internal IDisposable? WatchCamera(Chat chat, ShareItem camera, Surface surface, Action<int, int>? pictureSize = null) => null;
        public void StopWatching() { }
        private Chat? _cameraChat, _watchChat, _shareChat;
        private void RefreshShares(Chat chat) { }
    }
}
