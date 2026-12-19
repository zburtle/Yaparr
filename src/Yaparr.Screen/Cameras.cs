using System.Runtime.InteropServices;
using FFmpeg.AutoGen;

namespace Yaparr.Screen;

/// <summary>
/// One camera, as FFmpeg's input device for this system names it: <c>dshow</c> (DirectShow) on Windows, <c>v4l2</c> (Video4Linux) on Linux, <c>avfoundation</c> on a Mac. <see cref="Name"/>
/// is what the device is opened with (DirectShow's unique name, or a path like /dev/video0), <see cref="Description"/> what a person calls it.
/// </summary>
public sealed record CameraDevice(string Format, string Name, string Description)
{
    /// <summary>The text FFmpeg opens the device with: <c>video=</c> and the name for DirectShow, the name itself for Video4Linux, the number and <c>:none</c> (no microphone) for a Mac.</summary>
    public string Url => Format == "dshow" ? "video=" + Name : Format == "avfoundation" ? Name + ":none" : Name;

    public override string ToString() => Description;
}

/// <summary>The cameras of this computer, found through FFmpeg's libraries (Yaparr.FFmpeg ffmpeg-12 and newer have the camera devices).</summary>
public static unsafe class Cameras
{
    /// <summary>FFmpeg's input device for cameras on this system, or null where there is none (Android has its own camera code).</summary>
    public static string? DeviceFormat => OperatingSystem.IsWindows() ? "dshow" : OperatingSystem.IsLinux() ? "video4linux2" : OperatingSystem.IsMacOS() ? "avfoundation" : null;

    /// <summary>Why a camera cannot be used here, or null when it can (it may still be that there is no camera: see <see cref="List"/>).</summary>
    public static string? WhyNotSupported
    {
        get
        {
            if (DeviceFormat == null) return "Video calls with a camera are for Windows, Linux and the Mac here.";
            if (!FfmpegLibraries.TryLoad(out var why)) return why;
            ffmpeg.avdevice_register_all();
            return ffmpeg.av_find_input_format(DeviceFormat) == null
                ? "These FFmpeg libraries have no camera device. Update FFmpeg (Yaparr.FFmpeg ffmpeg-12 or newer)."
                : null;
        }
    }

    /// <summary>The cameras there are now, in the order the system gives them (its default first where it says which). Empty when there are none or cameras are not supported.</summary>
    public static IReadOnlyList<CameraDevice> List()
    {
        if (WhyNotSupported != null) return [];
        if (OperatingSystem.IsMacOS()) return MacList();
        var format = ffmpeg.av_find_input_format(DeviceFormat!);
        AVDeviceInfoList* list = null;
        if (ffmpeg.avdevice_list_input_sources(format, null, null, &list) < 0 || list == null) return [];
        try
        {
            var found = new List<CameraDevice>();
            string shortName = DeviceFormat == "video4linux2" ? "v4l2" : DeviceFormat!;
            for (int i = 0; i < list->nb_devices; i++)
            {
                var device = list->devices[i];
                if (!IsVideo(device)) continue;
                if (DeviceFormat == "avfoundation" && Marshal.PtrToStringUTF8((IntPtr)device->device_description) is { } screen && screen.StartsWith("Capture screen", StringComparison.Ordinal)) continue;   // a Mac lists its screens with its cameras
                string? name = Marshal.PtrToStringUTF8((IntPtr)device->device_name);
                if (string.IsNullOrEmpty(name)) continue;
                string description = Marshal.PtrToStringUTF8((IntPtr)device->device_description) is { Length: > 0 } d ? d : name;
                var camera = new CameraDevice(shortName, name, description);
                if (i == list->default_device) found.Insert(0, camera); else found.Add(camera);
            }
            return found;
        }
        finally { ffmpeg.avdevice_free_list_devices(&list); }
    }

    // FFmpeg's avfoundation cannot list its devices (-78), so a Mac's cameras come from AVFoundation itself.
    internal static IReadOnlyList<string> MacNamesForTest() => OperatingSystem.IsMacOS() ? MacCameras.Names() : [];

    [System.Runtime.Versioning.SupportedOSPlatform("macos")]
    private static IReadOnlyList<CameraDevice> MacList() => MacCameras.Names().Select(name => new CameraDevice("avfoundation", name, name)).ToList();

    // A device that gives pictures (DirectShow lists microphones in the same list); one that does not say is taken to.
    private static bool IsVideo(AVDeviceInfo* device)
    {
        if (device->nb_media_types == 0 || device->media_types == null) return true;
        for (int i = 0; i < device->nb_media_types; i++)
            if (device->media_types[i] == AVMediaType.AVMEDIA_TYPE_VIDEO) return true;
        return false;
    }
}
