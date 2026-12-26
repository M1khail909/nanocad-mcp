param([string]$EvidenceRoot)
Set-StrictMode -Version 2
$ErrorActionPreference='Stop'
$root=Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$source=Join-Path $root 'deployment\windows'
. (Join-Path $source 'Install.Common.ps1')
. (Join-Path $source 'Maintenance.ps1')
if(!$EvidenceRoot){$EvidenceRoot=Join-Path $root ('artifacts\installer-preservation-'+[guid]::NewGuid().ToString('N'))}
$evidence=[IO.Path]::GetFullPath($EvidenceRoot)
if(Test-Path -LiteralPath $evidence){throw 'Use a new evidence directory.'}
[void][IO.Directory]::CreateDirectory($evidence)
$checks=New-Object 'Collections.Generic.List[string]'
function Check([bool]$Value,[string]$Message){
    if(!$Value){throw $Message}
    [void]$checks.Add($Message)
}
function Expect-Rejection([scriptblock]$Action,[string]$Prefix){
    $rejected=$false
    try {& $Action|Out-Null}
    catch {
        if(!$_.Exception.Message.StartsWith($Prefix)){throw}
        $rejected=$true
    }
    Check $rejected ('Rejected '+$Prefix)
}

# Header lookalikes in strings, nested arrays, comments and sibling sections.
$replacement=New-CodexEntry 'new.exe'
$managed=[pscustomobject]@{name='Codex';installed_entry=$replacement+"`r`n"}
$lfEntry=$replacement.Replace("`r`n","`n")
Assert-ClientEntry $managed $lfEntry
Check ($lfEntry -cne $managed.installed_entry) 'Equivalent managed table survives CRLF to LF conversion'
foreach($change in @($lfEntry.Replace('new.exe','other.exe'),$lfEntry.Replace('[]',"['arg']"),$lfEntry.Replace('true','false'))){
    Expect-Rejection {Assert-ClientEntry $managed $change} 'Client settings changed'
}
Expect-Rejection {Assert-ClientEntry $managed ''} 'Client settings changed'
$sample=@'
description = """
[mcp_servers.nanocad]
command = 'old.exe'
"""
data = [
  ["a", "b"], # [mcp_servers.nanocad]
  [1, 2]
]
[projects."C:\\work"]
path = '[mcp_servers.nanocad]'
[mcp_servers.nanocad]
command = 'old.exe'
# Keep this comment with the section below.
  [mcp_servers.other]
  command = 'other.exe'
  ["mcp_servers".'nanocad'.env]
  TOKEN = 'keep'
[preferences]
theme = 'dark'
'@
$quoted="  [ `"mcp_servers`" . 'nanocad' ] # text`n  command = 'old.exe'`n  [[other.items]]`n  id = 'keep'`n"
$literal="[mcp_servers.nanocad]`ncommand = '''value`n[mcp_servers.other]`nend'''`nargs = [`n  ['a'],`n  ['b']`n]`n  [mcp_servers.other]`ncommand = 'keep'`n"
$cases=@($sample,$quoted,$literal,"[mcp_servers.nanocad]`ncommand = 'old.exe'",'[mcp_servers.nanocad]')
$n=0
foreach($text in $cases){
    $n++
    $prior=Get-CodexEntry $text
    $changed=Set-CodexEntry $text $replacement
    Check ((Get-CodexEntry $changed).Trim() -ceq $replacement.Trim()) "Replaced only the target table $n"
    Check ((Set-CodexEntry $changed $prior) -ceq $text) "Previous table restored exactly $n"
    Check ((Set-CodexEntry $changed $replacement) -ceq $changed) "Updating twice is idempotent $n"
    [IO.File]::WriteAllText((Join-Path $evidence "before-$n.toml"),$text)
    [IO.File]::WriteAllText((Join-Path $evidence "after-$n.toml"),$changed)
}
$changed=Set-CodexEntry $sample $replacement
Check ($changed.Contains("command = 'other.exe'") -and $changed.Contains("TOKEN = 'keep'")) 'Indented neighboring and nested tables are preserved'
Check ($changed.IndexOf("command = 'old.exe'") -lt $changed.IndexOf("command = 'new.exe'")) 'An identical header in a multiline string stays in the string'
$untouched="[preferences]`ntheme = 'dark'`n`n`n"
Check ((Set-CodexEntry (Set-CodexEntry $untouched $replacement) '') -ceq $untouched) 'Adding and removing preserves trailing lines'
Expect-Rejection {Set-CodexEntry "[mcp_servers.nanocad]`n  ['mcp_servers'.nanocad]" $replacement} 'Duplicate Codex'
foreach($invalid in @("mcp_servers.nanocad.command = 'old'","[mcp_servers]`nnanocad = {command = 'old'}",'[[mcp_servers.nanocad]]','[mcp_servers."nano\u0063ad"]','text = """unterminated','items = [1,')){
    Expect-Rejection {Set-CodexEntry $invalid $replacement} 'Invalid Codex'
}
Expect-Rejection {Set-CodexEntry $sample ($replacement+"[mcp_servers.other]`nname = 'bad'")} 'Invalid Codex'
Expect-Rejection {Set-CodexEntry "[mcp_servers.nanocad.command]`nkeep = true" $replacement} 'Invalid Codex'
Expect-Rejection {Set-CodexEntry "[mcp_servers.nanocad]`ncommand = " $replacement} 'Invalid Codex'

