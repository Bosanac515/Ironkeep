# BosaTek Ironkeep roadmap

## Rules for every step
- Security comes first. Ironkeep's own code never runs as admin.
- Build on Windows' own tools and trusted apps.
- Every change can be undone where Windows allows it, and nothing is removed without approval.
- The window never freezes: slow work runs in the background and can be stopped. (idea from Arke)

## Built, version 1.0 beta 11
1. The VPN steps open Proton's free sign-up directly, past the offer for a paid plan, and say what's free and what isn't

## Built, version 1.0 beta 10
1. Second opinion goes straight to the file's report on Hybrid Analysis. Their new search page ignored the old link

## Built, version 1.0 beta 9
1. Second opinion opens Hybrid Analysis next to VirusTotal, and works on every download, not only the ones with a warning
2. Every VMware and VirtualBox machine with its folder and size, and a search of every drive for forgotten ones
3. Delete a virtual machine (to the Recycle Bin) or a whole Linux (for good, after typing its name)

## Built, version 1.0 beta 8
1. Quick clicking: pages are read ahead once Health is done, stay drawn, and are only read again when something may have changed
2. Windows Update is asked once instead of once per page
3. Backups that run by themselves, daily or weekly. Off until you turn them on, never delete an old version, and say so when none has worked for about a week

## Built, version 1.0 beta 7
1. Start Ironkeep offers to install .NET when it's missing. Before, its window closed without a word
2. If the build tool itself crashes, it says why instead of blaming the antivirus
3. A button in Settings that checks for a new version
4. Every change is tested on a real Windows machine: all pages, Defender options, firewall blocks, schedules, and starting, copying and installing Ironkeep

## Built, version 1.0 beta 6
1. The Firewall page says when another firewall, such as Norton's, is in charge, and never calls an app blocked when it may still be online
2. Has your email address leaked? Looks it up in known breaches with XposedOrNot
3. A daily quick scan by Defender around noon that catches up when it was missed
4. A weekly note when a backup is overdue
5. The castle's walls and gate turn green when every layer is good

## Built, version 1.0 beta 5
1. The Security page opens on PCs where Norton or another antivirus is in charge
2. The README shows the command that installs the .NET 10 SDK

## Built, version 1.0 beta 4
1. Backing up Kali has a Stop button, and the line keeps it when you come back to the page
2. A slow drive no longer freezes the window at the end of a copy

## Built, version 1.0 beta 3
1. Every page where you can tick things has the bar at the bottom with a button to accept them, Gaming and Performance included
2. Ticks stay when you look at another page and come back
3. Updates can check again, and no longer shows updates that already went in
4. Apps you untick during a game boost go back to normal speed
5. Buttons that take a moment show right away that they're working, and none stays silent

## Built, version 1.0 beta 2
1. Copy to another PC and Install Ironkeep: Program Files, Microsoft's small .NET runtime, no developer kit
2. Windows versions that no longer get security fixes aren't called up to date
3. Reads one file at a time on spinning hard drives

## Built, version 1.0 beta
1. Bars with time left on everything slow, on the line itself and in the sidebar
2. Back up a whole Linux to another drive, without changing it
3. Shrinking says what you'd get back first, writes a test file, and checks twice with a restart in between
4. Ready for GitHub: tests on a real Windows after every change, and a way to report security problems

## Built, version 0.11
1. Ask the Advisor anything. It reads the README as its manual and knows this PC. A question mark beside each line and a button in each box fill in the question.
2. The AI suggests apps to remove in a list with ticks and reasons
3. This PC on Performance: make, model and parts
4. Shrinking a Linux disk uses WSL's own tool instead of DiskPart, with a checked copy that goes back by itself if anything is wrong

## Built, version 0.10
1. Drives, duplicates and photos are read many at a time. Reading the drive's own index would be faster still, but needs Ironkeep to run as admin, so it's out.
2. Microsoft's extra apps, with what each one does, removed in one go
3. Clears space inside Linux, then shrinks its disk file
4. Start Ironkeep.cmd closes the old version before it updates

## Built, version 0.9
1. Add-ons page. VeraCrypt isn't on it, because Microsoft blocked its driver signing in 2026.
2. Backups to Keybase's free online drive, never to a public or shared folder, and moving a backup to another place
3. A setting that Windows only shows to admins no longer stops a page

## Built, version 0.8
1. Every drive in one map, with filters and sorting both ways. Only Windows' and apps' own files are locked, and each lock says why.
2. Duplicates leave out app, game and project files, and copies can be compared side by side
3. Games from every launcher and Store apps, last used, suggestions, and proper uninstalls
4. "What's slowing this PC down" with one button, and driver updates through Windows Update
5. Walkthrough of every recommendation on Health
6. Names of recently deleted files, and how far back Windows' log goes
7. Ends a browser before clearing its cache, green and red for startup apps, new icon

## Built, version 0.7
1. File browser with list and blocks, space-saving ideas, bulk recycle and move, AI picks without file names
2. Performance page with live graphs, end task and speed-up ideas. Game boost can end apps too.
3. Checklist of apps to allow, scanned by Defender, before a protection goes on
4. Bulk ticking on every list, clearer on and off colors, one Windows prompt for several firewall changes
5. Guides for restore points, VPN and backup
6. Real sizes for Steam games

## Built, version 0.6
1. Block unfamiliar apps, with exceptions, in place of Smart App Control
2. Arrivals: checks new downloads, apps and startup entries, with history, lock away and delete
3. Scheduled cleaning, cleanup for 13 browsers, uninstall preview, leftovers
4. File recovery inside the app, and the Background page
5. Apps that are online now, and apps that used the camera or microphone
6. Typed warning before optional diagnostic data goes off, and it's out of the score

## Built, version 0.5
1. New look, dark by default. Sidebar sections, pin, move and hide.
2. Security and Firewall pages, scans, threats, stronger Defender options
3. Score with "I'm fine with this" and a strict score, welcome tour, quick setup
4. Developer page for Kali and trusted folders
5. Tune-up and gaming features: apps, cleanup, drive care, shredder, game boost
6. App logos, plain descriptions, signature checks, pixel drawings for drivers
7. Opens centered and never cut off, Alt+Enter for full screen

Built in 0.4: health check, fixes with undo, AI advisor, passwords, backup, VPN file check, debug report, launcher.

There is no admin helper. Admin changes run Microsoft's signed tools instead, which leaves nothing to attack.

## Next
- Private browser (Brave is an add-on for now)
- AntiTrack, hiding from website trackers (uBlock Origin is an add-on for now)

## Later
- Signed installer (Ironkeep-Setup.exe) with its own uninstaller, then a winget listing
- Code signing before a download for everyone
- Thinning out old backup versions, with a list of what goes first
- Watching an email address for new breaches (Have I Been Pwned's free alerts do that for now)
- Arke as an optional install after a security check. It's AGPL-3.0, so borrow ideas only, not code.
- A second backup place that runs at the same time
- Pentest each release
