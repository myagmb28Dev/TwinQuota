[CmdletBinding()]
param(
    [string]$Version,
    [switch]$NoLaunch
)

$ErrorActionPreference = "Stop"
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$repo = "myagmb28Dev/TwinQuota"
$headers = @{
    "User-Agent" = "TwinQuota-Installer"
    "Accept" = "application/vnd.github+json"
}

function Test-DotNetDesktopRuntime10 {
    $dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
    if (-not $dotnet) {
        return $false
    }

    try {
        $runtimes = & dotnet --list-runtimes 2>$null
        return [bool]($runtimes | Where-Object { $_ -match '^Microsoft\.WindowsDesktop\.App\s+10\.' })
    }
    catch {
        return $false
    }
}

if (-not (Test-DotNetDesktopRuntime10)) {
    Write-Host ".NET 10 Desktop Runtime not found."
    $winget = Get-Command winget -ErrorAction SilentlyContinue
    if ($winget) {
        Write-Host "Installing .NET 10 Desktop Runtime via winget..."
        & winget install --id Microsoft.DotNet.DesktopRuntime.10 --exact --accept-package-agreements --accept-source-agreements --silent
        if ($LASTEXITCODE -ne 0) {
            Write-Warning "Failed to install .NET 10 Desktop Runtime automatically. Please install it manually from https://dotnet.microsoft.com/download/dotnet/10.0"
        }
    }
    else {
        Write-Warning "Please install .NET 10 Desktop Runtime from https://dotnet.microsoft.com/download/dotnet/10.0 before launching TwinQuota."
    }
}

$releaseUrl = if ([string]::IsNullOrWhiteSpace($Version)) {
    "https://api.github.com/repos/$repo/releases/latest"
}
else {
    $tag = if ($Version.StartsWith("v", [StringComparison]::OrdinalIgnoreCase)) { $Version } else { "v$Version" }
    "https://api.github.com/repos/$repo/releases/tags/$tag"
}

Write-Host "Fetching TwinQuota release info..."
$release = Invoke-RestMethod -Uri $releaseUrl -Headers $headers
$asset = $release.assets | Where-Object { $_.name -match '^TwinQuota-Setup-v.+\.exe$' } | Select-Object -First 1
if (-not $asset) {
    throw "Installer asset was not found in release $($release.tag_name)."
}

$tempInstaller = Join-Path ([IO.Path]::GetTempPath()) $asset.name
try {
    Write-Host "Downloading $($asset.name)..."
    Invoke-WebRequest -Uri $asset.browser_download_url -OutFile $tempInstaller -Headers $headers

    $running = @(Get-Process -Name "TwinQuota" -ErrorAction SilentlyContinue)
    if ($running.Count -gt 0) {
        $running | Stop-Process -Force
        $running | Wait-Process -Timeout 10 -ErrorAction SilentlyContinue
    }

    Write-Host "Installing TwinQuota $($release.tag_name)..."
    $process = Start-Process -FilePath $tempInstaller -ArgumentList "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/CLOSEAPPLICATIONS" -Wait -PassThru
    if ($process.ExitCode -ne 0) {
        throw "Installer exited with code $($process.ExitCode)."
    }
}
finally {
    if (Test-Path -LiteralPath $tempInstaller) {
        Remove-Item -LiteralPath $tempInstaller -Force -ErrorAction SilentlyContinue
    }
}

$installedExe = Join-Path $env:LOCALAPPDATA "Programs\TwinQuota\TwinQuota.exe"
Write-Host "Installed TwinQuota $($release.tag_name) to $installedExe"

if (-not $NoLaunch -and (Test-Path -LiteralPath $installedExe)) {
    Start-Process -FilePath $installedExe -WorkingDirectory (Split-Path -Parent $installedExe)
}
