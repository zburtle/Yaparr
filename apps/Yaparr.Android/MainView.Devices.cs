using Avalonia.Controls;
using Yaparr.AppCore;
using Yaparr.Identity;

namespace Yaparr.AndroidApp;

// The devices of your account, under You in the settings, and removing a lost one (see ChatNode.RevokeDevice).
public partial class MainView
{
    private void ShowMyDevices()
    {
        MyDeviceList.Children.Clear();
        if (_session?.Node is not { } node) return;
        var removed = node.MyRevokedDevices.Select(d => d.Value).ToHashSet();
        var live = node.MyDevices.ToDictionary(d => d.Id.Value);
        var known = DeviceList.All(_settings).ToDictionary(d => d.Id);
        foreach (var id in live.Keys.Union(known.Keys).Where(id => !removed.Contains(id)))
        {
            var name = known.TryGetValue(id, out var device) ? device.Name : id[..8];
            var state = live.TryGetValue(id, out var here) ? (here.IsThisDevice ? "this phone" : "connected") : DeviceList.SeenText(device?.Seen, DateTimeOffset.UtcNow);
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
            row.Children.Add(new TextBlock { Text = $"{name} · {state}", TextWrapping = Avalonia.Media.TextWrapping.Wrap, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });
            if (live.TryGetValue(id, out var self) && self.IsThisDevice) { MyDeviceList.Children.Add(row); continue; }
            var remove = new Avalonia.Controls.Button { Content = "Remove…" };
            var chosen = id;
            remove.Click += (_, _) => Ask($"Remove {name}?\n\n{DeviceList.RemoveWarning}", "Remove", () =>
            {
                try
                {
                    node.RevokeDevice(new PeerId(chosen));
                    if (DeviceList.Forget(_settings, chosen)) _data.SaveSettings(_settings);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { ListStatus.Text = ex.Message; }
                ShowMyDevices();
                return Task.CompletedTask;
            });
            Grid.SetColumn(remove, 1);
            row.Children.Add(remove);
            MyDeviceList.Children.Add(row);
        }
    }
}
