using System;
using System.Collections.Generic;

namespace Netick.Transports.Facepunch
{
    /// <summary>Netick over Steam (Facepunch.Steamworks): host-client and peer-to-peer, with host migration.
    /// Members are addressed by SteamID and reached through Steam's relays. Every transport listens on
    /// <see cref="VirtualPort"/>, so the others can dial whichever member takes over as host. Given the
    /// session's <see cref="Lobby"/>, it is a room (<see cref="ITransportRoom"/>), which peer-to-peer needs and host-client
    /// may use: it keeps the session's settings in the lobby, connects its members only, and names its room owner. Initialize Steam with
    /// <c>SteamClient.Init</c> before starting it.</summary>
    public sealed class FacepunchTransport : INetworkTransport, INetworkDialer, ITransportIdentity, ITransportAddresses, ITransportRoom, ISteamLinkEvents
    {
        // Netick datagrams travel as Steam's unreliable messages, as they are. No Unity dependency.

        private sealed class Link
        {
            public int   Id;
            public uint  Connection;
            public ulong Remote;
            public bool  Outgoing, Connected, Closed;
        }

        private struct Change
        {
            public uint            Connection;
            public SteamLinkChange Kind;
            public ulong           Remote;
            public string          Reason;
        }

        private readonly ISteamSockets           _steam;
        private readonly object                  _lock         = new();
        private List<Change>                     _changes      = new();   // from Steam's callback thread
        private List<Change>                     _handling     = new();
        private readonly Dictionary<int, Link>   _links        = new();
        private readonly Dictionary<uint, Link>  _byConnection = new();
        private readonly Dictionary<ulong, Link> _byRemote     = new();
        private List<int>                        _closed       = new();
        private List<int>                        _reporting    = new();
        private ITransportHost                   _host;
        private ulong                            _dialOnStart;
        private int                              _nextId       = 1;

        /// <summary>The Steam virtual port this transport listens on and dials. Every member of a session uses
        /// the same one. Steam has no other ports: the port given to Start is not used.</summary>
        public int VirtualPort { get; set; }

        /// <summary>Accept connections from other members. On by default: host migration needs any member to be
        /// dialable, and so does a mesh. Set before Start.</summary>
        public bool Listen { get; set; } = true;

        /// <summary>Who may connect to this member, by SteamID: for example only the members of the platform
        /// lobby. Asked on the host's thread for each incoming connection; null accepts every one.</summary>
        public Func<ulong, bool> AcceptConnection { get; set; }

        /// <summary>Call <c>SteamClient.RunCallbacks</c> in every <see cref="Poll"/>, for Steam initialized
        /// with <c>asyncCallbacks: false</c>. Off by default.</summary>
        public bool RunSteamCallbacks { get; set; }

        /// <summary>A dial failed: the SteamID dialed and the reason.</summary>
        public event Action<ulong, string> ConnectFailed;

        /// <summary>Listens on <see cref="VirtualPort"/>; dial members with <see cref="Connect(ulong)"/>.</summary>
        public FacepunchTransport() : this(new SteamSockets(), 0) { }

        /// <summary>Dials <paramref name="hostSteamId"/> when first started, and listens like every member.</summary>
        public FacepunchTransport(ulong hostSteamId) : this(new SteamSockets(), hostSteamId) { }

        internal FacepunchTransport(ISteamSockets steam, ulong dialOnStart)
        {
            _steam       = steam;
            _dialOnStart = dialOnStart;
        }

        /// <summary>Open connections to members, the host's included.</summary>
        public int ConnectionCount => _links.Count;

        private const string SettingsKey = "netick.session";

        private ISteamLobby          _room;
        private string               _settingsText;
        private byte[]               _settings;
        private readonly List<ulong> _members = new();

        /// <summary>The Steam lobby the session lives in, which this member has joined or created; null for none.
        /// Set it before starting the sandbox. The sandbox then takes the session's settings from it, its room owner
        /// writing them there, connects to its members, and follows its room owner as the session's host; the
        /// transport takes connections from its members only.</summary>
        public Steamworks.Data.Lobby? Lobby
        {
            get => (_room as SteamLobby)?.Lobby;
            set => Room = value.HasValue ? new SteamLobby(value.Value) : null;
        }

        internal ISteamLobby Room
        {
            get => _room;
            set
            {
                _room         = value;
                _settingsText = null;
                _settings     = null;
            }
        }

        public bool  InRoom    => _room != null;
        public ulong RoomOwner => _room?.RoomOwner ?? 0;

