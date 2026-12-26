Set-StrictMode -Version 2
$ErrorActionPreference = 'Stop'

function Read-PreservedText([string]$Path) {
    if (!(Test-Path -LiteralPath $Path)) { return @{Text=''; Encoding=(New-Object Text.UTF8Encoding($false))} }
    $bytes=[IO.File]::ReadAllBytes($Path)
    $encoding=New-Object Text.UTF8Encoding($false,$true); $skip=0
    if($bytes.Length -ge 3 -and $bytes[0] -eq 239 -and $bytes[1] -eq 187 -and $bytes[2] -eq 191){$encoding=New-Object Text.UTF8Encoding($true);$skip=3}
    elseif($bytes.Length -ge 2 -and $bytes[0] -eq 255 -and $bytes[1] -eq 254){$encoding=[Text.Encoding]::Unicode;$skip=2}
    elseif($bytes.Length -ge 2 -and $bytes[0] -eq 254 -and $bytes[1] -eq 255){$encoding=[Text.Encoding]::BigEndianUnicode;$skip=2}
    try {$text=$encoding.GetString($bytes,$skip,$bytes.Length-$skip)}
    catch [Text.DecoderFallbackException] {$encoding=[Text.Encoding]::Default;$text=$encoding.GetString($bytes)}
    return @{Text=$text;Encoding=$encoding}
}
function Write-AtomicText([string]$Path,[string]$Text,[Text.Encoding]$Encoding) {
    $parent=Split-Path -Parent $Path
    [IO.Directory]::CreateDirectory($parent)|Out-Null
    $temp=Join-Path $parent ('.nanocad-mcp-'+[guid]::NewGuid().ToString('N')+'.tmp')
    try {
        [IO.File]::WriteAllText($temp,$Text,$Encoding)
        if([IO.File]::Exists($Path)){[IO.File]::Replace($temp,$Path,[NullString]::Value)}else{[IO.File]::Move($temp,$Path)}
    } finally {if([IO.File]::Exists($temp)){[IO.File]::Delete($temp)}}
}
function Edit-NetModules([string]$Text,[string]$BridgePath,[bool]$Remove) {
    if($BridgePath -match '[\r\n\[\]"]' -or ![IO.Path]::IsPathRooted($BridgePath)){throw 'Invalid bridge path.'}
    $newline="`r`n";if($Text.Contains("`n") -and !$Text.Contains("`r`n")){$newline="`n"}
    $lines=New-Object 'Collections.Generic.List[string]'
    foreach($line in [regex]::Split($Text,'\r\n|\n|\r')){[void]$lines.Add($line)}
    $inside=$false;$insert=-1;$sectionCount=0
    for($i=0;$i -lt $lines.Count;$i++){
        if($lines[$i] -match '^\s*\[([^\]]+)\]\s*$'){
            $inside=$Matches[1] -ieq '\NetModules'
            if($inside){$sectionCount++;if($insert -lt 0){$insert=$i+1}}
        } elseif($inside -and $lines[$i].Trim() -ieq $BridgePath){
            if(!$Remove){return $Text}
            $lines.RemoveAt($i);$i--
        }
    }
    if(!$Remove){
        if($sectionCount -gt 1){throw 'Multiple NetModules sections: preserve configuration for manual diagnosis.'}
        if($insert -ge 0){$lines.Insert($insert,$BridgePath)}
        else{[void]$lines.Add('[\NetModules]');[void]$lines.Add($BridgePath)}
    }
    return [string]::Join($newline,$lines)
}
function Set-BridgeRegistration([string]$IniPath,[string]$BridgePath,[bool]$Remove,[string]$ReplacePath) {
    if(!(Test-Path -LiteralPath $IniPath -PathType Leaf) -or [IO.Path]::GetFileName($IniPath) -ine 'ncad.ini'){throw 'Existing nCad.ini required.'}
    if(!$Remove){[void](Assert-NanoCadCompatibility (Split-Path -Parent ([IO.Path]::GetFullPath($IniPath))))}
    if(!$Remove -and !(Test-Path -LiteralPath $BridgePath -PathType Leaf)){throw 'Bridge DLL missing.'}
    $current=Read-PreservedText $IniPath
    $text=$current.Text
    if($ReplacePath -and $ReplacePath -ine $BridgePath){
        if($Remove -or [IO.Path]::GetFileName($ReplacePath) -ine 'NanoCADBridge.dll'){throw 'Invalid bridge replacement.'}
        $text=Edit-NetModules $text $ReplacePath $true
        if($text -ceq $current.Text){throw 'Bridge registration changed. Retry setup.'}
    }
    $changed=Edit-NetModules $text $BridgePath $Remove
    if($changed -ceq $current.Text){return}
    $backup=$IniPath+'.nanocad-mcp-'+[guid]::NewGuid().ToString('N')+'.bak'
    [IO.File]::Copy($IniPath,$backup,$false)
    Write-AtomicText $IniPath $changed $current.Encoding
}
function Find-CodexTable([string]$Text) {
    # Locate the editable table by offset. A header-shaped line inside a string
    # or array is data. Nested tables and adjacent comments retain their bytes.
    $key='(?<part>[-A-Za-z0-9_]+|''[^'']*''|"(?:[^"\\]|\\.)*")'
    $path=$key+'(?:[ \t]*\.[ \t]*'+$key+')*'
    $header=[regex]('^[ \t]*(?<open>\[\[?)[ \t]*'+$path+'[ \t]*(?<close>\]\]?)[ \t]*(?:#.*)?$')
    $assignment=[regex]('^[ \t]*'+$path+'[ \t]*=')
    $unsafe='Invalid Codex configuration or ambiguous nanoCAD table. Existing settings were preserved.'
    $table=@();$start=-1;$end=-1;$inside=$false
    $directKeys=New-Object 'Collections.Generic.HashSet[string]'
    $childKeys=New-Object 'Collections.Generic.HashSet[string]'
    $quote='';$multiline=$false;$closers=New-Object 'Collections.Generic.Stack[char]'
    foreach($row in [regex]::Matches($Text,'[^\n]*(?:\n|\z)')){
        $line=$row.Value.TrimEnd([char[]]"`r`n")
        $i=0
        if(!$quote -and !$closers.Count){
            if($line -match '^[ \t]*(?:#|$)'){continue}
            $isHeader=$line -match '^[ \t]*\['
            if($isHeader){$match=$header.Match($line)}else{$match=$assignment.Match($line)}
            if(!$match.Success){throw $unsafe}
            $parts=@()
            if(!$isHeader){$parts=$table}
            foreach($token in $match.Groups['part'].Captures){
                $name=$token.Value
                if($name.StartsWith('"') -or $name.StartsWith("'")){
                    # Escaped aliases can hide a table or value collision.
                    if($name.StartsWith('"') -and $name.Contains('\') -and
                        (!$parts.Count -or ($parts.Count -eq 1 -and $parts[0] -ceq 'mcp_servers') -or
                         ($parts.Count -eq 2 -and $parts[0] -ceq 'mcp_servers' -and $parts[1] -ceq 'nanocad'))){throw $unsafe}
                    $name=$name.Substring(1,$name.Length-2)
                }
                $parts+=@($name)
            }
            $servers=[string]::Equals($parts[0],'mcp_servers',[StringComparison]::Ordinal)
            $target=$servers -and $parts.Count -ge 2 -and [string]::Equals($parts[1],'nanocad',[StringComparison]::Ordinal)
            if($target -and $parts.Count -gt 2){
                if($isHeader -or $parts.Count -gt 3){[void]$childKeys.Add($parts[2])}
                elseif(!$directKeys.Add($parts[2])){throw $unsafe}
            }
            if($isHeader){
                $count=$match.Groups['open'].Length
                if($count -ne $match.Groups['close'].Length){throw $unsafe}
                $table=$parts
                $inside=$target -and $parts.Count -eq 2
                if($count -eq 2 -and ($inside -or ($servers -and $parts.Count -eq 1))){throw $unsafe}
                if($inside){
                    if($start -ge 0){throw 'Duplicate Codex nanoCAD entries.'}
                    $start=$row.Index;$end=$row.Index+$row.Length
                }
                continue
            }
            # Dotted assignments and inline tables can already define the server.
            if(($servers -and $parts.Count -eq 1) -or ($target -and $table.Count -lt 2)){throw $unsafe}
            $i=$match.Length
            if($line.Substring($i) -match '^[ \t]*(?:#|$)'){throw $unsafe}
        }
        while($i -lt $line.Length){
            $ch=$line[$i];$i++
            if($quote){
                if($quote -eq '"' -and $ch -eq '\'){$i++;continue}
                if($ch -ne $quote){continue}
                if($multiline){
                    $n=1
                    while($i -lt $line.Length -and $line[$i] -eq $quote){$n++;$i++}
                    if($n -lt 3){continue}
                    if($n -gt 5){throw $unsafe}
                }
                $quote='';$multiline=$false
            }elseif($ch -eq '#'){break}
            elseif($ch -eq '"' -or $ch -eq "'"){
                $quote=[string]$ch
                $multiline=$i+1 -lt $line.Length -and $line[$i] -eq $ch -and $line[$i+1] -eq $ch
                if($multiline){$i+=2}
            }elseif($ch -eq '['){$closers.Push(']')}
            elseif($ch -eq '{'){$closers.Push('}')}
            elseif($ch -eq ']' -or $ch -eq '}'){
                if(!$closers.Count -or $closers.Pop() -ne $ch){throw $unsafe}
            }
        }
        if($quote -and !$multiline){throw $unsafe}
        if($inside){$end=$row.Index+$row.Length}
    }
    if($quote -or $closers.Count -or $directKeys.Overlaps($childKeys)){throw $unsafe}
    if($start -ge 0){return [pscustomobject]@{Start=$start;End=$end;Entry=$Text.Substring($start,$end-$start)}}
}
function Get-CodexEntry([string]$Text) {
    $span=Find-CodexTable $Text
    if($span){return $span.Entry};return ''
}
function Set-CodexEntry([string]$Text,[string]$Entry) {
    $span=Find-CodexTable $Text
    if($span){$prefix=$Text.Substring(0,$span.Start);$suffix=$Text.Substring($span.End)}
    else{$prefix=$Text;$suffix=''}
    if($Entry){
        $replacement=Find-CodexTable $Entry
        if(!$replacement -or $replacement.Entry.Trim() -cne $Entry.Trim()){throw 'Invalid Codex replacement table.'}
        $Entry=$replacement.Entry
        if($prefix -and !$prefix.EndsWith("`n")){$prefix+="`r`n"}
        if($suffix -and !$Entry.EndsWith("`n")){$Entry+="`r`n"}
    }
    $result=$prefix+$Entry+$suffix
    if((Get-CodexEntry $result) -cne $Entry){throw 'Invalid Codex table after replacement. Existing settings were preserved.'}
    return $result
}
function New-CodexEntry([string]$Server) {
    if($Server -match "['\r\n]"){throw 'Path cannot be represented in a TOML literal.'}
    return "[mcp_servers.nanocad]`r`ncommand = '$Server'`r`nargs = []`r`nenabled = true`r`n"
}
function Set-ClaudeEntry([string]$Text,$Entry) {
    if([string]::IsNullOrWhiteSpace($Text)){$config=New-Object psobject}else{$config=$Text|ConvertFrom-Json}
    if(!$config.PSObject.Properties['mcpServers']){$config|Add-Member NoteProperty mcpServers (New-Object psobject)}
    if($null -eq $config.mcpServers -or $config.mcpServers -isnot [pscustomobject]){throw 'Invalid Claude mcpServers object.'}
    if($config.mcpServers.PSObject.Properties['nanocad']){$config.mcpServers.PSObject.Properties.Remove('nanocad')}
    if($null -ne $Entry){$config.mcpServers|Add-Member NoteProperty nanocad $Entry}
    return ($config|ConvertTo-Json -Depth 60)
}
function Assert-ClientEntry($Client,[string]$Text) {
    if($Client.name -eq 'Codex'){
        # Editors can normalize CRLF to LF on the machine-generated table.
        # Compare all other characters ordinally, without rewriting other tables.
        $current=(Get-CodexEntry $Text).Trim().Replace("`r`n","`n")
        $installed=([string]$Client.installed_entry).Trim().Replace("`r`n","`n")
        if($installed -and [string]::Equals($current,$installed,[StringComparison]::Ordinal)){return}
    }elseif($Client.name -eq 'ClaudeDesktop'){
        $config=$Text|ConvertFrom-Json
        if($config -and $config.PSObject.Properties['mcpServers'] -and $config.mcpServers -and
            $config.mcpServers.PSObject.Properties['nanocad'] -and
            ($config.mcpServers.nanocad|ConvertTo-Json -Depth 50 -Compress) -ceq ($Client.installed_entry|ConvertTo-Json -Depth 50 -Compress)){return}
    }
    throw 'Client settings changed after installation. Existing settings were preserved.'
}
function Assert-Package([string]$Root) {
    $manifest=Get-Content -LiteralPath (Join-Path $Root 'manifest.json') -Raw | ConvertFrom-Json
    if($manifest.platform -ne 'win-x64'){throw 'Unsupported package platform.'}
    $base=[IO.Path]::GetFullPath($Root).TrimEnd('\')+'\'
    foreach($item in $manifest.files){
        $path=[IO.Path]::GetFullPath((Join-Path $Root $item.path))
        if(!$path.StartsWith($base,[StringComparison]::OrdinalIgnoreCase)){throw 'Package path escapes root.'}
        if((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $item.sha256){throw ('Package file checksum mismatch: '+$item.path)}
    }
    return $manifest
}
function Get-NanoCadCompatibility([string]$Path) {
    # Minimum tested file-resource composition. Managed host files legitimately
    # use an earlier build than the executable and the MultiCAD/native runtime.
    $requirements=@(
        @{path='nCad.exe';minimum='26.0.7476.4950'},
        @{path='bin\hostmgd.dll';minimum='26.0.7476.3867'},
        @{path='bin\hostdbmgd.dll';minimum='26.0.7476.3867'},
        @{path='bin\hostPointCloudsMgd.dll';minimum='26.0.7476.3867'},
        @{path='bin\NrxDbGate.dll';minimum='26.0.7476.4950'},
        @{path='bin_nPlat\mapimgd.dll';minimum='26.0.7476.4950'},
        @{path='bin_nPlat\MapiBaseTypes.dll';minimum='26.0.7476.4950'},
        @{path='bin_nPlat\MapiBaseTypes2.dll';minimum='26.0.7476.4950';explicit_zero_resource=$true},
        @{path='bin_nPlat\mapinet.dll';minimum='26.0.7476.4950'},
        @{path='bin_nPlat\M3D.dll';minimum='26.0.7476.4950'},
        @{path='bin_nPlat\mt.dll';minimum='26.0.7476.4950'},
        @{path='bin_nPlat\McTyp.dll';minimum='26.0.7476.4950'},
        @{path='bin_nPlat\McGeL.dll';minimum='26.0.7476.4950'},
        @{path='bin_nPlat\MapiSwigCpp.dll';minimum='26.0.7476.4950'},
        @{path='bin_nPlat\McDDGate3.dll';minimum='26.0.7476.4950'}
    )
    $root=[IO.Path]::GetFullPath($Path)
    $files=New-Object 'Collections.Generic.List[object]'
    foreach($required in $requirements){
        $file=Join-Path $root $required.path
        $found=$null;$status='missing';$supported=$false
        if(Test-Path -LiteralPath $file -PathType Leaf){
            try {
                $info=[Diagnostics.FileVersionInfo]::GetVersionInfo($file)
                # Never parse display/product/assembly version text or load a DLL.
                $version=[version]('{0}.{1}.{2}.{3}' -f $info.FileMajorPart,$info.FileMinorPart,$info.FileBuildPart,$info.FilePrivatePart)
                $found=$version.ToString()
                if([string]::IsNullOrWhiteSpace($info.FileVersion)){$status='unknown_version'}
                elseif($version -eq [version]'0.0.0.0'){
                    # This mandatory SWIG assembly has an explicitly zero-valued
                    # version resource in the tested vendor installation.
                    $supported=$required.ContainsKey('explicit_zero_resource') -and $required.explicit_zero_resource
                    $status='unknown_version';if($supported){$status='known_unversioned_resource'}
                }
                elseif($version.Major -ne 26 -or $version.Minor -ne 0){$status='unsupported_series'}
                elseif($version -lt [version]$required.minimum){$status='older_version'}
                else{$status='supported';$supported=$true}
            } catch {$status='unreadable_version'}
        }
        $minimum=[string]$required.minimum
        if($required.ContainsKey('explicit_zero_resource')){$minimum+=' or the vendor explicit 0.0.0.0 resource'}
        [void]$files.Add([pscustomobject]@{path=$required.path;found_version=$found;required_version=$minimum;status=$status;compatible=$supported})
    }
    $iniExists=Test-Path -LiteralPath (Join-Path $root 'nCad.ini') -PathType Leaf
    [void]$files.Add([pscustomobject]@{path='nCad.ini';found_version=$null;required_version='existing configuration';status=$(if($iniExists){'present'}else{'missing'});compatible=$iniExists})
    $failed=@($files|Where-Object {!$_.compatible})
    $message='nanoCAD compatibility check passed.'
    if($failed.Count){
        $details=@($failed|ForEach-Object {
            $found=$_.found_version;if(!$found){$found=$_.status}
            $_.path+': found '+$found+'; required '+$_.required_version+' ('+$_.status+').'
        }) -join "`r`n"
        $message="nanoCAD compatibility check failed.`r`nFolder: $root`r`n$details`r`n`r`nRequired: nanoCAD 26.0 with nCad.exe 26.0.7476.4950 or later and the matching updated runtime files listed above. Earlier builds have not been supported by this installer. Install the latest nanoCAD 26.0 updates manually from Nanosoft (automatic updates may be disabled), or select an updated installation. Close nanoCAD after saving your work, then run setup again."
    }
    return [pscustomobject]@{cad_path=$root;compatible=($failed.Count -eq 0);supported_series='26.0';minimum_executable_version='26.0.7476.4950';files=$files.ToArray();message=$message}
}
function Assert-NanoCadCompatibility([string]$Path) {
    $report=Get-NanoCadCompatibility $Path
    if(!$report.compatible){throw $report.message}
    return $report
}
function Find-NanoCad {
    $paths=New-Object 'Collections.Generic.List[string]'
    foreach($root in @('HKLM:\SOFTWARE\Nanosoft','HKLM:\SOFTWARE\Nanosoft AS','HKCU:\SOFTWARE\Nanosoft')){
        if(Test-Path $root){Get-ChildItem $root -Recurse -ErrorAction SilentlyContinue | ForEach-Object {
            $v=Get-ItemProperty $_.PSPath -ErrorAction SilentlyContinue
            if($v -and $v.PSObject.Properties['InstallLocation']){[void]$paths.Add([string]$v.InstallLocation)}
        }}
    }
    foreach($vendor in @('Nanosoft AS','Nanosoft')){
        $root=Join-Path $env:ProgramFiles $vendor
        if(Test-Path -LiteralPath $root){Get-ChildItem -LiteralPath $root -Directory | Where-Object Name -Like '*26*' | ForEach-Object{[void]$paths.Add($_.FullName)}}
    }
    $detected=@($paths|ForEach-Object{[IO.Path]::GetFullPath($_).TrimEnd('\')}|Sort-Object -Unique|Where-Object{
        $exe=Join-Path $_ 'nCad.exe';$ini=Join-Path $_ 'nCad.ini'
        (Test-Path -LiteralPath $exe -PathType Leaf) -and (Test-Path -LiteralPath $ini -PathType Leaf)
    })
    if($detected.Count -gt 1){
        $eligible=@($detected|Where-Object {(Get-NanoCadCompatibility $_).compatible})
        if($eligible.Count){return $eligible}
    }
    return $detected
}

function Get-SetupErrorText($Failure) {
    # Keep diagnostic details available without exposing implementation errors in the UI.
    $raw=[string]$Failure.Exception.Message
    $message=switch -Regex ($raw) {
        '^Close nanoCAD' {'Сохраните чертежи и закройте nanoCAD перед продолжением.';break}
        'Choose at least one client' {'Выберите Codex или Claude Desktop.';break}
        'registration|NetModules|bridge path' {'Проверьте регистрацию моста в nCad.ini и разрешение на изменение файла.';break}
        'settings|Codex|Claude|Client profile' {'Проверьте настройки выбранного приложения и путь профиля. Установщик не заменяет конфликтующие записи.';break}
        '^nanoCAD compatibility check failed' {"Проверьте версию nanoCAD. $raw";break}
        default {'Не удалось завершить операцию. Подробности записаны в журнал.'}
    }
    try {
        $logs=Join-Path $env:LOCALAPPDATA 'NanoCADMCP-Fork\Logs'
        [IO.Directory]::CreateDirectory($logs)|Out-Null
        $log=Join-Path $logs ('setup-'+[guid]::NewGuid().ToString('N')+'.txt')
        [IO.File]::WriteAllText($log,($Failure|Out-String),[Text.Encoding]::UTF8)
        $message+="`r`n`r`nЖурнал: $log"
    } catch { }
    return $message
}

function Assert-CadClosed {
    if(Get-Process -Name nCad,nCadS -ErrorAction SilentlyContinue){throw 'Close nanoCAD before changing the bridge.'}
}
function Get-RegisteredBridge([string]$Ini) {
    $inside=$false
    $paths=@(foreach($line in ((Read-PreservedText $Ini).Text -split '\r?\n')){
        if($line -match '^\s*\[([^\]]+)\]\s*$'){$inside=$Matches[1] -ieq '\NetModules';continue}
        if($inside -and $line.Trim() -match '^[^;#].*\\NanoCADBridge\.dll$'){$line.Trim()}
    })
    if($paths.Count -gt 1){throw 'Multiple NetModules bridge entries. Keep only the intended bridge before installing.'}
    if($paths.Count){
        if($paths[0] -notmatch '^[a-zA-Z]:\\' -or !(Test-Path -LiteralPath $paths[0] -PathType Leaf)){throw 'Invalid bridge path.'}
        return $paths[0]
    }
}
function Test-BridgePayload([string]$Path,$Manifest) {
    $dir=Split-Path -Parent $Path
    $files=@($Manifest.files|Where-Object path -like 'bridge/*')
    if(!$files.Count){return $false}
    foreach($file in $files){
        $local=Join-Path $dir $file.path.Substring(7)
        if(!(Test-Path -LiteralPath $local -PathType Leaf) -or (Get-FileHash -LiteralPath $local).Hash -ne $file.sha256){return $false}
    }
    return $true
}
function Restore-Bridge([string]$Ini,[string]$Active,[string]$Previous) {
    if((Get-RegisteredBridge $Ini) -ine $Active){throw 'Bridge registration changed. Retry setup.'}
    if($Previous -ieq $Active){return}
    if($Previous){Register-OwnedBridge $Ini $Previous $false $Active}
    else{Register-OwnedBridge $Ini $Active $true}
}
function Get-UpgradedCodexEntry([string]$Previous,[string]$Server) {
    $entry=New-CodexEntry $Server
    if(!$Previous){return $entry}
    # Preserve flags, timeouts, comments and adjacent client settings.
    $lines=[regex]::Matches($Previous,'(?m)^[ \t]*command[ \t]*=[ \t]*(?<value>''[^''\r\n]*''|"(?:[^"\\\r\n]|\\.)*")[ \t]*(?:#[^\r\n]*)?\r?$')
    if($lines.Count -ne 1 -or $Previous.Contains('"""') -or $Previous.Contains("'''")){throw 'Invalid Codex command. Existing settings were preserved.'}
    $v=$lines[0].Groups['value']
    return $Previous.Remove($v.Index,$v.Length).Insert($v.Index,"'$Server'")
}
function Get-ForkRelease([int]$Current) {
    $url='https://api.github.com/repos/M1khail909/nanocad-mcp/releases/latest'
    $release=Invoke-RestMethod -Uri $url -TimeoutSec 20 -UserAgent 'nanoCAD-MCP-Fork'
    if($release.tag_name -notmatch '^fork-([1-9][0-9]{0,8})$' -or $release.draft -or $release.prerelease){throw 'Unexpected release.'}
    $number=[int]$Matches[1]
    if($number -le $Current){return}
    $name="NanoCAD-MCP-Setup-$number.exe"
    $download="https://github.com/M1khail909/nanocad-mcp/releases/download/fork-$number/$name"
    $assets=@($release.assets|Where-Object name -eq $name)
    if($assets.Count -ne 1 -or $assets[0].browser_download_url -cne $download -or $assets[0].digest -notmatch '^sha256:[0-9a-f]{64}$'){
        throw 'Missing verified installer.'
    }
    return [pscustomobject]@{Version=$number;Name=$name;Url=$download;Hash=$assets[0].digest.Substring(7)}
}
function Start-ForkUpdate($Release){
    $folder=Join-Path $env:LOCALAPPDATA ('NanoCADMCP-Fork\Updates\'+[guid]::NewGuid().ToString('N'))
    [void][IO.Directory]::CreateDirectory($folder)
    $target=Join-Path $folder $Release.Name
    Invoke-WebRequest -UseBasicParsing -Uri $Release.Url -OutFile $target -TimeoutSec 300
    if((Get-FileHash -LiteralPath $target).Hash -ne $Release.Hash){throw 'Installer checksum mismatch.'}
    Start-Process -FilePath $target
}

# Manual installations can have a fixed bridge path in a protected nCad.ini.
# Only swap a dedicated folder in the current user's known local layout.
function Test-ManualBridge([string]$Path) {
    $base=Join-Path $env:LOCALAPPDATA 'Programs\NanoCADMCP-Local'
    if(!$Path -or ![IO.Path]::GetFullPath($Path).StartsWith($base+'\',[StringComparison]::OrdinalIgnoreCase)){return $false}
    if($Path.Substring($base.Length) -notmatch '^\\[a-zA-Z0-9._-]+\\bridge\\NanoCADBridge\.dll$'){return $false}
    $cursor=Split-Path -Parent $Path
    while($cursor.Length -ge $base.Length){
        if((Get-Item -LiteralPath $cursor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint){return $false}
        $cursor=Split-Path -Parent $cursor
    }
    return $true
}
function Get-BridgeInventory([string]$Directory) {
    $result=@(Get-ChildItem -LiteralPath $Directory -Force | Sort-Object Name | ForEach-Object {
        if($_.PSIsContainer -or ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            $_.Name -notmatch '^NanoCAD(Bridge|\.(Contracts|Ipc|NativeAccessibility|NativeModelHistory421|NativeParameters412))\.(dll|pdb|deps\.json|runtimeconfig\.json)$'){
            throw 'Unexpected files in manual bridge folder. Existing files were preserved.'
        }
        $_.Name+'='+(Get-FileHash -LiteralPath $_.FullName).Hash
    })
    if(!$result.Count){throw 'Empty bridge folder.'}
    return ($result -join ';')
}
function Switch-ManualBridge([string]$Bridge,[string]$Next,[string]$Expected) {
    if(!(Test-ManualBridge $Bridge)){throw 'Invalid bridge path.'}
    $active=Split-Path -Parent $Bridge
    if([IO.Path]::GetDirectoryName($Next) -ine [IO.Path]::GetDirectoryName($active) -or
       [IO.Path]::GetFileName($Next) -notmatch '^bridge\.fork-[a-f0-9]{32}$' -or
       ((Get-Item -LiteralPath $Next -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -or
       !(Test-Path -LiteralPath (Join-Path $Next 'NanoCADBridge.dll') -PathType Leaf)){throw 'Invalid bridge backup path.'}
    Assert-CadClosed
    if((Get-BridgeInventory $active) -cne $Expected){throw 'Manual bridge changed. Existing files were preserved.'}
    $backup=$active+'.fork-'+[guid]::NewGuid().ToString('N')
    [IO.Directory]::Move($active,$backup)
    try{[IO.Directory]::Move($Next,$active)}
    catch{[IO.Directory]::Move($backup,$active);throw}
    return $backup
}
