<p align="center">
  <img src="src/SweetFtp.App/Assets/SweetFTP.png" width="96" alt="SweetFTP logo" />
</p>

<h1 align="center">SweetFTP</h1>

<p align="center">
  A modern FTP, FTPS and SFTP client for Windows, built with WinUI 3 and .NET 10.
</p>

<p align="center">
  <a href="https://github.com/edgeofsanity76/sweetftp/actions/workflows/build.yml"><img src="https://github.com/edgeofsanity76/sweetftp/actions/workflows/build.yml/badge.svg" alt="Build" /></a>
  <a href="https://github.com/edgeofsanity76/sweetftp/actions/workflows/test.yml"><img src="https://github.com/edgeofsanity76/sweetftp/actions/workflows/test.yml/badge.svg" alt="Test" /></a>
  <a href="https://github.com/edgeofsanity76/sweetftp/releases/latest"><img src="https://img.shields.io/github/v/release/edgeofsanity76/sweetftp?include_prereleases" alt="Release" /></a>
</p>

---

## Features

**Protocols and security**
- FTP, FTP over explicit TLS (FTPES), FTP over implicit TLS (FTPS), and SFTP (SSH)
- SFTP login with a password, keyboard-interactive auth, or a private key (OpenSSH or PuTTY `.ppk`, with optional passphrase)
- Server identities are checked on first use: SSH host keys and untrusted TLS certificates show their fingerprint, and you are warned loudly if a fingerprint changes
- Passive or active FTP mode, a choice of file-name encoding, and per-site timeouts

**Site Manager**
- Save favorite sites with their login details, grouped into folders and searchable
- Passwords and key passphrases are encrypted with Windows DPAPI, so only your Windows account on your PC can read them. They are never written to disk in plain text.
- Logon types: normal, anonymous, ask for password each time, or key file
- Set a default remote and local folder per site, and turn synchronized browsing on or off
- Import your sites from FileZilla (`sitemanager.xml`)
- Quick Connect bar that remembers recent hosts (but never their passwords)

**Transfers**
- Several transfers run at once (1–32 at a time), each on its own pooled connection
- Per-file and overall progress bars, with speed and time remaining
- Pause and resume the queue; cancel, retry, or move files to the top of the queue
- Failed transfers are retried automatically and continue from where they stopped
- Choose what happens when a file already exists: ask, overwrite, overwrite if newer, overwrite if different, resume, keep both (rename), or skip. You can apply one answer to all remaining files.
- Separate upload and download speed limits
- Whole folders transfer recursively, with exclude patterns (e.g. `Thumbs.db; *.tmp`)
- Keeps file modification times, and checks the file size after each upload

**Interface**
- Side-by-side local and remote panes with sorting, filtering, back and forward history, and an editable path box
- **Drag and drop** between the panes, from Windows Explorer into either pane, onto a folder row, and from the remote pane out to Explorer
- Compare folders: files that differ, or exist on only one side, are highlighted
- Synchronized browsing: open a folder on one side and the other side follows
- Synchronize folders (upload or download, with an optional mirror/delete mode) after previewing what will change
- View or edit remote files in your usual editor. When you save, SweetFTP offers to upload the file back.
- Rename, delete, create folders, and change permissions (chmod), recursively if you want
- Send custom FTP commands, copy file URLs, and read a color-coded message log
- Keyboard shortcuts (F2, F5, F6, F7, Del, Backspace, Alt+←/→, Ctrl+L, Ctrl+F, Ctrl+S, Ctrl+D)
- Light, dark, or system theme with Mica backdrop and resizable panes

## Download

Get the latest zip from [Releases](https://github.com/edgeofsanity76/sweetftp/releases/latest), extract it anywhere, and run `SweetFTP.exe`.
There is no installer, and you don't need to install .NET or the Windows App SDK. Windows 10 version 1809 or later is required.

## Building from source

Requirements: Windows 10/11 and the [.NET 10 SDK](https://dotnet.microsoft.com/download). Visual Studio 2022+ with the *WinUI application development* workload is optional.

```powershell
git clone https://github.com/edgeofsanity76/sweetftp.git
cd sweetftp
dotnet test --project tests/SweetFtp.Tests
dotnet run --project src/SweetFtp.App -p:Platform=x64
```

To create a self-contained build:

```powershell
dotnet publish src/SweetFtp.App -c Release -r win-x64 -p:Platform=x64 -o publish
```

## Project layout

| Path | What it is |
|---|---|
| `src/SweetFtp.Core` | UI-independent engine: FTP/FTPS (FluentFTP) and SFTP (SSH.NET) clients, transfer queue, planners, site storage, settings |
| `src/SweetFtp.App` | WinUI 3 desktop app (MVVM with CommunityToolkit.Mvvm) |
| `tests/SweetFtp.Tests` | xUnit v3 tests, including an in-memory fake server that exercises the transfer queue |
| `.github/workflows` | Build, test, and release pipelines |

## Releasing

There are two ways to publish a release:

- Push a version tag: `git tag v1.0.0 && git push origin v1.0.0`
- Run the **Release** workflow manually from the Actions tab and enter a version.

The workflow runs the tests, then publishes self-contained x64, x86, and ARM64 builds. It zips each one, adds SHA-256 checksums, and creates a GitHub release with auto-generated notes. A version with a suffix (e.g. `1.1.0-beta.1`) is marked as a pre-release.

## Where data is stored

Everything lives in `%APPDATA%\SweetFTP`:

- `sites.json`: saved sites, with credentials encrypted by DPAPI
- `settings.json`: your preferences and Quick Connect history (no passwords)
- `known_hosts.json`: trusted SSH host keys and TLS certificates
- `error.log`: details of unexpected errors
