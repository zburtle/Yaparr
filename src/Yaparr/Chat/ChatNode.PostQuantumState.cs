using System.Collections.Concurrent;
using Yaparr.Identity;

namespace Yaparr.Chat;

// Post-quantum signatures on voice state (docs/post-quantum-signatures.md, stage 3). Versions that already prove a key do not sign it, so it cannot be
// required from everyone whose key is remembered without their dropping out of calls. It is required from a person once one signed with their remembered
// key has been seen: that is remembered as an entry of the account, so the account's other devices require it too. Presence beacons are not signed this
// way: so many copies of them go round as people join that their size got in the way of streams.
public sealed partial class ChatNode
{
    private const string PqStatePrefix = "pqv:";

    private readonly ConcurrentDictionary<PeerId, bool> _pqStateRefused = new();   // told of in the log once, not every few seconds

    private bool SignsState(PeerId account)
    {
        lock (_acctGate) return _acct.TryGetValue(PqStatePrefix + account.Value, out var entry) && !entry.Deleted;
    }

    // Only call once the record's other signature has been checked: payload and author come from it.
    private bool TakesStatePq(PeerId author, byte[] payload, PqSignature[]? signatures, IReadOnlyDictionary<string, byte[]> carried)
    {
        var level = CheckPq(author, payload, signatures, carried, out bool wrong);
        if (level == PqLevel.Proven)
        {
            if (!SignsState(author)) Stamp(PqStatePrefix + author.Value, "1", deleted: false);
            _pqStateRefused.TryRemove(author, out _);
            return true;
        }
        // A signature that does not check out is refused from anyone.
        if (level != PqLevel.Refused || !wrong && !SignsState(author)) return true;
        if (_pqStateRefused.TryAdd(author, true))
            _options.Log?.Invoke($"ignoring voice state of {author.Short}: it lacks the post-quantum signature expected of them");
        return false;
    }

    // Our account's signatures on a voice statement of this device. It goes out on its own, so no key is made for it: until there is one (it is
    // made to be proved to someone, or to sign something written), nobody can be remembering it either.
    private StoredVoice OwnSigned(string roomKey, StoredVoice state) =>
        PqSeeds().Count > 0 ? state with { Pq = OwnPqFor(AccountId, SignedVoice.PqPayload(roomKey, state)) } : state;

    // Whether a state adds nothing to the one held: an older one, or the same one again. The same one with a signature the held copy lacks (an
    // earlier version passed that on and dropped it) is not.
    private static bool Stale(long heldTs, PqSignature[]? heldPq, long ts, PqSignature[]? pq) => heldTs > ts || heldTs == ts && !(heldPq == null && pq != null);
}
