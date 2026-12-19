# Reports local prerequisites only; no installation, packaging, or deployment.
$ErrorActionPreference = 'Stop'
$checks = @()
$checks += [pscustomobject]@{ Name = 'Windows host'; Present = ($env:OS -eq 'Windows_NT') }
foreach ($name in @('GDKLatest', 'GXDKLatest', 'WindowsSdkDir')) {
    $value = [Environment]::GetEnvironmentVariable($name)
    $present = -not [string]::IsNullOrWhiteSpace($value)
    if ($present) { $present = Test-Path -LiteralPath $value -PathType Container }
    $checks += [pscustomobject]@{ Name = "$name directory (presence only)"; Present = [bool]$present }
}
foreach ($name in @('dotnet', 'cl.exe', 'link.exe', 'makepkg.exe', 'vswhere.exe')) {
    $checks += [pscustomobject]@{ Name = "$name on PATH"; Present = [bool](Get-Command $name -ErrorAction SilentlyContinue) }
}
$checks | Format-Table -AutoSize | Out-Host
Write-Host 'Run from a Windows x64 Visual Studio developer shell with GDK Xbox extensions configured.'
Write-Host 'Directory/tool presence does not verify SDK versions, console access, or a working build.'
if (@($checks | Where-Object { -not $_.Present }).Count -gt 0) {
    Write-Host 'BLOCKED: local prerequisites missing or not configured.'
    exit 1
}
Write-Host 'Local prerequisite presence checks passed. Console host integration and devkit tests remain required.'
exit 0
