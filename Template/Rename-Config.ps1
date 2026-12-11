<#
.SYNOPSIS
    Renames the config model of the template packs next to this script.

.DESCRIPTION
    The config Id appears in three places, and this script changes all of them:
      - file names:   appsettings.<Env>.<Id>.json, appsettings.<Env>.<Id>.<Sts>.json, ...
      - config.json:  "Id" and "Company"
      - Deploy.txt:   the -c <Id> argument of arc4u.licmanager

.PARAMETER Name
    The new config Id.

.PARAMETER From
    The current Id. Default: the Id read from config.json (required when it holds several configs).

.PARAMETER Company
    The value for "Company". Default: the new Id.

.EXAMPLE
    ./Rename-Config.ps1 Acme

.EXAMPLE
    ./Rename-Config.ps1 Acme -Company AcmeCorp -WhatIf
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory, Position = 0)][string] $Name,
    [string] $From,
    [string] $Company
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if (-not $Company) { $Company = $Name }

# A dot would add a segment to the file names, which the generator splits on.
$valid = '^[A-Za-z][A-Za-z0-9_]*$'
if ($Name -cnotmatch $valid) { throw "Invalid Id '$Name': use letters, digits and _ only, starting with a letter." }
if ($Company -cnotmatch $valid) { throw "Invalid company '$Company': use letters, digits and _ only, starting with a letter." }

$root = $PSScriptRoot
$packs = @(Get-ChildItem -Path $root -Directory | Where-Object { Test-Path (Join-Path $_.FullName 'config.json') })
if ($packs.Count -eq 0) { throw "No template pack (folder with a config.json) found in $root." }

function Get-Relative([string] $path) { $path.Substring($root.Length).TrimStart('\', '/') }

# Reads and writes a text file as it is: keeps a BOM and the line endings.
function Read-Text([string] $path) {
    $bytes = [IO.File]::ReadAllBytes($path)
    $bom = $bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF
    $skip = if ($bom) { 3 } else { 0 }  # no ternary: keeps Windows PowerShell 5.1 working
    [pscustomobject]@{ Text = [Text.UTF8Encoding]::new($false).GetString($bytes, $skip, $bytes.Length - $skip); Bom = $bom }
}
function Write-Text([string] $path, [string] $text, [bool] $bom) {
    [IO.File]::WriteAllText($path, $text, [Text.UTF8Encoding]::new($bom))
}

# Find the current Id.
if (-not $From) {
    $ids = @($packs | ForEach-Object {
            [regex]::Matches((Read-Text (Join-Path $_.FullName 'config.json')).Text, '"Id"\s*:\s*"([^"]*)"') | ForEach-Object { $_.Groups[1].Value }
        } | Sort-Object -Unique)
    if ($ids.Count -ne 1) { throw "Found $($ids.Count) config Ids ($($ids -join ', ')); pass the one to rename with -From." }
    $From = $ids[0]
}
if ($From -ceq $Name) { throw "The config is already named '$Name'." }

Write-Host "Renaming config '$From' to '$Name' (Company: '$Company')"
$fromRx = [regex]::Escape($From)

foreach ($pack in $packs) {
    Write-Host "Pack $($pack.Name):"

    # 1. File names: every file with a name segment equal to the old Id.
    $renamed = 0
    foreach ($file in Get-ChildItem -Path $pack.FullName -Recurse -File -Filter "*.$From.*") {
        $newName = (($file.Name -split '\.') | ForEach-Object { if ($_ -ceq $From) { $Name } else { $_ } }) -join '.'
        if ($newName -ceq $file.Name) { continue }
        $target = Join-Path $file.DirectoryName $newName
        if (Test-Path $target) { throw "$(Get-Relative $target) already exists." }
        if ($PSCmdlet.ShouldProcess((Get-Relative $file.FullName), "Rename to $newName")) {
            Rename-Item -LiteralPath $file.FullName -NewName $newName
            Write-Host "  $(Get-Relative $file.FullName) -> $newName"
        }
        $renamed++
    }
    Write-Host "  $renamed file(s) renamed"

    # 2. config.json: Id and Company of the renamed config only (Company follows Id in the same object).
    $cfg = Join-Path $pack.FullName 'config.json'
    $content = Read-Text $cfg
    $idMatch = [regex]::Match($content.Text, "(`"Id`"\s*:\s*`")$fromRx`"")
    if (-not $idMatch.Success) { throw "No config with Id '$From' in $(Get-Relative $cfg)." }
    $text = $content.Text.Substring(0, $idMatch.Index) + $idMatch.Groups[1].Value + $Name + '"' + $content.Text.Substring($idMatch.Index + $idMatch.Length)
    $after = $idMatch.Index + $idMatch.Groups[1].Length + $Name.Length + 1
    $nextId = [regex]::Match($text.Substring($after), '"Id"\s*:')
    $end = if ($nextId.Success) { $after + $nextId.Index } else { $text.Length }
    $companyRx = [regex]::new('("Company"\s*:\s*")[^"]*"')
    $companyMatch = $companyRx.Match($text, $after, $end - $after)
    if ($companyMatch.Success) {
        $text = $text.Substring(0, $companyMatch.Index) + $companyMatch.Groups[1].Value + $Company + '"' + $text.Substring($companyMatch.Index + $companyMatch.Length)
    }
    if ($PSCmdlet.ShouldProcess((Get-Relative $cfg), 'Set Id and Company')) { Write-Text $cfg $text $content.Bom }
}

# 3. Deploy.txt: the -c argument.
$deploy = Join-Path $root 'Deploy.txt'
if (Test-Path $deploy) {
    Write-Host 'Deploy.txt:'
    $content = Read-Text $deploy
    $text = [regex]::Replace($content.Text, "(\s-c\s+)$fromRx(?=\s|$)", { param($m) $m.Groups[1].Value + $Name })
    if ($PSCmdlet.ShouldProcess('Deploy.txt', "Set -c $Name")) { Write-Text $deploy $text $content.Bom }
}

# Anything left is worth a look: the old name may also be part of a host, a namespace or a comment.
if (-not $WhatIfPreference) {
    $left = @(Get-ChildItem -Path $root -Recurse -File |
        Where-Object { $_.Name -notin 'rename-config.sh', 'Rename-Config.ps1' } |
        Where-Object { Select-String -LiteralPath $_.FullName -Pattern "\b$fromRx\b" -CaseSensitive -Quiet })
    if ($left.Count -gt 0) {
        Write-Warning "'$From' still appears in:"
        $left | ForEach-Object { Write-Host "  $(Get-Relative $_.FullName)" }
    }
}
Write-Host 'Done.'
