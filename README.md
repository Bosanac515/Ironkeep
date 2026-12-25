<p align="center">
  <img src="docs/banner.svg" alt="BosaTek Ironkeep: nothing changes until you say so" width="100%">
</p>

<p align="center">
  <a href="https://github.com/Bosanac515/Ironkeep/actions/workflows/test.yml"><img src="https://github.com/Bosanac515/Ironkeep/actions/workflows/test.yml/badge.svg" alt="tests"></a>
  <img src="https://img.shields.io/badge/Windows-11-6ba0d6" alt="Windows 11">
  <img src="https://img.shields.io/badge/.NET-10-6ba0d6" alt=".NET 10">
  <img src="https://img.shields.io/badge/status-beta-e5a94c" alt="Beta">
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-green" alt="MIT license"></a>
</p>

<p align="center">
  <a href="#start-it">Start it</a> ·
  <a href="#whats-in-it">What's in it</a> ·
  <a href="#promises">Promises</a> ·
  <a href="#what-each-action-does-and-how-to-take-it-back">Undo</a> ·
  <a href="SECURITY.md">Security</a>
</p>

# BosaTek Ironkeep

A free security and PC-care app for Windows 11. It turns on and explains the protection Windows already has, adds what's missing with trusted free tools, and never changes anything until you say so.

![The Health page, with the score and the castle tower](docs/health.png)

**This is a beta.** It has been used on very few PCs. Make a restore point before you change much, and keep a backup of files you can't replace. It isn't signed yet, so Windows warns about it, and Smart App Control blocks it (more on that below).

## Start it

Download the project, unpack it, and double-click **Start Ironkeep.cmd**. It builds the app on your own PC from the code you can read here. It needs Microsoft's free .NET 10 SDK, and offers to install it if it's missing. After the first run, you can also open Ironkeep from the Start menu. Use Start Ironkeep.cmd again after an update. If Ironkeep is still open, it asks to close it first.

To install the .NET 10 SDK yourself instead, run this in Terminal, then open Start Ironkeep.cmd:

```
winget install -e --id Microsoft.DotNet.SDK.10
```

## Put it on another PC

1. On a PC where Ironkeep already runs, double-click **Copy to another PC.cmd**. It makes a small folder called "Ironkeep for another PC".
2. Take that folder to the other PC on a USB stick, and copy it to the desktop.
3. Double-click **Install Ironkeep** in it. It gets Microsoft's .NET Desktop Runtime if it's missing, puts Ironkeep in Program Files and adds it to the Start menu. Windows asks for your permission.

Run it again with a newer copy to update. To remove Ironkeep, turn off background watching, scheduled cleaning, automatic backups and backup reminders, close it, and delete `C:\Program Files\BosaTek Ironkeep`.

Ironkeep is made for Windows 11. It also opens on Windows 10, but that's barely tested, and some settings there don't exist or have other names. On an old PC with a spinning hard drive, looking through files takes longer, because Ironkeep reads one at a time there.

## What's in it

