namespace Yaparr.Tests;

// The Windows app hands its start to Velopack only when Velopack installed it: the app in "current", Velopack's Update.exe in the folder above.
public class VelopackInstallTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "yaparr-velopack-" + Guid.NewGuid().ToString("N"));

    public VelopackInstallTests() => Directory.CreateDirectory(Path.Combine(_root, "current"));

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void The_app_in_current_with_Update_exe_above_is_a_Velopack_install()
    {
        File.WriteAllBytes(Path.Combine(_root, "Update.exe"), []);
        Assert.True(Desktop.Program.IsVelopackLayout(Path.Combine(_root, "current") + Path.DirectorySeparatorChar));
        Assert.True(Desktop.Program.IsVelopackLayout(Path.Combine(_root, "current")));
    }

    [Fact]
    public void Without_Update_exe_it_is_not()
    {
        Assert.False(Desktop.Program.IsVelopackLayout(Path.Combine(_root, "current")));
    }

    [Fact]
    public void An_MSI_install_is_not()
    {
        // %LocalAppData%\Programs\Yaparr, even with an Update.exe of something else beside it.
        var msi = Path.Combine(_root, "Programs", "Yaparr");
        Directory.CreateDirectory(msi);
        File.WriteAllBytes(Path.Combine(_root, "Programs", "Update.exe"), []);
        Assert.False(Desktop.Program.IsVelopackLayout(msi));
    }
}
