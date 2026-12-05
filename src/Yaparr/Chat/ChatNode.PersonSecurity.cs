using System.Security.Cryptography;
using System.Text;
using Yaparr.Identity;

namespace Yaparr.Chat;

/// <summary>What can be said of a person's post-quantum identity, whether or not they are connected (see <c>docs/post-quantum-signatures.md</c>).</summary>
public enum PersonSecurity
{
    /// <summary>No key of theirs is remembered.</summary>
    Unknown,
    /// <summary>Their key is remembered from the first time they showed it. Nobody has checked that it is theirs.</summary>
    Remembered,
    /// <summary>You compared security codes with them and said they matched, for the key remembered now.</summary>
    Verified,
    /// <summary>They have since shown a different key, which has not been trusted.</summary>
    Changed,
}

public sealed partial class ChatNode
{
    private const string PqComparedPrefix = "pqc:";
    private const string SecurityCodeContext = "yaparr-security-code-v1";

    public PersonSecurity GetPersonSecurity(PeerId person)
    {
        var account = AccountOf(person);
        if (account == AccountId) return PersonSecurity.Unknown;
        var remembered = RememberedPqKeys(account);
        if (remembered.Count == 0) return PersonSecurity.Unknown;
        if (_pqOffered.TryGetValue(account, out var shown) && !shown.Keys.Any(remembered.Contains)) return PersonSecurity.Changed;
        lock (_acctGate)
            return _acct.TryGetValue(PqComparedPrefix + account.Value, out var e) && !e.Deleted && e.Value == KeySetHash(remembered)
                ? PersonSecurity.Verified : PersonSecurity.Remembered;
    }

    /// <summary>
    /// Thirty digits made from both people's ids and post-quantum keys, the same on both sides, to compare in person or on a call. Null when there is
    /// nothing to compare: no key of theirs is remembered, it has changed, or this account has none of its own.
    /// </summary>
    public string? GetSecurityCode(PeerId person)
    {
        if (GetPersonSecurity(person) is PersonSecurity.Unknown or PersonSecurity.Changed) return null;
        var account = AccountOf(person);
        var own = PqSeeds().Select(seed => PqHash(MlDsa.PublicKey(seed))).ToList();
        if (own.Count == 0) return null;
        var sides = new[] { Side(AccountId, own), Side(account, RememberedPqKeys(account)) };
        Array.Sort(sides, StringComparer.Ordinal);
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(SecurityCodeContext + "\n" + sides[0] + "\n" + sides[1]));
        // Five bytes to each group of five digits.
        return string.Join(" ", Enumerable.Range(0, 6).Select(i =>
        {
            ulong n = 0;
            for (int b = 0; b < 5; b++) n = n << 8 | digest[i * 5 + b];
            return (n % 100_000).ToString("D5");
        }));

        static string Side(PeerId id, IEnumerable<string> keys) => id.Value + ":" + string.Join(",", keys.Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// Records that the codes matched, or takes that back. <paramref name="code"/> is the one that was compared: false, and nothing recorded, if it is no longer
    /// the code (a key changed in between). The mark goes where the remembered keys go (your devices, backups), and lapses when their keys change.
    /// </summary>
    public bool SetPersonVerified(PeerId person, string code, bool verified)
    {
        if (GetSecurityCode(person) != code) return false;
        var account = AccountOf(person);
        Stamp(PqComparedPrefix + account.Value, verified ? KeySetHash(RememberedPqKeys(account)) : null, deleted: !verified);
        return true;
    }

    private static string KeySetHash(IEnumerable<string> keys) => PqHash(Encoding.UTF8.GetBytes(string.Join(",", keys.Order(StringComparer.Ordinal))));
}
