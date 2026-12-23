using Avalonia.Controls;
using Yaparr.AppCore;
using Yaparr.Chat;
using Button = Avalonia.Controls.Button;
using CheckBox = Avalonia.Controls.CheckBox;

namespace Yaparr.AndroidApp;

// Replacing a room's key, which its owner does to lock someone out: the people to give the new one to are ticked in the same sheet the chat menu uses.
public partial class MainView
{
    private void ShowReplaceRoomKey(Chat chat)
    {
        if (_session is not { } session || chat.Room is not { MyRole: RoomRole.Owner } room) return;
        var people = room.RotationCandidates;
        if (people.Count == 0)
        {
            Ask(RoomKeyReplacement.NobodyElse, "Replace", () => { ReplaceRoomKey(session, chat, people); return Task.CompletedTask; });
            return;
        }

        ActionTitle.Text = RoomKeyReplacement.Title;
        ActionList.Children.Clear();
        ActionList.Children.Add(new TextBlock { Text = RoomKeyReplacement.Explanation, TextWrapping = Avalonia.Media.TextWrapping.Wrap, FontSize = 14, Margin = new Avalonia.Thickness(16, 0, 16, 8) });
        var boxes = new List<CheckBox>();
        foreach (var person in people)
        {
            var box = new CheckBox { Content = new TextBlock { Text = RoomKeyReplacement.Row(person), TextWrapping = Avalonia.Media.TextWrapping.Wrap }, IsChecked = !person.LeftOut, FontSize = 16, MinHeight = 48, Margin = new Avalonia.Thickness(16, 0) };
            boxes.Add(box);
            ActionList.Children.Add(box);
        }
        var replace = new Button { Content = "Replace the key", Classes = { "primary" }, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch, HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center, MinHeight = 48, Margin = new Avalonia.Thickness(16, 8) };
        replace.Click += (_, _) =>
        {
            ActionPanel.IsVisible = false;
            ReplaceRoomKey(session, chat, people.Where((_, i) => boxes[i].IsChecked == true).ToList());
        };
        ActionList.Children.Add(replace);
        ActionPanel.IsVisible = true;
    }

    private void ReplaceRoomKey(Session session, Chat chat, IReadOnlyList<RotationCandidate> people)
    {
        try
        {
            session.ReplaceRoomKey(chat, people.Select(p => p.Account).ToList());
            ShowChatNote(chat, $"New key for {people.Count} {(people.Count == 1 ? "person" : "people")}. Use \"Copy invite\" for anyone new.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { ShowChatNote(chat, ex.Message); }
    }
}
