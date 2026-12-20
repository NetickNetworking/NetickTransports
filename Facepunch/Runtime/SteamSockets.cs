using System;
using System.Collections.Generic;
using Steamworks;
using Steamworks.Data;

namespace Netick.Transports.Facepunch
{
    internal enum SteamLinkChange { Incoming, Connected, Closed }

    /// <summary>What the transport hears from Steam. <see cref="Changed"/> may come on any thread;
    /// <see cref="Message"/> only from inside <see cref="ISteamSockets.Receive"/>.</summary>
    internal interface ISteamLinkEvents
    {
        void Changed(uint connection, SteamLinkChange change, ulong remote, string reason);
        void Message(uint connection, ReadOnlySpan<byte> data);
    }

    internal interface ISteamSockets
    {
        ulong LocalId { get; }
        void Open(ISteamLinkEvents events, bool listen, int virtualPort);
        uint Dial(ulong remote, int virtualPort);
        void Accept(uint connection);
        void Close(uint connection, bool linger);
        void Send(uint connection, ReadOnlySpan<byte> data);
        void Receive();
        void RunCallbacks();
        void Shutdown();
    }

    internal interface ISteamLobby
    {
        ulong RoomOwner { get; }
        bool IsMember(ulong steamId);
        void Members(List<ulong> into);
        string GetData(string key);
        void SetData(string key, string value);
    }

    internal sealed class SteamLobby : ISteamLobby
    {
        internal readonly Lobby Lobby;

        public SteamLobby(Lobby lobby) => Lobby = lobby;

        public ulong RoomOwner => SteamClient.IsValid ? Lobby.Owner.Id.Value : 0;

        public bool IsMember(ulong steamId)
        {
            if (!SteamClient.IsValid)
                return false;
            foreach (Friend member in Lobby.Members)
                if (member.Id.Value == steamId)
                    return true;
            return false;
        }

        public void Members(List<ulong> into)
        {
            into.Clear();
            if (!SteamClient.IsValid)
                return;
            foreach (Friend member in Lobby.Members)
                into.Add(member.Id.Value);
        }

        public string GetData(string key) => SteamClient.IsValid ? Lobby.GetData(key) : "";

        public void SetData(string key, string value)
        {
            if (SteamClient.IsValid)
                Lobby.SetData(key, value);
        }
    }

    /// <summary><see cref="ISteamSockets"/> on Facepunch.Steamworks: one relay listen socket, and a connection manager
    /// per member dialed. Steam reports connection changes on its callback thread, which need not be the host's, so the
    /// transport queues them for Poll; messages arrive inside Receive, on the caller's thread.</summary>
    internal sealed class SteamSockets : ISteamSockets
    {
        private const int MessagesPerReceive = 256;

        // The sockets being made on this thread: Facepunch constructs a manager before it can call it back.
        [ThreadStatic] internal static SteamSockets Creating;

        private ISteamLinkEvents                       _events;
        private SteamListener                          _listen;
        private readonly Dictionary<uint, SteamDialer> _dials   = new();
        private readonly List<SteamDialer>             _scratch = new();

        public ulong LocalId => SteamClient.IsValid ? SteamClient.SteamId.Value : 0;

        public void Open(ISteamLinkEvents events, bool listen, int virtualPort)
        {
            if (!SteamClient.IsValid)
                throw new InvalidOperationException("Initialize Steam (SteamClient.Init) before starting the transport.");
            _events = events;
            SteamNetworkingUtils.InitRelayNetworkAccess();
            if (!listen)
                return;
            Creating = this;
            try
            {
                _listen = SteamNetworkingSockets.CreateRelaySocket<SteamListener>(virtualPort);
            }
            catch (ArgumentException)
            {
                throw new InvalidOperationException($"Steam could not listen on virtual port {virtualPort}.");
            }
            finally
            {
                Creating = null;
            }
        }

        public uint Dial(ulong remote, int virtualPort)
        {
            Creating = this;
            try
            {
                SteamDialer dialer = SteamNetworkingSockets.ConnectRelay<SteamDialer>(new SteamId { Value = remote }, virtualPort);
                uint        id     = dialer.Connection.Id;
                _dials[id] = dialer;
                return id;
            }
            catch (ArgumentException)
            {
                return 0;   // no connection: Facepunch refuses to register an invalid handle
            }
            finally
            {
                Creating = null;
            }
        }

