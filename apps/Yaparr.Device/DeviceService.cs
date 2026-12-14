using Microsoft.Extensions.Hosting;
using Yaparr.AppCore;
using Yaparr.Identity;

namespace Yaparr.Device;

internal sealed record DeviceSettings(string Directory, string? Code, bool Verbose);

/// <summary>Links the device if it is not, then keeps it running until the service or the container is stopped.</summary>
internal sealed class DeviceService(DeviceSettings settings) : BackgroundService
{
    private const long MaxLogBytes = 5 * 1024 * 1024;
    private readonly object _logGate = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        try
        {
            var data = new AppData(settings.Directory);
            // On Linux the keys are sealed with the system keyring where there is one; without it they are readable by this user only.
            SecretStore.StartKeyring(data.Directory, Say);
            Action<string> log = settings.Verbose ? Say : Keep;
            await HeadlessDevice.EnsureLinkedAsync(data, settings.Code, Say, log, ct: stoppingToken);

            using var device = new HeadlessDevice(data, log);
            device.Node.PeerConnected += p => Say($"{p.DisplayName} connected");
            device.Node.PeerDisconnected += p => Say($"{p.DisplayName} disconnected");
            device.Node.RemovedFromAccount += () => Say(DeviceList.RemovedNotice);
            // Removed: nothing to do, and stopping would only have it started again.
            if (device.IsRemoved) Say(DeviceList.RemovedNotice);
            else
            {
                await device.StartAsync();
                Say($"Running as {device.Node.DisplayName} (profile in {data.Directory}).");
            }
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Say("Stopping: " + ex.Message);
            // A failure exit, so that the service manager or Docker starts it again.
            Environment.Exit(1);
        }
    }

    // To the console (docker logs) and to the log file.
    private void Say(string line)
    {
        Console.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}");
        Keep(line);
    }

    // To the log file only, which a Windows service has nothing else than: logs/device.log in the profile, with one older file beside it.
    private void Keep(string line)
    {
        try
        {
            lock (_logGate)
            {
                var folder = Directory.CreateDirectory(Path.Combine(settings.Directory, "logs")).FullName;
                var file = Path.Combine(folder, "device.log");
                if (File.Exists(file) && new FileInfo(file).Length > MaxLogBytes) File.Move(file, file + ".old", overwrite: true);
                File.AppendAllText(file, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}{Environment.NewLine}");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
