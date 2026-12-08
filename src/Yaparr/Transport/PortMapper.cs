using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;

namespace Yaparr.Transport;

public sealed record PortMapping(string Method, IPEndPoint ExternalEndPoint, int LeaseSeconds);

public sealed class PortMapperOptions
{
    public IPAddress? Gateway { get; init; }
    public int NatPmpPort { get; init; } = 5351;
    public IPEndPoint SsdpEndPoint { get; init; } = new(IPAddress.Parse("239.255.255.250"), 1900);
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(2);
    public int LeaseSeconds { get; init; } = 3600;
}

public sealed class PortMapper : IDisposable
{
    private readonly int _internalPort;
    private readonly PortMapperOptions _options;
    private readonly Action<string>? _log;
    private readonly CancellationTokenSource _cts = new();
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(4) };
    private PortMapping? _mapping;
    private string? _controlUrl, _serviceType;
    private IPAddress? _gateway;
    private int _externalPort;

    public PortMapper(int internalPort, PortMapperOptions? options = null, Action<string>? log = null)
    {
        _internalPort = internalPort;
        _options = options ?? new PortMapperOptions();
        _log = log;
    }

    public PortMapping? Mapping => _mapping;

    public async Task<PortMapping?> MapAsync(CancellationToken ct = default)
    {
        _gateway = _options.Gateway ?? FindGateway();
        if (_gateway != null)
        {
            // PCP first (newer routers, and the one carriers use), then NAT-PMP on the same port. A router that said nothing at all to PCP does not
            // listen there, so NAT-PMP is not waited for as well.
            _mapping = await TryPcpAsync(_gateway, ct).ConfigureAwait(false);
            if (_mapping == null && !_pcpSilent) _mapping = await TryNatPmpAsync(_gateway, ct).ConfigureAwait(false);
            if (_mapping != null) { StartRenewal(); return _mapping; }
        }

        _mapping = await TryUpnpAsync(ct).ConfigureAwait(false);
        if (_mapping != null) StartRenewal();
        return _mapping;
    }

    private void StartRenewal()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    int lease = _mapping?.LeaseSeconds ?? 0;
                    if (lease <= 0) return;
                    await Task.Delay(TimeSpan.FromSeconds(Math.Max(30, lease / 2)), _cts.Token).ConfigureAwait(false);
                    var renewed = _mapping!.Method switch
                    {
                        "PCP" => await TryPcpAsync(_gateway!, _cts.Token).ConfigureAwait(false),
                        "NAT-PMP" => await TryNatPmpAsync(_gateway!, _cts.Token).ConfigureAwait(false),
                        _ => await RenewUpnpAsync(_cts.Token).ConfigureAwait(false),
                    };
                    if (renewed != null) _mapping = renewed;
                    else _log?.Invoke("port mapping renewal failed");
                }
            }
            catch (OperationCanceledException) { }
        });
    }

    internal static IPAddress? FindGateway()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(n => n.GetIPProperties().GatewayAddresses)
                .Select(g => g.Address)
                .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any));
        }
        // Android does not let an app read the gateways of an interface (PlatformNotSupportedException): then there is no mapping to ask the router for.
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException) { return null; }
    }

    private static IPAddress LocalAddressToward(IPAddress target)
    {
        using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        probe.Connect(new IPEndPoint(target, 9));
        return ((IPEndPoint)probe.LocalEndPoint!).Address;
    }

    private async Task<PortMapping?> TryNatPmpAsync(IPAddress gateway, CancellationToken ct)
    {
        try
        {
            using var udp = new UdpClient(AddressFamily.InterNetwork);
            var target = new IPEndPoint(gateway, _options.NatPmpPort);

            var external = await ExchangeAsync(udp, target, new byte[] { 0, 0 }, ct).ConfigureAwait(false);
            if (external is not { Length: >= 12 } || external[1] != 128 || BinaryPrimitives.ReadUInt16BigEndian(external.AsSpan(2)) != 0) return null;
            var address = new IPAddress(external.AsSpan(8, 4));

            var request = new byte[12];
            request[1] = 1;
            BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(4), (ushort)_internalPort);
            BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(6), (ushort)(_externalPort != 0 ? _externalPort : _internalPort));
            BinaryPrimitives.WriteUInt32BigEndian(request.AsSpan(8), (uint)_options.LeaseSeconds);

            var reply = await ExchangeAsync(udp, target, request, ct).ConfigureAwait(false);
            if (reply is not { Length: >= 16 } || reply[1] != 129 || BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(2)) != 0) return null;

            _externalPort = BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(10));
            int lease = (int)BinaryPrimitives.ReadUInt32BigEndian(reply.AsSpan(12));
            _log?.Invoke($"NAT-PMP mapped {address}:{_externalPort}");
            return new PortMapping("NAT-PMP", new IPEndPoint(address, _externalPort), lease);
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or ObjectDisposedException)
        {
            return null;
        }
    }

    // PCP (RFC 6887): the same nonce asks for, renews and deletes one mapping.
    private readonly byte[] _pcpNonce = System.Security.Cryptography.RandomNumberGenerator.GetBytes(12);
    private bool _pcpSilent;
    private const byte PcpVersion = 2, PcpMap = 1, PcpUdp = 17;

    /// <summary>A PCP MAP request (RFC 6887, sections 7.1 and 11.1) for our UDP port, for <paramref name="lifetime"/> seconds (0 deletes it).</summary>
    internal static byte[] PcpMapRequest(IPAddress client, byte[] nonce, int internalPort, int suggestedExternalPort, uint lifetime)
    {
        var request = new byte[60];
        request[0] = PcpVersion;
        request[1] = PcpMap;
        BinaryPrimitives.WriteUInt32BigEndian(request.AsSpan(4), lifetime);
        client.MapToIPv6().GetAddressBytes().CopyTo(request, 8);
        nonce.CopyTo(request, 24);
        request[36] = PcpUdp;
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(40), (ushort)internalPort);
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(42), (ushort)suggestedExternalPort);
        IPAddress.Any.MapToIPv6().GetAddressBytes().CopyTo(request, 44);   // any external address
        return request;
    }

    /// <summary>The mapping in a PCP MAP answer to our request, or null when it is not one (another version, a failure, someone else's nonce).</summary>
    internal static PortMapping? ParsePcpMapResponse(byte[] reply, byte[] nonce, int internalPort)
    {
        if (reply.Length < 60 || reply[0] != PcpVersion || reply[1] != (0x80 | PcpMap) || reply[3] != 0) return null;
        if (!reply.AsSpan(24, 12).SequenceEqual(nonce) || reply[36] != PcpUdp) return null;
        if (BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(40)) != internalPort) return null;
        int external = BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(42));
        var address = new IPAddress(reply.AsSpan(44, 16));
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        int lifetime = (int)Math.Min(int.MaxValue, BinaryPrimitives.ReadUInt32BigEndian(reply.AsSpan(4)));
        return external == 0 ? null : new PortMapping("PCP", new IPEndPoint(address, external), lifetime);
    }

    private async Task<PortMapping?> TryPcpAsync(IPAddress gateway, CancellationToken ct)
    {
        try
        {
            using var udp = new UdpClient(AddressFamily.InterNetwork);
            var target = new IPEndPoint(gateway, _options.NatPmpPort);
            // The router checks that the address in the request is the one the request came from.
            var client = LocalAddressToward(gateway);
            var request = PcpMapRequest(client, _pcpNonce, _internalPort, _externalPort != 0 ? _externalPort : _internalPort, (uint)_options.LeaseSeconds);
            var reply = await ExchangeAsync(udp, target, request, ct).ConfigureAwait(false);
            _pcpSilent = reply == null;
            if (reply == null) return null;
            // A router that only speaks NAT-PMP answers with its own version and "unsupported version"; NAT-PMP is asked next.
            if (ParsePcpMapResponse(reply, _pcpNonce, _internalPort) is not { } mapping) return null;
            _externalPort = mapping.ExternalEndPoint.Port;
            _log?.Invoke($"PCP mapped {mapping.ExternalEndPoint}");
            return mapping;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or ObjectDisposedException)
        {
            return null;
        }
    }

    private async Task<byte[]?> ExchangeAsync(UdpClient udp, IPEndPoint target, byte[] request, CancellationToken ct)
    {
        var wait = TimeSpan.FromMilliseconds(Math.Max(100, _options.Timeout.TotalMilliseconds / 3));
        for (int attempt = 0; attempt < 3; attempt++)
        {
            await udp.SendAsync(request, target, ct).ConfigureAwait(false);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(wait);
            try
            {
                var result = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
                if (result.RemoteEndPoint.Address.Equals(target.Address)) return result.Buffer;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
        return null;
    }

    private async Task<PortMapping?> TryUpnpAsync(CancellationToken ct)
    {
        try
        {
            var location = await DiscoverIgdAsync(ct).ConfigureAwait(false);
            if (location == null) return null;

            var description = await _http.GetStringAsync(location, ct).ConfigureAwait(false);
            if (!ParseDescription(description, location, out var control, out var service)) return null;
            _controlUrl = control;
            _serviceType = service;

            _gateway ??= IPAddress.Parse(new Uri(location).Host);
            return await RenewUpnpAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or SocketException or OperationCanceledException or FormatException or System.Xml.XmlException)
        {
            return null;
        }
    }

    private async Task<PortMapping?> RenewUpnpAsync(CancellationToken ct)
    {
        if (_controlUrl == null || _serviceType == null) return null;
        var host = IPAddress.Parse(new Uri(_controlUrl).Host);
        var local = LocalAddressToward(host);
        int external = _externalPort != 0 ? _externalPort : _internalPort;

        foreach (int lease in new[] { _options.LeaseSeconds, 0 })
        {
            var added = await SoapAsync("AddPortMapping", new (string, string)[]
            {
                ("NewRemoteHost", ""),
                ("NewExternalPort", external.ToString()),
                ("NewProtocol", "UDP"),
                ("NewInternalPort", _internalPort.ToString()),
                ("NewInternalClient", local.ToString()),
                ("NewEnabled", "1"),
                ("NewPortMappingDescription", "Yaparr"),
                ("NewLeaseDuration", lease.ToString()),
            }, ct).ConfigureAwait(false);
            if (added == null) continue;

            var ipReply = await SoapAsync("GetExternalIPAddress", Array.Empty<(string, string)>(), ct).ConfigureAwait(false);
            var ipText = ipReply?.Descendants().FirstOrDefault(e => e.Name.LocalName == "NewExternalIPAddress")?.Value;
            if (!IPAddress.TryParse(ipText, out var address) || address.Equals(IPAddress.Any)) return null;

            _externalPort = external;
            _log?.Invoke($"UPnP mapped {address}:{external}");
            return new PortMapping("UPnP", new IPEndPoint(address, external), lease);
        }
        return null;
    }

    internal static bool ParseDescription(string xml, string location, out string controlUrl, out string serviceType)
    {
        controlUrl = serviceType = "";
        var doc = XDocument.Parse(xml);
        var baseUri = new Uri(doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "URLBase")?.Value is { Length: > 0 } b ? b : location);

        var services = doc.Descendants().Where(e => e.Name.LocalName == "service");
        foreach (var s in services)
        {
            var type = s.Elements().FirstOrDefault(e => e.Name.LocalName == "serviceType")?.Value;
            var control = s.Elements().FirstOrDefault(e => e.Name.LocalName == "controlURL")?.Value;
            if (type == null || control == null) continue;
            if (!type.Contains("WANIPConnection") && !type.Contains("WANPPPConnection")) continue;
            controlUrl = new Uri(baseUri, control).ToString();
            serviceType = type;
            return true;
        }
        return false;
    }

    private async Task<XDocument?> SoapAsync(string action, (string Name, string Value)[] args, CancellationToken ct)
    {
        var body = new StringBuilder();
        body.Append("<?xml version=\"1.0\"?><s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\"><s:Body>");
        body.Append($"<u:{action} xmlns:u=\"{_serviceType}\">");
        foreach (var (name, value) in args) body.Append($"<{name}>{System.Security.SecurityElement.Escape(value)}</{name}>");
        body.Append($"</u:{action}></s:Body></s:Envelope>");

        using var request = new HttpRequestMessage(HttpMethod.Post, _controlUrl)
        {
            Content = new StringContent(body.ToString(), Encoding.UTF8, "text/xml"),
        };
        request.Headers.TryAddWithoutValidation("SOAPAction", $"\"{_serviceType}#{action}\"");
        try
        {
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            return XDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Xml.XmlException or TaskCanceledException)
        {
            return null;
        }
    }

    private async Task<string?> DiscoverIgdAsync(CancellationToken ct)
    {
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        var targets = new[]
        {
            "urn:schemas-upnp-org:device:InternetGatewayDevice:1",
            "urn:schemas-upnp-org:service:WANIPConnection:1",
            "upnp:rootdevice",
        };
        foreach (var st in targets)
        {
            var search = Encoding.ASCII.GetBytes(
                $"M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 2\r\nST: {st}\r\n\r\n");
            await udp.SendAsync(search, _options.SsdpEndPoint, ct).ConfigureAwait(false);
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_options.Timeout);
        try
        {
            while (true)
            {
                var result = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
                var text = Encoding.ASCII.GetString(result.Buffer);
                foreach (var line in text.Split("\r\n"))
                    if (line.StartsWith("LOCATION:", StringComparison.OrdinalIgnoreCase))
                        return line["LOCATION:".Length..].Trim();
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
    }

    public async Task UnmapAsync()
    {
        _cts.Cancel();
        var mapping = _mapping;
        _mapping = null;
        if (mapping == null) return;
        try
        {
            if (mapping.Method == "UPnP")
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await SoapAsync("DeletePortMapping", new (string, string)[]
                {
                    ("NewRemoteHost", ""),
                    ("NewExternalPort", mapping.ExternalEndPoint.Port.ToString()),
                    ("NewProtocol", "UDP"),
                }, cts.Token).ConfigureAwait(false);
            }
            else if (mapping.Method == "PCP" && _gateway != null)
            {
                using var udp = new UdpClient(AddressFamily.InterNetwork);
                var request = PcpMapRequest(LocalAddressToward(_gateway), _pcpNonce, _internalPort, mapping.ExternalEndPoint.Port, 0);
                await udp.SendAsync(request, new IPEndPoint(_gateway, _options.NatPmpPort)).ConfigureAwait(false);
            }
            else if (_gateway != null)
            {
                using var udp = new UdpClient(AddressFamily.InterNetwork);
                var request = new byte[12];
                request[1] = 1;
                BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(4), (ushort)_internalPort);
                await udp.SendAsync(request, new IPEndPoint(_gateway, _options.NatPmpPort)).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or ObjectDisposedException) { }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _http.Dispose();
    }
}
