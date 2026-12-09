SERVER MOVED FROM RAILWAY TO RENDER
====================================
The sync server now runs on Render (free tier) with a Neon PostgreSQL database. See README.md for deployment.
Every PC must get the NEW index.html: rebuild with Build-All-Portable-And-Setup.bat and reinstall.
On first start, a device that still had the old Railway address saved switches to the new server by itself
and uploads its local data and files. Open the app on your most complete PC first.

BRANCH OPS TRACKER v1.23.13 - FULL PACKAGE
==========================================
FIX IN THIS VERSION: "Open Folder" now opens Windows File Explorer from the installed EXE.
  Cause: the EXE was only a window launcher (Edge/Chrome --app on index.html). A web page cannot open
  File Explorer, and there was no desktop helper for the page to talk to, so it showed the
  "needs the desktop app / cannot be opened from a browser" message.
  Fix: BranchOpsTracker.exe now also runs a small local helper (127.0.0.1 only, token protected) that
  opens File Explorer, shows the folder picker, and lists/reads/opens staff files. index.html talks to it.
  Your data is NOT affected: the app page is still loaded the same way, from the same AppProfile folder.

BUILD (Windows):  double-click  Build-All-Portable-And-Setup.bat
   -> compiles BranchOpsTracker.exe (portable) and then, if Inno Setup 6.3+ is installed,
      Output\BranchOpsTracker_v1.23.13_Setup.exe   (installer)
   Inno Setup: https://jrsoftware.org/isdl.php   (the installer script refuses to compile if the .exe is missing)
   IMPORTANT: run the build .bat (not the .iss directly) so Launcher.cs is recompiled, then install the new Setup
   over the old one. An old installed copy keeps the OLD BranchOpsTracker.exe and index.html.

Portable only:   Build-Portable-EXE.bat

Staff folders
  Open Folder   -> opens the linked folder, or Y:\staff\<NAME> (created if missing; override with the
                   BO_STAFF_ROOT environment variable). If Y: is disconnected you get the real drive error.
  Change Folder -> native Windows folder picker. View Files -> files inside the app + the linked folder.
  Troubleshooting log: %LocalAppData%\BranchOpsTracker\launcher.log
  Always start the app from the Start-menu / desktop shortcut (BranchOpsTracker.exe), not by opening index.html.

Folders / files
  index.html                    the whole app
  Launcher.cs                   native launcher + desktop helper source (C# 5, compiled by Windows' own csc.exe)
  BranchOpsTracker.iss/.ico     Inno Setup script + icon
  branchops_*.py, backup_config.example.json   local one-way backup scripts
  electron_staff\               only for a separate Electron build - NOT used by the installed EXE
