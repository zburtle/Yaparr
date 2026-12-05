using Yaparr.Chat;

namespace Yaparr.AppCore;

/// <summary>The words about a person's security key: the lines in their details, and the comparing of security codes.</summary>
public static class PersonSecurityText
{
    public const string Menu = "Compare security code…";
    public const string Match = "They match";
    public const string Unmark = "Remove verified mark";

    /// <summary>The line in a person's details, or null when there is nothing to say.</summary>
    public static string? Title(PersonSecurity security) => security switch
    {
        PersonSecurity.Remembered => "Quantum-safe identity",
        PersonSecurity.Verified => "Quantum-safe identity · verified by you",
        PersonSecurity.Changed => "Security key changed",
        _ => null,
    };

    /// <summary>What the line means, under it.</summary>
    public static string? Detail(PersonSecurity security) => security switch
    {
        PersonSecurity.Remembered => "Their security key is remembered, and you are warned if it changes. You have not checked that it is theirs.",
        PersonSecurity.Verified => "You compared security codes with them and they matched.",
        PersonSecurity.Changed => "They are showing a different key from the one remembered.",
        _ => null,
    };

    public static string Question(string name, string code, bool verified) =>
        $"Security code for you and {name}:\n\n{code}\n\n"
        + (verified
            ? "You marked this as matching."
            : $"Compare it with the one {name} sees under your name, in person or on a call where you know it is them. Say they match only if every digit does.");
}
