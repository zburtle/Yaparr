# Development

[Documentation](README.md)

## Layout

| Folder | What it is |
|---|---|
| `src/Yaparr` | The library: discovery, transport, chat, voice, media. |
| `src/Yaparr.Screen` | Screen capture, encoding and decoding with FFmpeg. |
| `src/Yaparr.Voice.WebRtc` | `WebRtcVoiceProcessor`: echo cancellation, with RNNoise after it. |
| `src/Yaparr.Voice.Rnnoise` | `RnnoiseDenoiser` and `RnnoiseVoiceProcessor`: RNNoise 0.2 for background noise and judging speech, with its libraries built by `tools/rnnoise`. `NoiseRemover` switches between it and DeepFilterNet3. |
| `src/Yaparr.Voice.DeepFilter` | `DeepFilterDenoiser`: DeepFilterNet3 for advanced noise suppression, with its model and its libraries built by `tools/deepfilter`. |
| `src/Yaparr.AppCore` | What the desktop and Android apps share that has no window in it: the profile folder and settings, read marks, links, picture preparation, voice audio. |
| `apps/Yaparr.Cli` | A command line chat. |
| `apps/Yaparr.Desktop` | The desktop app. |
| `apps/Yaparr.Android` | The Android app (see [android-app.md](android-app.md)); not in `Yaparr.slnx`, so a plain `dotnet build` does not need the Android workload. It has its own workflow, `android.yml`. |
| `tests/Yaparr.Tests` | The tests. |
| `tools` | Network test agent and runner, and the screen sharing demo. |
| `installer` | The Windows builds (Velopack's installer and the MSI), the .deb and the Flatpak. |

## Tests

`dotnet test` runs everything.

For a quick run while editing, leave out the tests that start a node, open a socket or start a process:

```
dotnet test tests/Yaparr.Tests --filter "Category!=Integration"
```

CI runs the suite on several Windows runners (`.github/workflows/test.yml`), so that every test is in exactly one of them: the unit tests (`Category!=Integration`) first, the integration tests in two halves, the tests that run FFmpeg for real on their own, and the classes that run by themselves (`Run=Alone`, for the sake of their timing) split into the voice ones and the rest. A runner is skipped when nothing it depends on changed (an Android-only change runs none of the integration tests, a plugin-only change runs the unit tests and the plugin room tests), and the required checks `test` and `test-alone` count a skipped runner as passed. A test class that is slow and is not in the heavy lists still runs, on the second runner of its kind.

A new test class needs these labels where they apply; `TestTraitsTests` fails and names the class when one is missing:

- `[Trait(TestTraits.Run, TestTraits.Alone)]` beside `[Collection("real-time audio")]` or `[Collection("large room")]`.
- `[Trait(TestTraits.Category, TestTraits.Integration)]` if it starts a node, a socket or a process. The check does not see what product code does further down, so label a class by hand if it reaches the network or FFmpeg that way.

## Debugging the command line

`apps/Yaparr.Cli/Properties/launchSettings.json` has profiles for Visual Studio / Rider
(or `dotnet run --launch-profile "<name>"`): alice/bob/carol in a shared local room,
a "wait for a DM" instance, and one on the real DHT. The local ones pass `--local`, which swaps the DHT for a
temp-directory discovery so instances on one machine find each other in seconds. Start one profile at a time,
e.g. from separate terminals. `--history` keeps each name's group history on disk under the temp directory: run
alice and bob, stop bob, chat as alice, then start bob again to see the `missed` messages arrive.

## Network tests

`tools/` has a headless agent and a tool that runs it on DigitalOcean machines (with simulated NATs, packet loss and failures) and checks the result; see [tools/README.md](../tools/README.md).

## Licence

Everything is GPL-3.0-or-later (see [LICENSE.txt](../LICENSE.txt)), and a contribution is under the same licence. Anything new you depend on has to be compatible with GPL version 3: MIT, BSD, Apache-2.0, LGPL and similar are fine; GPL-2.0-only, proprietary and "non-commercial" licences are not.

## The library as a package

The chat library (`src/Yaparr`) is published as the NuGet package `Yaparr` to GitHub Packages, at `https://nuget.pkg.github.com/zburtle/index.json`. The release workflow runs `.github/workflows/nuget.yml` after it has tagged a release, so every release has a package with the same version. To publish the package for a release that already exists, run the `Publish package` workflow by hand and give it the version without the `v` (for example `1.30.0`); a version already in the feed is skipped.

GitHub Packages asks for a sign-in even to read a public package. To use it from another project, make a personal access token (classic) with `read:packages` and add the feed with it:

```
dotnet nuget add source https://nuget.pkg.github.com/zburtle/index.json --name yaparr --username <your GitHub name> --password <the token> --store-password-in-clear-text
dotnet add package Yaparr
```

The package is the library only (`net10.0`); `Yaparr.Screen`, the apps and the tools are not packaged. It is under the GPL, like everything else here, so a program that uses it has to be GPL-compatible.

## The FFmpeg build

Screen sharing runs a trimmed FFmpeg that has a repository of its own, [Yaparr.FFmpeg](https://github.com/zburtle/Yaparr.FFmpeg): `build.sh` (Windows, run by its `Build` workflow in MSYS2) and `build-linux.sh` (Linux x64 and arm64, on Ubuntu 22.04, so the program runs on any system with glibc 2.35 or newer), each checked by `verify.sh`. A pull request there builds and checks them; running the workflow by hand with a tag such as `ffmpeg-4` publishes the build, its exact source and its licences as a release. Its README has what is in the build, how to change it and how to pin a new one in `FfmpegPackage` here (`Default` for Windows, `LinuxX64` and `LinuxArm64`; a Linux entry stays empty until its release is published, and until then the app tells a Linux user to install `ffmpeg` with the package manager). Builds up to `ffmpeg-3` are releases of this repository, and stay here because Yaparr versions already out download them from these addresses. Nothing GPL or "nonfree" may go into it.

## Releases

There are four releases, each with its own version and its own tags, so that a change to one does not make a release of another, and a build that is late or fails on one does not hold up the others.

- **Windows** (`v1.2.3`): the Velopack installer and update package, the MSI and the Relay service installer. It is also the release that GitHub shows as the latest, and the one that publishes the Relay container image and the library package. Made by `.github/workflows/release-windows.yml`.
- **Linux** (`linux-v1.2.3`): the .deb packages and the Flatpak bundles (which it also adds to the Flatpak repository). Made by `.github/workflows/release-linux.yml`.
- **Mac** (`macos-v1.2.3`): the zipped app for Apple chips and Intel. Made by `.github/workflows/release-macos.yml`.
- **Android** (`android-v1.2.3`): the signed APK, made by `.github/workflows/release-android.yml`. See [the Android app](android-app.md#releases).

Releases are made by hand: run the workflow from the Actions tab (Run workflow, on `master`) when you want to ship, so that everything merged since the last release goes out as one version. Each runs [semantic-release](https://semantic-release.org), which reads the commit messages since the last tag of its own kind. `fix:` makes a patch release, `feat:` a minor one, and a `!` after the type (`feat!:`) or a `BREAKING CHANGE:` footer a major one; `docs:`, `chore:`, `test:`, `ci:` and `refactor:` release nothing. When a release is due, the packages are built with that version, the installers are [signed for the app's updater](installer-and-updates.md#signed-updates), then the tag, the release notes and the downloads are published. A commit with no such prefix is ignored, so use them from now on. Only the Windows release is the latest on GitHub; the others are published as not the latest, so that the signed manifest the other apps read for security fixes is always the Windows one's.

To make all of them at once, run `.github/workflows/release-all.yml` (Release all): it starts the four workflows side by side, each can be switched off with its checkbox, and none waits for another. If one fails (a runner for it that never turns up, say) the others still go out, and the failed one can be run again from its own workflow.

Which release a commit counts for is decided by the files it changed (`.github/release/track-filter.js`): the Android app's folder and its documentation page are only for the Android release; the library (`src/Yaparr`), the shared layer (`src/Yaparr.AppCore`), the other projects that the Android app is built from (history, plugins, screen formats and noise suppression; listed in the filter) and `Directory.Build.props` count for all four; the way a package is built counts only for its own system (`installer/*.ps1` and the WiX files for Windows, `build-deb.sh` and the Flatpak files for Linux, `build-macos.sh` for the Mac); everything else counts for Windows, Linux and the Mac. A commit that changes more than one counts for each. The configurations are `.github/release/windows.json`, `linux.json`, `macos.json` and `android.json`. To see what a release would be without making it, run semantic-release with `--dry-run` and `--extends ./.github/release/<track>.json` from the repository root (it needs a `GITHUB_TOKEN`).

The apps find their own release in the list of the repository's releases by its tag prefix (`Yaparr.Updates.DesktopReleases`, tested), not by what GitHub calls the latest. The Linux and Mac releases count from the last `v` release at the time they were separated: `linux-v1.146.0` and `macos-v1.146.0` were made by hand from `v1.146.0` (`git tag linux-v1.146.0 v1.146.0 && git push origin linux-v1.146.0`; a workflow's token cannot push a tag at an older commit, so the workflows only check that the tag is there), so the version carries on rather than starting at 1.0.0. A Linux `.deb` older than the split looks for `.deb` files in the latest release, which is now the Windows one, so it does not see updates: install the first `linux-v` release by hand once.

### Starting the Android releases

The Android release counts from the last `android-v` tag, and its version code is made from the version (1.36.2 is 1036002), so each release must be newer than the one before. The first one therefore needs a tag that says where the numbering stands: tag the commit of the last package that was released with its version, for example `git tag android-v1.46.0 v1.46.0 && git push origin android-v1.46.0`. Without it the release would start again at 1.0.0, no phone would take it as an update, and the workflow stops with a message saying so.

## Pinned workflow dependencies

Every action in `.github/workflows` is pinned to a full commit hash, with its version in a comment (`uses: actions/checkout@3d3c42e… # v7.0.1`), so a moved or hijacked tag cannot change what runs with the repository's permissions. The release tools (semantic-release and its plugin) are installed from `.github/release/package-lock.json` with `npm ci`, which checks the hash of every package. Dependabot raises weekly pull requests for both, and for a new action use the hash of its release, not the tag.

Pull requests are squash-merged, so the pull request title becomes the commit on `master`. A check fails a title that is not a conventional commit, such as `fix: ...` or `feat: ...`.

## Keeping the apps short

A setting in either app says what it does in one line. Anything longer goes in a guide in `docs/guides`, and the setting gets a "Learn more about …" link: `LearnMoreLink` on the desktop, a `TextBlock` with a `Tag` and `Tapped="LearnMoreTapped"` on Android. Both ask `Guides.Url(topic)` (`src/Yaparr.AppCore/Guides.cs`) for the address, which is a page of yaparr.com/learn. `GuidesTests` checks that every topic points at a guide and a heading that exist here. The website keeps its own copy of the guides (the Yaparr.Web repository, `node scripts/sync-learn.mjs ../Yaparr/docs/guides`), so after changing a guide or a heading, run that there and commit it, or the link goes nowhere. Warnings in a confirmation (what a ban or a backup means, why a Sync key cannot be recovered) stay in the app.
