# Updates

An update is downloaded from Yaparr's releases on GitHub, which sees your device's address, and is checked against the checksum published with it before it is used.

On Android, you are asked to confirm before it is installed, and Android only accepts a package signed with the same key as the app.

On Windows, the new version is downloaded while you use Yaparr, and a bar says when it is ready. **Restart now** applies it in a second or two; otherwise it is applied the next time Yaparr opens. A copy installed from the MSI asks first, and moves to the installer that updates in place with that update. With the `.deb` on Linux, Yaparr is closed and replaced when you accept; the Flatpak is updated with the rest of your software.

Turn **Look for updates when Yaparr opens** off and nothing is contacted until you choose **Check for updates**. See [Installer and updates](../installer-and-updates.md) for how it is built.
