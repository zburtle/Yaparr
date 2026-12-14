namespace Yaparr.AppCore;

/// <summary>What the person is told when the app cannot start, in place of closing without a word.</summary>
public static class StartupFailure
{
    /// <summary>The message for <paramref name="error"/>, and what to try. A problem with the history database also has it looked over at the next start.</summary>
    public static string Describe(Exception error, string dataDirectory)
    {
        var inner = error;
        while (inner is AggregateException or System.Reflection.TargetInvocationException or TypeInitializationException && inner.InnerException != null) inner = inner.InnerException;

        if (inner is Yaparr.Identity.KeyringUnavailableException)
            return $"Your Yaparr files are protected by this computer's keyring, and it could not be opened: {inner.Message}\n\nStart Yaparr again and unlock the keyring if you are asked to (signing out of the computer and in again usually unlocks it). " +
                   $"Do not delete the folder below: it holds your account. If the keyring has been reset, the folder can no longer be opened; move it elsewhere and restore a backup or link this device again.\n\n{dataDirectory}";
        if (inner is Yaparr.Identity.SealedFilesUnreadableException)
            return $"{inner.Message}\n\nNothing has been changed. If your password was reset, putting the old one back often lets Windows open them again. " +
                   $"Otherwise move the folder below somewhere else (do not delete it), start Yaparr again, and restore a backup or link this device to your account again.\n\n{dataDirectory}";
        if (inner is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: not 13 })
        {
            ProfileCheck.WantHistoryCheck(dataDirectory);
            return $"Yaparr could not read your message history: {inner.Message}\n\nStart Yaparr again: the history is checked and repaired when it starts.";
        }
        if (inner is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            return $"Yaparr could not read or write one of its files: {inner.Message}\n\nCheck that the disk is not full, that you may write to the folder below, and that no other program is holding its files. Then start Yaparr again.\n\n{dataDirectory}";
        return $"Something went wrong while Yaparr was starting: {inner.Message}\n\nStart Yaparr again. If this keeps happening, the log in the folder below says more. Do not delete the folder: it holds your account.\n\n{dataDirectory}";
    }
}
