# Receipt Guardian

Receipt Guardian sits between NCR CounterPoint and the receipt printer. It fixes each receipt's width, margins, alignment, blank space and paper feed before the printer sees it. A receipt that is already formatted correctly goes through untouched.

It's a single 170 KB program, `ReceiptGuardian.exe`, and the only thing it needs is .NET Framework 4.8, which ships with Windows 10 and 11. No database, no cloud service. Settings are in `%ProgramData%\ReceiptGuardian\settings.xml` and logs in `%ProgramData%\ReceiptGuardian\logs`.

## How it works

```
CounterPoint ──Crystal receipt (GDI)──► "Receipt Guardian" printer   (same driver + port as the real printer,
                                          EMF spooling, held/paused)
                                                │  ReadPrinter (spool data)
                                                ▼
                                   Receipt Guardian service (LocalSystem, auto-start)
                                     • detects format: EMF / RAW ESC/POS / XPS / other
                                     • measures content, corrects, or passes unchanged
                                                │
                                                ▼
                                   "EPSON TM-T88VII Receipt" (real printer, own driver settings)
```

### EMF jobs

CounterPoint prints its Crystal receipts through Windows GDI, so they arrive at the spooler as EMF. Receipt Guardian measures where the ink actually lands, then:

* shifts the receipt left, or centres it;
* shrinks it evenly, but only if it's wider than the printable width (read from the printer driver);
* cuts out oversized blank areas, such as a page footer sitting at the bottom of a 297 mm page;
* replays the vector drawing through the printer's own driver.

Text, amounts, logos and barcodes all come from the original job data. Nothing is retyped or guessed. The driver's cut and cash-drawer settings still apply. Epson APD *Control* fonts and barcode device fonts go to the driver unscaled, so the cut and drawer commands still fire.

### RAW ESC/POS jobs

These are corrected one command at a time:

* raster graphics are refitted to the printable width;
* oversized `GS L` margins, `GS W` widths and paper feeds are cut back;
* lines that are too long switch to the narrow font.

Drawer kicks (`ESC p`), cuts (`GS V`), barcodes and status commands are passed on byte for byte. A job that contains only control codes, like CounterPoint's generic cash drawer `1B 70 00 2C 2C`, is passed on untouched.

### Content that was lost before printing

Sometimes text is gone before the job ever reaches the spooler. Receipt Guardian reports why rather than guessing at what's missing. Two common cases:

* Crystal printed `#####` because a numeric field is too narrow.
* A description is clipped by its own field box in the report.

These show up in the preview report, and as `UPSTREAM` lines in the log.

### If something goes wrong

A job that can't be corrected is printed as it came in. If the service stops, it releases the source queue, so receipts keep printing (uncorrected) and none are lost.

## What we found in the lab (CounterPoint 8.5.7)

From the CounterPoint logs and the files on the `CPSQL.1` share:

1. Receipts are Crystal Reports printed through Windows GDI (`TCrystalReportObject`). They go to the `EPSON TM-T88VII Receipt` queue: Epson APD 6 driver (Unidrv, 180 dpi), port `TMUSB001`. The printable width is 72.25 mm (512 dots) on 80 mm paper. So the format to correct is EMF.
2. The printer names were wrong at the source. CounterPoint stores one per form in `DartBookEx.PS_FRM_GRP_FRM.PRTR_NAM`.
   * Several forms pointed at `EPSON TM-T88V Receipt`, which doesn't exist. CounterPoint said *"…is not defined on this workstation. Printing to the default printer instead."*
   * Others pointed at `\\192.168.2.10\EPSON TM-T88VII Receipt`, which the lab can't reach.

   At times the Windows default printer was the `Drawer` queue, which doesn't print any paper. On 2026-12-07 all 37 Epson rows were set to `Receipt Guardian`. The old values are saved in `dbo.RG_BAK_PS_FRM_GRP_FRM`, and `site\RevertCounterPointPrinters.sql` puts them back.
3. The receipt form `Receipt1TM-T88.rpt` had two problems:
   * The ticket barcode (`*{TKT_NO}*`) was set in Arial 32 pt, in a box too short for it, so it printed as half-cut digits instead of a barcode.
   * The rules on the total lines were one character wider than their fields.

   Both were fixed on 2026-12-07. The barcode now uses the OFL font *Libre Barcode 39 Text*, installed in `C:\Windows\Fonts`. The original form is kept as `Receipt1TM-T88.rpt.before-receipt-guardian`.