| Page | What it does |
|---|---|
| Health | Your PC's protection as a castle tower, with a score out of 100. A button under the tower goes through every recommendation one by one. Press "I'm fine with this" and something stops counting against you. |
| Security | Every antivirus Windows knows about, quick, full, folder and offline scans, threats and how to remove them, stronger Defender options, a daily scan that catches up when your PC was off, and blocking unfamiliar apps with exceptions |
| Arrivals | Checks every new download, app and startup entry. Keeps a history, and can lock a file away, delete it or put it back. Second opinion looks a file up on VirusTotal and Hybrid Analysis by its fingerprint. |
| Firewall | Firewall for each kind of network, which apps are online now, block an app from the internet, see which apps accept connections. If another firewall such as Norton's is in charge, it says so, because blocks only work in the one that is. |
| Privacy | 13 switches for what Windows shares and the ads it shows, and which apps used your camera and microphone |
| Passwords | Opens KeePassXC after an antivirus check, makes passwords, guided import, leaked-password check, and which known breaches your email address is in |
| VPN | Step-by-step WireGuard setup that works with Proton VPN's free plan (no card needed, one device at a time), and checks VPN files for danger before you use them |
| Backup | Step-by-step setup, encrypted backups with restic to a drive you plug in or to Keybase, test restores, restore, a reminder when a backup is overdue, and backups that run by themselves if you turn them on |
| Storage | Every drive in one file browser, as a list or blocks, with filters and sorting. Ways to save space, duplicates side by side, photos that look alike, bulk recycle and move, cleanup for every browser, scheduled cleaning, drive care, names of recently deleted files, file recovery, shredder |
| Startup | Every startup app with its logo, what it is, who signed it, and a warning if it looks odd |
| Performance | Live graphs, what's in this PC (make, model and parts), what's slowing the PC down and one button to fix it, what each app uses, end or slow down apps, before and after |
| Updates | Windows and app updates, one button for newer drivers from Windows Update, and the drivers you have |
| Apps | Apps, Store apps and games from every launcher, by size or last use, what you may not need, Microsoft's extra apps with what each one does, AI suggestions with a reason and a tick for each, uninstall the proper way with a preview, leftovers from removed apps |
| Gaming | Game boost, end apps or stop them starting with Windows, Windows' gaming settings, graphics card for each game, graphics driver age |
| Advisor | Optional AI (your own Groq or Gemini key). Ask it anything about Ironkeep or this PC, let it suggest next steps and apps to remove, or have it judge a scam |
| Add-ons | Free extras for things Ironkeep doesn't do itself, each with its catch: Keybase, Cryptomator, Brave, uBlock Origin, breach alerts, Malwarebytes, AdwCleaner and Autoruns |
| Developer | Trust Kali and project folders in Defender, clear space inside Kali and give it back to Windows, back up or delete a whole Linux, find and delete VMware and VirtualBox machines, open ports, Windows' developer settings |
| History | Everything Ironkeep changed, with undo, and restore points with their space limit |
| Settings | Colors, strict score, sidebar, tour, AI key, debug report, check for a new version |

Anything slow shows a bar with how far it is and about how long is left. The same bar sits at the bottom of the sidebar, so you can use other pages meanwhile.

Alt+Enter or F11 switches to full screen. Right-click a page in the sidebar to pin, move or hide it.

## The score

Antivirus counts for 25 points, firewall and updates 15 each, backup 12, passwords and privacy 10 each, storage 8, startup 5. A real problem, like no antivirus, keeps the score under 60 and can't be waved away. The strict score counts everything, even what you're fine with. Areas Windows couldn't report on aren't counted. Optional diagnostic data isn't either, because Windows won't let you turn Smart App Control back on without it.

## Promises

- Nothing changes until you press a button, and you see the list first.
- Your own files go to the Recycle Bin. Only caches, crash reports, the Recycle Bin itself, and a shredded file, new download, password export or whole Linux you confirm are deleted for good.
- Ironkeep's own code never runs as admin. Admin changes use Microsoft's own signed tools, after the Windows prompt.
- It goes online only when you ask the AI, check a password or email address, look for and install apps, check for a new version, or open a page about a threat, file or add-on. A password is never sent, only the start of its fingerprint. An email address is sent whole, to XposedOrNot. If you back up to Keybase, Keybase uploads the backup.
- No ads. Nothing runs in the background unless you turn on scheduled cleaning, automatic backups, backup reminders or background watching. All are off at first. While Ironkeep is open, it reads its other pages ahead so they open at once. That only looks at this PC.
- The AI can't change anything. Suggestions come from a fixed list, and you press the button. You see what's sent before a conversation starts. File names, serial numbers and keys are never sent.
- Keys are encrypted by Windows for your account. Names, folders and keys are removed from logs.
- No third-party code packages.
- If Windows doesn't answer, it says so. It never guesses "good".

App updates, uninstalls, installs and emptied Recycle Bins can't be undone.

## What each action does, and how to take it back

