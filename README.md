# Pixport

**Back up your iPhone's photos and videos to a Windows PC: plug in, click one button.**

Pixport is a small Windows 10/11 app. Connect your iPhone with a USB cable, pick a folder, and press **Back up now**.
It copies every photo and video, sorts them into folders by the date they were taken, and remembers what it already
copied, so the next backup only grabs what's new.

- **One file, nothing to install.** `Pixport.exe` (about 300 KB) runs on the .NET Framework 4.8 that's built into Windows 10 and 11.
- **Copy or Move.** *Copy* (the default) connects read-only and never changes the iPhone. *Move* deletes the originals from the iPhone,
  but only after each copy on the PC has been read back and matched the original byte-for-byte.
- **Starts copying within seconds.** The phone is read one folder at a time (about 1,000 photos each), and each folder is copied right after it's read. There's no long scan first.
- **Incremental and resumable.** Stop at any time, or unplug the phone. Next time it continues where it left off and never makes duplicates.
- **Safe copies.** Each file is downloaded to a temporary file, checked for completeness, then moved into place. A dropped cable never leaves a half-written photo behind.
- **Sorted by date taken.** The date is read from the photo's own metadata (JPEG/HEIC EXIF, MOV/MP4 headers). If that's missing, Pixport falls back to the phone's date.
- **Back up part of it when space is short.** Choose a percentage (by size) or "as much as fits", starting from the oldest or the newest items. Afterwards Pixport tells you which dates were covered. Back up the rest later and nothing is copied twice.
- **Never fills the drive completely.** It always leaves 2 GB free for Windows. When the drive fills up it stops cleanly, and the next run continues.
- **Keeps the PC awake** while backing up. It also warns you if the folder syncs to OneDrive.

## Getting started

