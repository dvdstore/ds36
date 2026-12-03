param(
    [string]$Runtime = '',
    [string]$OutputDirectory = (Join-Path ([IO.Path]::GetTempPath()) 'dvdstore-publish'),
    [string]$Dotnet = 'dotnet',
    # Publish self-contained single-file executables (no .NET install needed on the target). Defaults to win-x64 unless -Runtime is given.
    [switch]$SingleFile,
    # Skip the unit/desktop test gate (use after a normal build has already passed).
    [switch]$SkipTests
)
if ($SingleFile -and -not $Runtime) { $Runtime = 'win-x64' }
$ErrorActionPreference = 'Stop'
$sourceRoot = $PSScriptRoot
# If the default 'dotnet' has no SDK (runtime-only install), fall back to a repo-local SDK in ../.tools/dotnet.
if (-not $PSBoundParameters.ContainsKey('Dotnet')) {
    $hasSdk = $false
    try { $hasSdk = [bool](& $Dotnet --list-sdks 2>$null) } catch { }
    if (-not $hasSdk) {
        $local = Join-Path $sourceRoot '..' | Join-Path -ChildPath '.tools' | Join-Path -ChildPath ($(if ($IsLinux -or $IsMacOS) { 'dotnet/dotnet' } else { 'dotnet/dotnet.exe' }))
        if (Test-Path $local) { $Dotnet = (Resolve-Path $local).Path; Write-Output "Using local SDK: $Dotnet" }
        else { throw 'No .NET SDK found. Install the .NET 10 SDK or pass -Dotnet <path>.' }
    }
}
$staging = Join-Path ([IO.Path]::GetTempPath()) ('dvdstore-source-' + [guid]::NewGuid().ToString('N'))
$files = @('drivers/ds35xdriver.cs','drivers/DriverHost.cs','sqlserverds35/sqlserverds35.csproj','sqlserverds35/ds35sqlserverfns.cs','mysqlds35/mysqlds35.csproj','mysqlds35/ds35mysqlspfns.cs','oracleds35/oracleds35.csproj','oracleds35/ds35oraclefns.cs','pgsqlds35/dotnet/dotnet.csproj','pgsqlds35/dotnet/ds35pgsqlfns.cs','desktop/Desktop.csproj','desktop/Program.cs','tests/DriverTests.csproj','tests/Program.cs','tests/DesktopTests.csproj','tests/DesktopSmoke.cs')
foreach ($file in $files) {
    $destination = Join-Path $staging $file
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination)) | Out-Null
    [IO.File]::WriteAllText($destination, [IO.File]::ReadAllText((Join-Path $sourceRoot $file)))
}
if (-not $SkipTests) {
    & $Dotnet run --project (Join-Path $staging 'tests/DriverTests.csproj') -c Release
    if ($LASTEXITCODE -ne 0) { throw 'Controller tests failed.' }
    $env:DVDSTORE_DOTNET = (Get-Command $Dotnet).Source
    & $Dotnet run --project (Join-Path $staging 'tests/DesktopTests.csproj') -c Release -- (Join-Path $staging 'tests/bin/Release/net10.0/DriverTests.dll')
    if ($LASTEXITCODE -ne 0) { throw 'Desktop smoke tests failed.' }
}
$projects = @(@('sqlserverds35/sqlserverds35.csproj','sqlserver'),@('mysqlds35/mysqlds35.csproj','mysql'),@('oracleds35/oracleds35.csproj','oracle'),@('pgsqlds35/dotnet/dotnet.csproj','postgresql'),@('desktop/Desktop.csproj','desktop'))
foreach ($project in $projects) {
    $arguments = @('publish',(Join-Path $staging $project[0]),'-c','Release','-o',(Join-Path $OutputDirectory $project[1]))
    if ($Runtime) { $arguments += @('-r',$Runtime,'--self-contained','true') }
    if ($SingleFile) { $arguments += @('-p:PublishSingleFile=true','-p:IncludeNativeLibrariesForSelfExtract=true','-p:EnableCompressionInSingleFile=true','-p:DebugType=none','-p:SatelliteResourceLanguages=en') }
    & $Dotnet @arguments
    if ($LASTEXITCODE -ne 0) { throw ('Publish failed: ' + $project[0]) }
}
Write-Output ('Published drivers and native desktop application to ' + $OutputDirectory)
