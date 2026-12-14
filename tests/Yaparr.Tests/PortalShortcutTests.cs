using System.Diagnostics;
using Avalonia.Input;
using Yaparr.Desktop;

namespace Yaparr.Tests;

/// <summary>
/// Push-to-talk's key from the desktop (<see cref="PortalShortcut"/>), against a stand-in GlobalShortcuts portal on a session bus of the test's own.
/// It needs Linux, dbus-daemon and Python's dbus and gi modules, and does nothing without them.
/// </summary>
[Trait(TestTraits.Category, TestTraits.Integration)]
public class PortalShortcutTests(Xunit.Abstractions.ITestOutputHelper output)
{
    // Answers as xdg-desktop-portal does. A key asked for as F12 is turned down, as by a person saying no; any other is given, and "pressed" just after.
    private const string Portal = """
        import dbus, dbus.lowlevel, dbus.service
        from dbus.mainloop.glib import DBusGMainLoop
        from gi.repository import GLib

        DBusGMainLoop(set_as_default=True)
        bus = dbus.SessionBus()
        PATH = '/org/freedesktop/portal/desktop'
        SHORTCUTS = 'org.freedesktop.portal.GlobalShortcuts'
        registered = []

        def signal(to, path, interface, member, signature, *args):
            message = dbus.lowlevel.SignalMessage(path, interface, member)
            message.set_destination(to)
            message.append(*args, signature=signature)
            bus.send_message(message)

        def answer(sender, token, code, results):
            path = '%s/request/%s/%s' % (PATH, sender[1:].replace('.', '_'), token)
            def send():
                signal(sender, path, 'org.freedesktop.portal.Request', 'Response', 'ua{sv}', dbus.UInt32(code), dbus.Dictionary(results, signature='sv'))
                return False
            GLib.timeout_add(50, send)
            return dbus.ObjectPath(path)

        class Desktop(dbus.service.Object):
            @dbus.service.method('org.freedesktop.host.portal.Registry', in_signature='sa{sv}')
            def Register(self, app_id, options):
                registered.append(str(app_id))

            @dbus.service.method(SHORTCUTS, in_signature='a{sv}', out_signature='o', sender_keyword='sender')
            def CreateSession(self, options, sender):
                session = '%s/session/x/%s' % (PATH, options['session_handle_token'])
                return answer(sender, options['handle_token'], 0, {'session_handle': dbus.String(session)})

            @dbus.service.method(SHORTCUTS, in_signature='oa(sa{sv})sa{sv}', out_signature='o', sender_keyword='sender')
            def BindShortcuts(self, session, shortcuts, parent, options, sender):
                name, about = shortcuts[0]
                wanted = str(about.get('preferred_trigger', 'nothing'))
                if wanted == 'F12':
                    return answer(sender, options['handle_token'], 1, {})
                said = 'Press %s (%s, asked by %s)' % (wanted, name, ','.join(registered))
                given = dbus.Array([dbus.Struct((name, dbus.Dictionary({'description': about['description'], 'trigger_description': said}, signature='sv')), signature='sa{sv}')], signature='(sa{sv})')
                def press(member, delay, of):
                    def send():
                        signal(sender, PATH, SHORTCUTS, member, 'osta{sv}', dbus.ObjectPath(of), name, dbus.UInt64(1), dbus.Dictionary({}, signature='sv'))
                        return False
                    GLib.timeout_add(delay, send)
                press('Activated', 300, PATH + '/session/x/someone_else')
                press('Activated', 400, str(session))
                press('Deactivated', 500, str(session))
                return answer(sender, options['handle_token'], 0, {'shortcuts': given})

        name = dbus.service.BusName('org.freedesktop.portal.Desktop', bus)
        desktop = Desktop(bus, PATH)
        print('ready', flush=True)
        GLib.MainLoop().run()
        """;

    [Fact]
    public async Task The_desktop_is_asked_for_the_key_and_says_when_it_goes_down_and_up()
    {
        using var desktop = await StandInDesktop.StartAsync(output);
        if (desktop == null) return;
        var heard = new System.Collections.Concurrent.ConcurrentQueue<bool>();

        using var shortcut = await PortalShortcut.StartAsync(Key.F8, heard.Enqueue, output.WriteLine, desktop.Address, desktop.Patience);

        Assert.NotNull(shortcut);
        Assert.Equal("Press F8 (push-to-talk-f8, asked by yaparr)", shortcut!.Trigger);
        await TestUtil.WaitFor(() => heard.Count >= 2, 5_000);
        Assert.Equal(new[] { true, false }, heard.ToArray());   // once: what was pressed in another session is not ours
    }

    [Fact]
    public async Task A_key_the_person_turns_down_gives_nothing()
    {
        using var desktop = await StandInDesktop.StartAsync(output);
        if (desktop == null) return;

        Assert.Null(await PortalShortcut.StartAsync(Key.F12, _ => { }, output.WriteLine, desktop.Address, desktop.Patience));
        Assert.False(desktop.Patience.IsCancellationRequested, "it was refused, not left unanswered");
    }

    [Theory]
    [InlineData(Key.V, "v")]
    [InlineData(Key.D5, "5")]
    [InlineData(Key.F13, "F13")]
    [InlineData(Key.RightCtrl, "Control_R")]
    [InlineData(Key.OemTilde, "grave")]
    [InlineData(Key.OemPlus, null)]
    public void Keys_are_named_as_the_shortcuts_specification_names_them(Key key, string? expected)
        => Assert.Equal(expected, PortalShortcut.PreferredTrigger(key));

    private sealed class StandInDesktop(Process bus, Process portal, string address, Xunit.Abstractions.ITestOutputHelper output) : IDisposable
    {
        public string Address => address;

        /// <summary>Gives up, so that a stand-in that does not answer fails the test instead of holding it.</summary>
        public CancellationToken Patience { get; } = new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token;

        public static async Task<StandInDesktop?> StartAsync(Xunit.Abstractions.ITestOutputHelper output)
        {
            if (!OperatingSystem.IsLinux()) return null;
            Process? bus = null, portal = null;
            try
            {
                bus = Start("dbus-daemon", ["--session", "--print-address", "--nofork"]);
                var address = await bus.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
                portal = Start("python3", ["-c", Portal], address);
                if (await portal.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)) == "ready") return new StandInDesktop(bus, portal, address!, output);
                output.WriteLine("not run: " + await portal.StandardError.ReadToEndAsync());
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or TimeoutException) { output.WriteLine("not run: " + ex.Message); }
            Stop(portal);
            Stop(bus);
            return null;
        }

        private static Process Start(string program, string[] args, string? busAddress = null)
        {
            var start = new ProcessStartInfo(program, args) { RedirectStandardOutput = true, RedirectStandardError = true };
            if (busAddress != null) start.Environment["DBUS_SESSION_BUS_ADDRESS"] = busAddress;
            return Process.Start(start)!;
        }

        private static void Stop(Process? process)
        {
            try { process?.Kill(); }
            catch (InvalidOperationException) { }
            process?.Dispose();
        }

        public void Dispose()
        {
            try { portal.Kill(); output.WriteLine(portal.StandardError.ReadToEnd()); }
            catch (InvalidOperationException) { }
            Stop(portal);
            Stop(bus);
        }
    }
}