1. **Run `Pixport.exe`** from `dist\`. The exe isn't code-signed, so Windows SmartScreen may say "Windows protected your PC".
   Click **More info > Run anyway**.
2. **Connect your iPhone** with a USB cable and **unlock it**. When it asks *"Trust This Computer?"*, tap **Trust** and enter your passcode.
3. If the iPhone doesn't appear in Pixport, install the free **Apple Devices** app from the Microsoft Store (it installs Apple's
   USB drivers). Then unplug and reconnect the phone.
4. Choose where to save (default: `Pictures\iPhone Backup`) and click **Back up now**.

### Recommended iPhone setting

On the iPhone, open **Settings > Apps > Photos** (older iOS: **Settings > Photos**). Under **Transfer to Mac or PC**, choose **Keep Originals**.
With *Automatic*, the iPhone converts HEIC/HEVC to JPEG/H.264 during the transfer, and that conversion is a common cause of transfer errors.
To view HEIC photos on Windows, install **HEIF Image Extensions** from the Microsoft Store.

## Options

| Option | Choices |
| --- | --- |
| Folders | **By month** `2024\2024-05` (default), **By day** `2024\2024-05-17`, **Same folders as on the iPhone** (`100APPLE`...), **All in one folder** |
| Copy | Photos and videos, Photos only, Videos only. `.AAE` edit-sidecar files are always skipped. |
| How much | **Everything** (default), **A percentage of it** (by total size: 50% = half the gigabytes), or **As much as fits on the drive** |
| Start from | For partial backups: **Oldest first** (from the beginning of the timeline) or **Newest first** (from the end) |
| Mode | **Copy** (default, read-only) or **Move**: delete the originals from the iPhone after checking each copy. Never remembered, so the app always starts in Copy mode. |
| Only copy new items | On (default): items copied before are skipped, even if you've since moved or deleted them in the backup folder. Off: anything missing from the backup folder is copied again. |

### Move: free up the iPhone

With **Mode: Move**, Pixport asks for confirmation, then:

1. Copies everything as usual. While copying, it computes a SHA-256 fingerprint of what the iPhone sends, reads the saved file
   back from the PC's disk and compares the two.
2. Re-checks items that earlier backups already copied to this folder against the iPhone, byte-for-byte. If an old copy is missing
   or different, it copies the item again first.
3. Only **after all copying is done**, deletes from the iPhone the items that passed the check. A Live Photo (`IMG_1234.HEIC` + `IMG_1234.MOV`)
   or an edited photo (`IMG_E1234.HEIC`) is deleted only when **every** part of it was backed up, because deleting one part may delete the whole photo.
   With *Photos only*, Live Photos therefore stay on the phone.
4. If you stop the backup, the cable comes loose, or the drive-full message appears during reading, nothing that wasn't verified is deleted.
   (Stop or a lost phone means nothing is deleted at all.)

Important:
- Deleting over USB is permanent. The photos don't go to the iPhone's *Recently Deleted* album.
- If **iCloud Photos** is on, deleting on the iPhone also removes the photo from iCloud and your other devices. Some iPhones with iCloud
  Photos refuse deletes from a PC. Pixport then stops trying after 3 refusals and tells you; your copies are unaffected.
- `.AAE` files (edit instructions) are not copied or deleted.

### Not enough space for everything?

Example: the iPhone holds 136 GB, but the laptop has 122 GB free.

1. Set **How much** to *As much as fits on the drive* (or e.g. *A percentage of it* = 50%) and **Start from** to *Oldest first*.
2. Click **Back up now**. Copying starts right away from the chosen end. The progress shows which month it has reached,
   and the summary at the end says what was covered, e.g. *"This backup covered the oldest 50% of your library: 9,105 items (68 GB),
   taken Mar 2021 - Aug 2023. 9,297 items are left for a later backup."*
3. Later, after moving those to an external drive or freeing space, run it again on the same folder with *Newest first*, or *Everything*.
   Items already copied are skipped, so you get the rest without duplicates.

The percentage counts gigabytes, not number of items, because disk space is what's limited. The timeline follows the iPhone's
folders, read in name order (newer iPhones name them by month, e.g. `202305__`), and the items in each folder are sorted by the date the
iPhone reports. Items without any date go at the end of their folder. For a percentage, Pixport copies only what is certainly inside it
while it's still reading (50% of what it has read so far is always within 50% of the whole library). The exact cut-off is settled when
reading finishes.

Name clashes (two different photos both called `IMG_0001.JPG`) are kept side by side as `IMG_0001 (2).JPG`.

## Where things are stored

| What | Where |
| --- | --- |
| Your photos | The folder you pick |
| List of already-copied items | `<backup folder>\.pixport\index.tsv` (hidden). Delete it to start over. |
| Logs (the "Show details" link) | `%LocalAppData%\Pixport\Logs` |
| Settings | `%AppData%\Pixport\settings.txt` |

## Troubleshooting

| Problem | Try this |
| --- | --- |
| "No iPhone connected" | Unlock the phone, try another cable or USB port (some cables only charge), install **Apple Devices** from the Microsoft Store, then reconnect. |
| "No photos found" | The phone is locked or hasn't trusted this PC. Unlock it, tap **Trust**, unplug and replug. |
| Some items couldn't be copied | Click **Back up now** again; failed items are retried. If you use iCloud Photos with *Optimize iPhone Storage*, items that live only in iCloud can't be copied over USB. Switch to *Keep Originals* (see above). |
| Lost connection mid-backup | Keep the phone unlocked (set *Auto-Lock* to *Never* temporarily for big backups), reconnect, click **Back up now**. It resumes. |
| "Can't look for devices" | On Windows "N" editions, install the Media Feature Pack (Settings > Apps > Optional features). |

**Try it without a phone:** `Pixport.exe --demo` simulates an iPhone with 60 placeholder files (Move "deletes" them from the
simulated phone until you restart the app).

## Building from source

Requires the [.NET SDK](https://dot.net) (6 or newer) on Windows:

```cmd
build.cmd                                        :: -> dist\Pixport.exe
dotnet run --project tests\EngineTests -c Release :: engine tests (simulated phone)
```

On Linux/macOS it also builds, against Mono's reference assemblies (`apt install mono-devel`).

```
src/Pixport/
  Core/            Platform-independent backup engine (scan, plan, copy, verify, index), date reader, naming
  Device/          iPhone access via Windows Portable Devices (WPD), dedicated device thread, demo phone
  Native/          Folder picker, free space, keep-awake
  MainForm.cs      The window
tests/EngineTests/ Engine tests against a simulated phone, plus sample JPEG/HEIC/MOV/MP4 files
third_party/MediaDevices/  WPD wrapper (MIT), compiled in, with a few robustness fixes (see PATCHES.md)
```

### How it works

The iPhone exposes its camera roll (`Internal Storage\DCIM`) to Windows over USB through
[Windows Portable Devices](https://learn.microsoft.com/windows/win32/windows-portable-devices). That's the same channel
File Explorer and the Photos app use. Pixport talks to it through the MIT-licensed
[MediaDevices](https://github.com/Bassman2/MediaDevices) library by Ralf Beckers, with all COM calls on one dedicated
background thread.

A backup run works like this, one phone folder at a time (the iPhone answers one request at a time over USB, so Pixport
alternates: read a folder, copy it, read the next):
1. List the folder's files.
2. Skip the ones already recorded in `.pixport\index.tsv`. A file is identified by its name and size, which still works after iOS renumbers its DCIM folders.
3. Check the file still fits (2 GB is always left free).
4. Download each file to `.pixport\incoming\*.part`. Retry up to 3 times on errors, and verify the size (or, if the iPhone converted the file, verify its structure).
5. Read the date taken from the file, move it into its dated folder, set the file's timestamp, and record it in the index.

The log ("Show details") records how long each phone folder took to read.

## License

MIT. See [LICENSE](LICENSE). Includes MediaDevices (MIT, (c) Ralf Beckers).
