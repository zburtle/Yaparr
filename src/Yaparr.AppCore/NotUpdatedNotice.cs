using Yaparr.Chat;

namespace Yaparr.AppCore;

/// <summary>The words of the warning over a chat in which someone has not updated.</summary>
public static class NotUpdatedNotice
{
    /// <summary>The warning, or null when there is nothing to warn of.</summary>
    public static string? Text(NotUpdated who)
    {
        if (!who.Any) return null;
        var names = new List<string>();
        if (who.OwnDevice) names.Add("Your other device");
        names.AddRange(who.People);
        var list = names.Count switch
        {
            1 => names[0],
            2 => $"{names[0]} and {names[1]}",
            _ => $"{names[0]}, {names[1]} and {names.Count - 2} other{(names.Count == 3 ? "" : "s")}",
        };
        if (who.Refused)
            return $"{list} {(names.Count == 1 ? "hasn't" : "haven't")} updated Yaparr, so you aren't connected to {(names.Count == 1 && !who.OwnDevice ? "them" : "those devices")}. "
                + "Ask for an update, or turn off \"Only connect with post-quantum encryption\" in the settings.";
        return $"{list} {(names.Count == 1 ? "hasn't" : "haven't")} updated Yaparr, so this chat may not be secure. "
            + "Messages are encrypted but use an inferior method.";
    }
}
