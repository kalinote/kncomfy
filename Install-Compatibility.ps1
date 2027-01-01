# For the tested Windows x64 Python 3.12 / Torch 2.8 / Transformers 5.27.1 bundle.
# Files stay outside Python, ComfyUI and custom_nodes. No install script or pip is run.
[CmdletBinding()]
param([string] $Root = $PSScriptRoot, [string] $WheelDirectory)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$rootPath = (Resolve-Path -LiteralPath $Root).Path
$storage = Join-Path $rootPath '.kncomfy'
$target = Join-Path $storage 'compat-v1'
if (Test-Path -LiteralPath $target) { throw 'compat-v1 already exists. Move it aside before reinstalling.' }
if (!(Test-Path -LiteralPath (Join-Path $rootPath 'ComfyUI\main.py'))) { throw 'Missing ComfyUI\main.py' }
$packages = @(
    @{
        Name = 'peft-0.22.0-py3-none-any.whl'
        Path = '60/f2/107e752b64f5636ff92aed4010bad2448d9dd15d9fcf6c1c01b1075dfd76'
        Hash = '397f09710e3e1b6ad730211468839aa271732b51a50e99d4f44f2a6e8d9a9f0b'
    },
    @{
        Name = 'diffusers-0.44.0-py3-none-any.whl'
        Path = 'e5/b2/ed1d7fd27ce6d7538a106d30ba84528173db97a608f1a7bc04de7a63e3a4'
        Hash = '7e3237c05c099b384ea444dcebe9a0b338c4c1a56c4b14c55221a36190543b1d'
    },
    @{
        Name = 'triton_windows-3.4.0.post21-cp312-cp312-win_amd64.whl'
        Path = 'a1/e4/5e4886409737e9ac0f818604e5c50e5374b6abed10fbabec8599a2b20287'
        Hash = 'de50245877bb8693e23a02f8065309347828529ce9a934b363f856aa455e70ac'
    }
)
$null = New-Item -ItemType Directory -Force -Path $storage
if ((Get-Item -LiteralPath $storage -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Unexpected link' }
$stage = Join-Path $storage ([guid]::NewGuid().ToString('N'))
$payload = Join-Path $stage 'payload'
$null = New-Item -ItemType Directory -Path $payload -Force
foreach ($package in $packages) {
    if ($WheelDirectory) {
        $file = Join-Path (Resolve-Path -LiteralPath $WheelDirectory).Path $package.Name
    } else {
        $file = Join-Path $stage $package.Name
        Invoke-WebRequest -Uri "https://files.pythonhosted.org/packages/$($package.Path)/$($package.Name)" -OutFile $file -UseBasicParsing
    }
    if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $package.Hash) { throw "Digest mismatch: $file" }
    Write-Host "Verified $($package.Name)"
    [IO.Compression.ZipFile]::ExtractToDirectory($file, $payload)
}
Move-Item -LiteralPath $payload -Destination $target
Write-Host "Installed $target"
