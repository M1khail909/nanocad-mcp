function Register-Uninstaller {
    $powershell=Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $script=Join-Path $maintenance 'Setup.ps1'
    $command='"'+$powershell+'" -NoProfile -STA -ExecutionPolicy Bypass -WindowStyle Hidden -File "'+$script+'" -Mode UninstallGui'
    New-Item -Path $RegistrationKey -Force|Out-Null
    foreach($pair in @{
        DisplayName='nanoCAD MCP Fork';DisplayVersion=[string]$version;InstallLocation=$productRoot;
        UninstallString=$command;DisplayIcon=$server
    }.GetEnumerator()) {New-ItemProperty -LiteralPath $RegistrationKey -Name $pair.Key -Value $pair.Value -PropertyType String -Force|Out-Null}
    foreach($name in @('NoModify','NoRepair')){New-ItemProperty -LiteralPath $RegistrationKey -Name $name -Value 1 -PropertyType DWord -Force|Out-Null}
}

$maintenanceNames=@('Setup.ps1','Install.Common.ps1','Maintenance.ps1','Register-Bridge.ps1','Check-Connection.ps1')

function Assert-ProductPath([string]$File) {
    $root=[IO.Path]::GetFullPath($productRoot).TrimEnd('\')
    # Never follow junctions or accept a path outside this user's installed product.
    $path=[IO.Path]::GetFullPath($File)
    if(!$path.StartsWith($root+'\',[StringComparison]::OrdinalIgnoreCase)){throw 'Uninstall path validation failed.'}
    $cursor=$path
    while($cursor){
        try {
            if([IO.File]::GetAttributes($cursor) -band [IO.FileAttributes]::ReparsePoint){throw 'Uninstall path validation failed.'}
        }catch [IO.FileNotFoundException],[IO.DirectoryNotFoundException]{
            # A new target can have missing components. Still check its parents.
        }
        $cursor=[IO.Path]::GetDirectoryName($cursor)
    }
}

function Get-OwnershipRecords($State) {
    if(!$State.PSObject.Properties['owned_files']){return}
    $root=[IO.Path]::GetFullPath($productRoot).TrimEnd('\')
    foreach($file in $State.owned_files){
        # Earlier installers recorded every file in Maintenance. A path alone
        # cannot establish that a file was shipped or that it is unchanged.
        if($file -is [string]){continue}
        $path=[IO.Path]::GetFullPath([string]$file.path)
        Assert-ProductPath $path
        $relative=$path.Substring($root.Length+1)
        $scriptFile=$relative -match '^(versions\\[0-9]+\\)?Maintenance\\[^\\]+$' -and
            [IO.Path]::GetFileName($relative) -in $maintenanceNames
        if(!$scriptFile -and $relative -notmatch '^versions\\[0-9]+\\(server|bridge)\\.+$'){continue}
        if($file.sha256 -notmatch '^[A-Fa-f0-9]{64}$'){throw 'Uninstall path validation failed.'}
        [pscustomobject]@{path=$path;sha256=$file.sha256}
    }
}

function Test-MaintenanceDestination([string]$Path,$Records) {
    Assert-ProductPath $Path
    if(!(Test-Path -LiteralPath $Path)){return $true}
    return $Records.ContainsKey($Path) -and (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -eq $Records[$Path].sha256
}

function Find-MaintenanceDirectory([string]$Target,$Records) {
    # On upgrade leave unverifiable legacy scripts and edited copies intact.
    # The registered uninstaller always points to the newly verified scripts.
    foreach($parent in @($productRoot,$Target)){
        $directory=Join-Path $parent 'Maintenance'
        $available=$true
        foreach($name in $maintenanceNames){
            $path=Join-Path $directory $name
            if(!(Test-MaintenanceDestination $path $Records)){
                $available=$false;break
            }
        }
        if($available){return $directory}
    }
    throw 'Existing version differs. Maintenance files were preserved.'
}

function Get-OwnedPaths($State) {
    if(!$State.PSObject.Properties['owned_files']){throw 'Run the latest installer once before uninstalling.'}
    Get-OwnershipRecords $State | ForEach-Object {
        $file=$_
        if(!(Test-Path -LiteralPath $file.path -PathType Leaf)){return}
        try {$hash=(Get-FileHash -LiteralPath $file.path -Algorithm SHA256 -ErrorAction Stop).Hash}
        catch {throw 'Close nanoCAD and your AI assistants before uninstalling. Save your drawings first, then try again.'}
        if($hash -eq $file.sha256){$file.path}
    }
}

function Assert-UninstallFiles($State) {
    foreach($path in @(Get-OwnedPaths $State)){
        if(Test-Path -LiteralPath $path){
            try {$stream=[IO.File]::Open($path,'Open','ReadWrite','None');$stream.Dispose()}
            catch {throw 'Close nanoCAD and your AI assistants before uninstalling. Save your drawings first, then try again.'}
        }
    }
}

function Remove-InstalledFiles($State) {
    # Stream the hash checks so each file is checked immediately before removal.
    $files=@(Get-OwnedPaths $State | ForEach-Object {
        if(Test-Path -LiteralPath $_ -PathType Leaf){Remove-Item -LiteralPath $_ -Force;$_}
    })
    $directories=@($files|ForEach-Object {
        $directory=[IO.Path]::GetDirectoryName($_)
        while($directory.Length -gt $productRoot.Length){$directory;$directory=[IO.Path]::GetDirectoryName($directory)}
    }|Sort-Object -Unique|Sort-Object Length -Descending)
    foreach($directory in $directories){
        if((Test-Path -LiteralPath $directory) -and @(Get-ChildItem -LiteralPath $directory -Force).Count -eq 0){Remove-Item -LiteralPath $directory}
    }
    if(Test-Path -LiteralPath $RegistrationKey){Remove-Item -LiteralPath $RegistrationKey}
    Remove-Item -LiteralPath $statePath -Force
    if(@(Get-ChildItem -LiteralPath $productRoot -Force).Count -eq 0){Remove-Item -LiteralPath $productRoot}
}

function Show-Uninstaller {
    Add-Type -AssemblyName System.Windows.Forms
    $answer=[Windows.Forms.MessageBox]::Show('Удалить nanoCAD MCP Fork и восстановить прежние подключения? Сначала сохраните чертежи и закройте nanoCAD и приложения ИИ.','Uninstall nanoCAD MCP','OKCancel','Question')
    if($answer -ne 'OK'){return}
    try {$message=Remove-LocalPackage;[void][Windows.Forms.MessageBox]::Show('Удаление завершено. Изменённые и сторонние файлы сохранены.','nanoCAD MCP')}
    catch {[void][Windows.Forms.MessageBox]::Show((Get-SetupErrorText $_),'Ошибка удаления')}
}
