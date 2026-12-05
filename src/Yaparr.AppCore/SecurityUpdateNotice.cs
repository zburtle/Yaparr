namespace Yaparr.AppCore;

/// <summary>The words of the notice that stays while this version is missing a security fix.</summary>
public static class SecurityUpdateNotice
{
    public const string Text = "A newer version of Yaparr fixes a security problem. Update as soon as you can.";

    public const string FlatpakText = Text + " Use your software centre, or run \"flatpak update\".";
}
