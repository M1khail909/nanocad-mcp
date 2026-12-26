param([ValidateSet('Gui','Install','Remove','UninstallGui','Plan')][string]$Mode='Gui',[string]$NanoCadPath,[string[]]$Clients=@('Codex'),[switch]$NoElevation,[string]$RegistrationKey='HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\NanoCADMCP-Fork')
. (Join-Path $PSScriptRoot 'Install.Common.ps1')
$productRoot=Join-Path $env:LOCALAPPDATA 'Programs\NanoCADMCP-Fork'
$statePath=Join-Path $productRoot 'installation.json'
$utf8=New-Object Text.UTF8Encoding($false)
. (Join-Path $PSScriptRoot 'Maintenance.ps1')

function Register-OwnedBridge([string]$Ini,[string]$Bridge,[bool]$Remove,[string]$ReplacePath) {
    try {Set-BridgeRegistration $Ini $Bridge $Remove $ReplacePath;return}
    catch [UnauthorizedAccessException] {if($NoElevation){throw}}
    if($Ini -match '["\r\n]' -or $Bridge -match '["\r\n]' -or $PSScriptRoot -match '["\r\n]'){throw 'Invalid registration path.'}
    $action='Add';if($Remove){$action='Remove'}
    $helper=Join-Path $PSScriptRoot 'Register-Bridge.ps1'
    $arguments='-NoProfile -ExecutionPolicy Bypass -File "'+$helper+'" -IniPath "'+$Ini+'" -BridgePath "'+$Bridge+'" -Mode '+$action
    if($ReplacePath){
        if($ReplacePath -match '["\r\n]'){throw 'Invalid registration path.'}
        $arguments+=' -ReplacePath "'+$ReplacePath+'"'
    }
    # Elevate only the INI helper; client configuration stays in the initiating user's profile.
    $proc=Start-Process -FilePath (Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe') -ArgumentList $arguments -Verb RunAs -WindowStyle Hidden -PassThru -Wait
    if($proc.ExitCode -ne 0){throw 'nanoCAD registration was not completed. No client configuration was changed.'}
}
function Install-LocalPackage {
    $manifest=Assert-Package $PSScriptRoot
    if(![Environment]::Is64BitOperatingSystem){throw 'Windows x64 required.'}
    if(!$NanoCadPath){$found=@(Find-NanoCad);if($found.Count -ne 1){throw 'Choose the nanoCAD26 installation folder.'};$script:NanoCadPath=$found[0]}
    [void](Assert-NanoCadCompatibility $NanoCadPath)
    $ini=Join-Path $NanoCadPath 'nCad.ini'
    foreach($client in $Clients){if($client -notin @('Codex','ClaudeDesktop')){throw ('Unsupported client: '+$client)}}
    if(!$Clients.Count){throw 'Choose at least one client.'}
    $version=[string]$manifest.package_build
    if($version -notmatch '^\d+$'){throw 'Invalid release ID.'}
    $target=Join-Path $productRoot ('versions\'+$version)
    $bridge=Join-Path $target 'bridge\NanoCADBridge.dll';$server=Join-Path $target 'server\NanoCAD.McpServer.exe'
    $old=$null;if(Test-Path -LiteralPath $statePath){$old=Get-Content -LiteralPath $statePath -Encoding UTF8 -Raw|ConvertFrom-Json}
    if($old -and $old.ini_path -ine $ini){throw 'An installation for another nanoCAD exists. Remove it first to change the CAD target.'}
    $connected=$old -and (!$old.PSObject.Properties['disconnected'] -or !$old.disconnected)
    Assert-CadClosed
    $registeredBridge=Get-RegisteredBridge $ini
    if($connected -and $registeredBridge -ine $old.bridge_path){throw 'Bridge registration changed. Retry setup.'}
    $priorBridge=if($connected){$old.previous_bridge}else{$registeredBridge}
    # Keep a recognized manual registration and retain the original folder for removal.
    $manual=$null
    if($registeredBridge -and $registeredBridge -ieq $priorBridge -and (Test-ManualBridge $registeredBridge)){
        $bridge=$registeredBridge
        $inventory=Get-BridgeInventory (Split-Path -Parent $bridge)
        if($connected){
            $manual=$old.manual
            if(!$manual -or $inventory -cne $manual.installed){throw 'Manual bridge changed. Existing files were preserved.'}
        }else{
            $manual=[pscustomobject]@{installed=$inventory;original=$inventory;backup=$null}
        }
    }
    $records=@{}
    if($old){foreach($record in Get-OwnershipRecords $old){$records[$record.path]=$record}}
    $maintenance=Find-MaintenanceDirectory $target $records
    # Validate all client documents before changing either CAD registration or configs.
    $changes=New-Object 'Collections.Generic.List[object]'
    foreach($client in $Clients){
        $path=Join-Path $env:APPDATA 'Claude\claude_desktop_config.json'
        if($client -eq 'Codex'){$codexRoot=Join-Path $env:USERPROFILE '.codex';if($env:CODEX_HOME){$codexRoot=$env:CODEX_HOME};$path=Join-Path $codexRoot 'config.toml'}
        $path=[IO.Path]::GetFullPath($path)
        $previous=@()
        if($connected){
            $previous=@($old.clients|Where-Object name -eq $client)
            if($previous.Count -gt 1 -or ($previous.Count -eq 1 -and
                ![string]::Equals([IO.Path]::GetFullPath($previous[0].path),$path,[StringComparison]::OrdinalIgnoreCase))){
                throw 'Client profile changed. Update using the original profile or disconnect the previous installation before changing profiles.'
            }
        }
        $before=Read-PreservedText $path;$prior=$null
        if($previous.Count){Assert-ClientEntry $previous[0] $before.Text}
        if($client -eq 'Codex'){
            $prior=Get-CodexEntry $before.Text;$entry=Get-UpgradedCodexEntry $prior $server
            $text=Set-CodexEntry $before.Text $entry
        }else{
            if($before.Text.Trim()){$config=$before.Text|ConvertFrom-Json;if($config.PSObject.Properties['mcpServers'] -and $config.mcpServers.PSObject.Properties['nanocad']){$prior=$config.mcpServers.nanocad}}
            $entry=[pscustomobject]@{command=$server;args=@()}
            if($prior -and $prior.PSObject.Properties['command'] -and [IO.Path]::GetFileName($prior.command) -ieq 'NanoCAD.McpServer.exe'){
                $entry=$prior|ConvertTo-Json -Depth 50|ConvertFrom-Json
                $entry.command=$server
            }
            $text=Set-ClaudeEntry $before.Text $entry
        }
        $baseline=$prior
        if($previous.Count){
            $baseline=$previous[0].previous_entry
            # Check that a legacy backup can still be restored without adding
            # a second table or conflicting with a newly declared child key.
            if($client -eq 'Codex'){[void](Set-CodexEntry $text ([string]$baseline))}
        }
        [void]$changes.Add([pscustomobject]@{name=$client;path=$path;before=$before;after=$text;installed_entry=$entry;previous_entry=$baseline})
    }
    if($connected){foreach($entry in $old.clients){if($entry.name -notin $Clients){throw 'For an update, include all previously connected clients, or remove the old installation first.'}}}
    $runtime=@($manifest.files|Where-Object {$_.path -match '^(server|bridge)/'})
    foreach($file in $runtime){
        if($file.path -match '(^|/)\.\.?(/|$)|[\\:]'){throw 'Invalid package path.'}
        $destination=[IO.Path]::GetFullPath((Join-Path $target $file.path))
        Assert-ProductPath $destination
        $records[$destination]=[pscustomobject]@{path=$destination;sha256=$file.sha256}
    }
    if(Test-Path -LiteralPath $target){
        foreach($file in $runtime){
            if((Get-FileHash -LiteralPath (Join-Path $target $file.path) -Algorithm SHA256).Hash -ne $file.sha256){throw 'Existing version differs; it will not be overwritten.'}
        }
    }else{
        $staging=$target+'.staging-'+[guid]::NewGuid().ToString('N')
        [IO.Directory]::CreateDirectory($staging)|Out-Null
        foreach($folder in @('server','bridge')){Copy-Item -LiteralPath (Join-Path $PSScriptRoot $folder) -Destination $staging -Recurse}
        foreach($file in $runtime){
            if((Get-FileHash -LiteralPath (Join-Path $staging $file.path) -Algorithm SHA256).Hash -ne $file.sha256){throw 'Staged installation differs from package.'}
        }
        [IO.Directory]::Move($staging,$target)
    }
    $scriptsToRestore=@{}
    $undo=New-Object 'Collections.Generic.List[object]';$registered=$false;$retained=$null
    try{
        if($manifest.PSObject.Properties['fork_version']){
            $report=& (Join-Path $PSScriptRoot 'Check-Connection.ps1') -Server $server | ConvertFrom-Json
            if(!$report.server_started){throw 'MCP error during startup.'}
        }
        Assert-CadClosed
        if((Get-RegisteredBridge $ini) -ine $registeredBridge){throw 'Bridge registration changed. Retry setup.'}
        if($manual -and !(Test-BridgePayload $bridge $manifest)){
            $next=(Split-Path -Parent $bridge)+'.fork-'+[guid]::NewGuid().ToString('N')
            Copy-Item -LiteralPath (Join-Path $target 'bridge') -Destination $next -Recurse
            if(!(Test-BridgePayload (Join-Path $next 'NanoCADBridge.dll') $manifest)){throw 'Bridge checksum mismatch.'}
            $newInventory=Get-BridgeInventory $next
            $retained=Switch-ManualBridge $bridge $next $manual.installed
            if(!$manual.backup){$manual.backup=$retained}
            $manual.installed=$newInventory
        }
        if($registeredBridge -ine $bridge){
            Register-OwnedBridge $ini $bridge $false $registeredBridge
            $registered=$true
        }
        foreach($change in $changes){
            if((Read-PreservedText $change.path).Text -cne $change.before.Text){throw 'Client settings changed during installation. Try again.'}
            if(Test-Path -LiteralPath $change.path){[IO.File]::Copy($change.path,$change.path+'.nanocad-mcp-'+[guid]::NewGuid().ToString('N')+'.bak')}
            Write-AtomicText $change.path $change.after $change.before.Encoding;[void]$undo.Add($change)
        }
        $state=[ordered]@{package_build=$version;previous_bridge=$priorBridge;manual=$manual;ini_path=$ini;bridge_path=$bridge;server_path=$server;installed_at_utc=[DateTime]::UtcNow.ToString('o');clients=@($changes|Select-Object name,path,previous_entry,installed_entry)}
        [IO.Directory]::CreateDirectory($maintenance)|Out-Null
        foreach($name in $maintenanceNames){
            $source=Join-Path $PSScriptRoot $name
            $destination=Join-Path $maintenance $name
            $hash=(Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash
            if(!(Test-MaintenanceDestination $destination $records)){
                throw 'Existing version differs. Maintenance files were preserved.'
            }
            $saved=$null
            if(Test-Path -LiteralPath $destination){$saved=[IO.File]::ReadAllBytes($destination)}
            $scriptsToRestore[$destination]=@{bytes=$saved;hash=$hash}
            Copy-Item -LiteralPath $source -Destination $destination -Force
            if((Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash -ne $hash){throw 'Maintenance script checksum mismatch.'}
            $records[$destination]=[pscustomobject]@{path=$destination;sha256=$hash}
        }
        $state.owned_files=@($records.Values|Sort-Object path)
        $state.disconnected=$false
        Register-Uninstaller
        Write-AtomicText $statePath ($state|ConvertTo-Json -Depth 60) $utf8
    }catch{
        foreach($change in $undo){Write-AtomicText $change.path $change.before.Text $change.before.Encoding}
        if($retained){[void](Switch-ManualBridge $bridge $retained $manual.installed)}
        if($registered){Restore-Bridge $ini $bridge $registeredBridge}
        foreach($file in $scriptsToRestore.Keys){
            $saved=$scriptsToRestore[$file]
            if((Test-Path -LiteralPath $file) -and (Get-FileHash -LiteralPath $file).Hash -eq $saved.hash){
                if($null -eq $saved.bytes){[IO.File]::Delete($file)}
                else{[IO.File]::WriteAllBytes($file,$saved.bytes)}
            }
        }
        throw
    }
    $apps=(@($Clients|ForEach-Object {if($_ -eq 'ClaudeDesktop'){'Claude Desktop'}else{'Codex'}}) -join ', ')
    return "Сборка $version установлена. Запустите nanoCAD и откройте чертёж. Перезапустите $apps. Для проверки связи нажмите кнопку ниже."
}
function Remove-LocalPackage {
    if(!(Test-Path -LiteralPath $statePath)){return 'No managed installation found.'}
    $state=Get-Content -LiteralPath $statePath -Encoding UTF8 -Raw|ConvertFrom-Json
    Assert-CadClosed
    Assert-UninstallFiles $state
    if(!$state.PSObject.Properties['disconnected'] -or !$state.disconnected){
    $restore=New-Object 'Collections.Generic.List[object]'
    foreach($client in $state.clients){
        $current=Read-PreservedText $client.path
        Assert-ClientEntry $client $current.Text
        if($client.name -eq 'Codex'){$text=Set-CodexEntry $current.Text ([string]$client.previous_entry)}else{$text=Set-ClaudeEntry $current.Text $client.previous_entry}
        [void]$restore.Add([pscustomobject]@{path=$client.path;before=$current;after=$text})
    }
    $changed=New-Object 'Collections.Generic.List[object]';$detached=$false;$retained=$null
    try {
        Restore-Bridge $state.ini_path $state.bridge_path $state.previous_bridge;$detached=$true
        if($state.manual -and $state.manual.backup){
            if((Get-BridgeInventory $state.manual.backup) -cne $state.manual.original){throw 'Manual bridge backup changed.'}
            $retained=Switch-ManualBridge $state.bridge_path $state.manual.backup $state.manual.installed
        }
        foreach($entry in $restore){
            if((Read-PreservedText $entry.path).Text -cne $entry.before.Text){throw 'Client settings changed during removal. Try again.'}
            Write-AtomicText $entry.path $entry.after $entry.before.Encoding
            [void]$changed.Add($entry)
        }
        $state|Add-Member -NotePropertyName disconnected -NotePropertyValue $true -Force
        Write-AtomicText $statePath ($state|ConvertTo-Json -Depth 60) $utf8
    } catch {
        foreach($entry in $changed){Write-AtomicText $entry.path $entry.before.Text $entry.before.Encoding}
        if($retained){[void](Switch-ManualBridge $state.bridge_path $retained $state.manual.original)}
        if($detached -and $state.bridge_path -ine $state.previous_bridge){Register-OwnedBridge $state.ini_path $state.bridge_path $false $state.previous_bridge}
        throw
    }
    }
    Remove-InstalledFiles $state
    if(Test-Path -LiteralPath $productRoot){
        return "nanoCAD MCP has been disconnected. User files, edited files and older files without verified checksums are kept in $productRoot."
    }
    return 'nanoCAD MCP has been removed. Your drawings and other applications have not been deleted.' 
}
function Show-Setup {
    Add-Type -AssemblyName System.Windows.Forms
    $version=[int](Get-Content (Join-Path $PSScriptRoot 'manifest.json') -Raw | ConvertFrom-Json).package_build
    $existing=$null
    if(Test-Path -LiteralPath $statePath){$existing=Get-Content -LiteralPath $statePath -Raw -Encoding UTF8|ConvertFrom-Json}
    $form=New-Object Windows.Forms.Form;$form.Text="nanoCAD MCP Fork · $version";$form.Width=610;$form.Height=375;$form.StartPosition='CenterScreen';$form.FormBorderStyle='FixedDialog';$form.MaximizeBox=$false
    $label=New-Object Windows.Forms.Label;$label.Text='Папка nanoCAD 26 или СПДС 26';$label.SetBounds(18,20,540,24)
    $path=New-Object Windows.Forms.TextBox;$path.SetBounds(18,48,445,25);$found=@(Find-NanoCad);if($found.Count -eq 1){$path.Text=$found[0]}
    $browse=New-Object Windows.Forms.Button;$browse.Text='Обзор';$browse.SetBounds(470,47,85,27);$browse.Add_Click({$dialog=New-Object Windows.Forms.FolderBrowserDialog;if($dialog.ShowDialog() -eq 'OK'){$path.Text=$dialog.SelectedPath}})
    $codex=New-Object Windows.Forms.CheckBox;$codex.Text='Codex';$codex.Checked=$true;$codex.SetBounds(18,90,170,24)
    $claude=New-Object Windows.Forms.CheckBox;$claude.Text='Claude Desktop';$claude.SetBounds(200,90,200,24)
    if(!$existing){
        $claude.Checked=Test-Path -LiteralPath (Join-Path $env:APPDATA 'Claude\claude_desktop_config.json')
        $codexHome=if($env:CODEX_HOME){$env:CODEX_HOME}else{Join-Path $env:USERPROFILE '.codex'}
        $codex.Checked=(!$claude.Checked -or (Test-Path -LiteralPath $codexHome))
    }
    if($existing){
        $codex.Checked='Codex' -in $existing.clients.name
        $claude.Checked='ClaudeDesktop' -in $existing.clients.name
        $path.Text=Split-Path -Parent $existing.ini_path
    }
    $info=New-Object Windows.Forms.Label;$info.Text='Сохраните чертежи и закройте nanoCAD. Установщик подключит сервер и мост к выбранным приложениям. Прежние настройки будут сохранены.';$info.SetBounds(18,125,535,60)
    $install=New-Object Windows.Forms.Button;$install.Text='Установить';$install.SetBounds(18,215,165,36)
    if($existing){
        $install.Text=if([int]$existing.package_build -gt $version){'Откатить'}else{'Обновить'}
        $info.Text="Установлена сборка $($existing.package_build). "+$info.Text
    }elseif($path.Text){
        try{
            if(Get-RegisteredBridge (Join-Path $path.Text 'nCad.ini')){$info.Text='Обнаружен прежний мост. '+$info.Text}
        }catch{$info.Text=Get-SetupErrorText $_}
    }
    $update=New-Object Windows.Forms.Button;$update.Text='Проверить обновления';$update.SetBounds(194,215,198,36)
    $update.Add_Click({
        try{
            $form.Enabled=$false
            $current=$version
            if($existing){$current=[Math]::Max($current,[int]$existing.package_build)}
            $release=Get-ForkRelease $current
            if(!$release){[void][Windows.Forms.MessageBox]::Show('Более новой сборки нет.','Обновления');return}
            $choice=[Windows.Forms.MessageBox]::Show("Скачать сборку $($release.Version) с GitHub, проверить SHA-256 и запустить установщик?","Обновления",'YesNo','Question')
            if($choice -eq 'Yes'){Start-ForkUpdate $release;$form.Close()}
        }catch{[void][Windows.Forms.MessageBox]::Show('Не удалось получить или проверить обновление. Проверьте релизы на GitHub.','Обновления')}
        finally{$form.Enabled=$true}
    })
    $check=New-Object Windows.Forms.Button;$check.Text='Проверить подключение';$check.SetBounds(18,268,220,35)
    $check.Enabled=[bool]$existing
    $check.Add_Click({
        try{
            $config=Get-Content -LiteralPath $statePath -Raw -Encoding UTF8|ConvertFrom-Json
            & (Join-Path $PSScriptRoot 'Check-Connection.ps1') -Server $config.server_path -Gui | Out-Null
        }catch{[void][Windows.Forms.MessageBox]::Show('Не удалось проверить сервер.','Подключение')}
    })
    $close=New-Object Windows.Forms.Button;$close.Text='Закрыть';$close.SetBounds(405,215,150,36);$close.Add_Click({$form.Close()})
    $install.Add_Click({
        try {
            $script:NanoCadPath=$path.Text;$script:Clients=@()
            if($codex.Checked){$script:Clients+='Codex'}
            if($claude.Checked){$script:Clients+='ClaudeDesktop'}
            $form.Enabled=$false
            $message=Install-LocalPackage
            foreach($control in @($label,$path,$browse,$codex,$claude,$install)){$control.Visible=$false}
            $info.SetBounds(22,22,530,166)
            $info.Text=$message
            $check.Enabled=$true;$close.Text='Готово'
            $form.AcceptButton=$close
        } catch {
            [Windows.Forms.MessageBox]::Show((Get-SetupErrorText $_),'Установка не завершена')|Out-Null
        } finally {$form.Enabled=$true}
    })
    $form.AcceptButton=$install;$form.CancelButton=$close
    $form.Controls.AddRange(@($label,$path,$browse,$codex,$claude,$info,$install,$update,$check,$close));[void]$form.ShowDialog()
}
try{
    switch($Mode){
        'Gui'{Show-Setup}
        'Install'{Install-LocalPackage}
        'Remove'{Remove-LocalPackage}
        'UninstallGui'{Show-Uninstaller}
        'Plan'{$manifest=Assert-Package $PSScriptRoot;$candidates=@(Find-NanoCad);if($NanoCadPath){$candidates=@($NanoCadPath)};[pscustomobject]@{package=$manifest.package_build;cad_candidates=$candidates;cad_compatibility=@($candidates|ForEach-Object {Get-NanoCadCompatibility $_});install_root=$productRoot;clients=$Clients;changes_applied=$false}|ConvertTo-Json -Depth 7}
    }
}catch{Write-Error $_;exit 1}
