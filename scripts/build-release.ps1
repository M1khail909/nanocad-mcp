# Run in PowerShell 7 on Windows. The runtime has already been tested on the CAD workstation.
param(
    [Parameter(Mandatory)][ValidateRange(1001,65534)][int]$Build,
    [Parameter(Mandatory)][string]$Runtime,
    [string]$Destination
)
$ErrorActionPreference='Stop'
$root=Split-Path -Parent $PSScriptRoot
$Runtime=(Resolve-Path -LiteralPath $Runtime).Path
if(!$Destination){$Destination=Join-Path $root "artifacts\fork-$Build"}
if(Test-Path -LiteralPath $Destination){throw 'Use a fresh release directory.'}
$out=(New-Item -ItemType Directory -Path $Destination).FullName
$temp=New-Item -ItemType Directory -Path (Join-Path $root ('artifacts\pack-'+[guid]::NewGuid().ToString('N')))
$stage=(New-Item -ItemType Directory -Path (Join-Path $temp 'payload')).FullName
$zip=Join-Path $out "NanoCAD-MCP-Portable-$Build.zip"
$exe=Join-Path $out "NanoCAD-MCP-Setup-$Build.exe"
$compiler=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
foreach($folder in 'bridge','server'){
    $dest=New-Item -ItemType Directory -Path (Join-Path $stage $folder)
    foreach($item in Get-ChildItem -LiteralPath (Join-Path $Runtime $folder) -File){
        if($item.Extension -notin '.dll','.json','.exe'){continue}
        if($item.Name -match '^(host.*mgd|mapimgd|imapimgd|MapiBaseTypes2?|mapinet|nCadS?)\.' -or
           ($folder -eq 'bridge' -and $item.Name -notlike 'NanoCAD*')){throw "Unexpected host library $($item.Name)"}
        if($item.Extension -eq '.json' -and $item.Name -notmatch '^NanoCAD.+\.(deps|runtimeconfig)\.json$'){throw 'Unexpected runtime configuration.'}
        $bytes=[IO.File]::ReadAllBytes($item.FullName)
        if([Text.Encoding]::ASCII.GetString($bytes) -match '(?i)[a-z]:\\users\\' -or
           [Text.Encoding]::Unicode.GetString($bytes) -match '(?i)[a-z]:\\users\\'){throw "Local profile path in $($item.Name)"}
        Copy-Item -LiteralPath $item.FullName -Destination $dest.FullName
    }
}
foreach($file in 'bridge\NanoCADBridge.dll','bridge\NanoCAD.NativeAccessibility.dll','bridge\NanoCAD.NativeModelHistory421.dll',
    'bridge\NanoCAD.NativeParameters412.dll','server\NanoCAD.McpServer.exe','server\NanoCAD.VisualWorker.exe',
    'server\coreclr.dll','server\hostfxr.dll','server\NanoCAD.McpServer.dll'){
    if(!(Test-Path -LiteralPath (Join-Path $stage $file) -PathType Leaf)){throw "Missing $file"}
}
foreach($name in 'Install.cmd','Setup.ps1','Install.Common.ps1','Maintenance.ps1','Register-Bridge.ps1','Check-Connection.ps1'){
    Copy-Item -LiteralPath (Join-Path $root "deployment\windows\$name") -Destination $stage
}
foreach($name in 'README.md','RELEASE-NOTES.md','LICENSE','THIRD-PARTY-NOTICES.md','SECURITY.md','CONTRIBUTING.md'){
    Copy-Item -LiteralPath (Join-Path $root $name) -Destination $stage
}
New-Item -ItemType Directory -Path "$stage\docs","$stage\licenses" | Out-Null
Copy-Item -LiteralPath "$root\docs\en","$root\docs\spds-parameter-audit.md" -Destination "$stage\docs" -Recurse
Copy-Item "$root\licenses\*.txt" -Destination "$stage\licenses"
$files=@(Get-ChildItem $stage -File -Recurse | Sort-Object FullName | ForEach-Object {
    [ordered]@{path=$_.FullName.Substring($stage.Length+1).Replace('\','/');sha256=(Get-FileHash -LiteralPath $_.FullName).Hash}
})
[ordered]@{platform='win-x64';package_build=$Build;fork_version="fork-$Build";files=$files} |
    ConvertTo-Json -Depth 5 | Set-Content "$stage\manifest.json" -Encoding utf8
[IO.Compression.ZipFile]::CreateFromDirectory($stage,$zip,[IO.Compression.CompressionLevel]::Optimal,$false)
$hash=(Get-FileHash -LiteralPath $zip).Hash
$cs=Join-Path $temp 'BuildInfo.cs'
@"
using System.Reflection;
[assembly: AssemblyVersion("1.0.$Build.0")]
[assembly: AssemblyFileVersion("1.0.$Build.0")]
internal static class BuildInfo { internal const string PayloadSha256="$hash", Build="$Build"; }
"@ | Set-Content $cs -Encoding ascii
& $compiler /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 "/out:$exe" "/resource:$zip,payload.zip" "/win32manifest:$root\deployment\bootstrapper\app.manifest" /r:System.Web.Extensions.dll /r:System.IO.Compression.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll "$root\deployment\bootstrapper\Program.cs" $cs
if($LASTEXITCODE){throw 'Installer compilation failed.'}
$verify=Join-Path $temp 'verify'
$p=Start-Process -FilePath $exe -ArgumentList ('--verify "'+$verify+'"') -PassThru -WindowStyle Hidden
if(!$p.WaitForExit(120000) -or $p.ExitCode -ne 0){throw "Installer verification failed in $temp"}
$proof=Get-Content "$verify\bootstrapper-verification.json" -Raw | ConvertFrom-Json
if(!$proof.verified -or $proof.installed -or $proof.files -ne $files.Count){throw 'Unexpected verification result.'}
@($exe,$zip) | ForEach-Object { (Get-FileHash -LiteralPath $_).Hash.ToLowerInvariant()+'  '+[IO.Path]::GetFileName($_) } |
    Set-Content "$out\SHA256SUMS-$Build.txt" -Encoding ascii
Write-Output "Verified $($proof.files) files in $out"
