# Builds the portable executables into .\artifacts
#   DBManager.exe        runs on any 64-bit Windows 10/11 PC, nothing to install
#   DBManager-small.exe  much smaller, needs the .NET 10 Desktop Runtime
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$project = Join-Path $root 'src\DBManager.Desktop\DBManager.Desktop.csproj'
$out = Join-Path $root 'artifacts'
$work = Join-Path $root 'obj\publish'
New-Item -ItemType Directory -Force $out | Out-Null

function Publish-Exe([string]$name, [string[]]$options) {
    $dir = Join-Path $work $name
    if (Test-Path $dir) { Remove-Item -Recurse -Force $dir }
    dotnet publish $project -c Release -r win-x64 -o $dir --nologo -v q `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true @options
    if ($LASTEXITCODE -ne 0) { throw "Publishing $name failed." }
    $extra = Get-ChildItem $dir -File | Where-Object Name -ne 'DBManager.exe'
    if ($extra) { throw "$name is not a single file. Extra files: $($extra.Name -join ', ')" }
    Copy-Item (Join-Path $dir 'DBManager.exe') (Join-Path $out "$name.exe") -Force
    '{0,-22} {1,6:N1} MB' -f "$name.exe", ((Get-Item (Join-Path $out "$name.exe")).Length / 1MB)
}

Publish-Exe 'DBManager' @('--self-contained', 'true', '-p:EnableCompressionInSingleFile=true')
Publish-Exe 'DBManager-small' @('--self-contained', 'false')
