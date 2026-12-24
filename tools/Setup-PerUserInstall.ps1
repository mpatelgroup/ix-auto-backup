# Per-user install for IX Auto Backup + IX Backup Decryptor:
#   - copies the single-file exes to %LOCALAPPDATA%\Programs\IX Auto Backup
#   - creates Start Menu shortcuts (user's Start Menu, no admin needed)
#   - registers uninstall entries under HKCU so both apps appear in
#     Settings > Apps and Control Panel > Programs and Features
# Run: powershell -NoProfile -ExecutionPolicy Bypass -File Setup-PerUserInstall.ps1

param(
    [string]$MainExe = "$PSScriptRoot\..\src\IXAutoBackup.App\bin\Release\net8.0-windows\win-x64\publish\IXAutoBackup.exe",
    [string]$DecryptorExe = "$PSScriptRoot\..\src\IXAutoBackup.Decryptor\bin\Release\net8.0-windows\win-x64\publish\IXBackupDecryptor.exe"
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path $MainExe))    { throw "Main exe not found: $MainExe" }
if (-not (Test-Path $DecryptorExe)) { throw "Decryptor exe not found: $DecryptorExe" }

$prog    = Join-Path $env:LOCALAPPDATA 'Programs\IX Auto Backup'
$startLnk = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\IX Systems'
$uninst  = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall'

New-Item -ItemType Directory -Path $prog -Force | Out-Null
New-Item -ItemType Directory -Path $startLnk -Force | Out-Null

# --- install files (skip copy if already identical) ---
foreach ($pair in @(@($MainExe, 'IXAutoBackup.exe'), @($DecryptorExe, 'IXBackupDecryptor.exe'))) {
    $dst = Join-Path $prog $pair[1]
    if (-not (Test-Path $dst) -or (Get-Item $pair[0]).Length -ne (Get-Item $dst).Length) {
        Copy-Item $pair[0] $dst -Force
    }
}

# --- Start Menu shortcuts ---
$ws = New-Object -ComObject WScript.Shell
$shortcuts = @(
    @{ File = 'IX Auto Backup.lnk';      Target = (Join-Path $prog 'IXAutoBackup.exe');     Desc = 'Scheduled file & folder backups (IX Auto Backup)' },
    @{ File = 'IX Backup Decryptor.lnk'; Target = (Join-Path $prog 'IXBackupDecryptor.exe');Desc = 'Open .ixb backup archives without the main app' }
)
foreach ($s in $shortcuts) {
    $lnk = $ws.CreateShortcut((Join-Path $startLnk $s.File))
    $lnk.TargetPath       = $s.Target
    $lnk.WorkingDirectory = $prog
    $lnk.Description      = $s.Desc
    $lnk.Save()
}

# --- uninstall command: removes shortcuts, registry entries and the install folder ---
$un = "Remove-Item -Recurse -Force -ErrorAction SilentlyContinue '$prog'; " +
      "Remove-Item -Force -ErrorAction SilentlyContinue '$startLnk\IX Auto Backup.lnk','$startLnk\IX Backup Decryptor.lnk'; " +
      "Remove-Item -Recurse -Force -ErrorAction SilentlyContinue '$uninst\IXAutoBackup','$uninst\IXBackupDecryptor'"
$uninstallString = "powershell.exe -NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -Command `"$un`""

# --- Apps & features / Programs and Features entries ---
$apps = @(
    @{ Key = 'IXAutoBackup';      Name = 'IX Auto Backup';      Exe = 'IXAutoBackup.exe';     Size = 158091 },
    @{ Key = 'IXBackupDecryptor'; Name = 'IX Backup Decryptor'; Exe = 'IXBackupDecryptor.exe'; Size = 158035 }
)
foreach ($a in $apps) {
    $path = Join-Path $uninst $a.Key
    New-Item -Path $path -Force | Out-Null
    $exe = Join-Path $prog $a.Exe
    $props = @{
        DisplayName     = $a.Name
        DisplayVersion  = '1.0.0'
        Publisher       = 'IX Systems'
        DisplayIcon     = $exe
        InstallLocation = $prog
        EstimatedSize   = $a.Size            # KB
        UninstallString = $uninstallString
        NoModify        = 1
        NoRepair        = 1
        URLInfoAbout    = 'https://ixsystems.in'
        HelpLink        = 'https://ixsystems.in'
    }
    foreach ($k in $props.Keys) {
        $type = if ($props[$k] -is [int]) { 'DWord' } else { 'String' }
        New-ItemProperty -Path $path -Name $k -Value $props[$k] -PropertyType $type -Force | Out-Null
    }
}

Write-Host "Installed to: $prog"
Write-Host "Start Menu:   $startLnk"
Get-ChildItem $startLnk -Filter *.lnk | ForEach-Object { "  shortcut: $($_.Name)" }
foreach ($a in $apps) {
    $d = (Get-ItemProperty (Join-Path $uninst $a.Key)).DisplayName
    "  registered: $d"
}
