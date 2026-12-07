using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Yaparr.Desktop;

// The last step of moving a copy from the MSI to Velopack (docs/installer-and-updates.md): once the copy Velopack installed runs, the MSI install is
// removed. Only then, so that a move that fails leaves the old copy where it was. Chats and identity stay: they are in %LocalAppData%\Yaparr, which
// neither install owns.
//
// It runs first thing at start, before there is a window. The MSI asks every running Yaparr.Desktop.exe to quit as an uninstall begins
// (util:CloseApplication in installer/Package.wxs), and it asks through windows: with none yet, this copy is not asked.
[SupportedOSPlatform("windows")]
internal static class MsiRemoval
{
    /// <summary>The MSI's UpgradeCode (installer/Package.wxs), the same for every version.</summary>
    internal const string UpgradeCode = "{80FFEB1D-8F5E-4901-A554-8D837F3882F1}";

    /// <summary>Set when this start removed the MSI install, so the app can say what that changes.</summary>
    public static bool Removed { get; private set; }

    /// <summary>The product codes of installed versions of Yaparr's MSI, for this user or the machine.</summary>
    internal static IReadOnlyList<string> InstalledProducts()
    {
        var found = new List<string>();
        try
        {
            for (uint i = 0; ; i++)
            {
                var product = new StringBuilder(39);
                var result = MsiEnumRelatedProducts(UpgradeCode, 0, i, product);
                if (result != 0) break; // ERROR_NO_MORE_ITEMS (259), or anything else: nothing more to find
                found.Add(product.ToString());
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
        return found;
    }

    /// <summary>
    /// Removes the MSI install if there is one. The MSI's uninstall takes away the Start menu shortcut and the yaparr:// links it made, which have
    /// the same names as the ones Velopack's install made: so the shortcut is put back from a copy, and the links are registered again.
    /// </summary>
    public static void RemoveIfInstalled(Action<string> log)
    {
        var products = InstalledProducts();
        if (products.Count == 0) return;

        var shortcut = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Yaparr.lnk");
        byte[]? kept = null;
        try { if (File.Exists(shortcut)) kept = File.ReadAllBytes(shortcut); } catch (IOException) { } catch (UnauthorizedAccessException) { }

        foreach (var product in products)
        {
            log($"update: removing the MSI install {product}, now that Velopack's is running");
            try
            {
                using var msiexec = Process.Start(new ProcessStartInfo("msiexec.exe") { UseShellExecute = false, CreateNoWindow = true, ArgumentList = { "/x", product, "/qn", "/norestart" } });
                if (msiexec == null) continue;
                if (!msiexec.WaitForExit(TimeSpan.FromMinutes(2))) { log("update: removing the MSI install is taking long; carrying on"); continue; }
                // 0 done, 3010 done but a restart would finish it.
                if (msiexec.ExitCode is 0 or 3010) Removed = true;
                else log($"update: removing the MSI install ended with {msiexec.ExitCode}");
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { log("update: could not remove the MSI install: " + ex.Message); }
        }

        try { if (kept != null && !File.Exists(shortcut)) File.WriteAllBytes(shortcut, kept); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log("update: could not put the Start menu shortcut back: " + ex.Message); }
        VelopackHooks.RegisterLinks();
    }

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiEnumRelatedProducts(string lpUpgradeCode, uint dwReserved, uint iProductIndex, StringBuilder lpProductBuf);
}
