[CmdletBinding()]
param(
    [string] $WorkingDirectory = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repositoryRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$stageRuntimeScript = Join-Path $PSScriptRoot 'stage-runtime-dependency-delta.ps1'
$completePackager = Join-Path $PSScriptRoot 'package-complete-fast-patch.ps1'
$basePackager = Join-Path $PSScriptRoot 'package-patch-artifacts.ps1'
$baseInstallerScript = Join-Path $repositoryRoot 'scripts/Install-ProtonVPNPatch.ps1'
$completeInstallerScript = Join-Path $repositoryRoot 'scripts/Install-ProtonVPNCompletePatch.ps1'

$ownsWorkingDirectory = [string]::IsNullOrWhiteSpace($WorkingDirectory)
$testRoot = if ($ownsWorkingDirectory) {
    Join-Path ([System.IO.Path]::GetTempPath()) "protonvpn-complete-fast-patch-$([Guid]::NewGuid())"
} else {
    [System.IO.Path]::GetFullPath($WorkingDirectory)
}

function Assert-Condition {
    param([bool] $Condition, [string] $Message)
    if (-not $Condition) { throw $Message }
}

function Write-TestText {
    param([string] $Path, [AllowEmptyString()] [string] $Content)
    New-Item -ItemType Directory -Force -Path (Split-Path -Path $Path -Parent) | Out-Null
    [IO.File]::WriteAllText($Path, $Content, [Text.UTF8Encoding]::new($false))
}

function Write-PackageProps {
    param([string] $Path, [hashtable] $Versions)

    $items = @(
        foreach ($id in $Versions.Keys | Sort-Object) {
            '    <PackageVersion Include="{0}" Version="{1}" />' -f $id, $Versions[$id]
        }
    ) -join "`n"

    Write-TestText $Path @"
<Project>
  <PropertyGroup>
    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
  </PropertyGroup>
  <ItemGroup>
$items
  </ItemGroup>
</Project>
"@
}

function New-ClientDependencyFixture {
    param([string] $OutputDirectory)

    New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
    Write-TestText (Join-Path $OutputDirectory 'Grpc.Net.Client.dll') 'grpc-client-2.80'
    Write-TestText (Join-Path $OutputDirectory 'Grpc.Core.Api.dll') 'grpc-core-2.80'
    Write-TestText (Join-Path $OutputDirectory 'System.Security.Cryptography.Pkcs.dll') 'pkcs-10.0.10'

    $target = [ordered]@{
        'Grpc.Net.Client/2.80.0' = [ordered]@{
            dependencies = [ordered]@{ 'Grpc.Core.Api' = '2.80.0' }
            runtime = [ordered]@{ 'lib/net8.0/Grpc.Net.Client.dll' = [ordered]@{} }
        }
        'Grpc.Core.Api/2.80.0' = [ordered]@{
            runtime = [ordered]@{ 'lib/net8.0/Grpc.Core.Api.dll' = [ordered]@{} }
        }
        'Microsoft.Windows.Compatibility/10.0.10' = [ordered]@{
            dependencies = [ordered]@{ 'System.Security.Cryptography.Pkcs' = '10.0.10' }
        }
        'System.Security.Cryptography.Pkcs/10.0.10' = [ordered]@{
            runtime = [ordered]@{ 'lib/net8.0/System.Security.Cryptography.Pkcs.dll' = [ordered]@{} }
        }
    }
    $libraries = [ordered]@{}
    foreach ($key in $target.Keys) { $libraries[$key] = [ordered]@{ type = 'package' } }

    $document = [ordered]@{
        runtimeTarget = [ordered]@{ name = '.NETCoreApp,Version=v8.0/win-x64' }
        targets = [ordered]@{ '.NETCoreApp,Version=v8.0/win-x64' = $target }
        libraries = $libraries
    }

    $depsPath = Join-Path $OutputDirectory 'ProtonVPN.Client.deps.json'
    Write-TestText $depsPath ($document | ConvertTo-Json -Depth 12)
    return $depsPath
}

function Test-RuntimeDependencyClosure {
    $fixture = Join-Path $testRoot 'runtime-closure'
    $currentProps = Join-Path $fixture 'current.props'
    $baselineProps = Join-Path $fixture 'baseline.props'
    $clientOutput = Join-Path $fixture 'client-output'
    $stageDir = Join-Path $fixture 'runtime-stage'
    $metadataPath = Join-Path $fixture 'runtime-metadata.json'

    Write-PackageProps $baselineProps @{
        'coverlet.collector' = '8.0.0'
        'Grpc.Net.Client' = '2.76.0'
        'Microsoft.Windows.Compatibility' = '10.0.3'
    }
    Write-PackageProps $currentProps @{
        'coverlet.collector' = '10.0.1'
        'Grpc.Net.Client' = '2.80.0'
        'Microsoft.Windows.Compatibility' = '10.0.10'
    }
    $depsPath = New-ClientDependencyFixture $clientOutput

    & $stageRuntimeScript `
        -BuildMode client `
        -CurrentPackagesPath $currentProps `
        -BaselinePackagesPath $baselineProps `
        -UpstreamBaseCommit ('a' * 40) `
        -ClientDependenciesPath $depsPath `
        -ClientOutputDirectory $clientOutput `
        -StageDirectory $stageDir `
        -MetadataPath $metadataPath

    foreach ($file in @('Grpc.Net.Client.dll', 'Grpc.Core.Api.dll', 'System.Security.Cryptography.Pkcs.dll')) {
        Assert-Condition (Test-Path -LiteralPath (Join-Path $stageDir $file) -PathType Leaf) "Runtime dependency closure omitted $file."
    }

    $metadata = Get-Content -LiteralPath $metadataPath -Raw | ConvertFrom-Json
    Assert-Condition (@($metadata.changedDirectPackages).Count -eq 3) 'Changed direct package roots were not recorded.'
    Assert-Condition (@($metadata.runtimePackages).Count -eq 4) 'Transitive runtime package closure is incomplete.'
    Assert-Condition (@($metadata.files).Count -eq 3) 'Runtime dependency staged file count is incorrect.'
    $overlay = @($metadata.dependencyManifestOverlays)[0]
    Assert-Condition ([string] $overlay.graph -eq 'client') 'Client runtime probing metadata is missing.'
    Assert-Condition ($null -ne $overlay.assets.runtime.PSObject.Properties['Grpc.Core.Api.dll']) 'Transitive assembly is absent from runtime probing metadata.'

    $runtimePackageNames = @($metadata.runtimePackages | ForEach-Object { [string] $_.id })
    Assert-Condition ($runtimePackageNames -contains 'Grpc.Core.Api') 'Grpc transitive dependency was not followed.'
    Assert-Condition ($runtimePackageNames -contains 'System.Security.Cryptography.Pkcs') 'Compatibility transitive dependency was not followed.'

    return [ordered]@{ Stage = $stageDir; Metadata = $metadataPath }
}

function Test-WindowsSdkRuntimePack {
    $fixture = Join-Path $testRoot 'windows-sdk-runtimepack'
    $props = Join-Path $fixture 'packages.props'
    $client = Join-Path $fixture 'client'
    $service = Join-Path $fixture 'service'
    $stage = Join-Path $fixture 'stage'
    $metadataPath = Join-Path $fixture 'metadata.json'
    Write-PackageProps $props @{ 'Unchanged.Package' = '1.0.0' }
    $project = Join-Path $fixture 'assembly/SdkFixture.csproj'
    Write-TestText $project '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>'
    Write-TestText (Join-Path (Split-Path $project) 'Fixture.cs') 'public sealed class ProjectionFixture { }'
    & dotnet build $project -p:AssemblyName=Microsoft.Windows.SDK.NET -p:AssemblyVersion=10.0.26100.38 -o $client --nologo | Out-Host
    Assert-Condition ($LASTEXITCODE -eq 0) 'Could not build SDK projection fixture.'
    $winrtOutput = Join-Path $fixture 'winrt-output'
    & dotnet build $project -p:AssemblyName=WinRT.Runtime -p:AssemblyVersion=2.2.0.0 -o $winrtOutput --nologo | Out-Host
    Assert-Condition ($LASTEXITCODE -eq 0) 'Could not build WinRT projection fixture.'
    Copy-Item (Join-Path $winrtOutput 'WinRT.Runtime.dll') $client

    $targetName = '.NETCoreApp,Version=v10.0/win-x64'
    $packKey = 'runtimepack.Microsoft.Windows.SDK.NET.Ref/10.0.26100.57'
    $coreKey = 'runtimepack.Microsoft.NETCore.App.Runtime.win-x64/10.0.0'
    $target = [ordered]@{
        $packKey = [ordered]@{ runtime = [ordered]@{
            'Microsoft.Windows.SDK.NET.dll' = [ordered]@{ assemblyVersion = '10.0.26100.38' }
            'WinRT.Runtime.dll' = [ordered]@{ assemblyVersion = '2.2.0.0' }
        } }
        $coreKey = [ordered]@{ runtime = [ordered]@{ 'coreclr.dll' = [ordered]@{} } }
    }
    $document = [ordered]@{
        runtimeTarget = [ordered]@{ name = $targetName }
        targets = [ordered]@{ $targetName = $target }
        libraries = [ordered]@{
            $packKey = [ordered]@{ type = 'runtimepack' }
            $coreKey = [ordered]@{ type = 'runtimepack' }
        }
    }
    $clientDeps = Join-Path $client 'ProtonVPN.Client.deps.json'
    Write-TestText $clientDeps ($document | ConvertTo-Json -Depth 12)
    $serviceDeps = Join-Path $service 'ProtonVPNService.deps.json'
    Write-TestText $serviceDeps ((Get-Content $clientDeps -Raw).Replace('26100', '22621'))
    $stageArgs = @{
        CurrentPackagesPath = $props
        BaselinePackagesPath = $props
        UpstreamBaseCommit = ('a' * 40)
        ClientDependenciesPath = $clientDeps
        ClientOutputDirectory = $client
        ServiceDependenciesPath = $serviceDeps
        ServiceOutputDirectory = $service
        StageDirectory = $stage
        MetadataPath = $metadataPath
    }
    & $stageRuntimeScript -BuildMode both @stageArgs
    $metadata = Get-Content $metadataPath -Raw | ConvertFrom-Json
    Assert-Condition (@($metadata.changedDirectPackages).Count -eq 0) 'Fixture unexpectedly has a central package delta.'
    Assert-Condition (@($metadata.files).Count -eq 2) 'SDK pack was omitted or unrelated core runtime files were staged.'
    foreach ($name in @('Microsoft.Windows.SDK.NET.dll', 'WinRT.Runtime.dll')) {
        Assert-Condition (Test-Path (Join-Path $stage $name) -PathType Leaf) "SDK projection missing: $name"
        Assert-Condition ($null -ne $metadata.dependencyManifestOverlays[0].assets.runtime.PSObject.Properties[$name]) "SDK projection missing from client overlay: $name"
    }
    Assert-Condition (@($metadata.runtimePackages | Where-Object id -eq 'runtimepack.Microsoft.Windows.SDK.NET.Ref').Count -eq 1) 'SDK pack provenance omitted.'
    # Force both graphs through dependency traversal even with no matching package
    # roots, to prove the lower service SDK pack cannot collide with the client.
    $changedProps = Join-Path $fixture 'changed.props'
    Write-PackageProps $changedProps @{ 'Unchanged.Package' = '2.0.0' }
    $stageArgs.CurrentPackagesPath = $changedProps
    & $stageRuntimeScript -BuildMode both @stageArgs
    $metadata = Get-Content $metadataPath -Raw | ConvertFrom-Json
    Assert-Condition (@($metadata.files).Count -eq 2) 'Service graph interfered with the client SDK projection.'
    Assert-Condition (@($metadata.dependencyManifestOverlays).Count -eq 2) 'Both graphs were not evaluated.'
    & $stageRuntimeScript -BuildMode service @stageArgs
    Assert-Condition (@(Get-ChildItem $stage -File -Recurse).Count -eq 0) 'Service-only patch attempted to downgrade the client projection.'

    # A mismatched file must fail the build, not ship another unlaunchable patch.
    $target[$packKey].runtime['Microsoft.Windows.SDK.NET.dll'].assemblyVersion = '10.0.22621.38'
    Write-TestText $clientDeps ($document | ConvertTo-Json -Depth 12)
    $rejected = $false
    try { & $stageRuntimeScript -BuildMode client @stageArgs }
    catch { if ($_.Exception.Message -like '*does not match its dependency manifest*') { $rejected = $true } else { throw } }
    Assert-Condition $rejected 'An incompatible SDK projection was accepted.'
    Write-Host 'Windows SDK runtime pack regression tests passed.'
}

function Test-CompletePackaging {
    param([System.Collections.IDictionary] $RuntimeFixture)

    $fixture = Join-Path $testRoot 'complete-package'
    $binDir = Join-Path $fixture 'bin'
    $clientDir = Join-Path $fixture 'client'
    $launcherDir = Join-Path $fixture 'launcher'
    $toolsDir = Join-Path $fixture 'tools'
    $patchDir = Join-Path $fixture 'patch'
    $installerDir = Join-Path $fixture 'installer'

    foreach ($directory in @($binDir, $clientDir, $launcherDir, $toolsDir)) {
        New-Item -ItemType Directory -Force -Path $directory | Out-Null
    }

    Write-TestText (Join-Path $clientDir 'ProtonVPN.Client.dll') 'client'
    Write-TestText (Join-Path $clientDir 'ProtonVPN.Shared.dll') 'shared'
    Write-TestText (Join-Path $clientDir 'ProtonVPN.Client.pri') 'pri'
    Write-TestText (Join-Path $clientDir 'App.xbf') 'app'
    Write-TestText (Join-Path $clientDir 'MainWindow.xbf') 'main'
    Write-TestText (Join-Path $clientDir 'UI/FeaturePage.xbf') 'feature'
    Write-TestText (Join-Path $launcherDir 'ProtonVPN.Launcher.exe') 'single-file-launcher-with-runtime'

    $builder = Join-Path $toolsDir 'builder.ps1'
    Write-TestText $builder @'
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)] [string] $PatchPath,
    [Parameter(Mandatory = $true)] [string] $OutputPath,
    [Parameter(Mandatory = $true)] [string] $InstallerScriptPath,
    [Parameter(Mandatory = $true)] [string] $LauncherPath
)
New-Item -ItemType Directory -Force -Path (Split-Path -Path $OutputPath -Parent) | Out-Null
[IO.File]::WriteAllBytes($OutputPath, [byte[]]@(1, 2, 3, 4))
'@
    $installerLauncher = Join-Path $toolsDir 'installer.cmd'
    Write-TestText $installerLauncher '@echo off'

    & $completePackager `
        -BuildMode client `
        -TargetVersion '5.1.8' `
        -SourceCommit ('0123456789abcdef' * 2 + '01234567') `
        -SourceRef 'test/complete-runtime' `
        -WorkflowRunId '4321' `
        -BinDirectory $binDir `
        -ClientOutputDirectory $clientDir `
        -ApplicationLauncherOutputDirectory $launcherDir `
        -RuntimeDependencyOutputDirectory $RuntimeFixture.Stage `
        -RuntimeDependencyMetadataPath $RuntimeFixture.Metadata `
        -PatchDirectory $patchDir `
        -InstallerDirectory $installerDir `
        -InstallerFileName 'ProtonVPN-Custom-Patch-5.1.8-Legacy.exe' `
        -BasePackagerPath $basePackager `
        -BuilderPath $builder `
        -BaseInstallerScriptPath $baseInstallerScript `
        -CompleteInstallerScriptPath $completeInstallerScript `
        -InstallerLauncherPath $installerLauncher

    Assert-Condition (Test-Path -LiteralPath (Join-Path $installerDir 'ProtonVPN-Custom-Patch-5.1.8-Legacy.exe') -PathType Leaf) `
        'Complete packager did not respect custom InstallerFileName for legacy fallback output.'
    Assert-Condition (-not (Test-Path -LiteralPath (Join-Path $installerDir 'ProtonVPN-Custom-Patch-5.1.8.exe'))) `
        'Complete packager left default filename behind when custom InstallerFileName was requested.'

    $unsafeFileNameRejected = $false
    try {
        & $completePackager `
            -BuildMode client `
            -TargetVersion '5.1.8' `
            -SourceCommit ('0123456789abcdef' * 2 + '01234567') `
            -SourceRef 'test/complete-runtime' `
            -WorkflowRunId '4321' `
            -BinDirectory $binDir `
            -ClientOutputDirectory $clientDir `
            -ApplicationLauncherOutputDirectory $launcherDir `
            -RuntimeDependencyOutputDirectory $RuntimeFixture.Stage `
            -RuntimeDependencyMetadataPath $RuntimeFixture.Metadata `
            -PatchDirectory (Join-Path $fixture 'unsafe-name-patch') `
            -InstallerDirectory (Join-Path $fixture 'unsafe-name-installer') `
            -InstallerFileName '..\escape.exe' `
            -BasePackagerPath $basePackager `
            -BuilderPath $builder `
            -BaseInstallerScriptPath $baseInstallerScript `
            -CompleteInstallerScriptPath $completeInstallerScript `
            -InstallerLauncherPath $installerLauncher
    }
    catch {
        if ($_.Exception.Message -like '*InstallerFileName must be a simple .exe filename*') { $unsafeFileNameRejected = $true } else { throw }
    }
    Assert-Condition $unsafeFileNameRejected 'Complete packager accepted a path-traversal InstallerFileName.'

    $manifest = Get-Content -LiteralPath (Join-Path $patchDir 'patch-manifest.json') -Raw | ConvertFrom-Json
    Assert-Condition ([int] $manifest.schemaVersion -eq 2) 'Complete FastPatch did not upgrade to manifest schema v2.'
    Assert-Condition ([bool] $manifest.completeRuntimeCoverage) 'Manifest does not declare complete runtime coverage.'
    Assert-Condition ([bool] $manifest.launcherIncluded) 'Manifest does not record the application launcher.'
    Assert-Condition ([string] $manifest.upstreamBaseCommit -eq ('a' * 40)) 'Upstream baseline provenance was lost.'
    Assert-Condition ([int] $manifest.runtimeDependencyFileCount -eq 3) 'Runtime dependency file count is incorrect.'
    Assert-Condition (@($manifest.dependencyManifestOverlays).Count -eq 1) 'Complete manifest dropped runtime probing metadata.'

    $entries = @{}
    foreach ($file in @($manifest.files)) { $entries[[string] $file.path] = $file }
    foreach ($path in @(
        'ProtonVPN.Launcher.exe',
        'Grpc.Net.Client.dll',
        'Grpc.Core.Api.dll',
        'System.Security.Cryptography.Pkcs.dll',
        'Tools/Install-ProtonVPNPatch.base.ps1'
    )) {
        Assert-Condition $entries.ContainsKey($path) "Complete FastPatch manifest omitted $path."
    }
    Assert-Condition ([string] $entries['ProtonVPN.Launcher.exe'].scope -eq 'installRoot') 'Launcher was not assigned installRoot scope.'
    Assert-Condition ([string] $entries['Grpc.Net.Client.dll'].scope -eq 'version') 'Runtime dependency was not assigned version scope.'
    Assert-Condition ([string] $entries['Tools/Install-ProtonVPNPatch.base.ps1'].scope -eq 'tool') 'Base installer helper was not assigned tool scope.'

    $oldInstallerOutput = @(& powershell.exe `
        -NoProfile `
        -NonInteractive `
        -ExecutionPolicy Bypass `
        -File $baseInstallerScript `
        -PatchPath $patchDir `
        -TargetVersion '5.1.8' `
        -ValidateOnly 2>&1)
    $oldInstallerExitCode = $LASTEXITCODE
    Assert-Condition ($oldInstallerExitCode -ne 0) 'Schema-v1 installer accepted a schema-v2 complete FastPatch payload.'

    & powershell.exe `
        -NoProfile `
        -NonInteractive `
        -ExecutionPolicy Bypass `
        -File $completeInstallerScript `
        -PatchPath $patchDir `
        -TargetVersion '5.1.8' `
        -ValidateOnly
    Assert-Condition ($LASTEXITCODE -eq 0) 'Complete installer rejected an untampered schema-v2 payload.'

    $tamperedStage = Join-Path $fixture 'tampered-runtime-stage'
    Copy-Item -LiteralPath $RuntimeFixture.Stage -Destination $tamperedStage -Recurse
    Write-TestText (Join-Path $tamperedStage 'Grpc.Net.Client.dll') 'tampered'

    $tamperRejected = $false
    try {
        & $completePackager `
            -BuildMode client `
            -TargetVersion '5.1.8' `
            -SourceCommit '0123456789abcdef' `
            -SourceRef 'test/complete-runtime' `
            -WorkflowRunId '4322' `
            -BinDirectory $binDir `
            -ClientOutputDirectory $clientDir `
            -ApplicationLauncherOutputDirectory $launcherDir `
            -RuntimeDependencyOutputDirectory $tamperedStage `
            -RuntimeDependencyMetadataPath $RuntimeFixture.Metadata `
            -PatchDirectory (Join-Path $fixture 'tampered-patch') `
            -InstallerDirectory (Join-Path $fixture 'tampered-installer') `
            -BasePackagerPath $basePackager `
            -BuilderPath $builder `
            -BaseInstallerScriptPath $baseInstallerScript `
            -CompleteInstallerScriptPath $completeInstallerScript `
            -InstallerLauncherPath $installerLauncher
    }
    catch {
        if ($_.Exception.Message -like '*source hash mismatch*') { $tamperRejected = $true } else { throw }
    }
    Assert-Condition $tamperRejected 'Tampered runtime dependency was accepted.'
}

function Test-DependencyManifestRuntimeProbing {
    # Exercise the real .NET host, rather than only asserting JSON shapes.
    $tokens = $null
    $errors = $null
    $ast = [Management.Automation.Language.Parser]::ParseFile($completeInstallerScript, [ref] $tokens, [ref] $errors)
    Assert-Condition ($errors.Count -eq 0) 'Complete installer has PowerShell syntax errors.'
    $mergeFunction = $ast.Find({
        param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and
        $node.Name -eq 'Merge-RuntimeDependencyManifest'
    }, $true)
    Assert-Condition ($null -ne $mergeFunction) 'Runtime manifest merge function is missing.'
    Invoke-Expression $mergeFunction.Extent.Text

    $fixture = Join-Path $testRoot 'runtime-probing'
    $probe = Join-Path $fixture 'probe'
    $dependency = Join-Path $fixture 'dependency'
    $output = Join-Path $fixture 'output'
    $dependencyOutput = Join-Path $fixture 'dependency-output'
    Write-TestText (Join-Path $probe 'Probe.csproj') '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>'
    Write-TestText (Join-Path $probe 'Program.cs') @'
try
{
    System.Reflection.Assembly.Load("FastPatch.NewDependency");
    return 0;
}
catch (System.IO.FileNotFoundException)
{
    return 42;
}
'@
    Write-TestText (Join-Path $dependency 'Dependency.csproj') '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><AssemblyName>FastPatch.NewDependency</AssemblyName></PropertyGroup></Project>'
    Write-TestText (Join-Path $dependency 'Dependency.cs') 'public sealed class NewDependency { }'
    & dotnet build (Join-Path $probe 'Probe.csproj') -o $output --nologo
    Assert-Condition ($LASTEXITCODE -eq 0) 'Could not build runtime probing fixture.'
    & dotnet build (Join-Path $dependency 'Dependency.csproj') -o $dependencyOutput --nologo
    Assert-Condition ($LASTEXITCODE -eq 0) 'Could not build new runtime dependency.'
    Copy-Item (Join-Path $dependencyOutput 'FastPatch.NewDependency.dll') $output

    & dotnet (Join-Path $output 'Probe.dll')
    Assert-Condition ($LASTEXITCODE -eq 42) 'Fixture did not reproduce a DLL present on disk but absent from the dependency manifest.'

    $depsPath = Join-Path $output 'Probe.deps.json'
    $baselineJson = Get-Content -LiteralPath $depsPath -Raw
    $baseline = $baselineJson | ConvertFrom-Json
    $overlay = [pscustomobject]@{
        runtimeTarget = [string] $baseline.runtimeTarget.name
        assets = [pscustomobject]@{
            runtime = [pscustomobject]@{ 'FastPatch.NewDependency.dll' = [pscustomobject]@{ assemblyVersion = '1.0.0.0'; fileVersion = '1.0.0.0' } }
            native = [pscustomobject]@{}
            resources = [pscustomobject]@{}
        }
    }
    $mergedJson = Merge-RuntimeDependencyManifest -BaselineJson $baselineJson -Overlay $overlay
    Write-TestText $depsPath $mergedJson
    & dotnet (Join-Path $output 'Probe.dll')
    Assert-Condition ($LASTEXITCODE -eq 0) 'Dependency manifest merge did not restore actual .NET assembly loading.'

    # Reapplying is idempotent, and the installed framework and app entry survive.
    $again = Merge-RuntimeDependencyManifest -BaselineJson $mergedJson -Overlay $overlay | ConvertFrom-Json
    Assert-Condition ([string] $again.runtimeTarget.name -eq [string] $baseline.runtimeTarget.name) 'Installed runtime target changed.'
    Assert-Condition ($null -ne $again.libraries.PSObject.Properties['Probe/1.0.0']) 'Installed application library was removed.'
    Assert-Condition (@($again.targets.($again.runtimeTarget.name).PSObject.Properties | Where-Object Name -eq 'ProtonVPN.FastPatch.Runtime/1.0.0').Count -eq 1) 'Repeated merge duplicated the overlay.'

    foreach ($name in @('New-VersionPayload', 'Get-Sha256HexFromFile')) {
        $definition = $ast.Find({
            param($node)
            $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
        }, $true)
        Invoke-Expression $definition.Extent.Text
    }
    # Exercise the actual installer handoff, including the regenerated file hash.
    $installed = Join-Path $fixture 'installed'
    $versionPayload = Join-Path $fixture 'version-payload'
    Write-TestText (Join-Path $installed 'ProtonVPN.Client.deps.json') $baselineJson
    function Resolve-TargetDirectory { return $installed }
    $ValidateOnly = $false
    $dllPath = Join-Path $output 'FastPatch.NewDependency.dll'
    $manifest = [pscustomobject]@{
        targetVersion = '5.1.10'
        buildMode = 'client'
        sourceCommit = ('a' * 40)
        dependencyManifestOverlays = @([pscustomobject]@{
            graph = 'client'
            runtimeTarget = $overlay.runtimeTarget
            assets = $overlay.assets
        })
        files = @([pscustomobject]@{
            path = 'FastPatch.NewDependency.dll'
            scope = 'version'
            size = (Get-Item $dllPath).Length
            sha256 = (Get-FileHash $dllPath -Algorithm SHA256).Hash.ToLowerInvariant()
        })
    }
    New-VersionPayload -PayloadRoot $output -Manifest $manifest -Destination $versionPayload
    $handoff = Get-Content (Join-Path $versionPayload 'patch-manifest.json') -Raw | ConvertFrom-Json
    $generatedDeps = @($handoff.files | Where-Object path -eq 'ProtonVPN.Client.deps.json')
    Assert-Condition ($generatedDeps.Count -eq 1) 'Installer did not include the regenerated dependency manifest in its validated handoff.'
    Assert-Condition ($generatedDeps[0].sha256 -eq (Get-FileHash (Join-Path $versionPayload 'ProtonVPN.Client.deps.json') -Algorithm SHA256).Hash.ToLowerInvariant()) 'Generated dependency manifest hash is incorrect.'
    Write-TestText $depsPath (Get-Content (Join-Path $versionPayload 'ProtonVPN.Client.deps.json') -Raw)
    & dotnet (Join-Path $output 'Probe.dll')
    Assert-Condition ($LASTEXITCODE -eq 0) 'Installer-generated manifest did not restore runtime probing.'

    $unsafe = [pscustomobject]@{
        runtimeTarget = $overlay.runtimeTarget
        assets = [pscustomobject]@{
            runtime = [pscustomobject]@{ '../escape.dll' = [pscustomobject]@{} }
            native = [pscustomobject]@{}
            resources = [pscustomobject]@{}
        }
    }
    $rejected = $false
    try { $null = Merge-RuntimeDependencyManifest -BaselineJson $baselineJson -Overlay $unsafe }
    catch { if ($_.Exception.Message -like '*Unsafe runtime dependency overlay*') { $rejected = $true } else { throw } }
    Assert-Condition $rejected 'Unsafe runtime dependency overlay was accepted.'
}

function Test-InstallerLifecycleContracts {
    $content = Get-Content -LiteralPath $completeInstallerScript -Raw

    Assert-Condition (
        $content.Contains('return Invoke-ProcessAndWait') -and
        $content.Contains('-FilePath (Get-WindowsPowerShellPath)') -and
        $content.Contains('$startInfo.CreateNoWindow = $false')
    ) 'Complete FastPatch base-installer delegation must reuse the existing console through the trusted process helper.'
    Assert-Condition (-not $content.Contains("'-File', (ConvertTo-QuotedProcessArgument -Value `$PSCommandPath)")) `
        'Complete FastPatch must not cross UAC by reopening the mutable original script path.'
    Assert-Condition ($content.Contains('-EncodedCommand')) `
        'Complete FastPatch must use an inline encoded bootstrap across the elevation boundary.'
    Assert-Condition ($content.Contains('Assert-TrustedStage -StagePath $TrustedStagePath -PayloadPath $PatchPath')) `
        'Complete FastPatch must verify the protected stage before privileged consumption.'
    Assert-Condition ($content.Contains("`$arguments += '-TrustedStagePath'")) `
        'Complete FastPatch must keep the base helper inside the same protected stage.'
    Assert-Condition ($content.Contains('$clientWasRunningBeforeInstall = Test-ClientRunningForTarget -TargetDirectory $targetDirectory')) `
        'Complete FastPatch must capture client state before delegating the version-folder install.'
    Assert-Condition ($content.Contains('-not (Test-ClientRunningForTarget -TargetDirectory $targetDirectory)')) `
        'Complete FastPatch must avoid duplicate client restart when the base installer already restarted it.'
    Assert-Condition ($content.Contains("Base installer did not leave the previously running Proton VPN Client active; restarting it now.")) `
        'Complete FastPatch is missing its client restart fallback.'
}
function Test-NativeFastPatchDefaultContracts {
    $fastPatchWorkflow = Get-Content -LiteralPath (Join-Path $repositoryRoot '.github/workflows/windows-client-fast-patch.yml') -Raw
    $futureWorkflow = Get-Content -LiteralPath (Join-Path $repositoryRoot '.github/workflows/future-version-patch.yml') -Raw
    $toolingWorkflow = Get-Content -LiteralPath (Join-Path $repositoryRoot '.github/workflows/migration-patch-tooling.yml') -Raw
    $codeqlWorkflow = Get-Content -LiteralPath (Join-Path $repositoryRoot '.github/workflows/codeql.yml') -Raw
    $nativeBuildScript = Get-Content -LiteralPath (Join-Path $repositoryRoot 'scripts/Build-NativeFastPatch.ps1') -Raw
    $nativeProject = Get-Content -LiteralPath (Join-Path $repositoryRoot 'tools/FastPatch.Native/FastPatch.Native.csproj') -Raw

    Assert-Condition ($nativeProject.Contains('/DEPENDENTLOADFLAG:0x800')) `
        'FastPatch.Native.csproj must link with /DEPENDENTLOADFLAG:0x800 to restrict static IAT DLL loading to System32.'
    Assert-Condition ($nativeBuildScript.Contains('Assert-DependentLoadSearchSystem32')) `
        'Build-NativeFastPatch.ps1 must verify PE DependentLoadFlags before publishing.'

    foreach ($workflowInfo in @(
        @{ Name = 'windows-client-fast-patch.yml'; Content = $fastPatchWorkflow },
        @{ Name = 'future-version-patch.yml'; Content = $futureWorkflow }
    )) {
        Assert-Condition ($workflowInfo.Content.Contains('Build-NativeFastPatch.ps1')) `
            "$($workflowInfo.Name) must build the default Native AOT FastPatch installer."
        Assert-Condition ($workflowInfo.Content.Contains('protonvpn-custom-patch-installer-legacy-')) `
            "$($workflowInfo.Name) must retain the legacy fallback installer artifact."
        Assert-Condition ($workflowInfo.Content.Contains('artifacts-to-attest/installer/*.exe') -and
            $workflowInfo.Content.Contains('artifacts-to-attest/legacy-installer/*.exe')) `
            "$($workflowInfo.Name) must attest both the default Native installer and the legacy fallback installer."
    }

    Assert-Condition ($toolingWorkflow.Contains('tools/FastPatch.Native/**') -and $toolingWorkflow.Contains('--self-test-protected')) `
        'migration-patch-tooling.yml must cover Native FastPatch changes and run protected self-tests.'
    Assert-Condition ($codeqlWorkflow.Contains('tools/FastPatch.Native/FastPatch.Native.csproj')) `
        'codeql.yml must compile and analyze FastPatch.Native.csproj.'

    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    try {
        $isAdmin = [Security.Principal.WindowsPrincipal]::new($identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    } finally { $identity.Dispose() }
    $nativeTestFlag = if ($isAdmin) { '--self-test-protected' } else { '--self-test' }
    & dotnet run --project (Join-Path $repositoryRoot 'tools/FastPatch.Native/FastPatch.Native.csproj') -- $nativeTestFlag
    Assert-Condition ($LASTEXITCODE -eq 0) "Native FastPatch self-tests ($nativeTestFlag) failed."
    Write-Host 'Native FastPatch default-installer and workflow contract tests passed.'
}

New-Item -ItemType Directory -Force -Path $testRoot | Out-Null
try {
    Test-InstallerLifecycleContracts
    Test-NativeFastPatchDefaultContracts
    Test-DependencyManifestRuntimeProbing
    & (Join-Path $PSScriptRoot 'test-fast-patch-secure-staging.ps1')
    if ($LASTEXITCODE -ne 0) {
        throw "FastPatch secure staging tests failed with exit code $LASTEXITCODE."
    }
    Test-WindowsSdkRuntimePack
    $runtimeFixture = Test-RuntimeDependencyClosure
    Test-CompletePackaging $runtimeFixture
    Write-Host 'Complete FastPatch regression tests passed.'
}
finally {
    if ($ownsWorkingDirectory -and (Test-Path -LiteralPath $testRoot)) {
        Remove-Item -LiteralPath $testRoot -Recurse -Force
    }
}
