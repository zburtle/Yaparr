using System.Text;

namespace Yaparr.AppCore;

/// <summary>
/// A web link served the way an NFC tag would serve it (an NFC Forum Type 4 tag holding one URI record), so that a phone held
/// against this one opens the link with nothing installed. One of these answers one reader's commands in turn; it is read only.
/// </summary>
public sealed class NfcLinkTag
{
    private static readonly byte[] Application = { 0xD2, 0x76, 0x00, 0x00, 0x85, 0x01, 0x01 };
    private const int CapabilityFile = 0xE103;
    private const int MessageFile = 0xE104;
    private const int MaxRead = 0xFF;

    private static readonly byte[] Done = { 0x90, 0x00 };
    private static readonly byte[] NotFound = { 0x6A, 0x82 };
    private static readonly byte[] BadOffset = { 0x6B, 0x00 };
    private static readonly byte[] NotSupported = { 0x6D, 0x00 };

    private readonly byte[] _message;
    private readonly byte[] _capabilities;
    private bool _applicationSelected;
    private byte[]? _file;

    /// <param name="link">An https link, short enough for one short record (254 characters after the "https://").</param>
    public NfcLinkTag(string link)
    {
        const string scheme = "https://";
        if (!link.StartsWith(scheme, StringComparison.Ordinal)) throw new ArgumentException("Only https links.", nameof(link));
        var rest = Encoding.UTF8.GetBytes(link[scheme.Length..]);
        if (rest.Length > 254) throw new ArgumentException("The link is too long.", nameof(link));

        // The record: first and last of the message, short, a well-known type "U", whose first byte 4 stands for "https://".
        var record = new byte[5 + rest.Length];
        record[0] = 0xD1;
        record[1] = 1;
        record[2] = (byte)(rest.Length + 1);
        record[3] = (byte)'U';
        record[4] = 0x04;
        rest.CopyTo(record, 5);

        _message = new byte[2 + record.Length];
        _message[0] = (byte)(record.Length >> 8);
        _message[1] = (byte)record.Length;
        record.CopyTo(_message, 2);

        // Version 2.0; how much may be read and written at once; and the one file: where it is, how long, anyone may read, nobody may write.
        _capabilities = new byte[]
        {
            0x00, 0x0F, 0x20, 0x00, MaxRead, 0x00, MaxRead,
            0x04, 0x06, MessageFile >> 8, MessageFile & 0xFF, (byte)(_message.Length >> 8), (byte)_message.Length, 0x00, 0xFF,
        };
    }

    /// <summary>The reader has had the whole link.</summary>
    public bool WasRead { get; private set; }

    /// <summary>The answer to one command from the reader.</summary>
    public byte[] Answer(ReadOnlySpan<byte> command)
    {
        if (command.Length < 4 || command[0] != 0x00) return NotSupported;
        return command[1] switch
        {
            0xA4 => Select(command),
            0xB0 => Read(command),
            _ => NotSupported,
        };
    }

    private byte[] Select(ReadOnlySpan<byte> command)
    {
        if (command.Length < 5 || command.Length < 5 + command[4]) return NotFound;
        var name = command.Slice(5, command[4]);
        if (command[2] == 0x04)
        {
            _file = null;
            _applicationSelected = name.SequenceEqual(Application);
            return _applicationSelected ? Done : NotFound;
        }
        if (!_applicationSelected || name.Length != 2) return NotFound;
        _file = ((name[0] << 8) | name[1]) switch
        {
            CapabilityFile => _capabilities,
            MessageFile => _message,
            _ => null,
        };
        return _file != null ? Done : NotFound;
    }

    private byte[] Read(ReadOnlySpan<byte> command)
    {
        if (_file == null) return NotFound;
        int offset = (command[2] << 8) | command[3];
        if (offset >= _file.Length) return BadOffset;
        // A length of zero, or none, asks for as much as there is.
        int wanted = command.Length >= 5 && command[4] != 0 ? command[4] : MaxRead;
        int count = Math.Min(Math.Min(wanted, MaxRead), _file.Length - offset);
        var answer = new byte[count + 2];
        Array.Copy(_file, offset, answer, 0, count);
        Done.CopyTo(answer, count);
        if (_file == _message && offset + count == _message.Length) WasRead = true;
        return answer;
    }
}
