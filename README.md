# MRHUMedLIS

## Changing an account password

Three methods work on a deployed desktop, and none of them needs a development tool.

### One click: `Set MRHUMedLIS Password.cmd`

Double-click the file to give `mrhu.superuser` a new password on that computer. It is at the
repository root and is copied into the application folder by every build, so on a new desktop
double-click the copy next to `MRHUMedLIS.App.exe`.

What it does, in order:

1. Finds `MRHUMedLIS.App.exe` — in its own folder, then in the `bin` build and publish folders.
2. Refuses to continue if MRHUMedLIS is still running, because the database must not be open.
3. On a computer with no encryption key yet, runs `Database\SetupDatabase.ps1` so you enter the
   database encryption password once, then continues.
4. Runs `MRHUMedLIS.App.exe --set-password <account>`, which asks for the new password twice with
   masked input, then explains the result.

A first run on a brand-new machine also creates and seeds the encrypted database, so this one file
covers the whole sequence. Pass a different account name on the command line when needed:

```powershell
& 'C:\Path\To\MRHUMedLIS\Set MRHUMedLIS Password.cmd' lab.tech01
```

### `--set-password` — the same command by hand

Run the installed app executable with the command and the account name from a terminal:

```powershell
& 'C:\Users\micha\source\repos\MRHUMedLIS\MRHUMedLIS.App\bin\x64\Release\net10.0-windows10.0.19041.0\win-x64\MRHUMedLIS.App.exe' --set-password mrhu.superuser
```

Use the folder you actually deployed to — for a published build this is the release directory, not
the path above. The program name is `MRHUMedLIS.App.exe`; the option must come first.

The app does not open a window. It prompts twice with masked input, updates the password, prints
one confirmation line and exits. Exit code `0` means the password was changed; `1` means nothing
changed (mismatch, unknown account, refused reuse, cancelled with Esc); `2` means bad usage or no
terminal.

Notes:

- **Run it from a terminal** (PowerShell or cmd). Launching it by double-click gives no console, so
  it shows an error dialog instead.
- **Close the application first** — a running app can hold the database lock.
- It writes to the database of the **current Windows account** (`%LOCALAPPDATA%\MRHUMedLIS`), using
  that account's `database-key.bin`. `SetupDatabase.ps1` must already have been run, and it must be
  run as the same Windows user that owns the data, because the key is DPAPI-protected.
- Override the data location with `$env:MRHUMEDLIS_DATA_DIRECTORY` if this installation uses one.

### The in-app dialog

Sign in as the account and answer the *Set a new password* prompt. Use this when the account is
already signed in interactively; it enforces the same rules and writes the same audit rows.

### `Set-UserPassword.ps1` — repository only, PowerShell 7

The script `MRHUMedLIS.App/Database/Set-UserPassword.ps1` is not deployed with the app: the project
copies only `SetupDatabase.ps1` to the output folder. It also needs the source tree, because it
reads `../appsettings.json` and loads the SQLite and BCrypt assemblies from `../bin`. Prefer the
one-click file or `--set-password`. If you do use it, invoke it by full path — it resolves its own
location, so no `cd` is needed:

```powershell
& 'C:\Users\micha\source\repos\MRHUMedLIS\MRHUMedLIS.App\Database\Set-UserPassword.ps1' -Username 'mrhu.superuser'
```

**It cannot run on Windows PowerShell 5.1.** It loads .NET 10 assemblies, version 5.1 runs on
.NET Framework, and the script fails with `Add-Type` errors ending in `Unable to find type
[BCrypt.Net.BCrypt]`. Use **PowerShell 7 (`pwsh`)**.

Leave `-NewPassword` off so the script prompts twice. Passing it on the command line puts the
password into shell history and the process list.

### What every method enforces and records

- At least 8 characters, at most 72 UTF-8 bytes, and different from the password in use.
- The new password is hashed with BCrypt work factor 12. The plaintext is never stored.
- Changing a seeded default password is written to `ActivityLog` as `InitialPasswordChanged`;
  any other change is recorded as `PasswordChanged`. Both are tagged `--set-password` in the
  details column when done through the command.
- The stored hash is re-verified before success is reported.

### Publishing the release folder

```
dotnet publish MRHUMedLIS.App/MRHUMedLIS.App.csproj -c Release -p:Platform=x64 -p:SelfContained=true -o <folder>
```

