using System.Security.Cryptography;

namespace Yaparr.Updates;

/// <summary>The checks an update has to pass before it is run: where it came from, and that what arrived is what was published.</summary>
public static class UpdateVerifier
{
    /// <summary>True for an https address under the repository's own release downloads on GitHub, and nowhere else.</summary>
    public static bool IsTrustedDownload(string? url, string repository)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return false;
        return uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
               && uri.IsDefaultPort
               && uri.UserInfo.Length == 0
               && uri.AbsolutePath.StartsWith($"/{repository}/releases/download/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The script run as root to install a downloaded .deb. The package sits in the user's own folder, where any program running as that
    /// user could swap it between the check and the install. So root copies it into a folder only root can write to, checks the checksum
    /// of that copy, and installs the copy. Arguments: the package, its SHA-256, and the folder for the copy (/var/tmp).
    /// </summary>
    private const string InstallScript = """
        set -e
        dir=$(mktemp -d "$3/yaparr-update.XXXXXX")
        trap 'rm -rf "$dir"' EXIT
        cp -- "$1" "$dir/package.deb"
        chmod 755 "$dir"
        chmod 644 "$dir/package.deb"
        echo "$2  $dir/package.deb" | sha256sum -c --quiet - >/dev/null 2>&1 || { echo "The package does not match its checksum." >&2; exit 3; }
        apt-get install -y --allow-downgrades "$dir/package.deb"
        """;

    /// <summary>
    /// What runs, detached, after the app has asked to be closed for an update on Linux: it waits until the app's process is gone (so no files are
    /// replaced under a running program), runs the installer command it was given, and then starts the app again, with the failure marked for it if
    /// the installer did not succeed. Arguments: the app's process id, the app's program, then the installer command and its arguments. It gives up
    /// without installing anything if the app is still running after thirty seconds.
    /// </summary>
    private const string UpdateRunnerScript = """
        pid=$1; exe=$2; shift 2
        n=0
        while kill -0 "$pid" 2>/dev/null; do
          n=$((n+1))
          [ "$n" -gt 300 ] && exit 4
          sleep 0.1
        done
        if ! "$@"; then YAPARR_UPDATE_FAILED=1; export YAPARR_UPDATE_FAILED; fi
        YAPARR_RESTARTED=1; export YAPARR_RESTARTED
        exec "$exe"
        """;

    public static string LinuxUpdateRunnerScript { get; } = UpdateRunnerScript.Replace("\r", "");

    /// <summary>
    /// What runs, detached, after the app has asked to be closed for an update on a Mac. Arguments: the app's process id, the Yaparr.app that is running, the
    /// downloaded zip and its SHA-256. It waits for the app to end (thirty seconds at most), checks the zip again, unpacks it into a folder of its own, checks
    /// that what came out is a Yaparr.app with an intact signature, swaps it for the old one (put back if the swap fails) and starts the app again, with the
    /// failure marked for it if anything went wrong (the same variables as on Linux).
    /// </summary>
    private const string MacRunnerScript = """
        pid=$1; bundle=$2; zip=$3; sha=$4
        n=0
        while kill -0 "$pid" 2>/dev/null; do
          n=$((n+1))
          [ "$n" -gt 300 ] && exit 4
          sleep 0.1
        done
        ok=0
        work=$(mktemp -d "${TMPDIR:-/tmp}/yaparr-update.XXXXXX") || work=
        if [ -n "$work" ]; then
          have=$(/usr/bin/shasum -a 256 "$zip" 2>/dev/null | cut -d' ' -f1 | tr 'A-F' 'a-f')
          want=$(printf '%s' "$sha" | tr 'A-F' 'a-f')
          if [ -n "$have" ] && [ "$have" = "$want" ] && /usr/bin/ditto -x -k "$zip" "$work" && [ -d "$work/Yaparr.app/Contents/MacOS" ]              && /usr/bin/codesign --verify --deep --strict "$work/Yaparr.app" 2>/dev/null; then
            old="$bundle.old.$$"
            if mv "$bundle" "$old"; then
              if mv "$work/Yaparr.app" "$bundle"; then ok=1; rm -rf "$old"; else mv "$old" "$bundle"; fi
            fi
          fi
          rm -rf "$work"
        fi
        [ "$ok" = 1 ] || { YAPARR_UPDATE_FAILED=1; export YAPARR_UPDATE_FAILED; }
        YAPARR_RESTARTED=1; export YAPARR_RESTARTED
        exec "$bundle/Contents/MacOS/Yaparr.Desktop"
        """;

    public static string MacUpdateRunnerScript { get; } = MacRunnerScript.Replace("\r", "");

    /// <summary>
    /// What runs, detached, after the app has asked to be closed for an update on Windows: it runs the installer with the arguments it was given and waits for it,
    /// and then starts the app again, with the failure marked for it if the installer did not succeed (the same variables as on Linux). Without it an update
    /// would leave the person to find the app again, because a quiet install has no last page with a "Launch Yaparr" box. 0 and 3010 (done, a restart would
    /// finish it, which the installer is told not to do) are success. Parameters: the app's program, the installer's program, and the installer's arguments as
    /// one string.
    /// </summary>
    private const string WindowsRunnerScript = """
        param([string]$App, [string]$Installer, [string]$InstallerArguments)
        $failed = $true
        try {
          $p = Start-Process -FilePath $Installer -ArgumentList $InstallerArguments -Wait -PassThru
          $failed = ($p.ExitCode -ne 0 -and $p.ExitCode -ne 3010)
        } catch { $failed = $true }
        if ($failed) { $env:YAPARR_UPDATE_FAILED = '1' }
        $env:YAPARR_RESTARTED = '1'
        Start-Process -FilePath $App
        """;

    public static string WindowsUpdateRunnerScript { get; } = WindowsRunnerScript.Replace("\r\n", "\n").Replace("\n", "\r\n");

    /// <summary>
    /// What runs, detached, when a copy installed from the MSI updates by moving to Velopack (docs/installer-and-updates.md). It waits until the app's
    /// process is gone (a minute at most), so that the new copy does not hand over to the old one. It checks the installer's checksum again just before
    /// running it, runs it quietly (<c>--silent</c>), and makes sure the new copy is running: Velopack's installer starts it, and if no copy from the new
    /// folder is seen within fifteen seconds this starts it (once, so there are never two). When anything fails, the old copy is started again and told
    /// that the update did not install, and it is still there: the MSI is only removed by the new copy, once it runs. What it does is written to
    /// <c>move-runner.log</c> beside the installer. Parameters: the old process id, the installer, its SHA-256, the old app, the folder Velopack installs
    /// into, and how long to wait for the new copy. (<c>--silent</c> is in the script and not a parameter: PowerShell takes an argument that starts with
    /// "--" as the end of the parameters, so it would not arrive.)
    /// </summary>
    private const string MoveRunnerScript = """
        param([int]$WaitFor, [string]$Setup, [string]$Sha256, [string]$App, [string]$NewRoot, [int]$NewCopySeconds = 15)
        $log = Join-Path (Split-Path -Parent $Setup) 'move-runner.log'
        function Note([string]$text) { try { Add-Content -LiteralPath $log -Value ((Get-Date).ToString('s') + ' ' + $text) } catch { } }
        $deadline = (Get-Date).AddSeconds(60)
        while ((Get-Process -Id $WaitFor -ErrorAction SilentlyContinue) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 100 }
        $failed = $true
        if (Get-Process -Id $WaitFor -ErrorAction SilentlyContinue) { Note 'Yaparr did not close within a minute' }
        else {
          try {
            # .NET, not Get-FileHash: a PowerShell 7 PSModulePath can hide that cmdlet from Windows PowerShell.
            $stream = [System.IO.File]::OpenRead($Setup)
            try { $hash = [System.BitConverter]::ToString([System.Security.Cryptography.SHA256]::Create().ComputeHash($stream)).Replace('-', '') } finally { $stream.Dispose() }
            if ($hash -eq $Sha256) {
              $p = Start-Process -FilePath $Setup -ArgumentList '--silent' -Wait -PassThru
              $failed = ($p.ExitCode -ne 0)
              Note ('the installer ended with ' + $p.ExitCode)
            } else { Note ('the installer does not match its checksum: ' + $hash) }
          } catch { $failed = $true; Note ('could not run the installer: ' + $_) }
        }
        if ($failed) {
          $env:YAPARR_UPDATE_FAILED = '1'
          $env:YAPARR_RESTARTED = '1'
          Start-Process -FilePath $App
          exit 1
        }
        $root = [System.IO.Path]::GetFullPath($NewRoot).TrimEnd('\') + '\'
        $deadline = (Get-Date).AddSeconds($NewCopySeconds)
        do {
          $running = Get-Process -Name 'Yaparr.Desktop' -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($root, [System.StringComparison]::OrdinalIgnoreCase) }
          if ($running) { Note 'the new copy is running'; exit 0 }
          Start-Sleep -Milliseconds 250
        } while ((Get-Date) -lt $deadline)
        $launcher = Join-Path $root 'Yaparr.Desktop.exe'
        if (-not (Test-Path -LiteralPath $launcher)) { $launcher = Join-Path $root 'current\Yaparr.Desktop.exe' }
        Note ('starting the new copy: ' + $launcher)
        try { Start-Process -FilePath $launcher } catch { Note ('could not start the new copy: ' + $_) }
        """;

    public static string WindowsMoveRunnerScript { get; } = MoveRunnerScript.Replace("\r\n", "\n").Replace("\n", "\r\n");

    /// <summary>The arguments for msiexec for a quiet update: a progress bar and no pages to click through, and no restart of the computer.</summary>
    public static string WindowsInstallerArguments(string package) => $"/passive /norestart /i \"{package}\"";

    /// <summary>The script as <c>sh</c> needs it: a source file checked out with Windows line endings must not put carriage returns into it.</summary>
    public static string LinuxInstallScript { get; } = InstallScript.Replace("\r", "");

    /// <summary>True for 64 hexadecimal digits, the form of a SHA-256 checksum.</summary>
    public static bool IsSha256(string? text) => text is { Length: 64 } && text.All(Uri.IsHexDigit);

    /// <summary>Checks a file against the published checksum. A file that does not match is deleted and an exception thrown.</summary>
    public static async Task VerifyAsync(string path, string expectedSha256, CancellationToken ct = default)
    {
        string actual;
        // The file has to be closed again before it can be deleted.
        await using (var file = File.OpenRead(path))
            actual = Convert.ToHexString(await SHA256.HashDataAsync(file, ct).ConfigureAwait(false));
        if (actual.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase)) return;
        File.Delete(path);
        throw new InvalidDataException("The downloaded installer failed its checksum, so it was not used.");
    }

    /// <summary>
    /// Checks a file against the published checksum and keeps it that way: it is opened so that no other program can write to it,
    /// delete it or rename it, and the checksum is taken through that same handle. What is checked is therefore what is read while
    /// the handle stays open. A file that does not match is deleted and an exception thrown. Dispose the result to let go.
    /// </summary>
    public static async Task<FileStream> OpenVerifiedAsync(string path, string expectedSha256, CancellationToken ct = default)
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            var actual = Convert.ToHexString(await SHA256.HashDataAsync(file, ct).ConfigureAwait(false));
            if (actual.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                file.Position = 0;
                return file;
            }
        }
        catch
        {
            await file.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        await file.DisposeAsync().ConfigureAwait(false);
        File.Delete(path);
        throw new InvalidDataException("The downloaded installer failed its checksum, so it was not used.");
    }
}
