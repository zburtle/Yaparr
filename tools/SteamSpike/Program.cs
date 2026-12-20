// A throwaway spike, not part of Yaparr. It answers two questions about reading what a Steam user is playing through the Steam client protocol (SteamKit2):
//   1. Does the signed-in user's OWN rich presence (the "connect" string the game publishes) reach this program?
//   2. Does signing in this way disturb a Steam client that is already running on the same account?
// Run it on a machine where you play, with Steam running and a game in a lobby:
//   dotnet run --project tools/SteamSpike
// It shows a QR code (or a link) to approve in the Steam mobile app, then prints your own persona state and rich presence for a minute. The token is kept in memory only.
using QRCoder;
using SteamKit2;
using SteamKit2.Authentication;
using SteamKit2.Internal;

var client = new SteamClient();
var manager = new CallbackManager(client);
var user = client.GetHandler<SteamUser>()!;
var friends = client.GetHandler<SteamFriends>()!;
client.AddHandler(new RawPresence());
var done = new TaskCompletionSource();
SteamID? me = null;

manager.Subscribe<SteamClient.ConnectedCallback>(async _ =>
{
    Console.WriteLine("Connected to Steam. Starting QR sign-in...");
    // Steam drops a connection that sits unused for a couple of minutes, so a missed scan ends with a disconnect and a new connection (and code) is made below.
    var session = await client.Authentication.BeginAuthSessionViaQRAsync(new AuthSessionDetails { DeviceFriendlyName = "Yaparr spike" });
    void Show()
    {
        Console.WriteLine("\nApprove this in the Steam mobile app (Steam Guard > scan a QR code). The code changes about every 30 seconds:");
        using var data = new QRCodeGenerator().CreateQrCode(session.ChallengeURL, QRCodeGenerator.ECCLevel.L);
        Console.WriteLine(new AsciiQRCode(data).GetGraphic(1, "██", "  ", false));
        Console.WriteLine(session.ChallengeURL);
    }
    session.ChallengeURLChanged = Show;
    Show();
    AuthPollResult result;
    try { result = await session.PollingWaitForResultAsync(); }
    catch (Exception ex) { Console.WriteLine($"\nNo approval yet ({ex.GetType().Name}); connecting again..."); return; }
    Console.WriteLine($"Approved as {result.AccountName}. Logging on...");
    user.LogOn(new SteamUser.LogOnDetails { Username = result.AccountName, AccessToken = result.RefreshToken, ShouldRememberPassword = false });
});
var until = DateTime.UtcNow.AddMinutes(15);
var signedIn = false;
manager.Subscribe<SteamClient.DisconnectedCallback>(async _ =>
{
    Console.WriteLine("Disconnected.");
    if (signedIn || DateTime.UtcNow > until) { done.TrySetResult(); return; }
    await Task.Delay(1000);
    client.Connect();
});
manager.Subscribe<SteamUser.LoggedOnCallback>(cb =>
{
    if (cb.Result != EResult.OK) { Console.WriteLine("Logon result: " + cb.Result); return; }   // a refused logon ends in a disconnect, which reconnects or finishes
    signedIn = true;
    me = cb.ClientSteamID;
    Console.WriteLine($"Logged on as {me!.ConvertToUInt64()}. Setting persona state online and asking for our own info.");
    friends.SetPersonaState(EPersonaState.Invisible);   // so nobody sees this session come online
    friends.RequestFriendInfo(me, EClientPersonaStateFlag.PlayerName | EClientPersonaStateFlag.Presence | EClientPersonaStateFlag.SourceID | EClientPersonaStateFlag.GameDataBlob | EClientPersonaStateFlag.LastSeen);
    _ = Task.Run(async () => { await Task.Delay(TimeSpan.FromSeconds(60)); user.LogOff(); });
});
manager.Subscribe<SteamUser.LoggedOffCallback>(cb => Console.WriteLine("Logged off: " + cb.Result));   // "LoggedInElsewhere" here would answer question 2
manager.Subscribe<SteamFriends.PersonaStateCallback>(cb =>
{
    var own = me != null && cb.FriendID == me ? "SELF" : "friend";
    Console.WriteLine($"[persona {own}] {cb.FriendID.ConvertToUInt64()} {cb.Name} state={cb.State} game={cb.GameAppID} '{cb.GameName}' server={cb.GameServerIP}:{cb.GameServerPort} source={cb.SourceSteamID?.ConvertToUInt64()}");
});

Console.WriteLine("Connecting...");
client.Connect();
while (!done.Task.IsCompleted) manager.RunWaitCallbacks(TimeSpan.FromMilliseconds(200));
Console.WriteLine("Done. Did the SELF line show a game, and did the 'rich presence' lines include connect? Was your normal Steam client kicked off?");

// The raw persona state message holds the rich presence key/values that PersonaStateCallback does not pass on.
sealed class RawPresence : ClientMsgHandler
{
    public override void HandleMsg(IPacketMsg packetMsg)
    {
        if (packetMsg.MsgType != EMsg.ClientPersonaState) return;
        var msg = new ClientMsgProtobuf<CMsgClientPersonaState>(packetMsg);
        foreach (var f in msg.Body.friends)
        {
            if (f.rich_presence.Count == 0 && f.game_lobby_id == 0) continue;
            Console.WriteLine($"[rich presence] {f.friendid} app={f.game_played_app_id} lobby={f.game_lobby_id}");
            foreach (var kv in f.rich_presence) Console.WriteLine($"    {kv.key} = {kv.value}");
        }
    }
}
