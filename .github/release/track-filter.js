// A release track: semantic-release that looks only at the commits that concern one product of this repository.
//
// Yaparr is one repository with four things that are released on their own: the Windows app (MSI, Velopack), the Linux app (.deb, Flatpak), the Mac
// app and the Android app (APK). Each has its own version and its own tags, so that one that cannot be built (a runner that never turns up) does not
// hold up the others. Without this, a commit that only changes the Android app would make a new Windows release, and the other way round. The track
// decides which commits count by the files each one changed:
//
//   android  the Android app, the library and the other projects it is built from, and its page in the documentation
//   windows, linux, macos  everything except what is only for the Android app or only for one of the other systems
//
// A commit that changes more than one counts for each of them. A commit that counts for neither (a change to the website, say) makes no release.
//
// It stands in for the commit analyser and the release notes generator, which it runs on the commits that count. Use it first in "plugins":
//   ["./.github/release/track-filter.js", { "track": "android" }]

const { execFileSync } = require('node:child_process');
const commitAnalyzer = require('@semantic-release/commit-analyzer');
const notesGenerator = require('@semantic-release/release-notes-generator');

// Only for the Android app.
const ANDROID_ONLY = [/^apps\/Yaparr\.Android\//, /^docs\/android-app\.md$/];
// Only for one of the computer systems: how its package is built.
const SYSTEM_ONLY = {
  windows: [/^installer\/[^/]+\.(ps1|wxs)$/, /^src\/Yaparr\.WindowsToast\//, /^\.github\/release\/windows\.json$/],
  linux: [/^installer\/build-(deb|flatpak)\.sh$/, /^installer\/publish-flatpak-repo\.sh$/, /^installer\/flatpak\//, /^\.github\/release\/linux\.json$/],
  macos: [/^installer\/build-macos\.sh$/, /^docs\/macos-parity\.md$/, /^\.github\/release\/macos\.json$/],
};
// What the Android app is built from, besides its own folder: the projects it references, directly or through another one, and the files it packages.
// Add a project here when Yaparr.Android.csproj starts to use it, or a change to it alone makes no Android release.
const ANDROID_USES = [/^src\/Yaparr(\.(AppCore|History\.Sqlite|Plugins|Plugins\.Avalonia|Screen|Voice\.DeepFilter|Voice\.Rnnoise))?\//,
  /^apps\/Yaparr\.Desktop\/yaparr\.release\.json$/, /^Directory\.Build\.props$/, /^\.github\/release\/android\.json$/];

function filesOf(hash) {
  // -m: for a merge commit, the files against each parent; --root: a first commit has no parent.
  return execFileSync('git', ['diff-tree', '--no-commit-id', '--name-only', '-r', '-m', '--root', hash], { encoding: 'utf8' })
    .split('\n')
    .map(line => line.trim())
    .filter(Boolean);
}

function concerns(track, files) {
  const androidOnly = file => ANDROID_ONLY.some(pattern => pattern.test(file));
  if (track === 'android') return files.some(file => androidOnly(file) || ANDROID_USES.some(pattern => pattern.test(file)));
  if (SYSTEM_ONLY[track]) {
    const ofAnotherSystem = file => Object.entries(SYSTEM_ONLY).some(([system, patterns]) => system !== track && patterns.some(pattern => pattern.test(file)));
    return files.some(file => !androidOnly(file) && !ofAnotherSystem(file));
  }
  throw new Error(`Unknown release track "${track}"; use "android", "windows", "linux" or "macos".`);
}

function onlyThisTrack(pluginConfig, context) {
  const commits = context.commits.filter(commit => concerns(pluginConfig.track, filesOf(commit.hash)));
  context.logger.log(`Release track "${pluginConfig.track}": ${commits.length} of ${context.commits.length} commits concern it.`);
  return { ...context, commits };
}

module.exports = {
  analyzeCommits: (pluginConfig, context) => commitAnalyzer.analyzeCommits(pluginConfig, onlyThisTrack(pluginConfig, context)),
  generateNotes: (pluginConfig, context) => notesGenerator.generateNotes(pluginConfig, onlyThisTrack(pluginConfig, context)),
  // Exported for the test below.
  concerns,
};
