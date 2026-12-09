# Fixes the two problems found in CounterPoint's Receipt1TM-T88.rpt (lab, 2026-12-07):
#   * {@Barcode} ('*' + ticket no + '*') was in Arial 32pt in a box too short -> printed as half-cut digits.
#     Now Libre Barcode 39 Text 36pt (real Code 39 bars + digits underneath) in a taller box.
#   * The '------------' / '=============' rules around Total were 1 character too wide -> widened to the left.
# Every copy of the form on this machine is checked: the company copy (Toplevel\<Company>\Configuration\PSForms, which
# CounterPoint uses when present) and the System copy. Copies without these objects (e.g. NCR's stock form) are left alone.
# Each changed form is backed up first (Receipt1TM-T88.rpt.before-receipt-guardian). Safe to run twice.
# Must run in 32-bit PowerShell (the Crystal runtime is 32-bit) - use FixReceiptForm.cmd. Run on the server AND on CPWS02.
param([string[]]$Form)
$ErrorActionPreference = 'Stop'
if ([IntPtr]::Size -ne 4) { throw 'Run this from FixReceiptForm.cmd (needs 32-bit PowerShell).' }
$fontOk = [bool]((Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts').PSObject.Properties.Name -match '^Libre Barcode 39 Text\b')
if (-not $fontOk) { throw 'Install the barcode font first (InstallBarcodeFont.cmd).' }
if (-not $Form) {
    $Form = Get-ChildItem 'C:\Program Files (x86)\Radiant Systems\CounterPoint\*\Toplevel', 'C:\Program Files\Radiant Systems\CounterPoint\*\Toplevel' `
        -Recurse -Filter 'Receipt1TM-T88.rpt' -ErrorAction SilentlyContinue | ForEach-Object FullName
}
if (-not $Form) { throw 'No Receipt1TM-T88.rpt found under the CounterPoint folders.' }

function Get-FontProp($o, $p) { [System.__ComObject].InvokeMember($p, 'GetProperty', $null, $o.Font, $null) }
function Set-ObjFont($o, $name, $size) {
    $fo = $o.Font
    [void][System.__ComObject].InvokeMember('Name', 'SetProperty', $null, $fo, @($name))
    [void][System.__ComObject].InvokeMember('Size', 'SetProperty', $null, $fo, @([decimal]$size))
    $o.Font = $fo
}

function Repair-ReceiptForm([string]$Path) {
    "--- $Path"
    $tmp = Join-Path $env:TEMP 'Receipt1TM-T88-fixed.rpt'
    Remove-Item $tmp -ErrorAction SilentlyContinue
    $app = New-Object -ComObject CrystalRuntime.Application
    $r = $app.OpenReport($Path, 1)
    $changed = 0
    foreach ($s in $r.Sections) {
        $objs = @{}; foreach ($o in $s.ReportObjects) { $objs[$o.Name] = $o }
        foreach ($pair in @(@('Barcode2', 'Text87'), @('Barcode1', 'Text5'))) {
            $b = $objs[$pair[0]]
            if ($b -and (Get-FontProp $b 'Name') -ne 'Libre Barcode 39 Text') {
                if ($s.Height -lt 1440) { $s.Height = 1440 }
                if ($objs[$pair[1]]) { $objs[$pair[1]].Top = 1230 }
                $b.Height = 760
                Set-ObjFont $b 'Libre Barcode 39 Text' 36
                $changed++; "  fixed $($pair[0]): Code 39 barcode font, taller box"
            }
        }
        foreach ($n in 'Text28', 'Text29') {
            $o = $objs[$n]
            if ($o -and $o.Left -gt 2700) { $right = $o.Left + $o.Width; $o.Left = 2700; $o.Width = $right - 2700; $changed++; "  fixed ${n}: widened" }
        }
    }
    if ($changed -eq 0) { '  nothing to change (already fixed, or a form without these fields)'; $r = $null; $app = $null; [GC]::Collect(); return }
    $r.SaveAs($tmp, 2048)
    $r = $null; $app = $null; [GC]::Collect(); [GC]::WaitForPendingFinalizers()
    $bak = "$Path.before-receipt-guardian"
    if (-not (Test-Path $bak)) { Copy-Item $Path $bak; "  backup: $bak" }
    Copy-Item $tmp $Path -Force
    Remove-Item $tmp -ErrorAction SilentlyContinue
    "  saved ($changed change(s)). Undo: copy the .before-receipt-guardian file back over it."
}

foreach ($f in $Form) { Repair-ReceiptForm $f }
