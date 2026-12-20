# Netick Facepunch Steam Transport

Carries Netick 3 traffic over Steam networking with [Facepunch.Steamworks](https://github.com/Facepunch/Facepunch.Steamworks).
Members are addressed by their SteamID and connected through Steam's relay network, supporting host-client and
peer-to-peer sessions with automatic Steam lobby host migration.

This is version 0.5.1.

## Installation (Unity / Netick for GameObjects)

1. Install [Netick for GameObjects](https://github.com/NetickNetworking/NetickForGameObjects).
2. Add [Facepunch.Steamworks](https://github.com/Facepunch/Facepunch.Steamworks) to your project (`Facepunch.Steamworks.*.dll` and `steam_api` native libraries for your target platforms).
3. In Unity, open **Window > Package Manager**, click **+** > **Add package from git URL...**, and enter:
   `https://github.com/NetickNetworking/NetickTransports.git?path=Facepunch`

Create a transport asset with **Create > Netick > Transport > Steam (Facepunch)**, or instantiate `FacepunchTransport` directly in code:

```csharp
var transport = new FacepunchTransport { Lobby = lobby };
```

See the [Transports documentation](https://netick.net/docs/3/host-client/articles/transports.html#steam-transport) for full setup and usage.

## Installation (Standalone C# / Netick SDK)

Add a project reference to `Facepunch/Netick.Transports.Facepunch.csproj` alongside [Netick SDK](https://github.com/NetickNetworking/NetickSDK):

```xml
<PropertyGroup>
  <NetickProject>path/to/NetickSDK/csharp/Netick/Netick.csproj</NetickProject>
</PropertyGroup>
<ItemGroup>
  <ProjectReference Include="path/to/NetickTransports/Facepunch/Netick.Transports.Facepunch.csproj" />
</ItemGroup>
```

If `NetickSDK` sits beside `NetickTransports`, `NetickProject` defaults to `../../NetickSDK/csharp/Netick/Netick.csproj`.

## License

Licensed under the [MIT License](LICENSE.md).
