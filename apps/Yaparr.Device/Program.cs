using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Yaparr.Device;

// run (the default) | install [--code <code>] | uninstall, each with [--data <folder>]; see docs/headless.md.
var rest = args.ToList();
string? Option(string name)
{
    int at = rest.IndexOf(name);
    if (at < 0 || at + 1 >= rest.Count) return null;
    var value = rest[at + 1];
    rest.RemoveRange(at, 2);
    return value;
}

var directory = Option("--data") ?? (Environment.GetEnvironmentVariable("YAPARR_DATA") is { Length: > 0 } chosen ? chosen : DefaultDirectory());
var code = Option("--code") ?? Environment.GetEnvironmentVariable("YAPARR_LINK_CODE");
bool verbose = rest.Remove("--verbose") || Environment.GetEnvironmentVariable("YAPARR_VERBOSE") is "1" or "true";
var command = rest.Count == 0 ? "run" : rest.Count == 1 ? rest[0] : "";

switch (command)
{
    case "run":
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddWindowsService(o => o.ServiceName = WindowsInstall.ServiceName);
        builder.Services.AddSingleton(new DeviceSettings(directory, code, verbose));
        builder.Services.AddHostedService<DeviceService>();
        await builder.Build().RunAsync();
        return Environment.ExitCode;
    case "install" or "uninstall" when OperatingSystem.IsWindows():
        return command == "install" ? WindowsInstall.Install(directory, code) : WindowsInstall.Uninstall();
    default:
        Console.WriteLine("usage: Yaparr.Device [run] | install [--code <code>] | uninstall   (all with [--data <folder>]; install and uninstall are for Windows)");
        return 2;
}

// The Windows service has its profile where every account's services can have one; anyone else, in their own.
static string DefaultDirectory() => Path.Combine(Environment.GetFolderPath(
    OperatingSystem.IsWindows() ? Environment.SpecialFolder.CommonApplicationData : Environment.SpecialFolder.LocalApplicationData,
    Environment.SpecialFolderOption.Create), "Yaparr.Device");