4. `CDSalesDraft1French.rpt` and `CDSalesDraft1English.rpt` are set up as form IDs, but the files aren't in `PSForms`, so that form group can't print.
5. The APD queue's default datatype is RAW. Windows renders the receipt inside the Epson driver before spooling it, and anything a Crystal form draws past 72.25 mm is thrown away at that point. You can't get it back later. That's why Receipt Guardian creates its own queue with EMF spooling: it gets the whole drawing.
6. `System\PSForms` has narrower TM-T88 versions of the forms (`Receipt1TM-T88.rpt` and others). If a receipt has to shrink below 80% (the log warns when it does), switching the form group to the TM-T88 version reads better than scaling.

## Install (on the POS workstation)

1. Run `ReceiptGuardian-<version>.msi`, either by double-clicking it or unattended (below). It:
   * installs to `C:\Program Files\ReceiptGuardian`;
   * installs the service (starts at boot, restarts if it fails), the tray icon (starts at every logon) and a Start-menu shortcut;
   * installs the Code 39 barcode font;
   * creates the `Receipt Guardian` queue for the real printer, with the same driver, port and printing preferences, EMF spooling, and paused. Paused is normal: the service empties it;
   * can share that queue for the server. Jobs are rendered on this PC, so other PCs send the full drawing;
   * fixes CounterPoint's `Receipt1TM-T88.rpt` if CounterPoint is installed on this PC;
   * if you give it a SQL login in the wizard, points CounterPoint's receipt, pay-in/out and void forms at the queue. **Test connection** shows you the list first.

   The finish page lists what it did.

   A newer MSI upgrades in place and keeps your settings. It also replaces an older `Install.cmd` installation. Problems never fail the install; they're written to `%ProgramData%\ReceiptGuardian\logs`.
   ```
   msiexec /i ReceiptGuardian-<version>.msi /qn SQLSERVER=<server> SQLUSER=sa SQLPASSWORD=<password>
   ```
   | Property | Default | Meaning |
   |---|---|---|
   | `DESTPRINTER` | `EPSON TM-T88VII Receipt` | the real receipt printer queue |
   | `QUEUENAME` | `Receipt Guardian` | the queue CounterPoint prints to |
   | `FIXFORM` | `1` | fix `Receipt1TM-T88.rpt` on this PC |
   | `SHAREQUEUE` | `1` | share the queue (share name = queue name) with "Render print jobs on client computers" off; `0` = don't share |
   | `UPDATEDB` | `1` | update CounterPoint's form printers (needs `SQLSERVER`) |
   | `SQLSERVER` | (none, remembered) | SQL Server holding the company database, e.g. `SERVER` or `SERVER\INSTANCE` |
   | `SQLDATABASE` | `DartBookEx` | company database |
   | `SQLAUTH` | `sql` | `sql` = SQL login; `windows` = the account running setup |
   | `SQLUSER` / `SQLPASSWORD` | `sa` / (none) | SQL login. The password is never stored or logged. |
   | `CPPRINTER` | `\\<this PC's IP>\<QUEUENAME>` | printer name written to CounterPoint |

   `Install.cmd` (no MSI) still works, but it only installs the program. Create the queue yourself in the settings window with **Create / repair interception printer…**.
