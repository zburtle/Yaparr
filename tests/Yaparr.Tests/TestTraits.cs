namespace Yaparr.Tests;

/// <summary>
/// The labels test classes carry, for <c>dotnet test --filter</c>. Both go on the class; <see cref="TestTraitsTests"/> fails when one is missing.
/// </summary>
internal static class TestTraits
{
    /// <summary>
    /// <c>Run=Alone</c>: the class is in a collection that runs by itself. CI runs these on a runner of their own
    /// (<c>--filter "Run=Alone"</c>) and everything else on another (<c>--filter "Run!=Alone"</c>), so every test is in exactly one of the two.
    /// </summary>
    public const string Run = "Run", Alone = "Alone";

    /// <summary>
    /// <c>Category=Integration</c>: the class starts a node, opens a socket or starts a process.
    /// <c>--filter "Category!=Integration"</c> leaves these out, for a quick run while editing.
    /// </summary>
    public const string Category = "Category", Integration = "Integration";
}