# Use the real installation and removal functions without running the UI, host
# compatibility check, registration, or final deletion of files or registry keys.
$tokens=$null;$errors=$null
$ast=[Management.Automation.Language.Parser]::ParseFile((Join-Path $source 'Setup.ps1'),[ref]$tokens,[ref]$errors)
Check (!$errors.Count) 'Setup parses in this PowerShell version'
$defs=$ast.FindAll({param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -in @('Install-LocalPackage','Remove-LocalPackage')},$false)
Check ($defs.Count -eq 2) 'Both setup actions found'
foreach($def in $defs){. ([scriptblock]::Create($def.Extent.Text.Replace('$PSScriptRoot','$package')))}
function Assert-NanoCadCompatibility([string]$Path){return $true}
function Assert-CadClosed {}
function Get-RegisteredBridge {if($script:bound.Count){return @($script:bound.Keys)[0]}}
function Register-OwnedBridge([string]$Ini,[string]$Bridge,[bool]$Remove,[string]$ReplacePath){
    if($ReplacePath){$script:bound.Remove($ReplacePath)}
    if($Remove){$script:bound.Remove($Bridge)}else{$script:bound[$Bridge]=$true}
}
function Register-Uninstaller {$script:installedScript=Join-Path $maintenance 'Setup.ps1'}
function Remove-InstalledFiles($State){$script:removals=@(Get-OwnedPaths $State)}
function Set-FixtureVersion([int]$Version){
    $manifest=[ordered]@{platform='win-x64';package_build=$Version;files=$runtime}
    [IO.File]::WriteAllText((Join-Path $package 'manifest.json'),($manifest|ConvertTo-Json -Depth 5))
}
$package=Join-Path $evidence 'package'
foreach($folder in @('server','bridge')){[void][IO.Directory]::CreateDirectory((Join-Path $package $folder))}
foreach($name in $maintenanceNames){[IO.File]::Copy((Join-Path $source $name),(Join-Path $package $name))}
$runtime=foreach($relative in @('server/NanoCAD.McpServer.exe','bridge/NanoCADBridge.dll')){
    $p=Join-Path $package $relative
    [IO.File]::WriteAllText($p,'fixture')
    [pscustomobject]@{path=$relative;sha256=(Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash}
}
$utf8=New-Object Text.UTF8Encoding($false)
$clients=@('Codex','ClaudeDesktop')
$NanoCadPath=Join-Path $evidence 'CAD fixture'
$savedHome=$env:CODEX_HOME;$savedAppData=$env:APPDATA
try {
    foreach($scenario in @('upgrade','legacy')){
        $base=Join-Path $evidence $scenario
        $productRoot=Join-Path $base 'product'
        $statePath=Join-Path $productRoot 'installation.json'
        $a=Join-Path $base 'A';$b=Join-Path $base 'B'
        $env:APPDATA=Join-Path $base 'roaming'
        $claude=Join-Path $env:APPDATA 'Claude\claude_desktop_config.json'
        foreach($dir in @($a,$b,(Split-Path -Parent $claude))){[void][IO.Directory]::CreateDirectory($dir)}
        $pathA=Join-Path $a 'config.toml';$pathB=Join-Path $b 'config.toml'
        [IO.File]::WriteAllText($pathA,$sample)
        [IO.File]::WriteAllText($pathB,$quoted)
        [IO.File]::WriteAllText($claude,'{"mcpServers":{"nanocad":{"command":"previous"}}}')
        $env:CODEX_HOME=$a;$bound=@{};$installedScript='';$removals=@()
        Set-FixtureVersion 10
        [void](Install-LocalPackage)
        $initial=[IO.File]::ReadAllText($pathA)
        $initialState=[IO.File]::ReadAllText($statePath)
        $prior=$initialState|ConvertFrom-Json
        Check ($prior.owned_files.Count -eq ($maintenanceNames.Count+2) -and $bound.Count -eq 1) 'Only maintenance scripts and two manifest files were installed'
        $notes=Join-Path $productRoot 'Maintenance\my-notes.txt'
        [IO.File]::WriteAllText($notes,'user data')
        $firstScript=$installedScript
        if($scenario -eq 'legacy'){
            $prior.owned_files=@($prior.owned_files|Select-Object -ExpandProperty path)+@($notes)
            $initialState=$prior|ConvertTo-Json -Depth 60
            [IO.File]::WriteAllText($statePath,$initialState)
            [IO.File]::WriteAllText($firstScript,'custom legacy script')
        }
        Set-FixtureVersion 11
        $env:CODEX_HOME=$b
        Expect-Rejection {Install-LocalPackage} 'Client profile changed'
        Check (([IO.File]::ReadAllText($pathA) -ceq $initial) -and ([IO.File]::ReadAllText($pathB) -ceq $quoted)) 'Profile change cannot transplant a prior section'
        Check (([IO.File]::ReadAllText($statePath) -ceq $initialState) -and $bound.Count -eq 1 -and $bound.ContainsKey($prior.bridge_path)) 'Profile mismatch leaves state and registration unchanged'
        $env:CODEX_HOME=$a
        [IO.File]::WriteAllText($pathA,$quoted)
        Expect-Rejection {Install-LocalPackage} 'Client settings changed after installation'
        [IO.File]::WriteAllText($pathA,$initial.Replace('dark','light'))
        [void](Install-LocalPackage)
        [void](Install-LocalPackage)
        $updated=[IO.File]::ReadAllText($statePath)|ConvertFrom-Json
        Expect-Rejection {Assert-ProductPath $pathB} 'Uninstall path validation failed'
        $fakeNote=[pscustomobject]@{path=$notes;sha256=(Get-FileHash -LiteralPath $notes -Algorithm SHA256).Hash}
        Check (@(Get-OwnedPaths ([pscustomobject]@{owned_files=@($fakeNote)})).Count -eq 0) 'Unlisted maintenance file cannot become owned even with a matching hash'
        Check ($bound.Count -eq 1 -and $bound.ContainsKey($updated.bridge_path)) 'Upgrade activates just one current registration'
        Check ($installedScript -in @(Get-OwnedPaths $updated)) 'Registered uninstaller is from current verified package'
        $lock=[IO.File]::Open($updated.server_path,'Open','Read','None')
        try{Expect-Rejection {Assert-UninstallFiles $updated} 'Close nanoCAD'}
        finally{$lock.Dispose()}
        if($scenario -eq 'legacy'){
            Check ($installedScript -ne $firstScript -and [IO.File]::ReadAllText($firstScript) -ceq 'custom legacy script') 'Legacy script is preserved outside active uninstaller'
        }
        $edited=Join-Path (Split-Path -Parent $installedScript) 'Register-Bridge.ps1'
        [IO.File]::AppendAllText($edited,'# edited')
        [IO.File]::WriteAllText($updated.server_path,'user edited')
        $message=Remove-LocalPackage
        Check ($bound.Count -eq 0 -and $message.Contains('without verified checksums')) 'Removal detaches the bridge and reports preserved files'
        Check ($notes -notin $removals -and $edited -notin $removals -and $updated.server_path -notin $removals) 'User notes and edited files excluded from removal'
        Check ($installedScript -in $removals -and $updated.bridge_path -in $removals) 'Verified installed files are scheduled for removal'
        Check (($prior.server_path -in $removals) -eq ($scenario -eq 'upgrade')) 'Only verified prior version files are scheduled for removal'
        Check ([IO.File]::ReadAllText($pathA) -ceq $sample.Replace('dark','light') -and [IO.File]::ReadAllText($pathB) -ceq $quoted) 'Disconnect restores original settings without losing other edits'
        Check (([IO.File]::ReadAllText($claude)|ConvertFrom-Json).mcpServers.nanocad.command -ceq 'previous') 'Claude entry restored independently'
    }
}finally{$env:CODEX_HOME=$savedHome;$env:APPDATA=$savedAppData}
[ordered]@{passed=$true;power_shell_version=$PSVersionTable.PSVersion.ToString();checks=$checks.ToArray()}|
    ConvertTo-Json -Depth 4|Set-Content -LiteralPath (Join-Path $evidence 'report.json') -Encoding UTF8
Write-Output "$($checks.Count) checks passed. Evidence: $evidence"