| Action | What happens | Taking it back |
|---|---|---|
| Privacy, startup and Defender switches | One Windows setting changes. Startup apps stay installed. | Undo in the message, or in History |
| Moving files to the Recycle Bin | They leave their folder, and the space comes back when the bin is emptied. | Restore them from the Recycle Bin |
| Clearing caches and temporary files | Apps build them again. The first start or game after that can be slower. | Not needed |
| Uninstalling an app or game | Its own uninstaller runs. Settings and saved games often stay, and Ironkeep offers to clear those separately. | Install it again |
| Removing Microsoft's extra apps | Windows removes them for your account, with anything saved inside them. | Get them from the Microsoft Store |
| Installing drivers | They come from Windows Update, after a restore point if those are on. | Go back to the restore point |
| Restore points | Windows saves its settings and system files, not your own files. | Delete them by lowering their space limit |
| Block unfamiliar apps | Defender stops programs few people have and nobody signed. It can stop small tools. | Allow one app, or turn it off, on the Security page |
| Ransomware protection | Only trusted apps can change Documents, Pictures and Desktop. It can stop coding tools. | Allow one app, or turn it off, on the Security page |
| Turning off optional diagnostic data | Microsoft gets less, but Smart App Control can't be turned on again. | Turn it on again. That may not bring Smart App Control back |
| Shrinking the sleep file | Hibernate goes away. Sleep and fast startup stay. | Set it back in Storage |
| Locking a file away in Arrivals | It moves to Ironkeep's own folder and can't run. | Put it back in Arrivals |
| Trusting a folder or Kali | Defender stops checking it, so malware in there isn't caught. | Turn it off on the Developer page |
| Shredding a file | It's overwritten and gone. | Nothing brings it back |
| Setting up a backup | restic makes encrypted copies. Only the recovery key opens them. | Restore on the Backup page. Without the key, nobody can |
| Deleting a virtual machine | Its whole VMware or VirtualBox folder moves to the Recycle Bin, with everything saved inside the machine. Ironkeep refuses if the folder holds anything else, if the machine is open, or if a linked copy needs its disk. | Restore it from the Recycle Bin. For VirtualBox, open its .vbox file afterwards |
| Deleting a Linux, such as Kali | The Linux you open in Terminal is erased with everything in it. You type its name first. | Nothing brings it back. Press Back up first if you might need it |
| Clearing space in Kali | Old installers, old logs and download caches go. Tools, wordlists and your files stay. | They download again when needed |
| Backing up Kali | Linux shuts down. Ironkeep copies its whole disk to a folder you choose and checks the copy byte for byte. The copy isn't encrypted. | Delete the copy |
| Shrinking Kali's disk | Linux shuts down. Ironkeep makes a copy and checks it, WSL's own tool shrinks the disk, and Ironkeep starts Linux twice, reads every file's details and writes a test file. If anything is wrong, the copy goes back by itself. | Put it back on the Developer page, until you delete the copy |

Shrinking is optional. It only gives space back to Windows, and Kali runs the same without it. Ironkeep says how much you'd get back first, and doesn't offer it for less than 5 GB. It needs WSL 3.0.1 or newer, and room for the copy. WSL's shrinking is new and there are a few reports of trouble with it, so back up Kali to another drive first if you can't replace what's in it. Ironkeep doesn't use DiskPart for it, because that has left some Linux disks unreadable.

## Why Ironkeep doesn't run as admin

An admin program can change anything, so a mistake in it, or malware that swaps its files, could too. With **Start Ironkeep.cmd** it's built in your own user folder, where any program you run could swap them. So it stays a normal app and asks Windows for admin one action at a time, using Microsoft's own signed tools. **Install Ironkeep** puts it in Program Files, where only an admin can swap its files. It still runs as a normal app there.

## Smart App Control

Windows' Smart App Control blocks every unsigned program and can't make exceptions, so it blocks Ironkeep too. Turn it off to use Ironkeep, then turn on **Block unfamiliar apps** on the Security page. It's a Defender rule that does a similar job, and it lets you allow the apps you know. Ironkeep allows only its own two files, `Ironkeep.exe` and `Ironkeep.dll`. Defender still scans allowed apps for malware.

## Ransomware protection and OneDrive

Ransomware protection never turns OneDrive on. Windows Security may suggest OneDrive on the same page, and you can ignore that. Before it goes on, Ironkeep lists the apps it could stop, has Defender check each one, and allows the ones you tick.

