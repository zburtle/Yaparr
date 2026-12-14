using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Yaparr.AppCore;
using Yaparr.Relay;

// run (the default) | set-code <code>, each with [--data <folder>]; see docs/headless.md. The Windows installer (installer/Relay.wxs) uses set-code.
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
var command = rest.Count == 0 ? "run" : rest[0];

switch (command)
{
    case "run" when rest.Count <= 1:
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddWindowsService(o => o.ServiceName = "YaparrRelay");     // as installer/Relay.wxs names it
        builder.Services.AddSingleton(new RelaySettings(directory, code, verbose));
        builder.Services.AddHostedService<RelayService>();
        await builder.Build().RunAsync();
        return Environment.ExitCode;
    case "set-code" when rest.Count == 2:
        // Left where a device that is not linked yet looks for it; one that is linked has no use for it.
        // Only the file is written: the installer runs this as SYSTEM, and opening the profile would seal its keys to whoever opens it, which
        // the service could then not read.
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, HeadlessDevice.CodeFile), rest[1].Trim());
        return 0;
    default:
        Console.WriteLine("usage: Yaparr.Relay [run] | set-code <code>   (both with [--data <folder>])");
        return 2;
}

// The Windows service has its profile where every account's services can have one; anyone else, in their own.
static string DefaultDirectory() => Path.Combine(Environment.GetFolderPath(
    OperatingSystem.IsWindows() ? Environment.SpecialFolder.CommonApplicationData : Environment.SpecialFolder.LocalApplicationData,
    Environment.SpecialFolderOption.Create), "Yaparr.Relay");
