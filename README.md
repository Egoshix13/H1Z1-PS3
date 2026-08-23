# H1Z1 2017 C# Server

An unofficial C# local server for the H1Z1: King of the Kill Preseason 3
client from 2017.

## Required client

- Game build: `0.23.4.161178`
- Client protocol: `1087`
- `H1Z1.exe` size: `54,908,352` bytes
- `H1Z1.exe` SHA-256:
  `a03e8f6d7d5db772ea2b94aa17f8d2849b1127c5c249cc8cb3bb6bd2df98a112`

The game client is not included. Other versions are not supported.

## Features

- Login, character creation, local account saving and Z2 world streaming
- Random parachute drop and a new safe-zone route each match
- Fast ground looting, proximity inventory, equipment, dropping and crafting
- Shooting, reloads, projectiles, damage, healing and weapon skins
- Doors that remain usable during reloads and medical actions
- Cars, pickup trucks, ATVs and off-roaders with fuel, condition and boost
- Clothing, backpacks, armour, wardrobe selections and persistent skins
- Gas progression, match completion, reset and lobby admission handling
- F8 developer console with commands such as `/help`, `/give`, `/tp`,
  `/spawncar`, `/godmode`, `/heal`, `/gas`, `/startmatch` and `/lobby`

This is an alpha focused on local solo play. Airdrops, spectator mode,
duo/fives groups, daily challenges and a real voice service are not complete.

## Build from source

Install the .NET 10 SDK, then run:

```powershell
dotnet build .\H1Z1.Server.csproj -c Release
dotnet build .\tools\ToggleConsole\ToggleConsole.csproj -c Release
```

To publish self-contained Windows x64 executables:

```powershell
dotnet publish .\H1Z1.Server.csproj -c Release -r win-x64 --self-contained true
dotnet publish .\tools\ToggleConsole\ToggleConsole.csproj -c Release -r win-x64 --self-contained true
```

For normal play, use the prebuilt Windows release ZIP. Extract the complete
archive, copy `ClientConfig.example.ini` beside your client as
`ClientConfig.ini`, run `Start-H1Z1.cmd`, launch the game, and press `F8`.

The server is intended for local/private testing. Do not expose its UDP ports
directly to the public internet: local and private-network sessions receive
developer permissions and opaque session IDs are accepted by default.

## Source layout

- `Account`, `Login`, `Soe` and `Zone`: C# server implementation
- `Data` and `RuntimeData`: required version-pinned game/server data
- `Compatibility`: exact-client compatibility checks
- `tools/ToggleConsole`: exact-build F8 console helper

## Licence

GPL-3.0. See `LICENSE`, `THIRD_PARTY_NOTICES.md` and `UPSTREAM_AUTHORS`.

This project is unofficial and is not affiliated with or endorsed by Daybreak
Game Company. H1Z1 and related names and assets belong to their respective
owners.
