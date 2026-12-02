param([Parameter(Mandatory)][string]$Version, [Parameter(Mandatory)][string]$Destination)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..\..')).Path
$Destination = [IO.Path]::GetFullPath($Destination)
$work = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('N'))
$payload = Join-Path $work 'payload'
New-Item -ItemType Directory -Force $Destination,$payload | Out-Null
try {
    & (Join-Path $root 'tools\build-windows.ps1') -Publish -Version $Version -Channel stable -StagingDirectory (Join-Path $work 'src') -OutputDirectory $payload
    if ($LASTEXITCODE) { throw 'Windows publish failed' }
    Get-ChildItem $payload -Filter '*.pdb' | Remove-Item
    $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    & $csc /nologo /target:winexe /optimize+ /codepage:65001 "/win32icon:$root\desktop\Verbic\Assets\verbic.ico" "/resource:$root\desktop\Verbic\Assets\verbic.png,Verbic.Brand" /r:System.Windows.Forms.dll /r:System.Drawing.dll "/out:$payload\VerbicUpdate.exe" "$PSScriptRoot\UpdateHost.cs"
    if ($LASTEXITCODE) { throw 'Windows update helper failed' }
    $tools = Join-Path $work 'tools'
    dotnet tool install wix --version 5.0.2 --tool-path $tools
    if ($LASTEXITCODE) { throw 'WiX tool setup failed' }
    & "$tools\wix.exe" build "$PSScriptRoot\Verbic.wxs" -arch x64 -d "Version=$Version" -d "Source=$payload" -intermediateFolder "$work\obj" -pdbtype none -o "$Destination\Verbic-Windows-x64.msi"
    if ($LASTEXITCODE) { throw 'MSI build failed' }
} finally { Remove-Item -Recurse -Force $work }
