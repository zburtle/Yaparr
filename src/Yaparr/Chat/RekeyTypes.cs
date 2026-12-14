using Yaparr.Identity;

namespace Yaparr.Chat;

/// <summary>Someone seen in a room: who, the name they last used, whether they are here now, and when they were last seen.</summary>
public sealed record RoomPerson(PeerId Account, string Name, bool Online, DateTimeOffset LastSeen);

/// <summary>Someone who can be given a room's new secret.</summary>
/// <param name="LeftOut">The owner did not give them the secret the last time it was replaced, and they have not been seen in the room since.</param>
public sealed record RotationCandidate(PeerId Account, string Name, bool Online, DateTimeOffset LastSeen, bool LeftOut = false);

internal sealed record PreviousKey(RoomKey Key, long At);

/// <param name="LeftAt">When the owner last replaced the secret without giving it to them; 0 if never.</param>
/// <param name="GivenAt">When the owner last replaced the secret and did give it to them; 0 if never.</param>
internal sealed record RosterEntry(string Name, long LastSeen, long LeftAt = 0, long GivenAt = 0);

/// <summary>A <see cref="RosterEntry"/> as it is kept and as one of the owner's devices passes it to another.</summary>
internal sealed record RosterRow(string A, string N, long T, long L = 0, long G = 0);