The folder must carry its own .NET runtime: `MRHUMedLIS.App.csproj` sets `SelfContained`, so
`coreclr.dll` sits beside the exe and `MRHUMedLIS.App.runtimeconfig.json` reads `includedFrameworks`
rather than `framework`. A folder published framework-dependent still looks complete and the launcher
only answers with a prompt to install .NET, which the laboratory desktops are not permitted to do.

### First-time setup on a new desktop

Copy the release folder to the computer and start `MRHUMedLIS.App.exe` (or `Run MRHUMedLIS.cmd`). A
computer that has no database key of its own shows **SET UP THIS COMPUTER** on the login page: press
it, type the database encryption password twice, and the protected key, the encrypted database and its
seeded accounts are created there, with no terminal and no script. Then sign in with the account issued
for that workstation; the first sign-in asks you to choose that account's password.

The same button recovers a folder copied from another machine, because a key is sealed to the Windows
account that made it: the page says the key was protected elsewhere, and entering the password the
records were encrypted with opens them again. A wrong password is refused, the key it wrote is removed,
and the unreadable key is put back untouched.

`Set MRHUMedLIS Password.cmd` remains the shortest route when the seeded superuser password has not
been retired yet: it runs `Database\SetupDatabase.ps1` for the key and then changes that password, in
one pass.

Use a **different password per machine**. The seeded default is identical everywhere, and a single
shared password turns one leaked credential into access to every clinic's patient results.

### Bringing in the records of the previous program

A desktop that replaces an MSHCMedLIS installation starts with an empty `MRHUMedLIS` folder while the
patients are still in `%LOCALAPPDATA%\MSHCMedLIS`. Sign in is then impossible, because the accounts
live in the old file. The login page notices and shows **USE THE PREVIOUS RECORDS**, which copies
`MSHCMedLIS.db` into the workstation folder as `MRHUMedLIS.db` and seals its password to this Windows
account, so the next start opens the records of the previous program directly.

- The old folder is **only read**. Nothing in `%LOCALAPPDATA%\MSHCMedLIS` is written, renamed or
  deleted, so the previous program goes on running from it until the laboratory retires it.
- On a **different computer**, copy that folder's `MSHCMedLIS.db` into the same place there —
  `%LOCALAPPDATA%\MSHCMedLIS` — before starting the program. The copied `database-key.bin` is sealed to
  the old machine and cannot be read, so the dialog asks for the database password instead. Without
  that password the old records stay closed; SQLCipher cannot be worked around.
- No password is asked when this Windows account can read the old `database-key.bin`, which is the
  usual case on the same login. Otherwise the dialog asks for the database password MSHCMedLIS used,
  and writes it only into the new folder.
- The workstation's own file is moved to `MRHUMedLIS.db.replaced-<timestamp>` instead of being
  deleted, and `legacy-records-imported.txt` is left in the folder so the takeover is not offered
  again — it replaces the database rather than merging two of them.
- The button is therefore **not offered** when this workstation already holds laboratory requests of
  its own, or when its own database cannot be opened. Back up, then copy the old folder over the new
  one by hand if the two need to be switched.
- On a computer that has neither a key nor records yet, the takeover is the button on the page, and the dialog it opens
  carries **Set up this computer with no previous records** for a laboratory that is starting a fresh register beside
  the old one. The login page shows one offer at a time so neither is buried under the fold.
- Close the previous program before pressing it, so the copy is taken while nothing is writing.

`MRHUMEDLIS_LEGACY_DATA_DIRECTORY` points the search somewhere else than `%LOCALAPPDATA%\MSHCMedLIS`,
which is what `LegacyImportDesktopSmoke.ps1` uses to build a disposable predecessor folder.

## Why the initial-password prompt exists

`DatabaseService.UsesDefaultSeedPassword` compares the stored hash with the two BCrypt hashes
hardcoded in `Database/UserDatabase.sql`. There is no "must change password" column; the state is
derived from the hash itself, so the prompt disappears as soon as the hash is no longer a seeded
value. This guard is the remediation for finding C-1 in `AUDIT-2026-10-30.md` and must not be
relaxed: bypassing it lets anyone holding a copy of this repository sign in as Superuser on any
installation.