It also stops build tools like `dotnet.exe` from writing in Documents. Start Ironkeep.cmd builds a copy in AppData, so Ironkeep itself works either way. If you write code in Documents, leave the protection off. Allowing `dotnet.exe`, Python or Node would let any script through.

## How the storage ideas work

They go by a file's kind, age and place. "Opened" dates are only used when Windows keeps them. Nothing is ticked for you, files go to the Recycle Bin, and one copy of a duplicate always stays. If you ask the AI, it sees kinds, sizes and ages, never names or folders.

Duplicates are compared byte by byte, never by name. Copies inside apps, games, websites and code projects are left out, because those look for their own copy. Ironkeep recognizes them by signs like program files, project files, and folders that start with a dot, so it can miss one. Use Compare before you clear a file you don't recognize.

A line with a lock belongs to Windows or an app. Apps and games go through their own uninstaller instead.

## Deleted files

Windows logs the names of deleted files on each drive until the log is full, and Ironkeep shows how far back yours goes. That's names only. Most SSDs wipe the contents soon after deleting, so recovery often fails there. A backup is the real protection.

## What Arrivals can and can't do

Microsoft Defender does the malware check. Ironkeep adds who signed a file, which website it came from, tricks in its name, a history, and a place to lock files away. It watches your Downloads folder, installed apps and startup entries. It doesn't watch other folders, but Defender does.

## Left out on purpose

- Registry cleaner: Microsoft doesn't support them, and they can break Windows.
- Memory booster: it pushes your apps out to disk, so they get slower when you go back to them.
- Clearing browser history and cookies: it signs you out and can't be undone, so Ironkeep opens the browser and tells you which keys to press.
- Turning protection off for games: the speed you'd gain is small, and the risk isn't.

## When something goes wrong

Settings, **Copy report**, then paste it into a new issue on GitHub. Names, folders and keys are taken out, but read it before you post it. For a security problem, see `SECURITY.md` instead. If the app won't open, look in `%LOCALAPPDATA%\Ironkeep\logs`.

## For developers

```powershell
dotnet run --project tests    # more than 300 checks, never touches your real settings
```

GitHub runs the same checks on Windows after every change (`.github/workflows/test.yml`). On a machine that's thrown away afterwards, it also opens every page, really changes Defender, firewall and schedule settings (`tests/Real.cs`), starts, copies and installs Ironkeep like someone new would (`tests/newuser.ps1`), and clicks through every page to catch a window that freezes (`tests/clicks.ps1`). Those refuse to run anywhere else.

- `Checks.cs` asks Windows. `Verdicts.cs` decides what the answers mean.
- `Fixes.cs` makes every change and its undo. `Admin` in `Tools.cs` is the full list of admin actions.
- `Score.cs` works out the score. `Protect.cs` reads Defender, the firewall, connections, WSL and drivers.
- `Guard.cs` checks new files. `Schedule.cs` starts cleaning, backups and reminders on a timer. `Backup.cs` runs restic. `Vms.cs` finds and deletes virtual machines. `AddOns.cs` is the list of add-ons. `Leftovers.cs` finds what removed apps left.
- `Savings.cs` finds space to save. `Explorer.cs` is the file browser. `Meter.cs` reads the live numbers and decides what slows a PC down. `Installed.cs` and `Games.cs` find apps, Store apps and games. `Deleted.cs` reads Windows' log of deleted names. `Walk.cs` is the walkthrough on Health.
- `Trust.cs` knows apps by name and checks signatures. `Icons.cs` holds the pixel drawings.
- `Pages.cs` and `MorePages.cs` describe the pages. `Theme.xaml` and `MainWindow.xaml` draw them.
- Start Ironkeep.cmd copies the source to `%LOCALAPPDATA%\Ironkeep-source` and builds it into `%LOCALAPPDATA%\Ironkeep-build`, so OneDrive doesn't sync either. Keep them apart: .NET skips source inside its own output folder.

`words.txt` is the EFF's long word list, CC BY 3.0, Electronic Frontier Foundation.

## License

[MIT](LICENSE)
