<#
  UI smoke test: starts the program in background-test mode (no focus, no taskbar button, off-screen - it never disturbs
  whatever you are doing, e.g. a full-screen game), feeds it a generated demo export in a throw-away data folder and checks
  through UI Automation that the main views come up with the expected content.

  Usage:  powershell -File tools\ui-smoke.ps1 [-Exe path\to\GuildStash.exe] [-ShotDir folder]
  Exit code 0 = all checks passed.
#>
param(
  [string]$Exe = (Join-Path (Split-Path -Parent $PSScriptRoot) 'release\GuildStash.exe'),
  [string]$ShotDir = ''
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing
Add-Type @"
using System; using System.Runtime.InteropServices;
public class SmokeWin { [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r); [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr dc, uint f); public struct RECT { public int L,T,R,B; } }
"@
if (-not (Test-Path $Exe)) { throw "Program not found: $Exe" }
$A = [System.Windows.Automation.AutomationElement]; $S = [System.Windows.Automation.TreeScope]
$work = Join-Path ([IO.Path]::GetTempPath()) ('gs_smoke_' + [guid]::NewGuid().ToString('N'))
$dl = Join-Path $work 'dl'; $data = Join-Path $work 'data'
New-Item $dl, $data -ItemType Directory | Out-Null

# --- demo export in the exact GGG layout, made-up players, deterministic
$rows = 300; $rnd = New-Object System.Random 7
$stashes = 'Currency', 'Unique', 'Gear'; $items = 'Chaos Orb', 'Divine Orb', 'Scroll of Wisdom', 'Exalted Orb'
$sb = New-Object System.Text.StringBuilder
[void]$sb.AppendLine('"Date","Id","League","Account","Action","Stash","Item","X","Y"')
$id = 1000; $t = [datetime]::UtcNow.AddHours(-1)
for ($i = 0; $i -lt $rows; $i++) {
  $id += $rnd.Next(1, 50); $t = $t.AddMinutes(-$rnd.Next(1, 60))
  $acc = 'Player{0:00}#{1}' -f $rnd.Next(1, 9), (1000 + $rnd.Next(1, 9))
  $act = @('added', 'removed', 'added', 'removed', 'modified')[$rnd.Next(0, 5)]
  $item = ('{0}x {1}' -f $rnd.Next(1, 100), $items[$rnd.Next(0, 4)]).Replace('x', [string][char]0xD7)
  [void]$sb.AppendLine(('"{0:yyyy-MM-ddTHH:mm:ss}.000Z",{1},"Smoke League","{2}","{3}","{4}","{5}",{6},{7}' -f $t, $id, $acc, $act, $stashes[$rnd.Next(0, 3)], $item, $rnd.Next(1, 24), $rnd.Next(1, 24)))
}
[IO.File]::WriteAllText((Join-Path $dl 'smoke-export.csv'), $sb.ToString(), (New-Object Text.UTF8Encoding $true))
$settings = @{ GuildId = '1152921504607303940'; Language = 'en'; CheckUpdates = $false; WatchEnabled = $true; WatchFolder = $dl
  TrustedFolders = @([IO.Path]::GetFullPath($dl).TrimEnd('\').ToLowerInvariant()); DailyReminderEnabled = $false } | ConvertTo-Json
[IO.File]::WriteAllText((Join-Path $data 'settings.json'), $settings)

$fails = New-Object System.Collections.Generic.List[string]
function Check($ok, $what) { if ($ok) { "  ok    $what" } else { "  FAIL  $what"; $script:fails.Add($what) } }
function ById($root, $name) { $root.FindFirst($S::Descendants, (New-Object System.Windows.Automation.PropertyCondition($A::AutomationIdProperty, $name))) }

$env:GUILDSTASH_DATA = $data
$p = Start-Process $Exe -ArgumentList '--background-test' -PassThru
try {
  $win = $null
  for ($i = 0; $i -lt 40 -and -not $win; $i++) {
    Start-Sleep -Milliseconds 500
    $win = $A::RootElement.FindFirst($S::Children, (New-Object System.Windows.Automation.PropertyCondition($A::ProcessIdProperty, $p.Id)))
  }
  Check ($null -ne $win) 'main window appears'
  if ($win) {
    $hwnd = [IntPtr]$win.Current.NativeWindowHandle
    Start-Sleep 3
    $ops = (ById $win 'CardOps').Current.Name -replace '[^0-9]', ''
    Check ([int]$ops -gt 0) "summary shows imported operations ($ops)"
    $tabs = $win.FindAll($S::Descendants, (New-Object System.Windows.Automation.PropertyCondition($A::ControlTypeProperty, [System.Windows.Automation.ControlType]::TabItem)))
    Check ($tabs.Count -eq 5) "five tabs ($($tabs.Count))"
    # WPF builds a tab's content when it is selected, so each tab is checked right after selecting it
    $expect = @(@('CardOps', 'ChartLegend', 'ExcelBtn'), @('MemberGrid', 'RuleBtn'), @('HistGrid'), @('AlertGrid', 'MuteBtn'), @('ThemeBox', 'BackupBtn', 'RestoreBtn', 'ImportGrid'))
    $rowsExpected = @{ MemberGrid = 1; HistGrid = 1; ImportGrid = 1 }
    for ($i = 0; $i -lt [Math]::Min(5, $tabs.Count); $i++) {
      $tabs[$i].GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select(); Start-Sleep -Milliseconds 900
      foreach ($id2 in $expect[$i]) {
        $el = ById $win $id2
        Check ($null -ne $el) "tab $($i + 1): $id2 exists"
        if ($el -and $id2 -eq 'ChartLegend') { Check ($el.Current.Name -match 'max') "activity chart is drawn (legend: $($el.Current.Name))" }
        if ($el -and $rowsExpected.ContainsKey($id2)) {
          $n = $el.GetCurrentPattern([System.Windows.Automation.GridPattern]::Pattern).Current.RowCount
          if ($id2 -eq 'ImportGrid') { Check ($n -eq 1) "import history lists exactly the one imported file ($n)" } else { Check ($n -gt 0) "$id2 has rows ($n)" }
        }
      }
      if ($ShotDir) {
        New-Item $ShotDir -ItemType Directory -Force | Out-Null
        $r = New-Object SmokeWin+RECT; [void][SmokeWin]::GetWindowRect($hwnd, [ref]$r)
        $bmp = New-Object System.Drawing.Bitmap ($r.R - $r.L), ($r.B - $r.T); $g = [System.Drawing.Graphics]::FromImage($bmp); $dc = $g.GetHdc(); [void][SmokeWin]::PrintWindow($hwnd, $dc, 2); $g.ReleaseHdc($dc)
        $bmp.Save((Join-Path $ShotDir "tab$($i + 1).png")); $g.Dispose(); $bmp.Dispose()
      }
    }
  }
}
finally {
  if ($p -and -not $p.HasExited) { Stop-Process -Id $p.Id }
  Start-Sleep -Milliseconds 500
  Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}
if ($fails.Count -gt 0) { "`n$($fails.Count) check(s) failed."; exit 1 }
"`nAll UI smoke checks passed."
