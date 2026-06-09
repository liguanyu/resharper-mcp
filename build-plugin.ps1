param(
    [string]$JavaHome,
    [string]$Proxy = "http://127.0.0.1:1080",
    [switch]$NoProxy,
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"

$PluginName = "ReSharperMcp_fork"
$BackendAssemblyName = "ReSharperMcp"
$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$StagingDir = Join-Path $ScriptDir ".build-staging"
$PluginDir = Join-Path $StagingDir $PluginName

function Find-Jdk21 {
    $candidates = @(
        "C:\Program Files\Java\jdk-21.0.10",
        "C:\Program Files\Java\jdk-21",
        "C:\Program Files\Eclipse Adoptium",
        "C:\Program Files\Microsoft"
    )

    foreach ($candidate in $candidates) {
        if (Test-Path -LiteralPath $candidate -PathType Container) {
            if (Test-Path -LiteralPath (Join-Path $candidate "bin\java.exe") -PathType Leaf) {
                return $candidate
            }

            $jdk = Get-ChildItem -LiteralPath $candidate -Directory -ErrorAction SilentlyContinue |
                Where-Object { $_.Name -match "jdk-21|21\." } |
                Sort-Object FullName |
                Select-Object -First 1
            if ($jdk -and (Test-Path -LiteralPath (Join-Path $jdk.FullName "bin\java.exe") -PathType Leaf)) {
                return $jdk.FullName
            }
        }
    }

    return $null
}

if ([string]::IsNullOrWhiteSpace($JavaHome)) {
    $JavaHome = Find-Jdk21
}

if ([string]::IsNullOrWhiteSpace($JavaHome) -or
    -not (Test-Path -LiteralPath (Join-Path $JavaHome "bin\java.exe") -PathType Leaf)) {
    throw "JDK 21 was not found. Pass -JavaHome or install JDK 21."
}

$env:JAVA_HOME = $JavaHome
$env:Path = "$JavaHome\bin;$env:Path"
$env:CLASSPATH = ""

if (-not $NoProxy) {
    $env:http_proxy = $Proxy
    $env:https_proxy = $Proxy

    $proxyUri = [Uri]$Proxy
    $proxyHost = $proxyUri.Host
    $proxyPort = $proxyUri.Port
    $proxyOpts = "-Dhttp.proxyHost=$proxyHost -Dhttp.proxyPort=$proxyPort -Dhttps.proxyHost=$proxyHost -Dhttps.proxyPort=$proxyPort"
    $env:JAVA_OPTS = $proxyOpts
    $env:GRADLE_OPTS = $proxyOpts
}

Write-Host "Using JAVA_HOME=$env:JAVA_HOME"
& (Join-Path $env:JAVA_HOME "bin\java.exe") -version

Write-Host "Building backend..."
dotnet build (Join-Path $ScriptDir "src\ReSharperMcp\ReSharperMcp.csproj") -c $Configuration -v quiet

Write-Host "Building frontend..."
Push-Location (Join-Path $ScriptDir "rider-plugin")
try {
    .\gradlew.bat jar --no-daemon --quiet
}
finally {
    Pop-Location
}

Write-Host "Assembling plugin ZIP..."
$resolvedScriptDir = [System.IO.Path]::GetFullPath($ScriptDir)
$resolvedStagingDir = [System.IO.Path]::GetFullPath($StagingDir)
if (-not $resolvedStagingDir.StartsWith($resolvedScriptDir, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "Refusing to remove staging directory outside repository: $resolvedStagingDir"
}

if (Test-Path -LiteralPath $StagingDir) {
    Remove-Item -LiteralPath $StagingDir -Recurse -Force
}

New-Item -ItemType Directory -Force -Path (Join-Path $PluginDir "lib") | Out-Null
New-Item -ItemType Directory -Force -Path (Join-Path $PluginDir "dotnet") | Out-Null

Copy-Item -LiteralPath (Join-Path $ScriptDir "rider-plugin\build\libs\$PluginName.jar") -Destination (Join-Path $PluginDir "lib")
Copy-Item -LiteralPath (Join-Path $ScriptDir "src\ReSharperMcp\bin\$Configuration\net472\$BackendAssemblyName.dll") -Destination (Join-Path $PluginDir "dotnet")

$zipPath = Join-Path $ScriptDir "$PluginName.zip"
if (Test-Path -LiteralPath $zipPath) {
    Remove-Item -LiteralPath $zipPath -Force
}

Compress-Archive -Path $PluginDir -DestinationPath $zipPath -Force
Remove-Item -LiteralPath $StagingDir -Recurse -Force

Write-Host ""
Write-Host "Done! Plugin ZIP created: $zipPath"
