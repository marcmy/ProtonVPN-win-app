[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $PatchPath,
    [Parameter(Mandatory)] [string] $OutputDirectory
)
$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot '../tools/FastPatch.Native/FastPatch.Native.csproj'
$patch = (Resolve-Path -LiteralPath $PatchPath).Path
$output = [IO.Path]::GetFullPath($OutputDirectory, (Get-Location).Path)
New-Item -ItemType Directory -Path $output -Force | Out-Null
$work = Join-Path ([IO.Path]::GetTempPath()) ('fastpatch-native-build-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
try {
    $zip = Join-Path $work 'payload.zip'
    [IO.Compression.ZipFile]::CreateFromDirectory($patch, $zip, [IO.Compression.CompressionLevel]::Optimal, $false)
    $publish = Join-Path $work 'publish'
    dotnet publish $project -c Release -r win-x64 "-p:FastPatchPayload=$zip" -o $publish -v:minimal
    if ($LASTEXITCODE -ne 0) { throw "Native AOT publish failed: $LASTEXITCODE" }
    $exe = Join-Path $publish 'ProtonVPN.FastPatch.Native.exe'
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
        Write-Warning 'Fixture mutation self-tests require a non-elevated process; only embedded validation was run under this token.'
    }
    Copy-Item -LiteralPath $exe -Destination (Join-Path $output 'ProtonVPN-FastPatch-Native-Preview.exe') -Force
} finally {
    Remove-Item -LiteralPath $work -Recurse -Force
}
