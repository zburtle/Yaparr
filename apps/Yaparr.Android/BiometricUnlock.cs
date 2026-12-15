using Android.App;
using Android.Content;
using Android.Hardware.Biometrics;
using Android.OS;
using Android.Security.Keystore;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;
using Yaparr.Identity;

namespace Yaparr.AndroidApp;

/// <summary>
/// Opening the app lock with a fingerprint or a face instead of typing. The key that opens the lock (see <see cref="AppLock.ExportKey"/>) is
/// sealed with a key of the phone's keystore that only works right after a biometric check and is lost when a fingerprint or face is added; what
/// is kept in the data folder is that sealed key, useless anywhere else. The passphrase always still works. Android's own prompt is used, so no
/// library and no Google services are needed (Android 10 and up).
/// </summary>
internal static class BiometricUnlock
{
    private const string Alias = "yaparr.applock";
    private const string Transformation = "AES/GCM/NoPadding";

    private static string BlobPath(string directory) => Path.Combine(directory, AppLock.BiometricFileName);

    /// <summary>True when this phone can check a biometric strongly enough, and one is set up on it.</summary>
    public static bool Available(Context context)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(29) || context.GetSystemService(Context.BiometricService) is not BiometricManager manager) return false;
        try
        {
            return OperatingSystem.IsAndroidVersionAtLeast(30)
                ? manager.CanAuthenticate(BiometricStrong) == 0
                : manager.CanAuthenticate() == 0;   // BIOMETRIC_SUCCESS
        }
        catch (Java.Lang.SecurityException) { return false; }   // a phone that refuses to say: no offer
    }

    private const int BiometricStrong = 0xF;   // BiometricManager.Authenticators.BIOMETRIC_STRONG

    /// <summary>True when the biometric unlock is on for this profile.</summary>
    public static bool IsOn(string directory) => File.Exists(BlobPath(directory));

    /// <summary>Takes the biometric unlock away, and the keystore key with it.</summary>
    public static void TurnOff(string directory)
    {
        try { File.Delete(BlobPath(directory)); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        try { var store = KeyStore.GetInstance("AndroidKeyStore")!; store.Load(null); if (store.ContainsAlias(Alias)) store.DeleteEntry(Alias); }
        catch (Exception ex) when (ex is KeyStoreException or Java.IO.IOException or NoSuchAlgorithmException or Java.Security.Cert.CertificateException) { }
    }

    /// <summary>Turns it on: the person touches the sensor once, which also shows that it works. The lock must be open. Returns what to tell them.</summary>
    public static async Task<string> TurnOnAsync(Activity activity, string directory)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(29) || !Available(activity)) return "This phone has no fingerprint or face set up that Yaparr can use.";
        var key = AppLock.ExportKey(directory);
        if (key == null) return "Open Yaparr with its passphrase first.";
        try
        {
            TurnOff(directory);   // always a fresh keystore key, so a new fingerprint added earlier cannot matter
            var cipher = Cipher.GetInstance(Transformation)!;
            cipher.Init(CipherMode.EncryptMode, NewKey());
            var done = await AskAsync(activity, cipher, "Turn on unlocking with your fingerprint or face");
            if (done == null) return "Not turned on.";
            var iv = done.GetIV()!;
            var sealedKey = done.DoFinal(key)!;
            var blob = new byte[1 + iv.Length + sealedKey.Length];
            blob[0] = (byte)iv.Length;
            iv.CopyTo(blob, 1);
            sealedKey.CopyTo(blob, 1 + iv.Length);
            File.WriteAllBytes(BlobPath(directory), blob);
            return "Yaparr now also opens with your fingerprint or face. The passphrase still works.";
        }
        catch (Exception ex) when (ex is GeneralSecurityException or Java.Lang.Exception or IOException)
        {
            TurnOff(directory);
            return "That did not work: " + ex.Message;
        }
        finally { Array.Clear(key); }
    }

    /// <summary>Asks for the biometric and opens the lock with it. Null if it worked, else what to tell the person (empty when they only chose the passphrase).</summary>
    public static async Task<string?> UnlockAsync(Activity activity, string directory)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(29) || !IsOn(directory)) return "";
        try
        {
            var blob = File.ReadAllBytes(BlobPath(directory));
            int n = blob[0];
            var cipher = Cipher.GetInstance(Transformation)!;
            cipher.Init(CipherMode.DecryptMode, LoadKey(), new GCMParameterSpec(128, blob, 1, n));
            var done = await AskAsync(activity, cipher, "Open Yaparr");
            if (done == null) return "";
            var key = done.DoFinal(blob, 1 + n, blob.Length - 1 - n)!;
            try { return AppHost.UnlockWithKey(key) ? null : Lost(directory); }
            finally { Array.Clear(key); }
        }
        catch (KeyPermanentlyInvalidatedException) { return Lost(directory); }
        catch (Exception ex) when (ex is GeneralSecurityException or Java.Lang.Exception or IOException or IndexOutOfRangeException or ArgumentException)
        {
            return Lost(directory);
        }
    }

    // The sealed key cannot be used any more (a fingerprint or face was added, or the phone's screen lock was changed): back to the passphrase.
    private static string Lost(string directory)
    {
        TurnOff(directory);
        return "The fingerprint or face unlock stopped working, as it does when a fingerprint or face is added. Use your passphrase; you can turn it on again in the settings.";
    }

    private static IKey NewKey()
    {
        var generator = KeyGenerator.GetInstance(KeyProperties.KeyAlgorithmAes, "AndroidKeyStore")!;
        var spec = new KeyGenParameterSpec.Builder(Alias, KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt)
            .SetBlockModes(KeyProperties.BlockModeGcm)!
            .SetEncryptionPaddings(KeyProperties.EncryptionPaddingNone)!
            .SetKeySize(256)!
            .SetUserAuthenticationRequired(true)!
            .SetInvalidatedByBiometricEnrollment(true)!;
        if (OperatingSystem.IsAndroidVersionAtLeast(30)) spec.SetUserAuthenticationParameters(0, (int)KeyPropertiesAuthType.BiometricStrong);
        generator.Init(spec.Build());
        return generator.GenerateKey()!;
    }

    private static IKey LoadKey()
    {
        var store = KeyStore.GetInstance("AndroidKeyStore")!;
        store.Load(null);
        return store.GetKey(Alias, null) as IKey ?? throw new UnrecoverableKeyException("The key is gone.");
    }

    // The prompt, with the cipher it unlocks. Null when the person cancelled, chose the passphrase, or it failed for good.
    [System.Runtime.Versioning.SupportedOSPlatform("android29.0")]
    private static Task<Cipher?> AskAsync(Activity activity, Cipher cipher, string title)
    {
        var result = new TaskCompletionSource<Cipher?>();
        var prompt = new BiometricPrompt.Builder(activity)
            .SetTitle(title)!
            .SetNegativeButton("Use the passphrase", activity.MainExecutor!, new Cancelled(result))!
            .Build();
        prompt.Authenticate(new BiometricPrompt.CryptoObject(cipher), new CancellationSignal(), activity.MainExecutor!, new Callback(result));
        return result.Task;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("android29.0")]
    private sealed class Cancelled(TaskCompletionSource<Cipher?> result) : Java.Lang.Object, IDialogInterfaceOnClickListener
    {
        public void OnClick(IDialogInterface? dialog, int which) => result.TrySetResult(null);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("android29.0")]
    private sealed class Callback(TaskCompletionSource<Cipher?> result) : BiometricPrompt.AuthenticationCallback
    {
        public override void OnAuthenticationSucceeded(BiometricPrompt.AuthenticationResult? authResult) => result.TrySetResult(authResult?.CryptoObject?.Cipher);
        public override void OnAuthenticationError(BiometricErrorCode errorCode, Java.Lang.ICharSequence? errString) => result.TrySetResult(null);
    }
}
