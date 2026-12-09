# Receipt Guardian

A Windows service that sits between NCR CounterPoint and an Epson TM-T88 receipt printer. It catches each receipt in a held print queue and fixes the width, margins, blank space and paper feed. Then it prints the result on the real printer. A receipt that's already fine goes through unchanged, and if anything fails, the original prints.

The user and installer guide is [package/README.md](package/README.md). The step-by-step for the live site is [package/site/DEPLOY-ON-SITE.md](package/site/DEPLOY-ON-SITE.md).

## Repo layout

| Path | What's there |
|---|---|
| `src/ReceiptGuardian/` | The app: .NET Framework 4.8 WinForms + Windows service, one exe |
| `src/ReceiptGuardian/Emf/`, `Render/` | Reading EMF spool files and redrawing them corrected |
| `src/ReceiptGuardian/EscPos/` | Parsing and correcting raw ESC/POS jobs |
| `src/ReceiptGuardian/Printing/` | Spooler access: held queue, reading jobs, printing output |
| `src/ReceiptGuardian/Core/` | Service loop, settings, install/uninstall, CounterPoint database update, self-test |
| `installer/` | WiX 5 MSI source and `build-msi.cmd` |
| `package/` | Files that ship with the app: guide, install/diagnostic scripts, sample output |
| `package/site/` | Server-side scripts for the live site (font, receipt form fix, SQL) |

## Building

You need the .NET SDK (any recent version builds `net48`) and, for the MSI, WiX 5:

```
dotnet tool install --global wix --version 5.0.2
wix extension add -g WixToolset.Util.wixext/5.0.2 WixToolset.UI.wixext/5.0.2
```

Then:

```
installer\build-msi.cmd
```

This builds the exe in Release, copies it to `package\`, and writes `dist\ReceiptGuardian-<version>.msi`. The version is set in two places, `src/ReceiptGuardian/ReceiptGuardian.csproj` and `installer/build-msi.cmd`. Keep them in step.

For the exe on its own: `dotnet build src\ReceiptGuardian -c Release`.

## Testing

The exe has its own test suite. It builds sample receipts (EMF and ESC/POS), runs them through the correction engine and checks the result. It doesn't need a printer.

```
ReceiptGuardian.exe --selftest <output folder>
```

It should finish with `RESULT: 37 passed, 0 failed`, and it writes before/after PNGs to the output folder. On a machine with the Epson driver installed, `package\RunLabTests.cmd` also does a no-paper round trip through the real spooler.

## What isn't in git

`bin/`, `obj/`, `dist/` and the copied `package/ReceiptGuardian.exe` are build output. Release MSIs belong on a GitHub release, not in the tree.

Captured print jobs (`.spl`, `.prn`, `.emf`) and receipt screenshots are ignored on purpose. They come from real tills and contain real customer and staff details. The only images tracked are the synthetic ones in `package/samples/`.

## Security notes

* The SQL password is only used during install. The MSI marks it hidden, so it isn't written to MSI logs, and the app never saves it to `settings.xml` or the log.
* Database changes use parameterised queries. Before touching anything, they back up the original printer names to `dbo.RG_BAK_PS_FRM_GRP_FRM`.
* The service runs as LocalSystem, because it has to pause queues and read spool data. It doesn't listen on the network.
* Don't commit customer data, connection strings or passwords. `.gitignore` covers the usual suspects, but check `git status` before you commit.
