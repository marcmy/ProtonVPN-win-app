[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $PatchPath,
    [Parameter(Mandatory)] [string] $OutputDirectory,
    [string] $OutputFileName = '',
    [string] $ProjectPath = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.IO.Compression.FileSystem

function Assert-NoReparsePoints {
    param([Parameter(Mandatory)] [string] $Root)
    $rootItem = Get-Item -LiteralPath $Root -Force -ErrorAction Stop
    if (($rootItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw "Patch payload root must not be a reparse point: $Root"
    }
    foreach ($entry in @(Get-ChildItem -LiteralPath $Root -Recurse -Force -ErrorAction Stop)) {
        if (($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "Patch payload must not contain symbolic links or reparse points: $($entry.FullName)"
        }
    }
}

function Assert-DependentLoadSearchSystem32 {
    param([Parameter(Mandatory)] [string] $ExecutablePath)
    $bytes = [IO.File]::ReadAllBytes($ExecutablePath)
    if ($bytes.Length -lt 0x100 -or $bytes[0] -ne 0x4D -or $bytes[1] -ne 0x5A) {
        throw "Native FastPatch output is not a valid PE executable: $ExecutablePath"
    }
    $peOffset = [BitConverter]::ToInt32($bytes, 0x3C)
    if ($peOffset -le 0 -or ($peOffset + 24) -gt $bytes.Length -or
        $bytes[$peOffset] -ne 0x50 -or $bytes[$peOffset + 1] -ne 0x45) {
        throw "Native FastPatch PE signature is invalid: $ExecutablePath"
    }
    $numSections = [BitConverter]::ToUInt16($bytes, $peOffset + 6)
    $optSize = [BitConverter]::ToUInt16($bytes, $peOffset + 20)
    $optOffset = $peOffset + 24
    $magic = [BitConverter]::ToUInt16($bytes, $optOffset)
    if ($magic -ne 0x20B) {
        throw "Native FastPatch must be a 64-bit PE32+ executable (magic 0x$($magic.ToString('X')))."
    }
    $secOffset = $optOffset + $optSize
    $sections = for ($i = 0; $i -lt $numSections; $i++) {
        $o = $secOffset + ($i * 40)
        [pscustomobject]@{
            VAddr   = [BitConverter]::ToUInt32($bytes, $o + 12)
            VSize   = [BitConverter]::ToUInt32($bytes, $o + 8)
            RawPtr  = [BitConverter]::ToUInt32($bytes, $o + 20)
            RawSize = [BitConverter]::ToUInt32($bytes, $o + 16)
        }
    }
    $loadConfigRva = [BitConverter]::ToUInt32($bytes, $optOffset + 112 + 80)
    if ($loadConfigRva -eq 0) {
        throw "Native FastPatch executable is missing IMAGE_LOAD_CONFIG_DIRECTORY: $ExecutablePath"
    }
    $loadConfigOffset = -1
    foreach ($section in $sections) {
        $span = [Math]::Max($section.VSize, $section.RawSize)
        if ($loadConfigRva -ge $section.VAddr -and $loadConfigRva -lt ($section.VAddr + $span)) {
            $loadConfigOffset = [int]($section.RawPtr + ($loadConfigRva - $section.VAddr))
            break
        }
    }
    if ($loadConfigOffset -lt 0 -or ($loadConfigOffset + 0x50) -gt $bytes.Length) {
        throw "Could not map Native FastPatch Load Config directory: $ExecutablePath"
    }
    $structSize = [BitConverter]::ToUInt32($bytes, $loadConfigOffset)
    if ($structSize -lt 0x50) {
        throw "Native FastPatch Load Config directory is too small to carry DependentLoadFlags (size=0x$($structSize.ToString('X')))."
    }
    # IMAGE_LOAD_CONFIG_DIRECTORY64.DependentLoadFlags is at offset 0x4E (winnt.h).
    $dependentLoadFlags = [BitConverter]::ToUInt16($bytes, $loadConfigOffset + 0x4E)
    if (($dependentLoadFlags -band 0x0800) -ne 0x0800) {
        throw "Native FastPatch PE DependentLoadFlags must include LOAD_LIBRARY_SEARCH_SYSTEM32 (0x0800); found 0x$($dependentLoadFlags.ToString('X4'))."
    }
    Write-Host "Verified Native AOT PE DependentLoadFlags=0x$($dependentLoadFlags.ToString('X4')) (LOAD_LIBRARY_SEARCH_SYSTEM32)."
}

$resolvedProject = if ([string]::IsNullOrWhiteSpace($ProjectPath)) {
    Join-Path $PSScriptRoot '../tools/FastPatch.Native/FastPatch.Native.csproj'
} else {
    $ProjectPath
}
$resolvedProject = (Resolve-Path -LiteralPath $resolvedProject -ErrorAction Stop).Path
$patch = (Resolve-Path -LiteralPath $PatchPath -ErrorAction Stop).Path
Assert-NoReparsePoints -Root $patch

$manifestPath = Join-Path $patch 'patch-manifest.json'
if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
    throw "Patch payload manifest was not found: $manifestPath"
}
$manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json -ErrorAction Stop
$targetVersion = ([string] $manifest.targetVersion).Trim()
if ($targetVersion -notmatch '^\d+\.\d+\.\d+(?:\.\d+)?$') {
    throw "Patch manifest targetVersion is invalid: '$targetVersion'"
}

$resolvedOutputFileName = if ([string]::IsNullOrWhiteSpace($OutputFileName)) {
    "ProtonVPN-Custom-Patch-$targetVersion.exe"
} else {
    $OutputFileName.Trim()
}
if ([IO.Path]::GetFileName($resolvedOutputFileName) -ne $resolvedOutputFileName -or
    -not [IO.Path]::GetExtension($resolvedOutputFileName).Equals('.exe', [StringComparison]::OrdinalIgnoreCase)) {
    throw "OutputFileName must be a simple .exe filename: '$resolvedOutputFileName'"
}

$output = if ([IO.Path]::IsPathRooted($OutputDirectory)) {
    [IO.Path]::GetFullPath($OutputDirectory)
} else {
    [IO.Path]::GetFullPath((Join-Path (Get-Location).Path $OutputDirectory))
}
New-Item -ItemType Directory -Path $output -Force | Out-Null
$work = Join-Path ([IO.Path]::GetTempPath()) ('fastpatch-native-build-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
try {
    $zip = Join-Path $work 'payload.zip'
    [IO.Compression.ZipFile]::CreateFromDirectory($patch, $zip, [IO.Compression.CompressionLevel]::Optimal, $false)
    $publish = Join-Path $work 'publish'
    dotnet publish $resolvedProject -c Release -r win-x64 "-p:FastPatchPayload=$zip" -o $publish -v:minimal
    if ($LASTEXITCODE -ne 0) { throw "Native AOT publish failed: $LASTEXITCODE" }
    $exe = Join-Path $publish 'ProtonVPN.FastPatch.Native.exe'
    if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) {
        throw "Native AOT publish did not produce expected executable: $exe"
    }
    Assert-DependentLoadSearchSystem32 -ExecutablePath $exe
    & $exe --validate
    if ($LASTEXITCODE -ne 0) { throw 'Embedded payload validation failed.' }
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    try {
        $admin = [Security.Principal.WindowsPrincipal]::new($identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    } finally { $identity.Dispose() }
    if (-not $admin) {
        & $exe --self-test
        if ($LASTEXITCODE -ne 0) { throw 'Native self-tests failed.' }
    } else {
        & $exe --self-test-protected
        if ($LASTEXITCODE -ne 0) { throw 'Protected native self-tests failed.' }
    }
    $destination = Join-Path $output $resolvedOutputFileName
    Copy-Item -LiteralPath $exe -Destination $destination -Force
    $item = Get-Item -LiteralPath $destination -ErrorAction Stop
    if ($item.Length -le 0) {
        throw "Native FastPatch output executable is empty: $destination"
    }
    $sha256 = (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash.ToLowerInvariant()
    Write-Host "Built Native AOT FastPatch installer: $destination ($($item.Length) bytes, SHA-256 $sha256)"
} finally {
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}
