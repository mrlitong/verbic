param([switch]$Publish, [string]$OutputDirectory, [string]$StagingDirectory, [string]$Version, [ValidateSet('dev','stable')][string]$Channel = 'dev')
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
# Stage the whole desktop folder so project references such as ..\Verbic.Core resolve.
$source = Join-Path $root 'desktop'
# Fingerprint exactly the Windows build inputs: the Windows head plus the shared Avalonia interface,
# the Windows native layer and the shared core it references, plus SDK and build script. macOS-only
# folders are copied but never compiled, so they stay out. Paths are relative and sorted; source-only
# exports work without Git.
$inputs = @(foreach ($project in @('Verbic', 'Verbic.App', 'Verbic.Windows.Native', 'Verbic.Core')) {
    Get-ChildItem (Join-Path $source $project) -File -Recurse | Where-Object { $_.FullName -notmatch '[\\/](bin|obj)[\\/]' }
})
$props = Join-Path $source 'Directory.Build.props'
if (-not $Version) { $Version = ([xml](Get-Content -Raw $props)).Project.PropertyGroup.Version.InnerText }
$inputs += Get-Item $props
$inputs += Get-Item (Join-Path $root 'global.json'), $PSCommandPath
$manifest = ($inputs | Sort-Object FullName | ForEach-Object {
    $_.FullName.Substring($root.Length).Replace('\', '/') + ':' + (Get-FileHash $_.FullName -Algorithm SHA256).Hash
}) -join "`n"
$sha = [System.Security.Cryptography.SHA256]::Create()
try { $fingerprint = ([BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($manifest)))).Replace('-', '').ToLowerInvariant() }
finally { $sha.Dispose() }
$revision = 'source'
if (Get-Command git -ErrorAction SilentlyContinue) {
    try {
        $head = & git -C $root rev-parse HEAD 2>$null
        if ($LASTEXITCODE -eq 0 -and $head -match '^[0-9a-f]{40}$') { $revision = $head }
    } catch { } # Source fingerprint remains authoritative when Git is unavailable.
}
$identity = "$Version+$Channel.$revision.$fingerprint"
$stage = if ($StagingDirectory) { $StagingDirectory } else { Join-Path $env:LOCALAPPDATA 'Verbic\build' }
New-Item -ItemType Directory -Force $stage | Out-Null
# Mirror source deletions as well as additions, so moved or deleted files never compile from a stale copy.
# Build outputs and SDK caches stay out of the sync; global.json is restored right after.
$source = [System.IO.Path]::GetFullPath($source).TrimEnd('\')
$stage = [System.IO.Path]::GetFullPath($stage).TrimEnd('\')
if ($source -eq $stage -or $source.StartsWith($stage + '\', [StringComparison]::OrdinalIgnoreCase) -or $stage.StartsWith($source + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Source and staging directories must be separate.'
}
robocopy $source $stage /MIR /XD bin obj .build .swiftpm /R:2 /W:1 /NFL /NDL /NJH /NJS /NP | Out-Null
# Robocopy exit codes 0-7 mean success (with or without copied or extra files); 8 and above mean failure.
if ($LASTEXITCODE -ge 8) { throw "Source staging failed: robocopy exit $LASTEXITCODE" }
Copy-Item (Join-Path $root 'global.json') $stage -Force
$project = Join-Path $stage 'Verbic\Verbic.csproj'
if (-not $OutputDirectory) { $OutputDirectory = Join-Path $env:LOCALAPPDATA 'Verbic\app' }
Push-Location $stage
try {
    if ($Publish) {
        # Single file, self-contained; native libraries (Skia, HarfBuzz, ANGLE, the WPF runtime used by the
        # native layer) are not bundled and stay next to Verbic.exe.
        dotnet publish $project -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true "-p:Version=$Version" "-p:VerbicChannel=$Channel" "-p:InformationalVersion=$identity" -p:IncludeSourceRevisionInInformationalVersion=false -o $OutputDirectory
    } else {
        dotnet build $project -c Release "-p:Version=$Version" "-p:VerbicChannel=$Channel" "-p:InformationalVersion=$identity" -p:IncludeSourceRevisionInInformationalVersion=false
    }
    $buildExit = $LASTEXITCODE
} finally {
    Pop-Location
}
if ($buildExit -ne 0) { exit $buildExit }
if ($Publish) {
    $appFolder = $OutputDirectory
    Copy-Item (Join-Path $root 'LICENSE') $appFolder -Force
    Copy-Item (Join-Path $root 'THIRD_PARTY_NOTICES.md') $appFolder -Force
    Copy-Item (Join-Path $root 'licenses') $appFolder -Recurse -Force
    $packages = Join-Path $env:USERPROFILE '.nuget\packages'
    foreach ($package in @('microsoft.netcore.app.runtime.win-x64','microsoft.windowsdesktop.app.runtime.win-x64')) {
        $folder = Get-ChildItem (Join-Path $packages $package) -Directory -ErrorAction SilentlyContinue | Sort-Object Name -Descending | Select-Object -First 1
        if ($folder) {
            Get-ChildItem $folder.FullName -File | Where-Object { $_.Name -match 'license|notice' } | ForEach-Object {
                Copy-Item $_.FullName (Join-Path $appFolder "licenses\$package-$($_.Name)") -Force
            }
        }
    }
}
