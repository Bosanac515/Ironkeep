# Security

## Report a problem

Please don't open a public issue for a security problem. On this project's GitHub page, open **Security**, then **Report a vulnerability**. Only the maintainer sees it.

Say what you did, what happened, and which version you have (Settings shows it). A small example helps. Leave out passwords, keys and personal files.

Only the newest version gets fixes.

## What Ironkeep protects against, and what it doesn't

- Ironkeep's own code never runs as admin. Admin actions run Microsoft's signed tools, one at a time, after the Windows prompt. The full list is `Admin` in `src/Tools.cs`.
- It has no third-party code packages. It starts KeePassXC, restic and WireGuard as separate programs, and installs them only from winget after you agree.
- The AI is optional and can only pick from fixed lists. It never runs anything.
- Keys you save are encrypted by Windows for your account. A program that already runs as you can still read them, and could also change Ironkeep's own files when it's started with Start Ironkeep.cmd, because that builds it in your user folder. Install Ironkeep puts it in Program Files instead, where that takes an admin.
- Ironkeep doesn't replace your antivirus. Microsoft Defender, or the one you use, does the malware checks.

Finding a way around any of the points above, or a way to make Ironkeep delete or change something the user didn't approve, counts as a security problem.
