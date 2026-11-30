$ErrorActionPreference = 'Stop'
$projects = @(
    'src/Client/ProtonVPN.Client/ProtonVPN.Client.csproj',
    'src/ProtonVPN.Service/ProtonVPN.Service.csproj',
    'src/ProtonVPN.Launcher/ProtonVPN.Launcher.csproj'
)
foreach ($project in $projects) {
    & dotnet build $project -c Release --runtime win-x64 --no-restore --disable-build-servers -p:Platform=x64 -p:BuildInParallel=false -p:UseSharedCompilation=false -m:1 -v:minimal
    if ($LASTEXITCODE -ne 0) { throw "Coverity build failed: $project" }
}