        public void Accept(uint connection) => new Connection { Id = connection }.Accept();

        public void Close(uint connection, bool linger)
        {
            var handle = new Connection { Id = connection };
            handle.Close(linger);
            _listen?.Forget(handle);
            _dials.Remove(connection);
        }

        public unsafe void Send(uint connection, ReadOnlySpan<byte> data)
        {
            if (data.IsEmpty)
                return;
            fixed (byte* bytes = data)
                new Connection { Id = connection }.SendMessage((IntPtr)bytes, data.Length, SendType.Unreliable | SendType.NoNagle);
        }

        public void Receive()
        {
            _listen?.Receive(MessagesPerReceive);
            if (_dials.Count == 0)
                return;
            _scratch.Clear();
            _scratch.AddRange(_dials.Values);   // a message may close a link
            for (int i = 0; i < _scratch.Count; i++)
                if (_dials.ContainsKey(_scratch[i].Connection.Id))
                    _scratch[i].Receive(MessagesPerReceive);
        }

        public void RunCallbacks() => SteamClient.RunCallbacks();

        public void Shutdown()
        {
            foreach (SteamDialer dialer in _dials.Values)
                dialer.Connection.Close();
            _dials.Clear();
            _listen?.Close();
            _listen = null;
            _events = null;
        }

        internal void Changed(uint connection, SteamLinkChange change, ConnectionInfo info)
            => _events?.Changed(connection, change, info.Identity.SteamId.Value, change == SteamLinkChange.Closed ? $"{info.State}: {info.EndReason}" : null);

        internal unsafe void Message(uint connection, IntPtr data, int size)
            => _events?.Message(connection, new ReadOnlySpan<byte>((void*)data, size));
    }

    /// <summary>Connections arriving on the listen socket. Facepunch closes a connection the moment its peer
    /// closes it, dropping what is still unread, a goodbye among it; this leaves the close to the
    /// transport, which reads what is left first. The transport accepts or refuses each connection.</summary>
    internal sealed class SteamListener : SocketManager
    {
        private readonly SteamSockets _sockets = SteamSockets.Creating;
        private readonly object       _sync    = new();   // the connection lists, between Steam's thread and the host's

        public override void OnConnectionChanged(Connection connection, ConnectionInfo info)
        {
            lock (_sync)
                base.OnConnectionChanged(connection, info);
        }

        public override void OnConnecting(Connection connection, ConnectionInfo info) => _sockets.Changed(connection.Id, SteamLinkChange.Incoming, info);

        public override void OnConnected(Connection connection, ConnectionInfo info)
        {
            base.OnConnected(connection, info);
            _sockets.Changed(connection.Id, SteamLinkChange.Connected, info);
        }

        public override void OnDisconnected(Connection connection, ConnectionInfo info)
        {
            Connecting.Remove(connection);
            Connected.Remove(connection);
            _sockets.Changed(connection.Id, SteamLinkChange.Closed, info);
        }

        public override void OnMessage(Connection connection, NetIdentity identity, IntPtr data, int size, long messageNum, long recvTime, int channel)
            => _sockets.Message(connection.Id, data, size);

        internal void Forget(Connection connection)
        {
            lock (_sync)
            {
                Connecting.Remove(connection);
                Connected.Remove(connection);
            }
        }
    }

    internal sealed class SteamDialer : ConnectionManager
    {
        private readonly SteamSockets _sockets = SteamSockets.Creating;

        public override void OnConnected(ConnectionInfo info)
        {
            base.OnConnected(info);
            _sockets.Changed(Connection.Id, SteamLinkChange.Connected, info);
        }

        public override void OnDisconnected(ConnectionInfo info)
        {
            base.OnDisconnected(info);
            _sockets.Changed(Connection.Id, SteamLinkChange.Closed, info);
        }

        public override void OnMessage(IntPtr data, int size, long messageNum, long recvTime, int channel) => _sockets.Message(Connection.Id, data, size);
    }
}
