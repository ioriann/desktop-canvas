param(
    [ValidatePattern('^[a-p]{32}$')]
    [string]$ExtensionId,
    [switch]$Uninstall
)

$ErrorActionPreference = 'Stop'
$registration = 'HKCU:\Software\Google\Chrome\NativeMessagingHosts\com.desktopcanvas.zoom'
if ($Uninstall) {
    if (Test-Path -LiteralPath $registration) {
        Remove-Item -LiteralPath $registration
    }
    Write-Output 'DCA Chrome zoom host registration removed.'
    return
}

if (!$ExtensionId) {
    throw 'Pass the extension ID displayed on chrome://extensions with -ExtensionId.'
}
$launcher = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'Start-DCA.cmd') -Raw
$relativeDca = [regex]::Match($launcher, '%~dp0([^"]+)').Groups[1].Value
if (!$relativeDca) {
    throw 'Start-DCA.cmd does not identify a build.'
}
$build = Join-Path $PSScriptRoot (Split-Path $relativeDca)
$hostExe = (Resolve-Path -LiteralPath (Join-Path $build 'chrome-host\ChromeZoomHost.exe')).Path
$manifest = Join-Path (Split-Path $hostExe) 'com.desktopcanvas.zoom.json'
$json = @{
    name = 'com.desktopcanvas.zoom'
    description = 'Desktop Canvas Chrome zoom bridge'
    path = $hostExe
    type = 'stdio'
    allowed_origins = @("chrome-extension://$ExtensionId/")
} | ConvertTo-Json
[IO.File]::WriteAllText($manifest, $json, [Text.UTF8Encoding]::new($false))
New-Item -Path $registration -Force | Out-Null
Set-Item -LiteralPath $registration -Value $manifest
Write-Output 'DCA Chrome zoom host registered for the current Windows user.'
