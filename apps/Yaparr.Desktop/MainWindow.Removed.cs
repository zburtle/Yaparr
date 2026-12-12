using Yaparr.AppCore;

namespace Yaparr.Desktop;

// Another of your devices removed this one from your account (see ChatNode.RevokeDevice).
public partial class MainWindow
{
    private async void ShowRemovedFromAccount()
    {
        StatusText.Text = DeviceList.RemovedNotice;
        Activate();
        await Dialogs.MessageAsync(this, "This device was removed", DeviceList.RemovedNotice + "\n\nWhat is on it is still here. To use it again, log out (Settings, Devices) and link it as a new device.");
    }
}