        public bool TryGetSessionSettings(out byte[] settings)
        {
            settings = null;
            string text = _room?.GetData(SettingsKey);
            if (string.IsNullOrEmpty(text))
                return false;
            if (text != _settingsText)
            {
                try
                {
                    _settings = Convert.FromBase64String(text);
                }
                catch (FormatException)
                {
                    return false;
                }

                _settingsText = text;
            }

            settings = _settings;
            return true;
        }

        public void SetSessionSettings(ReadOnlySpan<byte> settings)
        {
            if (_room != null && _room.RoomOwner == LocalIdentity)   // Steam lets only the room owner write lobby data
                _room.SetData(SettingsKey, Convert.ToBase64String(settings));
        }

        public void ConnectToRoom(bool everyone)
        {
            if (_room == null || _host == null)
                return;
            if (!everyone)
            {
                ulong roomOwner = _room.RoomOwner;
                if (roomOwner != 0 && roomOwner != LocalIdentity)
                    Connect(roomOwner);
                return;
            }

            _room.Members(_members);
            foreach (ulong member in _members)
                if (member != LocalIdentity)
                    Connect(member);
        }

        /// <summary>This member's SteamID; 0 before Steam is initialized.</summary>
        public ulong LocalIdentity => _steam.LocalId;

        /// <summary>The SteamID on a connection, as Steam authenticated it.</summary>
        public bool TryGetRemoteIdentity(int connectionId, out ulong identity)
        {
            identity = _links.TryGetValue(connectionId, out Link link) ? link.Remote : 0;
            return identity != 0;
        }

        /// <summary>The SteamID on a connection, in decimal: what <see cref="Connect(string, int)"/> dials.</summary>
        public string RemoteAddress(int connectionId)
            => _links.TryGetValue(connectionId, out Link link) && link.Remote != 0 ? link.Remote.ToString() : null;

        public void Start(ITransportHost host, bool isServer, int port)
        {
            if (_host != null)
                throw new InvalidOperationException("The transport is already started.");
            _steam.Open(this, Listen, VirtualPort);
            _host = host;
            if (_dialOnStart != 0)
                Connect(_dialOnStart);
            _dialOnStart = 0;
        }

        /// <summary>Dial a member by SteamID on <see cref="VirtualPort"/>. A member holds at most one connection:
        /// dialing one already connected does nothing.</summary>
        public void Connect(ulong steamId) => Dial(steamId, VirtualPort);

        /// <summary>Dial a member: <paramref name="address"/> is its SteamID in decimal, and
        /// <paramref name="port"/> the virtual port it listens on; 0 dials this transport's <see cref="VirtualPort"/>.</summary>
        public void Connect(string address, int port)
        {
            if (!ulong.TryParse(address, out ulong steamId))
                throw new ArgumentException($"'{address}' is not a SteamID.", nameof(address));
            Dial(steamId, port != 0 ? port : VirtualPort);
        }

        public void Poll()
        {
            if (_host == null)
                return;
            if (RunSteamCallbacks)
                _steam.RunCallbacks();
            lock (_lock)
                (_changes, _handling) = (_handling, _changes);

            // Opens before the messages and closes after them: a link's last messages, a goodbye among
            // them, are read before its close is handled.
            for (int i = 0; i < _handling.Count && _host != null; i++)
                if (_handling[i].Kind != SteamLinkChange.Closed)
                    Handle(_handling[i]);
            if (_host != null)
                _steam.Receive();
            for (int i = 0; i < _handling.Count && _host != null; i++)
                if (_handling[i].Kind == SteamLinkChange.Closed)
                    Handle(_handling[i]);
            _handling.Clear();

            FlushClosed();
        }

        private bool HasPendingClose(uint connection)
        {
            for (int i = 0; i < _handling.Count; i++)
                if (_handling[i].Kind == SteamLinkChange.Closed && _handling[i].Connection == connection)
                    return true;
            return false;
        }

        private void FlushClosed()
        {
            while (_closed.Count > 0 && _host != null)
            {
                (_closed, _reporting) = (_reporting, _closed);
                for (int i = 0; i < _reporting.Count && _host != null; i++)
                    _host.TransportDisconnected(_reporting[i]);
                _reporting.Clear();
            }
        }

        public void Send(int connectionId, ReadOnlySpan<byte> data)
        {
            if (_links.TryGetValue(connectionId, out Link link) && link.Connected)
                _steam.Send(link.Connection, data);
        }

        /// <summary>Close a connection. What was already sent on it, a goodbye among it, still goes out.</summary>
        public void Disconnect(int connectionId)
        {
            if (!_links.TryGetValue(connectionId, out Link link))
                return;
            Forget(link, report: link.Connected);
            _steam.Close(link.Connection, linger: true);
        }

