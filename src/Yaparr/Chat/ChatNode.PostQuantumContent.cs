using Yaparr.Identity;

namespace Yaparr.Chat;

// Post-quantum signatures on the records that are not messages and do not run a room: sounds and plays of them, GIFs and custom emoji, the watch playlist and
// requests about it, and profile pictures (docs/post-quantum-signatures.md, stage 3). There is nowhere to mark one as unverified, so they are treated as room
// control is: from a person whose ML-DSA key is remembered, one without a good signature by it is refused. What a device already holds is kept, and a device
// signs its own account's earlier records when it next sends them.
public sealed partial class ChatNode
{
    // Whether a record may be taken. Only call once its other signature has been checked: payload and author come from it.
    private bool TakesPq(PeerId author, byte[] payload, PqSignature[]? signatures, IReadOnlyDictionary<string, byte[]> carried, string what, out bool proven)
    {
        var level = CheckPq(author, payload, signatures, carried);
        proven = level == PqLevel.Proven;
        if (level != PqLevel.Refused) return true;
        _options.Log?.Invoke($"ignored {what} from {author.Short}: it lacks the post-quantum signature expected of them");
        return false;
    }

    // Our signatures for a record about to be published, if it is one of our account's.
    private PqSignature[]? OwnPqFor(PeerId author, byte[] payload) => SignMessages && author == AccountId ? SignPq(payload) : null;

    // This device may be a linked one, whose account is not the one its own id gives.
    private PeerId AuthorOfDevice(string from) => from == Id.Value ? AccountId : AccountOf(new PeerId(from));

    // What signing our earlier records needs: our hashes, or null when there is nothing to sign with.
    private HashSet<string>? OwnPqForBackfill()
    {
        if (!SignMessages) return null;
        var seeds = PqSeeds();
        return seeds.Count == 0 ? null : OwnPqHashes(seeds);
    }

    private bool IsOwnDevice(string from) => IsValidPeerId(from) && AuthorOfDevice(from) == AccountId;

    private void BackfillOwnSoundPq(ChatRoom room)
    {
        if (OwnPqForBackfill() is not { } own) return;
        List<StoredSound> unsigned;
        lock (room.SoundGate) unsigned = room.SoundEntries.Values.Where(s => NeedsOwnPq(s.Pq, own)).ToList();
        unsigned.RemoveAll(s => !IsOwnDevice(s.From));
        if (unsigned.Count == 0) return;
        foreach (var s in unsigned)
        {
            var signed = s with { Pq = SignPq(SignedSound.PqPayload(room.Key, s)) };
            lock (room.SoundGate) if (room.SoundEntries.TryGetValue(s.Id, out var now) && now.Sig == s.Sig) room.SoundEntries[s.Id] = signed;
        }
        SaveSounds(room);
    }

    private void BackfillOwnPinPq(ChatRoom room)
    {
        if (OwnPqForBackfill() is not { } own) return;
        List<StoredPin> unsigned;
        lock (room.PinGate) unsigned = room.PinEntries.Values.Where(p => NeedsOwnPq(p.Pq, own)).ToList();
        unsigned.RemoveAll(p => !IsOwnDevice(p.From));
        if (unsigned.Count == 0) return;
        foreach (var p in unsigned)
        {
            var signed = p with { Pq = SignPq(SignedPin.PqPayload(room.Key, p)) };
            lock (room.PinGate) if (room.PinEntries.TryGetValue(p.Id, out var now) && now.Sig == p.Sig) room.PinEntries[p.Id] = signed;
        }
        SavePins(room);
    }

    private void BackfillOwnGifPq(ChatRoom room)
    {
        if (OwnPqForBackfill() is not { } own) return;
        List<StoredGif> unsigned;
        lock (room.GifGate) unsigned = room.GifEntries.Values.Where(g => NeedsOwnPq(g.Pq, own)).ToList();
        unsigned.RemoveAll(g => !IsOwnDevice(g.From));
        if (unsigned.Count == 0) return;
        foreach (var g in unsigned)
        {
            var signed = g with { Pq = SignPq(SignedGif.PqPayload(room.Key, g)) };
            lock (room.GifGate) if (room.GifEntries.TryGetValue(g.Id, out var now) && now.Sig == g.Sig) room.GifEntries[g.Id] = signed;
        }
        SaveGifs(room);
    }

    private void BackfillOwnPlaylistPq(ChatRoom room)
    {
        if (OwnPqForBackfill() is not { } own) return;
        StoredPlaylist? s;
        lock (room.PlaylistGate) s = room.PlaylistState;
        if (s == null || !NeedsOwnPq(s.Pq, own) || !IsOwnDevice(s.From)) return;
        var signed = s with { Pq = SignPq(SignedPlaylist.PqPayload(room.Key, s)) };
        lock (room.PlaylistGate) if (room.PlaylistState?.Sig == s.Sig) room.PlaylistState = signed;
        SavePlaylist(room);
    }

    private void BackfillOwnAvatarPq()
    {
        if (OwnPqForBackfill() is not { } own) return;
        lock (_avatarGate)
            if (!_avatarClaims.TryGetValue(AccountId, out var claim) || !NeedsOwnPq(claim.Pq, own)) return;
        StoredAvatar held;
        lock (_avatarGate) held = _avatarClaims[AccountId];
        var signed = held with { Pq = SignPq(AvatarPayload(held.Hash, held.Ts)) };
        lock (_avatarGate) if (_avatarClaims[AccountId].Sig == held.Sig) _avatarClaims[AccountId] = signed;
        SaveAvatars();
    }
}
