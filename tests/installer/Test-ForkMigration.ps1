# Run the actual setup functions in a disposable profile. No product registry writes.
$ErrorActionPreference='Stop'
$root=Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$package=Join-Path $root ('artifacts\migration-'+[guid]::NewGuid().ToString('N'))
$source=Join-Path $root 'deployment\windows'
Copy-Item -LiteralPath $source -Destination $package -Recurse
. (Join-Path $package 'Install.Common.ps1')
. (Join-Path $package 'Maintenance.ps1')
$tokens=$null;$errors=$null
$ast=[Management.Automation.Language.Parser]::ParseFile((Join-Path $package 'Setup.ps1'),[ref]$tokens,[ref]$errors)
foreach($def in $ast.FindAll({param($x) $x -is [Management.Automation.Language.FunctionDefinitionAst]},$false)){
    . ([scriptblock]::Create($def.Extent.Text.Replace('$PSScriptRoot','$package')))
}
function Assert-CadClosed {}
function Assert-NanoCadCompatibility {return $true}
function Register-Uninstaller {if($script:inject){throw 'simulated failure'}}
function Remove-InstalledFiles {}
function Check($condition,$text){if(!$condition){throw $text}}
$utf8=New-Object Text.UTF8Encoding($false)
$NoElevation=$true
$clients=@('Codex','ClaudeDesktop')
$script:inject=$false
$prior=@($env:LOCALAPPDATA,$env:APPDATA,$env:CODEX_HOME)
try{
    foreach($kind in 'manual','upstream','fresh'){
        $homeDir=Join-Path $package $kind
        $env:LOCALAPPDATA=$homeDir;$env:APPDATA=$homeDir;$env:CODEX_HOME=$homeDir
        $productRoot=Join-Path $homeDir 'Programs\NanoCADMCP-Fork'
        $statePath=Join-Path $productRoot 'installation.json'
        $NanoCadPath=Join-Path $homeDir 'nanoCAD 26'
        $ini=Join-Path $NanoCadPath 'nCad.ini'
        $old=Join-Path $homeDir 'Programs\NanoCADMCP-Local\465-test\bridge\NanoCADBridge.dll'
        if($kind -eq 'upstream'){$old=Join-Path $homeDir 'Programs\NanoCADMCP\versions\470\bridge\NanoCADBridge.dll'}
        $settings=Join-Path $homeDir 'config.toml'
        $claude=Join-Path $homeDir 'Claude\claude_desktop_config.json'
        $text="[mcp_servers.nanocad]"+[Environment]::NewLine+"command = 'NanoCAD.McpServer.exe'"+[Environment]::NewLine+"startup_timeout_sec = 45"
        $data='{"mcpServers":{"nanocad":{"command":"NanoCAD.McpServer.exe","args":["keep"]}}}'
        Write-AtomicText $settings $text $utf8
        Write-AtomicText $claude $data $utf8
        Write-AtomicText $old 'original' $utf8
        $initial='[\NetModules]'+[Environment]::NewLine
        if($kind -ne 'fresh'){$initial+=$old+[Environment]::NewLine}
        Write-AtomicText $ini $initial $utf8
        $manifest=Join-Path $package 'manifest.json'
        foreach($version in 1001,1002,1001){
            $entries=foreach($name in 'server/NanoCAD.McpServer.exe','bridge/NanoCADBridge.dll'){
                $file=Join-Path $package $name
                Write-AtomicText $file "$version" $utf8
                @{path=$name;sha256=(Get-FileHash $file).Hash}
            }
            Write-AtomicText $manifest (@{platform='win-x64';package_build=$version;files=$entries}|ConvertTo-Json -Depth 4) $utf8
            $script:inject=$true
            $before=(Read-PreservedText $settings).Text
            $was=(Read-PreservedText $ini).Text
            $priorFile=(Read-PreservedText $old).Text
            try{Install-LocalPackage;throw 'Failure was not simulated'}catch{if($_.Exception.Message -ne 'simulated failure'){throw}}
            Check (((Read-PreservedText $settings).Text -ceq $before) -and ((Read-PreservedText $ini).Text -ceq $was) -and
                ((Read-PreservedText $old).Text -ceq $priorFile)) 'Rollback failed'
            $script:inject=$false
            [void](Install-LocalPackage)
            $active=Get-RegisteredBridge $ini
            Check ((Read-PreservedText $active).Text -ceq "$version") 'Bridge mismatch'
            Check ((Read-PreservedText $settings).Text.Contains('startup_timeout_sec = 45')) 'Codex flag lost'
            Check (((Read-PreservedText $claude).Text|ConvertFrom-Json).mcpServers.nanocad.args[0] -eq 'keep') 'Claude argument lost'
        }
        [void](Remove-LocalPackage)
        Check (((Read-PreservedText $old).Text -ceq 'original') -and ((Read-PreservedText $ini).Text -ceq $initial)) 'INI restore failed'
        Check ((Read-PreservedText $settings).Text -ceq $text) 'Codex restore failed'
        Write-Output "PASS $kind installation, upgrade, downgrade, failure rollback and disconnect"
    }
    function Invoke-RestMethod {return $script:fixture}
    $script:fixture=@{tag_name='fork-1002';draft=$false;prerelease=$false;assets=@(@{
        name='NanoCAD-MCP-Setup-1002.exe';digest='sha256:'+('a'*64)
        browser_download_url='https://github.com/M1khail909/nanocad-mcp/releases/download/fork-1002/NanoCAD-MCP-Setup-1002.exe'
    })}
    Check ((Get-ForkRelease 1001).Version -eq 1002) 'New version missing'
    Check ($null -eq (Get-ForkRelease 1002)) 'Offered installed release'
    $script:fixture.assets[0].digest='invalid'
    try{Get-ForkRelease 1001;throw 'Digest accepted'}catch{if($_.Exception.Message -ne 'Missing verified installer.'){throw}}
    Write-Output 'PASS update selection and invalid digest rejection'
}finally{
    $env:LOCALAPPDATA,$env:APPDATA,$env:CODEX_HOME=$prior
}