2. To check or change the setup, double-click the tray icon or use the Start-menu shortcut.
3. Test it without wasting paper. From an elevated command prompt:
   ```
   "C:\Program Files\ReceiptGuardian\ReceiptGuardian.exe" --spooltest "Receipt Guardian"
   ```
   This holds a test receipt in the queue, reads it back the way the service does, analyses it and deletes it. The format line should read `EMF (Windows GDI spool, NT EMF 1.008)`. Results go to `%ProgramData%\ReceiptGuardian\spooltest\`. The service ignores held test jobs, so you can leave it running.

   If the format line says RAW, the Epson driver refused EMF spooling. Receipt Guardian then works on the driver's ESC/POS output instead: it can fix margins, feed and graphics width, but it can't recover anything the driver already clipped. Please report it if you see this.
4. In CounterPoint, go to Setup > Point of Sale > Workstations (and Form Groups, if receipt printers are set there) and set the receipt printer to `Receipt Guardian`. That also takes care of finding 2.
5. Print a receipt from Touchscreen Ticket Entry. In the settings window, click **Refresh** and select the job. The left preview is what the printer would have printed (red means cut off); the right one is the corrected receipt.

The cash drawer isn't affected. If it's driven by the APD `EPSON TM-T88VII Drawer` queue or by the printer driver's settings, it works as before. If it's set to CounterPoint's generic printer-driven drawer, the raw kick passes through Receipt Guardian unchanged.

## What runs in the background

| Part | Starts | Purpose |
|---|---|---|
| Service `ReceiptGuardian` (LocalSystem) | At boot, before anyone logs on. Restarts itself if it fails. | Does all the correcting and printing. |
| Tray icon (`ReceiptGuardian.exe --tray`) | At each user logon, from `HKLM\...\CurrentVersion\Run`. One per user. | Shows the state. A coloured printer means receipts are being corrected; grey means the service is stopped and receipts print uncorrected. The tooltip shows the last receipt. A balloon pops up if the service stops or a receipt form is cutting content off. The menu has settings, start/stop, recent receipts and the log folder. |

"Hide tray icon" only closes the icon. The service keeps correcting.

The service also cleans up after itself, at start and every 6 hours. It removes:

* job history past the newest 25, or older than 30 days, plus orphaned report files;
* logs older than 14 days;
* `selftest`/`spooltest` output older than 7 days;
* test print jobs that were interrupted (document "Receipt Guardian spool test", more than 10 minutes old);
* `*.old`/`*.tmp` files left over from upgrades;
* its own temp files.

After each burst of receipts it frees the spool buffers' memory. It never deletes a receipt that hasn't printed.

## Settings window

| Setting | Meaning |
|---|---|
| Source / destination | The queue CounterPoint prints to (held by Receipt Guardian) and the real printer |
| Output | *Windows driver* (recommended) prints the corrected receipt through the printer's driver, so cut and drawer behaviour stay the same. *Direct ESC/POS raster* has Receipt Guardian render the receipt itself and send it as ESC/POS. That gives exact control of paper length; its own cut and drawer kick are optional. |
| Detect printable width | Reads the printable width and resolution from the destination driver. Otherwise the manual values are used. |
| Margins | Margins to aim for after correction (mm) |
| Max blank gap | Blank space up to this height is treated as deliberate spacing and kept. Anything taller is cut down to this height. |
| Max left margin / Tolerance | Below these, nothing is changed, so correct receipts are left alone |
| Correction enabled | Off = pass-through (diagnostics are still logged) |

The **Intercepted job** list keeps the last 25 jobs. **Open file…** loads a saved `.spl`, `.emf` or `.prn` file. **Print corrected to destination** reprints whatever is in the preview.

## Command line

```
ReceiptGuardian.exe                        settings and preview window
  --tray                                   tray icon (started at logon by --install)
  --install | --uninstall                  install/upgrade/remove service, tray icon, shortcuts (admin)
  --create-queue "<printer>" ["<name>"]    create the interception queue (admin)
  --start-service | --stop-service
  --spooltest "<queue>" [dir]              no-paper round trip through a queue
  --selftest [dir]                         built-in correction tests (37 checks)
  --process <file> [dir]                   analyse a saved job, write previews and a report
  --console                                run the engine in a console window (debugging)
  --counterpoint-db test|apply "<sql server>" "<database>" sql|windows "<login>" "<printer name>" "<queue>" "<receipt printer>" [--pw <password>]
                                           point CounterPoint's receipt/pay-in/out/void forms at the queue (test = show only)
```

## Paper feed in Windows driver mode

In Windows driver mode, the Epson driver decides how long the last page is. Receipt Guardian removes blank space inside the receipt, but the blank tail of the 297 mm page is only skipped if the driver's paper reduction is on. Check *Printing Preferences > Paper Reduction (Bottom margin)* on `EPSON TM-T88VII Receipt`. If it still feeds too much paper, switch Output to *Direct ESC/POS raster*. That sends exactly the receipt's length, then a cut.

## Uninstall

Go to Settings > Apps > Receipt Guardian > Uninstall, or run `Uninstall.cmd` if it was installed with `Install.cmd`. This removes:

* the service;
* the tray icon and its logon entry;
* the shortcuts;
* the job history and test output;
* `C:\Program Files\ReceiptGuardian`.

`settings.xml` and the logs stay in `%ProgramData%\ReceiptGuardian` in case you reinstall. The barcode font stays too, because the fixed receipt form needs it. The `Receipt Guardian` queue is released and keeps printing, uncorrected, to the same port. After that, switch CounterPoint back to the Epson printer and delete the queue.
