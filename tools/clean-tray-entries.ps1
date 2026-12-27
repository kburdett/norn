<#
.SYNOPSIS
    Removes the taskbar settings entries that development builds of Norn leave behind.
.DESCRIPTION
    ./tools/clean-tray-entries.ps1 -WhatIf    # only says what it would remove
    ./tools/clean-tray-entries.ps1

    Windows lists every program that has shown a tray icon under Settings > Personalization >
    Taskbar > Other system tray icons, once for each folder it ran from, and never forgets one. This
    removes those of every Norn.exe but the installed one. Close Settings first, and quit Norns
    that run from other folders: Windows adds a copy again when it next shows its icon.
#>
[CmdletBinding(SupportsShouldProcess)]
param()

$ErrorActionPreference = 'Stop'
# Inno Setup's entry for Norn: the AppId in installer/Norn.iss.
$uninstall = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{392F1061-661F-4601-A2EC-0849D3EBACD9}_is1'
$folder = (Get-ItemProperty $uninstall -ErrorAction SilentlyContinue).InstallLocation
$installed = if ($folder) { Join-Path $folder 'Norn.exe' }

$kept = $removed = 0
foreach ($entry in Get-ChildItem 'HKCU:\Control Panel\NotifyIconSettings') {
    $path = $entry.GetValue('ExecutablePath')
    if (-not $path -or (Split-Path $path -Leaf) -ne 'Norn.exe') { continue }
    if ($path -eq $installed) { $kept++; continue }
    if ($PSCmdlet.ShouldProcess($path, 'Remove tray entry')) {
        Remove-Item $entry.PSPath -Recurse
        $removed++
    }
}
"Removed $removed, kept $kept."
if (-not $installed) { "Norn isn't installed, so none was kept on purpose." }
