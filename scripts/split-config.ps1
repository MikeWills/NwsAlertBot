#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Moves the sections of one big appsettings.Local.json into sources.Local.json and
    delivery.Local.json.

.DESCRIPTION
    Run it only after updating the bot: older versions don't read the new files, so they would lose
    every setting moved into them. update.ps1 installs this script together with a version that
    reads them.

    Which section goes where comes from the sources.json and delivery.json templates in
    -InstallDir, or from the list below when they're missing (self-updated installs never receive
    new templates). Sections in neither (History, Update, anything unknown) stay in
    appsettings.Local.json.

    Safe to run more than once. Before changing anything it:
      - stops if a section is already in the file it would move to, and names it, so you decide
        which copy to keep;
      - saves the original as appsettings.Local.json.bak-<date and time>.

    Values are moved exactly. Comments are not kept in the rewritten files; the backup has them.
    Output names sections only, never their values.

.PARAMETER InstallDir
    Folder holding the bot and its config files. Defaults to this script's own folder.

.PARAMETER DryRun
    Show what would move without changing any file.

.EXAMPLE
    pwsh ./split-config.ps1 -DryRun

.EXAMPLE
    pwsh ./split-config.ps1
#>
#Requires -Version 7.3
param(
    [string]$InstallDir = $PSScriptRoot,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'

# The bot reads its config with comments and trailing commas allowed; read it the same way.
$readOptions = [System.Text.Json.JsonDocumentOptions]@{ CommentHandling = 'Skip'; AllowTrailingCommas = $true }
# Write URLs, & and accented letters as they are, not as \u0026 escapes.
$writeOptions = [System.Text.Json.JsonSerializerOptions]@{
    WriteIndented = $true
    Encoder       = [System.Text.Encodings.Web.JavaScriptEncoder]::UnsafeRelaxedJsonEscaping
}

function Stop-Split([string]$message) {
    Write-Host "split-config: $message" -ForegroundColor Red
    Write-Host 'split-config: Nothing was changed.'
    exit 1
}

function Read-JsonObject([string]$path) {
    try {
        $node = [System.Text.Json.Nodes.JsonNode]::Parse([IO.File]::ReadAllText($path), $null, $readOptions)
    } catch {
        Stop-Split "$(Split-Path -Leaf $path) is not valid JSON: $($_.Exception.InnerException.Message ?? $_.Exception.Message)"
    }
    if ($node -isnot [System.Text.Json.Nodes.JsonObject]) { Stop-Split "$(Split-Path -Leaf $path) must hold a { ... } object." }
    # The comma stops PowerShell from unpacking the object into a list of its sections.
    , $node
}

function Get-SectionNames([System.Text.Json.Nodes.JsonObject]$obj) { @($obj | ForEach-Object { $_.Key }) }

function Find-Section([System.Text.Json.Nodes.JsonObject]$obj, [string]$name) {
    # .NET config ignores case in section names, so this does too.
    Get-SectionNames $obj | Where-Object { $_ -ieq $name } | Select-Object -First 1
}

$localPath = Join-Path $InstallDir 'appsettings.Local.json'
# Used only when a template is missing. Must match the templates' top-level sections.
$targets = @(
    [pscustomobject]@{ Template = 'sources.json';  Local = 'sources.Local.json'
        BuiltIn = 'Location', 'Polling', 'Nws', 'Spc', 'SpcMcd', 'Hwo', 'Ero', 'Pwpf', 'Wssi', 'Cpc', 'WeatherStory' }
    [pscustomobject]@{ Template = 'delivery.json'; Local = 'delivery.Local.json'
        BuiltIn = 'Bluesky', 'Discord', 'DiscordDm', 'Facebook', 'Instagram', 'Mastodon', 'Telegram', 'X',
                  'Pushover', 'Twilio', 'VoipMs', 'Map' }
)

if (-not (Test-Path $localPath)) { Stop-Split "appsettings.Local.json not found in $InstallDir." }

$local = Read-JsonObject $localPath
foreach ($t in $targets) {
    $templatePath = Join-Path $InstallDir $t.Template
    $sections = if (Test-Path $templatePath) { Get-SectionNames (Read-JsonObject $templatePath) } else { $t.BuiltIn }
    $t | Add-Member Sections $sections
    $t | Add-Member Path (Join-Path $InstallDir $t.Local)
    $t | Add-Member Existed (Test-Path $t.Path)
    $obj = if ($t.Existed) { Read-JsonObject $t.Path } else { , [System.Text.Json.Nodes.JsonObject]::new() }
    $t | Add-Member -NotePropertyName Object -NotePropertyValue $obj
    $t | Add-Member Moving ([System.Collections.Generic.List[string]]::new())
}

# Plan every move, and check for clashes, before touching any file.
$staying = [System.Collections.Generic.List[string]]::new()
$clashes = [System.Collections.Generic.List[string]]::new()
foreach ($name in Get-SectionNames $local) {
    $target = $targets | Where-Object { $_.Sections -icontains $name } | Select-Object -First 1
    if (-not $target) { $staying.Add($name); continue }
    $already = Find-Section $target.Object $name
    if ($already) { $clashes.Add("$name (already in $($target.Local) as `"$already`")"); continue }
    $target.Moving.Add($name)
}

if ($clashes.Count) {
    Stop-Split ("These sections are in both files: $($clashes -join ', '). " +
        "Keep one copy, delete the other by hand, then run this again.")
}

$moveCount = ($targets | ForEach-Object { $_.Moving.Count } | Measure-Object -Sum).Sum
if ($moveCount -eq 0) {
    Write-Host 'split-config: Nothing to move. appsettings.Local.json has no source or delivery sections.'
    exit 0
}

foreach ($t in $targets) {
    if ($t.Moving.Count) { Write-Host "  $($t.Local) <- $($t.Moving -join ', ')" }
}
Write-Host "  appsettings.Local.json keeps: $(if ($staying.Count) { $staying -join ', ' } else { '(nothing)' })"

if ($DryRun) {
    Write-Host 'split-config: Dry run. No files were changed.'
    exit 0
}

$backup = "$localPath.bak-$(Get-Date -Format 'yyyyMMdd-HHmmss')"
Copy-Item $localPath $backup
# The backup holds every key and password: keep it as private as the original.
if (-not $IsWindows) { [IO.File]::SetUnixFileMode($backup, [IO.File]::GetUnixFileMode($localPath)) }

# New files get the same owner and permissions as appsettings.Local.json, so the service account can
# still read them and other users still can't.
function Write-JsonFile([string]$path, [System.Text.Json.Nodes.JsonObject]$obj, [bool]$isNew) {
    $tmp = "$path.tmp"
    Remove-Item -Force -ErrorAction SilentlyContinue $tmp
    # Created readable by its owner only, so the keys are never briefly open to other users.
    $fileOptions = [IO.FileStreamOptions]@{ Mode = 'CreateNew'; Access = 'Write' }
    if (-not $IsWindows) { $fileOptions.UnixCreateMode = [IO.UnixFileMode]'UserRead, UserWrite' }
    $writer = [IO.StreamWriter]::new($tmp, [Text.UTF8Encoding]::new($false), $fileOptions)
    try { $writer.Write($obj.ToJsonString($writeOptions) + [Environment]::NewLine) } finally { $writer.Dispose() }
    if (-not $IsWindows) {
        $source = if ($isNew) { $localPath } else { $path }
        [IO.File]::SetUnixFileMode($tmp, [IO.File]::GetUnixFileMode($source))
        & chown --reference=$source $tmp 2>$null
        if ($LASTEXITCODE -ne 0) {
            Write-Host "split-config: Warning: couldn't give $(Split-Path -Leaf $path) the owner of $(Split-Path -Leaf $source). Run with sudo if the bot runs as another user."
        }
    }
    Move-Item -Force $tmp $path
}

# Write the new files first. If anything stops halfway, a section is briefly in both files with the
# same values, which the bot reads the same way.
foreach ($t in $targets) {
    if (-not $t.Moving.Count) { continue }
    foreach ($name in $t.Moving) {
        $node = $local[$name]
        [void]$local.Remove($name)
        $t.Object.Add($name, $node)
    }
    Write-JsonFile $t.Path $t.Object (-not $t.Existed)
}
Write-JsonFile $localPath $local $false

Write-Host "split-config: Done. Original saved as $(Split-Path -Leaf $backup). Restart the bot to load the new files."
