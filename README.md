# HFS Reader

A Windows app for opening Mac-formatted external drives (HFS+, also called Mac OS Extended, Journaled). Browse, preview, copy, and, if you turn it on, edit.

![HFS Reader in the dark theme](docs/screenshot-dark.png)

> [!WARNING]
> **Back up your drive before you turn on Editing.** The app's writes pass its own checker and tests, but no Mac has verified them yet. If Windows says "You need to format the disk", choose **Cancel**: formatting erases the drive.

## Features

- Finds HFS+ drives when you plug them in, and opens raw disk images
- List and grid views, sorting, name search, thumbnails and previews
- Copy to your PC with a button or by dragging files out
- Add, rename, move and delete files, with a trash folder on the drive so you can restore them
- Drag in files or whole folders
- Back up installed Steam games straight to the drive, and restore them with one click
- Double-click a file to open it in its Windows program, then save your changes back to the drive
- Dark and light themes
- No network code or telemetry

![HFS Reader in the light theme](docs/screenshot-light.png)

## Steam games

Open a drive and choose **Steam games** in the sidebar. Backups go into a `Steam Games` folder laid out like a normal Steam library, so you can also copy them back by hand.

- Already copied a game folder to the drive by hand? If the game is still installed, choose **Use this copy**: only missing or different files are copied, and the folder moves into the backup layout.
- An existing backup is replaced only after the new one is complete, so an update temporarily needs space for both.
- Restore uses the Steam library with the most free space, and never touches a game that is already installed. Restart Steam afterwards.
- Workshop content, and saves that a game keeps outside its own folder, are not included.

## Staying safe

- **Drives always open read-only.** Editing is a separate switch, and it is off again each time you connect.
- **Damaged drives can't be edited.** Turning on Editing first checks the drive's whole structure.
- **Writes are journaled.** File data goes to free space first, then the index changes go through the drive's own journal, so an unplugged cable should leave either the old or the new state.
- **Admin rights are kept small.** The window runs as a normal user. A separate helper, approved through one Windows prompt, reads and writes only inside the chosen HFS+ partition.

## Limits

- No APFS or encrypted drives
- No drive letter in File Explorer; you work inside the app
- No formatting or repairing
- Time Machine folders and hard-linked files are read-only
- Ejecting has not yet been tested on a physical USB drive

## Build

You need Windows 10 or 11 (64-bit) and the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
dotnet publish src/HfsReader.App -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o dist
```

This creates `dist\HFS Reader.exe`, which runs without installing anything.

## Test

```powershell
dotnet test HfsReader.slnx
```

The tests include thousands of random operations compared with a reference model, and a simulated unplug at every write of an operation.

To try the app without a real drive, make a demo image, then choose **Open disk image** in the app:

```powershell
dotnet run --project tools/ImageGen -- demo.img
```

## Project layout

| Folder | Contents |
|---|---|
| `src/Hfs.Core` | The HFS+ engine: reading, writing, journal and checker. No Windows dependency. |
| `src/HfsReader.Helper` | Finds drives, and the admin helper that accesses the disk |
| `src/HfsReader.App` | The WPF app |
| `tools/ImageGen` | Creates HFS+ test images |
| `tools/DriveCheck` | Checks a real drive read-only and prints only counts and pass/fail |
| `tests` | Automated tests |

## Licence

[MIT](LICENSE). The bundled [Geist](https://github.com/vercel/geist-font) font has its own licence, the [SIL Open Font License](src/HfsReader.App/Assets/Geist-OFL.txt).
