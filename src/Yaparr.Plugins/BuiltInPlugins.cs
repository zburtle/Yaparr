using Yaparr.Chat;

namespace Yaparr.Plugins;

/// <summary>The plugins that come with the app.</summary>
public static class BuiltInPlugins
{
    /// <summary>Adds them to a node, so that its rooms can start and play them.</summary>
    public static void Register(ChatNode node)
    {
        node.Plugins.Register(ScriptActivityPlugin.Chess());
        node.Plugins.Register(ScriptActivityPlugin.Scrabble());
        node.Plugins.Register(ScriptActivityPlugin.Whiteboard());
    }
}
