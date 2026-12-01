# WeighT360Pro: finds how the OLD weighbridge software read the indicator.
# It only READS. It changes nothing, installs nothing and sends nothing over the network.
# It writes a report to your Desktop: old-software-report.txt  (then send that file or a photo of it).

$ErrorActionPreference = 'SilentlyContinue'
$report = Join-Path ([Environment]::GetFolderPath('Desktop')) 'old-software-report.txt'
$out = New-Object System.Collections.Generic.List[string]
function Add-Section($title) { $out.Add(''); $out.Add('==== ' + $title + ' ====') }

$out.Add('Report made: ' + (Get-Date).ToString('yyyy-MM-dd HH:mm') + '  on ' + $env:COMPUTERNAME)

Add-Section 'SERIAL PORTS ON THIS PC'
Get-ItemProperty 'HKLM:\HARDWARE\DEVICEMAP\SERIALCOMM' | Select-Object -Property * -ExcludeProperty PS* | Format-List | Out-String -Width 200 | ForEach-Object { $out.Add($_.Trim()) }
Get-CimInstance Win32_PnPEntity | Where-Object { $_.Name -match '\(COM\d+\)' } | ForEach-Object { $out.Add($_.Name + '   [' + $_.Status + ']') }

Add-Section 'INSTALLED PROGRAMS'
$keys = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*', 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*', 'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*'
Get-ItemProperty $keys | Where-Object { $_.DisplayName } | Sort-Object DisplayName -Unique | ForEach-Object { $out.Add($_.DisplayName + '   ' + $_.DisplayVersion + '   ' + $_.InstallLocation) }

Add-Section 'RUNNING PROGRAMS (not from Windows itself)'
Get-Process | Where-Object { $_.Path -and $_.Path -notmatch '^C:\\Windows\\' } | Sort-Object ProcessName -Unique | ForEach-Object { $out.Add($_.ProcessName + '   ' + $_.Path) }

Add-Section 'RUNNING SERVICES (not from Windows itself)'
Get-CimInstance Win32_Service | Where-Object { $_.State -eq 'Running' -and $_.PathName -and $_.PathName -notmatch 'C:\\Windows\\' } | ForEach-Object { $out.Add($_.Name + '   ' + $_.PathName) }

Add-Section 'STARTUP PROGRAMS'
Get-CimInstance Win32_StartupCommand | ForEach-Object { $out.Add($_.Name + '   ' + $_.Command) }

Add-Section 'SHORTCUTS ON THE DESKTOP AND START MENU'
$shell = New-Object -ComObject WScript.Shell
$lnkRoots = @([Environment]::GetFolderPath('Desktop'), [Environment]::GetFolderPath('CommonDesktopDirectory'), "$env:ProgramData\Microsoft\Windows\Start Menu\Programs", "$env:APPDATA\Microsoft\Windows\Start Menu\Programs")
Get-ChildItem $lnkRoots -Recurse -Filter *.lnk | ForEach-Object { $out.Add($_.Name + '   ->   ' + $shell.CreateShortcut($_.FullName).TargetPath) }

Add-Section 'WAMP / XAMPP / WEB FOLDERS'
foreach ($r in (Get-ChildItem 'C:\' -Directory | Where-Object { $_.Name -match '^(wamp|xampp|laragon|inetpub|Apache|nginx)' })) {
    $out.Add('Found: ' + $r.FullName)
    foreach ($w in @('www', 'htdocs', 'wwwroot')) {
        $p = Join-Path $r.FullName $w
        if (Test-Path $p) { Get-ChildItem $p | ForEach-Object { $out.Add('   ' + $w + '\' + $_.Name) } }
    }
}

Add-Section 'SETTINGS FILES MENTIONING A COM PORT, BAUD RATE OR SERIAL'
$roots = @('C:\wamp', 'C:\wamp64', 'C:\xampp', 'C:\laragon', 'C:\inetpub', 'C:\Program Files', 'C:\Program Files (x86)', 'C:\ProgramData', [Environment]::GetFolderPath('Desktop'), [Environment]::GetFolderPath('MyDocuments'), "$env:APPDATA", "$env:LOCALAPPDATA") + (Get-ChildItem 'C:\' -Directory | Where-Object { $_.FullName -notmatch '^C:\\(Windows|Program Files|Program Files \(x86\)|ProgramData|Users|\$Recycle|System Volume|Recovery|PerfLogs|wamp|wamp64|xampp)' } | ForEach-Object { $_.FullName })
$pattern = 'COM\d{1,2}\b|baud|serialport|serial port|mode com|parity|databits|stopbits'
$skip = '\\(Windows|Microsoft|Google|Mozilla|Adobe|Python|node_modules|\.git|Common Files|WindowsApps|Packages|Temp|Cache|Code Cache|Edge|Brave|Chrome|Telegram|WhatsApp|Dropbox|OneDrive|vendor|mysql\\data|bin\\apache|bin\\php|bin\\mysql)\\'
$found = 0
foreach ($root in ($roots | Where-Object { $_ -and (Test-Path $_) } | Select-Object -Unique)) {
    Get-ChildItem $root -Recurse -File -Include *.php, *.ini, *.json, *.js, *.config, *.xml, *.cfg, *.txt, *.bat, *.cmd, *.py, *.vbs, *.conf, *.properties -ErrorAction SilentlyContinue |
        Where-Object { $_.Length -lt 1MB -and $_.FullName -notmatch $skip } |
        ForEach-Object {
            if ($found -ge 80) { return }
            $hits = Select-String -Path $_.FullName -Pattern $pattern -List -ErrorAction SilentlyContinue
            foreach ($h in $hits) {
                $found++
                $line = $h.Line.Trim(); if ($line.Length -gt 160) { $line = $line.Substring(0, 160) }
                $out.Add($_.FullName + ' :' + $h.LineNumber + ':  ' + $line)
            }
        }
}
if ($found -eq 0) { $out.Add('(nothing found)') }

$out | Set-Content -Path $report -Encoding UTF8
Write-Host ''
Write-Host "Done. The report is on your Desktop: old-software-report.txt" -ForegroundColor Green
Write-Host 'Send me that file, or take photos of it.'
Start-Process notepad.exe $report
