# H1Z1 PreSeason 3 — C# Server for 29 March 2017

An unofficial C# server implementation for the 2017 H1Z1: King of the Kill
PreSeason 3 client, built for preservation, research, and community development.
This maintained fork continues the work from
[Mixcria/H1Z1-C-Server-for-29-March-2017](https://github.com/Mixcria/H1Z1-C-Server-for-29-March-2017).



https://github.com/user-attachments/assets/57b5035f-99f7-4f60-bf2e-95d55b8d7e9d


Full youtube video here: https://www.youtube.com/watch?v=xYZ_iCj9jV4



This is an alpha focused on local solo play. Airdrops, spectator mode,
duo/fives groups, daily challenges and a real voice service are not complete.

## Features

- Login, character creation, local account saving and Z2 world streaming
- Random parachute drop and a new safe-zone route each match
- Fast ground looting, proximity inventory, equipment, dropping and crafting
- Shooting, reloads, projectiles, damage, healing and weapon skins
- Destructible Z2 windows and fences for gunfire and vehicle collisions
- Doors that remain usable during reloads and medical actions
- Cars, pickup trucks, ATVs and off-roaders with fuel, condition and boost
- Clothing, backpacks, armour, wardrobe selections and persistent skins
- Gas progression, match completion, reset and lobby admission handling
- F8 developer console with commands such as `/help`, `/give`, `/tp`,
  `/spawncar`, `/godmode`, `/heal`, `/gas`, `/startmatch` and `/lobby`

---

# How to run the H1Z1 2017 local server

Works on Windows 10/11 (64-bit). Nothing to install — .NET is bundled.

## 1. You need the right game client

This server only works with **one exact build** of H1Z1: King of the Kill
(Preseason 3, 2017). Check your `H1Z1.exe` before doing anything else:

- Build: `0.23.4.161178`
- Client protocol: `1087`
- `H1Z1.exe` size: **54,908,352 bytes**
- SHA-256: `a03e8f6d7d5db772ea2b94aa17f8d2849b1127c5c249cc8cb3bb6bd2df98a112`

To check the hash, open PowerShell in your game folder and run:

```powershell
Get-FileHash .\H1Z1.exe -Algorithm SHA256
```

If the hash does not match, this server will not work with your client.
The game client is **not** included and we cannot provide it.

## 2. Download and extract

1. Download `H1Z1-2017-CSharp-Server-Windows-x64-READY-TO-UPLOAD.zip` from the
   [Releases](../../releases) page.
2. Right-click the ZIP → **Extract All…** to any folder, e.g.
   `C:\H1Z1Server\`. Keep every file in the package together.
3. (Optional) verify the download:
   `Get-FileHash .\H1Z1-2017-CSharp-Server-Windows-x64-READY-TO-UPLOAD.zip -Algorithm SHA256`
   should match the value in the `.sha256` file.

## 3. Point the game at the local server

1. In the extracted folder, copy `ClientConfig.example.ini`.
2. Paste it into your **game folder** (the folder containing `H1Z1.exe`).
3. Rename the copy to `ClientConfig.ini`. If a `ClientConfig.ini` already
   exists, back it up first, then replace it.

## 4. Start the server

1. Double-click `Start-H1Z1.cmd` in the extracted folder.
2. Two windows open: the server, and a minimised "H1Z1 Developer Console"
   watcher (this is what makes F8 work in game).
3. Windows Firewall may ask about `H1Z1.Server.exe` — click **Allow**. It only
   listens on your own PC (UDP 20042 and 60000).
4. Wait until the server window shows
   `[login] listening on UDP 20042` and `[zone] listening on UDP 60000`
   (takes a few seconds while it loads the world data).

Leave the server window open while you play.

## 5. Start the game

1. Launch **`H1Z1.exe` directly** from your game folder. Do **not** use
   `LaunchPad.exe`.
2. Create a character and play. Your character is saved locally in
   `Server\accounts\`.
3. Press **F8** in game to open/close the developer console. Useful commands:
   `/help`, `/give`, `/tp`, `/spawncar`, `/godmode`, `/heal`, `/gas`,
   `/startmatch`, `/lobby`.

## Troubleshooting

- **Windows Defender / SmartScreen warns about the EXEs.** The files are
  unsigned. Click "More info → Run anyway". `ToggleConsole.exe` reads the
  game's memory to toggle the console flag, so antivirus may flag it — allow
  it, or delete it if you don't need F8 (the server still runs without it).
- **Game closes about 1 second after launch.** This is a known client-side
  issue. Just launch `H1Z1.exe` again; it usually works on a retry.
- **Stuck at "connecting" / login fails.** Make sure the server window is open
  and shows both "listening" lines, and that `ClientConfig.ini` is next to
  `H1Z1.exe` and contains `Server=127.0.0.1:20042`.
- **"This package is incomplete" message.** You extracted only part of the ZIP.
  Extract the whole archive again.
- **Want a fresh start?** Close the server and delete `Server\accounts\`.

## Important

This server is for **local / private play only**. Do not forward its UDP ports
to the internet: local and private-network connections receive developer
permissions and opaque session IDs are accepted by default.

---

# Build from source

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

## Source layout

- `Account`, `Login`, `Soe` and `Zone`: C# server implementation
- `Data` and `RuntimeData`: required version-pinned game/server data
- `Compatibility`: exact-client compatibility checks
- `tools/ToggleConsole`: exact-build F8 console helper

## Licence

GPL-3.0. See `LICENSE`, `THIRD_PARTY_NOTICES.md` and `UPSTREAM_AUTHORS`.
This project contains logic and data derived from
[QuentinGruber/h1z1-server](https://github.com/QuentinGruber/h1z1-server)
(GPL-3.0), which is why it cannot be relicensed under MIT.

This project is unofficial and is not affiliated with or endorsed by Daybreak
Game Company. H1Z1 and related names and assets belong to their respective
owners.