        public void Stop()
        {
            if (_host == null)
                return;
            foreach (Link link in _links.Values)
                _steam.Close(link.Connection, linger: true);
            _steam.Shutdown();
            _links.Clear();
            _byConnection.Clear();
            _byRemote.Clear();
            _closed.Clear();
            _reporting.Clear();
            lock (_lock)
                _changes.Clear();
            _host = null;
        }

        private void Dial(ulong remote, int virtualPort)
        {
            if (_host == null)
                throw new InvalidOperationException("Start the transport before connecting.");
            if (remote == 0 || remote == _steam.LocalId)
                throw new ArgumentException("Dial another member's SteamID.", nameof(remote));
            if (_byRemote.ContainsKey(remote))
                return;
            uint connection = _steam.Dial(remote, virtualPort);
            if (connection == 0)
            {
                ConnectFailed?.Invoke(remote, "Steam could not start the connection");
                _host?.TransportConnectFailed(ConnectionFailedReason.Refused);
                return;
            }

            AddLink(connection, remote, outgoing: true);
        }

        private void Handle(in Change change)
        {
            switch (change.Kind)
            {
                case SteamLinkChange.Incoming:
                    Incoming(change.Connection, change.Remote);
                    break;
                case SteamLinkChange.Connected:
                    if (_byConnection.TryGetValue(change.Connection, out Link opened))
                        MarkConnected(opened);
                    break;
                case SteamLinkChange.Closed:
                    if (_byConnection.TryGetValue(change.Connection, out Link lost))
                    {
                        bool  reportFail = lost.Outgoing && !lost.Connected;
                        ulong remote     = lost.Remote;
                        uint  conn       = lost.Connection;
                        Forget(lost, report: lost.Connected);
                        _steam.Close(conn, linger: false);
                        if (reportFail)
                        {
                            ConnectFailed?.Invoke(remote, change.Reason);
                            bool timedOut = change.Reason != null && change.Reason.StartsWith("ProblemDetectedLocally", StringComparison.Ordinal);
                            _host?.TransportConnectFailed(timedOut ? ConnectionFailedReason.Timeout : ConnectionFailedReason.Refused);
                        }
                    }

                    break;
            }
        }

        private void Incoming(uint connection, ulong remote)
        {
            if (HasPendingClose(connection) || !Listen || remote == 0 || (_room != null && !_room.IsMember(remote)) || (AcceptConnection != null && !AcceptConnection(remote)))
            {
                _steam.Close(connection, linger: false);
                return;
            }

            if (_byRemote.TryGetValue(remote, out Link existing))
            {
                // Both dialed each other: the lower SteamID's dial goes ahead, on both ends, unless it already closed.
                if (existing.Outgoing && !existing.Connected && _steam.LocalId < remote && !HasPendingClose(existing.Connection))
                {
                    _steam.Close(connection, linger: false);
                    return;
                }

                Forget(existing, report: existing.Connected);
                _steam.Close(existing.Connection, linger: false);
                FlushClosed();   // report the replaced link gone before the new one can connect
                if (_host == null)
                {
                    _steam.Close(connection, linger: false);
                    return;
                }
            }

            AddLink(connection, remote, outgoing: false);
            _steam.Accept(connection);
        }

        private void MarkConnected(Link link)
        {
            if (link.Connected || link.Closed)
                return;
            link.Connected = true;
            _host.TransportConnected(link.Id);
        }

        private void AddLink(uint connection, ulong remote, bool outgoing)
        {
            var link = new Link { Id = _nextId++, Connection = connection, Remote = remote, Outgoing = outgoing };
            _links[link.Id]           = link;
            _byConnection[connection] = link;
            _byRemote[remote]         = link;
        }

        private void Forget(Link link, bool report)
        {
            if (link.Closed)
                return;
            link.Closed = true;
            _links.Remove(link.Id);
            _byConnection.Remove(link.Connection);
            if (_byRemote.TryGetValue(link.Remote, out Link current) && current == link)
                _byRemote.Remove(link.Remote);
            if (report)
                _closed.Add(link.Id);
        }

        void ISteamLinkEvents.Changed(uint connection, SteamLinkChange change, ulong remote, string reason)
        {
            lock (_lock)
                _changes.Add(new Change { Connection = connection, Kind = change, Remote = remote, Reason = reason });
        }

        void ISteamLinkEvents.Message(uint connection, ReadOnlySpan<byte> data)
        {
            if (_host == null || data.Length < 1 || !_byConnection.TryGetValue(connection, out Link link))
                return;
            MarkConnected(link);   // a message can overtake its link's connected notice from Steam's thread
            if (_host == null || link.Closed)
                return;
            _host.ReceivePacket(link.Id, data);
        }
    }
}
