using System.Net;
using System.Net.Sockets;
using Yaparr.AppCore;
using Yaparr.Chat;
using Yaparr.Discovery;
using Yaparr.Identity;
using Yaparr.Transport;

namespace Yaparr.Tests;

/// <summary>A device with no window (the command line's <c>device</c>): linked with a code, it is in the account's rooms and keeps what is said while the others are off.</summary>
[Trait(TestTraits.Category, TestTraits.Integration)]
public class HeadlessDeviceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "yaparr-headless-" + Guid.NewGuid().ToString("N"));
    private readonly InMemoryDiscoveryHub _hub = new();
    private static readonly TimeSpan Often = TimeSpan.FromMilliseconds(300);

    private IPeerDiscovery Discovery(UdpMux mux) => _hub.CreateClient(new IPEndPoint(IPAddress.Loopback, mux.LocalPort));

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); }
        catch (IOException) { }
    }

    private async Task<AppData> Linked(ChatNode computer)
    {
        var data = new AppData(_directory);
        using var offer = computer.OfferLink();
        var name = await HeadlessDevice.LinkAsync(data, offer.Code, timeout: TimeSpan.FromSeconds(30), discovery: Discovery, discoveryInterval: Often);
        Assert.Equal(computer.DisplayName, name);
        return data;
    }

    [Fact]
    public async Task A_linked_device_joins_the_rooms_and_has_the_messages_for_someone_who_comes_after_the_others_left()
    {
        var computer = TestUtil.NewNode(_hub, "sam", identity: PeerIdentity.Generate());
        var key = RoomKey.Generate(computer.AccountId);
        var room = await computer.JoinRoomAsync(key, "den");
        var data = await Linked(computer);

        using var device = new HeadlessDevice(data, discovery: Discovery, discoveryInterval: Often);
        await device.StartAsync();
        Assert.Equal(computer.AccountId, device.Node.AccountId);
        Assert.NotEqual(computer.Id, device.Node.Id);
        await TestUtil.WaitFor(() => device.Node.Rooms.Any(r => r.RoomId == room.RoomId), 30_000);

        var held = device.Node.Rooms.Single();
        var got = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        held.MessageReceived += m => got.TrySetResult(m.Text);
        await TestUtil.WaitFor(() => room.Members.Count > 0, 30_000);
        await room.SendAsync("kept while away");
        Assert.Equal("kept while away", await got.Task.WaitAsync(TimeSpan.FromSeconds(20)));
        computer.Dispose();

        using var late = TestUtil.NewNode(_hub, "kim");
        var lateRoom = await late.JoinRoomAsync(key, "den");
        await TestUtil.WaitFor(() => lateRoom.GetHistory().Any(m => m.Body == "kept while away"), 30_000);
    }

    [Fact]
    public async Task Given_a_public_address_it_listens_on_that_port_and_tells_others_the_address()
    {
        using var computer = TestUtil.NewNode(_hub, "sam", identity: PeerIdentity.Generate());
        computer.Start();
        var data = await Linked(computer);
        int port;
        using (var probe = new UdpClient(0)) port = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;

        using var device = new HeadlessDevice(data, discovery: Discovery, discoveryInterval: Often, publicAddress: $"localhost:{port}");
        await device.StartAsync();

        Assert.Equal(port, device.Node.LocalPort);
        await TestUtil.WaitFor(() => new IPEndPoint(IPAddress.Loopback, port).Equals(device.Node.PublicEndPoint), 10_000);
    }

    [Fact]
    public async Task A_direct_message_sent_while_your_other_devices_are_off_is_kept()
    {
        var computer = TestUtil.NewNode(_hub, "sam", identity: PeerIdentity.Generate());
        computer.Start();
        var account = computer.AccountId;
        var data = await Linked(computer);
        using var device = new HeadlessDevice(data, discovery: Discovery, discoveryInterval: Often);
        await device.StartAsync();
        computer.Dispose();

        using var kim = TestUtil.NewNode(_hub, "kim");
        kim.Start();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var chat = await kim.OpenDirectChatAsync(account, cts.Token);
        await chat.SendAsync("for when you are back");
        await TestUtil.WaitFor(() => device.Node.GetDirectChat(kim.AccountId).History.Any(m => m.Text == "for when you are back"), 30_000);
    }

    [Fact]
    public async Task Linking_never_writes_over_a_profile_that_is_there()
    {
        using var computer = TestUtil.NewNode(_hub, "sam", identity: PeerIdentity.Generate());
        computer.Start();
        var data = await Linked(computer);
        using var offer = computer.OfferLink();
        await Assert.ThrowsAsync<InvalidOperationException>(() => HeadlessDevice.LinkAsync(data, offer.Code, discovery: Discovery));
    }

    [Fact]
    public async Task A_device_waits_for_a_code_to_be_put_in_its_folder_and_throws_a_bad_one_away()
    {
        using var computer = TestUtil.NewNode(_hub, "sam", identity: PeerIdentity.Generate());
        computer.Start();
        var data = new AppData(_directory);
        var file = Path.Combine(_directory, HeadlessDevice.CodeFile);
        var said = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var linking = HeadlessDevice.EnsureLinkedAsync(data, "nonsense", said.Enqueue, poll: TimeSpan.FromMilliseconds(100),
            timeout: TimeSpan.FromSeconds(30), discovery: Discovery, discoveryInterval: Often);

        await TestUtil.WaitFor(() => said.Any(s => s.StartsWith("Waiting for a link code")));
        Assert.False(linking.IsCompleted);
        using var offer = computer.OfferLink();
        File.WriteAllText(file, offer.Code + Environment.NewLine);
        await linking.WaitAsync(TimeSpan.FromSeconds(60));

        Assert.True(data.HasIdentity);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void A_folder_that_was_never_linked_is_not_started() =>
        Assert.Throws<InvalidOperationException>(() => new HeadlessDevice(new AppData(_directory), discovery: Discovery));
}
