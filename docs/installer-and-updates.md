# Installer and updates

[Documentation](README.md)

## Installer

On Windows, install with `Yaparr-<version>-x64-setup.exe` from the [latest release](https://github.com/zburtle/Yaparr/releases/latest) (yaparr.com offers it to Windows visitors). It needs no administrator rights and no clicks, and Yaparr then updates itself in place ([Velopack](#velopack) below). The MSI is still published for those who deploy software with MSIs; a copy installed from it moves over to Velopack with its first update ([Moving from the MSI](#moving-from-the-msi)). On Linux, use the Flatpak or the `.deb` (below).

`.\installer\build.ps1` publishes the desktop app self-contained (no .NET install needed on the target machine) and wraps it in `artifacts\Yaparr-<version>-x64.msi` (about 75 MB) using WiX 5, which is restored as a local dotnet tool. The MSI installs per user to `%LOCALAPPDATA%\Programs\Yaparr` by default with a Start menu shortcut and needs no administrator rights. It is a single file: double-clicking opens a wizard (welcome, install folder, progress, finish with a "Launch Yaparr" checkbox), and `msiexec /i Yaparr-1.0.0-x64.msi /qn` installs it silently. Installing a newer version upgrades in place and uninstalling leaves your chats and identity in `%LOCALAPPDATA%\Yaparr`. Pass `-Version` to set the version; the default is the `Version` in `apps/Yaparr.Desktop/Yaparr.Desktop.csproj`, and releases pass the version worked out from the tag (see [Releases](development.md#releases)). The installer is unsigned, so Windows SmartScreen will warn on first run, and Windows Firewall will ask to allow the app (allow private networks for LAN discovery; allow public for internet peers).

### Velopack

The same build script also makes the app into a [Velopack](https://velopack.io) release, which is how the Windows app will update in place: the update is downloaded and unpacked while the app runs, and a restart of a second or two applies it, with no installer window. `vpk` (Velopack's packing tool) is restored as a local dotnet tool, pinned like WiX. Each release carries:

- `Yaparr-<version>-x64-setup.exe`, Velopack's installer. It installs per user to `%LOCALAPPDATA%\Yaparr.Desktop` (the app itself in `current`, Velopack's `Update.exe` beside it) with a Start menu shortcut, without a wizard; `--silent` installs without any window.
- `Yaparr.Desktop-<version>-full.nupkg`, the whole app, which an installed copy updates from.
- `releases.win.json`, Velopack's list of the release's packages.

All three are in the signed manifest (below). The package id is `Yaparr.Desktop` and not `Yaparr` on purpose: Velopack's uninstall deletes `%LOCALAPPDATA%\<id>` whole, and `%LOCALAPPDATA%\Yaparr` holds your chats and identity. The app calls Velopack at start (`VelopackApp`, the first thing in `Program.Main`) only when Velopack installed it, recognised by `Update.exe` in the folder above the app's: the installer and the updater start the app to run their steps, and elsewhere the call would only write a log of Velopack's own on every start.

A copy Velopack installed updates from the release's Velopack package (`Updater.Velopack.cs`, `MainWindow.UpdateReady.cs`):

1. The check at start, and again every six hours while Yaparr is open (or **Help → Check for updates…**), finds the release as for the MSI, and takes its `-full.nupkg` and `releases.win.json`, both of which must be in the signed manifest.
2. Both are downloaded to the private `update` folder and checked against the manifest. The list must describe exactly that package, with the same SHA-256, or nothing is handed over.
3. Velopack is pointed at that folder (`SimpleFileSource`) and gets the update ready. The copy it keeps in its `packages` folder is checked against the manifest again.
4. A bar says the new version is ready. **Restart now** closes Yaparr the usual way; Velopack's `Update.exe` waits for it to end, swaps `current` and starts the new version, with no window. Left alone, Velopack applies the update the next time Yaparr starts.

The checks do all of this in the background, without asking first; turning off **Look for new versions when Yaparr starts and every few hours** turns them off. While it downloads, the line at the bottom of the window says so, and says so if the download failed (the next check tries again); a check that cannot reach GitHub is only written to the log. From the Help menu the download is shown, and Yaparr asks to restart when it is ready.

The ready bar's ✕ hides it until Yaparr starts again (or a newer version is ready); the Help menu is then marked with a dot and its item reads **Restart to update to …**. If the release has a security fix, the ready bar says so and the security notice steps aside; with the ready bar hidden the notice comes back, and its button restarts into the update. A copy that asks before it updates (the MSI, a .deb) asks once a run about a version, not at every check.

The first start of a newer version, however it was installed, says **Yaparr was updated to …** in the same bar, with **What's new** opening the release's page (the settings keep the version that ran last).

When Velopack installs or updates the app it starts it to finish: Yaparr then registers `yaparr://` links for the current user (pointing at Velopack's launcher in the install folder, which starts whatever version is current), as the MSI did. Before an uninstall it takes them away again, but only if they still start this install.

#### Moving from the MSI

A copy installed from the MSI moves to Velopack with its next update, the usual way: the update dialog, the download, and Yaparr closes. The release's `Yaparr-<version>-x64-setup.exe` is what it downloads, when the signed manifest lists it (otherwise it updates from the MSI as before). Versions from before this only know the MSI: they update to the latest MSI first, and move with the update after that. Then:

1. A small script (`UpdateVerifier.WindowsMoveRunnerScript`) waits for Yaparr to close, so that the new copy does not hand over to the old one.
2. It checks the installer's SHA-256 again and runs it with `--silent`. Velopack installs to `%LOCALAPPDATA%\Yaparr.Desktop` and starts the new copy; if no copy from there is running fifteen seconds later, the script starts it.
3. If anything fails, the old copy is started again and says the update was not installed. Nothing has been removed yet.
4. The new copy, as it starts and before it opens a window, finds the MSI install by its UpgradeCode and removes it quietly (`MsiRemoval`). The MSI's uninstall takes away the Start menu shortcut and the `yaparr://` links, which have the same names as Velopack's, so the shortcut is put back from a copy and the links are registered again. Doing this before there is a window matters: the MSI asks running copies of Yaparr to quit through their windows.
5. The app says once that it now updates itself in place, and that a taskbar pin points at the old install and needs pinning again.

Chats and identity are not touched: they are in `%LOCALAPPDATA%\Yaparr`, which neither install owns. A folder picked in the MSI's wizard is not kept; Velopack always uses its own. Running the Velopack installer by hand over an MSI install does the same last step.

The website offers Velopack's installer to Windows visitors, with the MSI listed right after it.

## Flatpak

Each release also has a Flatpak bundle for 64-bit Intel/AMD and for ARM (`yaparr_<version>_amd64.flatpak` and `yaparr_<version>_arm64.flatpak`). Install one with `flatpak install --user yaparr_<version>_amd64.flatpak` and start it from the menu or with `flatpak run com.yaparr.Yaparr`. The app id is `com.yaparr.Yaparr`.

- It is built by `installer/build-flatpak.sh` from the manifest in `installer/flatpak/`: the self-contained app, plus a small FFmpeg built from source that shares and shows a screen (it copies an X11 screen, encodes VP8 and, on a graphics card, H.264, and decodes both), and the small X11 programs that list monitors and windows (xrandr, xprop, xwininfo), so sharing and watching a screen work without installing anything else. The sound tools (`pactl`, `parec`) and GStreamer (`gst-launch-1.0` with its PipeWire plugin, for Wayland) come from the runtime.
- The sandbox has network access (the DHT, hole punching, port mapping and local discovery all need it), the Wayland socket for the window (and to know the desktop is Wayland, so that sharing uses the portal) with X11 for where there is no Wayland, and PulseAudio (or PipeWire's PulseAudio service) for the microphone and speakers. It cannot see your home folder; pictures are picked through the file dialog.
- Its data is in `~/.var/app/com.yaparr.Yaparr/data/Yaparr`, not `~/.local/share/Yaparr`, so a profile from the `.deb` is not found. Use Settings > Account > Back up profile in the old app and Restore a backup in the new one.
- **Updates come from a hosted repository** at `https://flatpak.yaparr.com` (the `gh-pages` branch of the separate repository [Yaparr.Flatpak](https://github.com/zburtle/Yaparr.Flatpak), served by GitHub Pages), signed with a key whose public half is `installer/flatpak/yaparr-flatpak.gpg`. Install from it with `flatpak install https://flatpak.yaparr.com/com.yaparr.Yaparr.flatpakref`, and `flatpak update` or the software centre keeps it current. A bundle file from a release has the same address built in, so it updates too. The app itself does not check for updates inside a Flatpak; it says so under Help > Check for updates. It does read the signed manifest of the latest release for [security fixes](#security-updates).
- A release signs the bundles and adds them to the repository when the repository secret `FLATPAK_GPG_PRIVATE_KEY` holds the private key; without it the bundles are unsigned and do not update. Adding them to the other repository needs a deploy key with write access to that repository only, kept as the secret `FLATPAK_REPO_DEPLOY_KEY` (a release's token cannot write to another repository). Only the last three versions are kept in the repository. The branch is rewritten as a single commit each time, so it does not grow with history.
- The app's branch in the repository is `stable`; `installer/publish-flatpak-repo.sh` adds builds to the site.
- The `Flatpak build` workflow builds the bundles for a pull request that changes the packaging and when started by hand, installs them and checks that the FFmpeg (its decoders, encoders and screen grabber), the screen-sharing tools and the audio libraries are inside, and captures a virtual screen in the sandbox. A release builds the same bundles and attaches them.

## FFmpeg in the installer

The Windows installer carries the FFmpeg that screen sharing runs (`installer/build.ps1` fetches the pinned build, checks its hash, and puts it in an `ffmpeg` folder next to the app), together with its licence, its note about where the source is and the licences of what is built in. Where the app has no copy, it offers to download the same pinned build. See [Sharing a screen](screen-sharing.md).

## Updates

The desktop app updates itself from this repository's releases, and the download shows a progress bar and can be cancelled. An update is only taken from this repository's release downloads over https, must be listed in the release's signed manifest (below), is downloaded under a `.part` name and only gets its real name after its checksum matches the manifest's, and a mismatch deletes it.

### Signed updates

Each desktop release (Windows, Linux and Mac are released separately, see [Releases](development.md#releases)) carries `update-manifest.json`: the version, and the name, size and SHA-256 of every file of that system that the app installs (the MSI and Velopack files, the `.deb`, the zipped Mac app), signed with ECDSA P-256 and with ML-DSA-65 (`UpdateSignature`). The public key is built into the app. The app installs an update only if both signatures are good, the manifest is for the version being offered and it lists the installer. The checksum GitHub publishes for a file is not used. The MSI and `.deb` themselves are still unsigned, so this protects updates made by the app, not a download made by hand.

**What it protects against.** The private key is a secret of the `release` environment of this repository, and the release workflow signs with it. Someone who can only change a release's files (a leaked token that can edit releases, say) cannot make the app install them. Someone who controls the repository still can: they can merge code, or change a workflow, so that their build is signed or the key is read.

**Setting it up (once).**

1. Make the key: `dotnet run --project tools/Yaparr.ReleaseSign -- keygen ~/yaparr-update.key` (outside the repository, so it cannot be committed; in PowerShell write `$HOME\yaparr-update.key`). The public half, in `yaparr-update.key.pub`, goes into `UpdateSignature.ReleaseKey`.
2. In the repository's settings, make an environment named `release` and allow only `master` to deploy to it.
3. Put the private key there: `gh secret set UPDATE_SIGNING_KEY --env release < ~/yaparr-update.key` (in PowerShell: `Get-Content -Raw $HOME\yaparr-update.key | gh secret set UPDATE_SIGNING_KEY --env release`).
4. Keep a copy somewhere safe, such as a password manager, and delete the file. GitHub cannot show a secret again.

A release without the secret, or with a key that does not belong to the one in the app, fails before anything is tagged.

**One key.** If the private key is lost, installed apps cannot be updated by the app: people have to download the next version, which has a new key built in, by hand. To change a key that is not lost, build the new public key into a release that is still signed with the old one; apps that have not passed through that release need a download by hand. If the key may have been stolen, replace it and say so. A fork that builds with its own `UpdateRepository` has to put its own key in too.

### Security updates

A release can say that older versions have a security problem. In the change that fixes it, raise `SecurityUpdates.Level` by one and make it a `fix:` commit that touches the library, so that both apps are released. The signed manifest of every computer release carries the number it was built with. An app with a lower number shows a notice that stays until it is updated; nothing is switched off.

- The computer app and the phone app read the manifest only when they have found a newer version, and keep the number, so the notice is still there without a network.
- In a Flatpak, which does not otherwise look for updates, the app reads the manifest when it starts, unless "Look for security updates when Yaparr starts" is off.
- The Android app reads the latest release's manifest, which is the Windows release's (the other releases are published as not the latest). A Windows release has to go out for the phone to hear of a fix; "Release all" makes them all.
- The Google Play build never looks, and neither does a version from before this notice.

Apps from before signed updates ignore the manifest, so they update to the first signed release as they always have.

**The update dialog** shows what is in the release as short lines under plain headings (New, Fixed, and so on), in a list that scrolls. `ReleaseNotes` makes them from the text of the GitHub release by dropping the version heading and the issue and commit links that semantic-release adds.

**Between the check and the install.** On Linux the package is copied where only root can write, checked again there and installed from that copy. On Windows the MSI sits in the user's own folder, so just before msiexec is started the file is opened so that no other program can write to it, delete it or rename it, and its checksum is taken again through that same handle (`UpdateVerifier.OpenVerifiedAsync`). The handle is kept until msiexec has the package open itself, asked of the Windows Restart Manager (`FileHolders`), for at most 15 seconds. This closes the gap in which another program of the same user could swap the file after the check. It is not a security boundary: such a program can also change the installed app, which lives in the same user's folder.

## The app is closed before it is replaced

Installing a new version must not replace the files of a running Yaparr (and a Yaparr hidden in the notification area is still running), so every kind of install first makes sure it is closed.

- **Windows, by hand or from the app.** The MSI asks a running Yaparr to quit before it copies files, as an upgrade or an uninstall begins (`util:CloseApplication` in `installer/Package.wxs`, `EndSessionMessage`, ten seconds), and if it is still there the installer's usual "files in use" prompt follows. The request is the one Windows sends a program when a session ends (`WM_QUERYENDSESSION`), which the app takes as a real quit and not as a click on X (`MainWindow.QuitWhenWindowsAsksToEndTheSession`); Avalonia alone answers "yes" and leaves the program running. This was checked by sending that message to a running copy, in front and hidden in the notification area: both end. A plain close message (`WM_CLOSE`) only hides it, which is why the installer does not use it. From the app's own update, msiexec is started and the app quits straight away.
- **Linux `.deb`, by hand.** The package's `preinst` (written by `installer/build-deb.sh`) refuses to install over a running `/opt/yaparr/Yaparr.Desktop` and says to close it first, so `dpkg`, `apt` and the software centre never half-replace a running program.
- **Linux `.deb`, from the app.** The app no longer installs while it runs. It starts a small helper (`UpdateVerifier.LinuxUpdateRunnerScript`) and quits; the helper waits until the app's process is gone (and gives up without installing after thirty seconds), runs the same verified install as before (asking for the password through the desktop), and starts the app again either way, with `YAPARR_UPDATE_FAILED=1` if the install did not succeed, so the new copy says "The update was not installed" (`Program.UpdateFailed`).
- **Any install, any package: a newer copy is started while an older one runs.** A second launch hands over to the running copy as before, and now also tells it its version (a second line, `version 1.2.3`, which a copy that does not know it ignores). A running copy that is older than the one started offers "Restart now" or "Later" (`MainWindow.OfferRestartAsync`).
- **Only one copy per data folder runs.** `ProfileLock` takes a lock on `instance.lock` in the data folder first thing, and the lock goes when the process ends, even if it crashes. A second launch that finds no copy listening yet (the first is still loading, or asking for the app lock passphrase) ends at once, instead of running as a second member with the same identity, which made the others drop and redial it for a minute. A copy started by a restart waits up to 15 seconds for the old one to close. Copies run with `--data` on another folder do not meet.
- **Flatpak.** Flatpak installs updates itself (`flatpak update`, the software centre) and never closes a running app, which carries on with the old files; nothing in the app can stand in the way of that. Instead the app asks the Flatpak portal to tell it when a new version has been installed (`org.freedesktop.portal.Flatpak.UpdateMonitor`, `FlatpakUpdates`) and offers to restart. Restarting inside a sandbox would start the old files again, so the portal starts the latest version in a new sandbox (`Spawn` with the latest-version flag); if it will not, the app closes and says to open it again. Not checked on a real Flatpak install yet (the portal calls follow the portal's documentation); the "newer copy was started" offer above works there too.

What the updater does not cover is listed in the [issues](https://github.com/zburtle/Yaparr/issues?q=is%3Aissue+is%3Aopen+label%3A%22area%3A+security%22).
