[CmdletBinding()]
param(
    [switch] $Publish,
    [switch] $Render,
    [string] $TestPython
)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$localSdk = Join-Path $root '.dev\dotnet'
$dotnet = if (Test-Path -LiteralPath "$localSdk\dotnet.exe") {
    Join-Path $localSdk 'dotnet.exe'
} else {
    (Get-Command dotnet.exe -ErrorAction Stop).Source
}

# Keep SDK and NuGet state out of both the bundle and the user's global settings.
$variables = @{
    DOTNET_ROOT = Split-Path $dotnet
    DOTNET_CLI_HOME = Join-Path $root '.dev\home'
    DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
    DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = '0'
    DOTNET_NOLOGO = '1'
    NUGET_PACKAGES = Join-Path $root '.dev\packages'
    APPDATA = Join-Path $root '.dev\home\AppData\Roaming'
    LOCALAPPDATA = Join-Path $root '.dev\home\AppData\Local'
}
$original = @{}
function Invoke-KNComfyDotnet {
    & $dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet failed ($LASTEXITCODE)" }
}
Push-Location -LiteralPath $root
try {
    foreach ($key in $variables.Keys) {
        $original[$key] = [Environment]::GetEnvironmentVariable($key, 'Process')
        [Environment]::SetEnvironmentVariable($key, $variables[$key], 'Process')
    }
    Invoke-KNComfyDotnet build KNComfy.slnx '-m:1' -c Release
    $testArgs = @('tests\KNComfy.Tests\bin\Release\net10.0-windows\KNComfy.Tests.dll')
    if ($TestPython) { $testArgs += @('--python', (Resolve-Path -LiteralPath $TestPython).Path) }
    if ($Render) { $testArgs += '--render' }
    Invoke-KNComfyDotnet @testArgs
    if ($Publish) {
        Invoke-KNComfyDotnet publish src\KNComfy\KNComfy.csproj -c Release -r win-x64 --self-contained true '-m:1' '-p:PublishSingleFile=true' '-p:IncludeNativeLibrariesForSelfExtract=true' '-p:EnableCompressionInSingleFile=true' '-p:DebugType=None' -o .dev\publish
        Copy-Item -LiteralPath '.dev\publish\KNComfy.exe' -Destination '.\KNComfy.exe' -Force
        Get-FileHash -LiteralPath '.\KNComfy.exe' -Algorithm SHA256
    }
}
finally {
    foreach ($key in $original.Keys) {
        [Environment]::SetEnvironmentVariable($key, $original[$key], 'Process')
    }
    Pop-Location
}
