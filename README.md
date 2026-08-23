# H1Z1-C-Server-for-29-March-2017
An unofficial C# server implementation for the 2017 H1Z1 Preseason 3 client, built for preservation, research, and community development.

---

How to run the H1Z1 2017 local server

Works on Windows 10/11 (64-bit). Nothing to install — .NET is bundled.

1. You need the right game client

This server only works with one exact build of H1Z1: King of the Kill (Preseason 3, 2017). Check your H1Z1.exe before doing anything else:

- Build: 0.23.4.161178
- H1Z1.exe size: 54,908,352 bytes
- SHA-256: a03e8f6d7d5db772ea2b94aa17f8d2849b1127c5c249cc8cb3bb6bd2df98a112

To check the hash, open PowerShell in your game folder and run:
Get-FileHash .\H1Z1.exe -Algorithm SHA256
If the hash does not match, this server will not work with your client. The game client is not included and we cannot provide it.

2. Download and extract

1. Download H1Z1-2017-CSharp-Server-Windows-x64-READY-TO-UPLOAD.zip from the Releases page.
2. Right-click the ZIP → Extract All… to any folder, e.g. C:\H1Z1Server\. Keep every file together.
3. (Optional) verify: Get-FileHash .\<zip> -Algorithm SHA256 should match the .sha256 file.

3. Point the game at the local server

1. Copy ClientConfig.example.ini from the extracted folder.
2. Paste it into your game folder (where H1Z1.exe is).
3. Rename it to ClientConfig.ini. If one already exists, back it up first, then replace it.

4. Start the server

1. Double-click Start-H1Z1.cmd.
2. Two windows open: the server, and a minimised "H1Z1 Developer Console" watcher (this makes F8 work).
3. If Windows Firewall asks about H1Z1.Server.exe, click Allow — it only listens on your own PC (UDP 20042 and 60000).
4. Wait for [login] listening on UDP 20042 and [zone] listening on UDP 60000 in the server window.

Leave the server window open while you play.

5. Start the game

1. Launch H1Z1.exe directly. Do not use LaunchPad.exe.
2. Create a character and play. Saves go to Server\accounts\.
3. Press F8 in game for the console: /help, /give, /tp, /spawncar, /godmode, /heal, /gas

Troubleshooting

- Defender / SmartScreen warns about the EXEs. They're unsigned — "More info → Run anyway". ToggleConsole.exe reads the game's memory to flip the console flag, so AV may flag it; allow it, or delete it if you don't need F8 (the server runs without it).
- Game closes ~1 second after launch. Known client-side issue — launch H1Z1.exe again.
- Stuck connecting / login fails. Check the server window shows both "listening" lines and that ClientConfig.ini sits next to H1Z1.exe with Server=127.0.0.1:20042.
- "This package is incomplete". Only part of the ZIP was extracted — extract the whole archive again.
- Fresh start? Close the server and delete Server\accounts\.

Important

Local / private play only. Do not forward the UDP ports to the internet — local connections get developer permissions automatically.

---
