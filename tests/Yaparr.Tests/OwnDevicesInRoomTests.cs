using System.Buffers.Binary;
using System.Collections.Concurrent;
using Yaparr.Chat;
using Yaparr.Discovery;
using Yaparr.Identity;

namespace Yaparr.Tests;

// Your other devices in a room are you, not other members: they do not show as typing, they do not count as people a message
// was delivered to, and what one of them added to the room the others may change as their own.
[Trait(TestTraits.Category, TestTraits.Integration)]
public class OwnDevicesInRoomTests
{
    private sealed class Setup : IDisposable
    {
        public readonly InMemoryDiscoveryHub Hub = new();
        public readonly PeerIdentity DesktopId = PeerIdentity.Generate();
        public PeerIdentity LaptopId = null!;
        public ChatNode Desktop = null!, Laptop = null!, Friend = null!;
        public ChatRoom OnDesktop = null!, OnLaptop = null!, OnFriend = null!;

        public static async Task<Setup> StartAsync()
        {
            var s = new Setup();
            s.LaptopId = s.DesktopId.CreateDevice();
            s.Desktop = TestUtil.NewNode(s.Hub, "zach", identity: s.DesktopId);
            s.Laptop = TestUtil.NewNode(s.Hub, "zach", identity: s.LaptopId);
            s.Friend = TestUtil.NewNode(s.Hub, "bob");
            s.OnDesktop = await s.Desktop.JoinRoomAsync("lobby");
            s.OnLaptop = await s.Laptop.JoinRoomAsync("lobby");
            s.OnFriend = await s.Friend.JoinRoomAsync("lobby");
            await TestUtil.WaitFor(() => s.OnDesktop.MemberStates.Count == 2 && s.OnLaptop.MemberStates.Count == 2 && s.OnFriend.MemberStates.Count == 2, 30_000);
            await TestUtil.WaitFor(() => s.Desktop.IsMyDevice(s.Laptop.Id) && s.Laptop.IsMyDevice(s.Desktop.Id), 30_000);
            return s;
        }

        public void Dispose()
        {
            Desktop.Dispose(); Laptop.Dispose(); Friend.Dispose();
            DesktopId.Dispose(); LaptopId.Dispose();
        }
    }

    private static byte[] Png(int width)
    {
        var b = new byte[40];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R' }.CopyTo(b, 0);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(16), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(20), 20);
        return b;
    }

    private static float[] Tone(double hz, double seconds, int rate = 48000) =>
        Enumerable.Range(0, (int)(rate * seconds)).Select(i => (float)(0.4 * Math.Sin(2 * Math.PI * hz * i / rate))).ToArray();

    [Fact]
    public async Task Typing_on_another_of_your_devices_does_not_show_you_as_typing_in_the_room()
    {
        using var s = await Setup.StartAsync();

        s.OnLaptop.SendTyping();
        // The friend sees it, so it was sent; the desktop, being the same person, does not list it.
        await TestUtil.WaitFor(() => s.OnFriend.Typing.Count == 1, 20_000);
        await Task.Delay(300);
        Assert.Empty(s.OnDesktop.Typing);
    }

    [Fact]
    public async Task A_room_message_counts_only_other_people_as_recipients()
    {
        using var s = await Setup.StartAsync();

        var seen = new ConcurrentQueue<DeliveryStatus>();
        s.OnDesktop.DeliveryChanged += seen.Enqueue;
        string id = await s.OnDesktop.SendAsync("hello");

        await TestUtil.WaitFor(() => seen.Any(d => d.MessageId == id && d.State == DeliveryState.Delivered), 20_000);
        var done = seen.Last(d => d.MessageId == id);
        Assert.Equal(1, done.Total);
        Assert.Equal(new[] { "bob" }, s.OnDesktop.GetDeliveryDetails(id).Select(d => d.Name));
        // The laptop still gets the message, as your own.
        await TestUtil.WaitFor(() => s.OnLaptop.GetHistory().Any(m => m.Text == "hello"), 20_000);
    }

    [Fact]
    public async Task A_picture_added_on_one_device_can_be_removed_from_another_and_the_room_accepts_it()
    {
        using var s = await Setup.StartAsync();

        var added = s.OnLaptop.AddGif(Png(41));
        await TestUtil.WaitFor(() => s.OnDesktop.Gifs.Count == 1 && s.OnFriend.Gifs.Count == 1, 20_000);
        Assert.True(s.Desktop.IsMyDevice(s.OnDesktop.Gifs.Single().Owner));
        Assert.False(s.Friend.IsMyDevice(s.OnFriend.Gifs.Single().Owner));

        // The desktop is not an admin's stand-in here: it removes the picture as its owner.
        s.OnDesktop.RemoveGif(added.Id);
        await TestUtil.WaitFor(() => s.OnFriend.Gifs.Count == 0 && s.OnLaptop.Gifs.Count == 0, 20_000);

        // Someone else's picture is still not yours to remove.
        var bobs = s.OnFriend.AddGif(Png(42));
        await TestUtil.WaitFor(() => s.OnLaptop.Gifs.Count == 1, 20_000);
        Assert.Throws<InvalidOperationException>(() => s.OnLaptop.RemoveGif(bobs.Id));
    }

    [Fact]
    public async Task A_sound_added_on_one_device_can_be_renamed_from_another_and_the_room_accepts_it()
    {
        using var s = await Setup.StartAsync();

        var added = s.OnLaptop.AddSound("airhorn", SoundClip.FromPcm(Tone(440, 0.3)));
        await TestUtil.WaitFor(() => s.OnDesktop.Sounds.Count == 1 && s.OnFriend.Sounds.Count == 1, 20_000);

        s.OnDesktop.RenameSound(added.Id, "foghorn");
        await TestUtil.WaitFor(() => s.OnFriend.Sounds.SingleOrDefault()?.Name == "foghorn" && s.OnLaptop.Sounds.SingleOrDefault()?.Name == "foghorn", 20_000);

        s.OnDesktop.RemoveSound(added.Id);
        await TestUtil.WaitFor(() => s.OnFriend.Sounds.Count == 0 && s.OnLaptop.Sounds.Count == 0, 20_000);
    }
}
