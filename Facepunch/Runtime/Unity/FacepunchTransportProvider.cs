using Netick;
using Netick.Transports.Facepunch;
using UnityEngine;

namespace Netick.Unity
{
    /// <summary>The Steam transport as an asset (Create > Netick > Transport > Steam (Facepunch)) for host-client
    /// sessions without a lobby: a client dials the host with <c>sandbox.Connect(steamId.ToString(), VirtualPort)</c>.
    /// A session in a lobby, as every peer-to-peer one is, starts with a <see cref="FacepunchTransport"/> given the
    /// lobby (<see cref="FacepunchTransport.Lobby"/>).</summary>
    [CreateAssetMenu(fileName = "Steam Transport", menuName = "Netick/Transport/Steam (Facepunch)", order = 3)]
    public sealed class FacepunchTransportProvider : NetworkTransportProvider
    {
        [Tooltip("The Steam virtual port every member listens on and dials. Members of one game must use the same one. Default: 0")]
        public int  VirtualPort;
        [Tooltip("Accept connections from other members. Leave it on so any member can be dialed, as a mesh and host migration need. Default: on")]
        public bool Listen = true;
        [Tooltip("Run Steam's callbacks from this transport's poll. Turn it on only if nothing else in the game runs them. Default: off")]
        public bool RunSteamCallbacks;

        public override INetworkTransport MakeTransportInstance()
            => new FacepunchTransport { VirtualPort = VirtualPort, Listen = Listen, RunSteamCallbacks = RunSteamCallbacks };
    }
}
