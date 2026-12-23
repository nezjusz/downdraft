# Downdraft

A lightweight download manager for Windows with a Fluent design. Small, with no dependencies.

- Pause and resume, even after restarting the app
- Retries dropped connections by itself
- Compares files with a published SHA-256 checksum
- Paste or drop several links at once
- Splits large files across several connections
- Notifications, and progress on the taskbar icon
- Browser extension for Chrome and Edge
- Tabs for downloading, done, errored, paused and archived
- Scans each file with the antivirus engines you choose before it appears in your folder
- Follows your accent colour, light or dark mode, and high contrast

Needs .NET Framework 4.8, which Windows 11 includes.

## Install

Run `DowndraftSetup.exe` from the latest release. It installs for your user only, needs no administrator rights, and can be removed in Windows Settings. `Downdraft.exe` also works on its own, but keep it out of your Downloads folder.

## Browser extension

Install Downdraft with the installer first. Then open Settings in Downdraft, press Show next to Browser extension, open the extensions page in Chrome or Edge, turn on Developer mode, choose Load unpacked and pick that folder.

Right-click a link and choose Download with Downdraft, or click the extension icon to send all downloads. Downdraft has to be open. Downloads that need you to be signed in do not work, because the extension does not share your cookies.

## Build

Uses the C# compiler that ships with Windows, so there is nothing to install:

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

This makes `Downdraft.exe` and `DowndraftSetup.exe`. Add `-Test` to run the engine tests instead, or `-Version 1.2.3` to set the version.

To publish a release on GitHub, open Actions, choose Release, press Run workflow and type the version.

Files are saved to your Downloads folder. To keep the files and the list somewhere else, pass a folder: `Downdraft.exe D:\Files`.

## Security

- The app never opens downloaded files, and Windows blocks its main process from starting any program.
- Scanners are started by a small helper process, only from their registered location and only if their signature is valid.
- A file that could not be scanned is never shown as clean.
- File names from servers are cleaned: no paths, hidden characters, shortcuts or other auto-run types.
- Redirects from https to http, or to anything that is not a web address, are blocked.
- The browser extension talks to the app through the browser's private messaging and a pipe only your Windows user can open. No network port is opened, and only this extension is accepted.
- Finished files carry the "from the internet" mark, so SmartScreen and Office still check them.

## License

[MIT](LICENSE)
