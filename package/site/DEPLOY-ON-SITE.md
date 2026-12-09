# Receipt Guardian: on-site deployment

## The site (checked 2026-12-07)

* The Epson TM-T88VII is plugged into CPWS02 by USB. CPWS02 is 192.168.2.10, in a workgroup.
  * Queue `EPSON TM-T88VII Receipt` on `TMUSB001`, driver APD 6.
  * Queue `EPSON TM-T88VII Drawer`, shared as `CP-T88VII-Drawer`. It opens the drawer. Leave it alone.
* CounterPoint prints receipts from both CPWS02 and the server.

Receipt Guardian runs only on CPWS02, because that's where the printer is. CPWS02 gets a shared printer called `Receipt Guardian`, and CounterPoint on both machines prints to `\\192.168.2.10\Receipt Guardian`. On CPWS02 itself, that name just resolves to the local printer.

```
Server (CounterPoint) ──┐
                        ├──► \\192.168.2.10\Receipt Guardian ──► Receipt Guardian service ──► EPSON TM-T88VII Receipt (USB)
CPWS02 (CounterPoint) ──┘          (held queue)                      (corrects)                 (real printer)
```

## What to bring

| File | Used on |
|---|---|
| `ReceiptGuardian-<version>.msi` | CPWS02 |
| `site\` folder (ServerSetup.cmd and the files next to it) | server |

You'll also need the SQL login CounterPoint uses (usually `sa` and its password) and the server's name or IP address.

## 1. CPWS02: run the MSI (about 3 minutes)

Close CounterPoint on every PC, then double-click the MSI.

1. On the **Receipt printer** page the defaults are already right for this site:

   | Field | Value |
   |---|---|
   | Real receipt printer | `EPSON TM-T88VII Receipt` |
   | New printer | `Receipt Guardian` |
   | Share it on the network so the server can print to it | ticked |
   | Fix CounterPoint's Receipt1TM-T88 form on this PC | ticked |

2. On the **CounterPoint database** page:

   | Field | Value |
   |---|---|
   | SQL Server | the server's name or IP (add `\INSTANCE` if CounterPoint uses a named instance) |
   | Company database | `DartBookEx` |
   | Login | a SQL Server login, e.g. `sa`, and its password. A Windows login usually won't work across a workgroup. |
   | Printer name | leave it blank. It fills in as `\\192.168.2.10\Receipt Guardian`. |

   Click **Test connection**. It lists each form that will change and what it printed to before. Nothing changes yet. You should see the receipt, pay-in/out (`PAYINOUT`, `VOID-PIO`), void, hold, layaway and order forms that print to the Epson. Forms that go to the default printer, e-mail or preview are left alone.
3. Click **Install**, then **Finish** with "Show what setup did" ticked. Every line should start with `OK`. A line marked `CHECK` tells you what to do about it.

The install:

* sets up the service (starts at boot) and the tray icon (starts at every logon);
* installs the barcode font;
* creates and shares the `Receipt Guardian` printer, rendering on CPWS02 so the server's receipts arrive complete;
* fixes CPWS02's copy of the receipt form;
* points CounterPoint's forms at `\\192.168.2.10\Receipt Guardian`, saving the old names in `dbo.RG_BAK_PS_FRM_GRP_FRM`.

It remembers the SQL server, database and login for upgrades. It never stores the password.

To do the same thing silently:

```
msiexec /i ReceiptGuardian-<version>.msi /qn SQLSERVER=<server> SQLUSER=sa SQLPASSWORD=<password>
```

Results are written to `C:\ProgramData\ReceiptGuardian\setup-report.txt`.

The server needs the same access to the `Receipt Guardian` share that it already has to `CP-T88VII-Drawer`. On a default workgroup setup you don't need to change anything.

## 2. Server: run ServerSetup.cmd (about 2 minutes)

Close CounterPoint on the server, including every user session. Copy the `site` folder to the server and double-click `ServerSetup.cmd`. Press Enter to accept the printer name. Answer **N** to the database question, since the MSI already did that part.

It then:

1. installs the barcode font;
2. fixes the server's `Receipt1TM-T88.rpt`, backing up each form it changes;
3. adds the `\\192.168.2.10\Receipt Guardian` printer connection for all users. Anyone already logged on gets it next time they log on.

If **Test connection** in the MSI couldn't reach SQL from CPWS02, answer **Y** instead. ServerSetup will then back up the database and update the forms from the server using Windows authentication. To run it unattended: `ServerSetup.cmd "\\192.168.2.10\Receipt Guardian" DartBookEx . /y /db`

## 3. Test

Print one receipt from the server and one from CPWS02. Then do a pay-in or pay-out.

On CPWS02, the tray tooltip shows the last receipt, and double-clicking the icon opens the before/after previews. Each job in `C:\ProgramData\ReceiptGuardian\logs` should look like:

```
Job N '…' (EMF (Windows GDI spool, NT EMF 1.008), …): corrected/unchanged, printed through the Windows driver
```

| If you see | It means |
|---|---|
| A server receipt logged as `RAW ESC/POS` | Client-side rendering is on. It still prints, but only gets ESC/POS-level correction. On CPWS02, untick "Render print jobs on client computers" on the printer's Sharing tab. |
| The receipt comes out of the wrong printer | That user doesn't have the `\\192.168.2.10\Receipt Guardian` connection yet, so CounterPoint fell back to the Windows default printer. Log off and back on, or run `Add-Printer -ConnectionName "\\192.168.2.10\Receipt Guardian"` as that user. |
| The barcode prints as `*123…*` digits | The machine that printed it is missing the barcode font. Run `site\InstallBarcodeFont.cmd` there and restart CounterPoint. |

## Rollback

Each step stands on its own, so do them in any order.

* Database: run `site\RevertCounterPointPrinters.sql` against the company database to restore the old printer names.
* Form: copy `Receipt1TM-T88.rpt.before-receipt-guardian` back over `Receipt1TM-T88.rpt`.
* CPWS02: Settings > Apps > Receipt Guardian > Uninstall. The `Receipt Guardian` printer is released and keeps printing, uncorrected, to the same USB printer, so printing never stops.

If the service on CPWS02 stops or crashes, it releases the printer and receipts print uncorrected. The tray icon goes grey and shows a warning.
