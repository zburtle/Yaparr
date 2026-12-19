// The phone screens and the session (apps/Yaparr.Android: MainView, Session, Chat and the files beside them) have no Android code of their own except for a few
// calls spelled out in full (Android.Util.Log, Android.App.Application.Context, ...). The iPhone app compiles those same files, so this file gives it types
// with those names and just enough members for them to compile. Nothing here does what the real one does: it logs to the console, answers "nothing", or
// does nothing. Each is replaced, as the iPhone app learns to do the thing, by a call into a seam that both apps implement. See docs/ios-app.md.
#pragma warning disable CA1822, CA1823, IDE0060, CS0067

namespace Android.Util
{
    internal static class Log
    {
        public static void Debug(string tag, string message) => Console.WriteLine($"D {tag}: {message}");
        public static void Info(string tag, string message) => Console.WriteLine($"I {tag}: {message}");
        public static void Warn(string tag, string message) => Console.WriteLine($"W {tag}: {message}");
        public static void Error(string tag, string message) => Console.WriteLine($"E {tag}: {message}");
    }
}

namespace Android.Views
{
    /// <summary>What a video decoder draws on. There is no such thing on the iPhone yet.</summary>
    internal sealed class Surface { }
}

namespace Android.OS
{
    internal static class Build
    {
        public static string Manufacturer => "Apple";
        public static string Model => "iPhone";
        public static class VERSION { public static string Release => Environment.OSVersion.Version.ToString(); }
    }

    internal sealed class StatFs
    {
        private readonly string _directory;
        public StatFs(string directory) => _directory = directory;
        public long AvailableBytes => new DriveInfo(Path.GetPathRoot(Path.GetFullPath(_directory)) ?? "/").AvailableFreeSpace;
    }
}

namespace Android.Content
{
    public class Context
    {
        public object? ContentResolver => null;
        internal PM.PackageManager? PackageManager => null;
        public string? PackageName => "org.yaparr.ios";
    }
}

namespace Android.Content.PM
{
    internal sealed class PackageManager
    {
        public sealed class NameNotFoundException : Java.Lang.Exception { }
        public PackageInfo? GetPackageInfo(string package, int flags) => null;
    }

    internal sealed class PackageInfo { public string? VersionName => null; }
}

namespace Android.App
{
    internal static class Application
    {
        public static Content.Context Context { get; } = new();
    }
}

namespace Android.Media
{
    internal enum RingtoneType { Ringtone }

    internal sealed class Ringtone
    {
        public void Play() { }
        public void Stop() { }
    }

    internal static class RingtoneManager
    {
        public static Uri? GetDefaultUri(RingtoneType type) => null;
        public static Ringtone? GetRingtone(Content.Context context, Uri? uri) => null;
    }
}

namespace Android.Provider
{
    internal static class Settings
    {
        public static class Secure
        {
            public const string AndroidId = "android_id";
            public static string? GetString(object? resolver, string name) => null;
        }
    }
}

namespace Android.Runtime
{
    internal sealed class RaiseThrowableEventArgs : EventArgs { public Exception Exception { get; init; } = new InvalidOperationException(); }

    internal static class AndroidEnvironment
    {
        public static event EventHandler<RaiseThrowableEventArgs>? UnhandledExceptionRaiser;
    }
}

namespace Java.Lang
{
    internal class Exception : System.Exception { }
    internal sealed class RuntimeException : Exception { }
    internal sealed class IllegalArgumentException : Exception { }
}
