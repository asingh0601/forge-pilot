<#
.SYNOPSIS
    Rebuilds src/ForgePilot.UI/Assets/highlight.min.js.

.DESCRIPTION
    The transcript highlights code with highlight.js, embedded in
    ForgePilot.UI the same way showdown.min.js is: the WebView gets the script
    inline, so highlighting works with no network and no CSP relaxation.

    cdnjs publishes a "common" bundle that omits C#, PowerShell, TypeScript,
    JSON, YAML, Markdown and diff — between them, most of what appears in a
    Visual Studio transcript. This script concatenates the common bundle with
    those language files, which register themselves against the global hljs.

    Run it from anywhere; paths are resolved relative to the script.
#>
[CmdletBinding()]
param(
    [string] $Version = '11.11.1'
)

$ErrorActionPreference = 'Stop'

# Languages the common bundle leaves out. typescript depends on javascript,
# which the common bundle already provides, so order matters: core first.
$extraLanguages = @(
    'csharp', 'powershell', 'typescript', 'json',
    'yaml', 'markdown', 'diff', 'ini', 'dockerfile'
)

$base = "https://cdnjs.cloudflare.com/ajax/libs/highlight.js/$Version"
$destination = Join-Path $PSScriptRoot '..\src\ForgePilot.UI\Assets\highlight.min.js'
$destination = [System.IO.Path]::GetFullPath($destination)

Write-Host "Fetching highlight.js $Version ..."

$header = @"
/*!
  Highlight.js v$Version
  (c) 2006-2024 Josh Goebel <hello@joshgoebel.com> and other contributors
  License: BSD-3-Clause  -  https://github.com/highlightjs/highlight.js

  Vendored bundle: the cdnjs "common" build plus the language definitions a
  Visual Studio user actually needs and the common build omits ($($extraLanguages -join ', ')).
  Embedded rather than fetched so the transcript renders with no network and no
  CSP relaxation, exactly the way showdown.min.js is handled.

  To refresh: assets/vendor-highlight.ps1.
*/
"@

$builder = [System.Text.StringBuilder]::new()
[void]$builder.AppendLine($header)

foreach ($url in @("$base/highlight.min.js") + ($extraLanguages | ForEach-Object { "$base/languages/$_.min.js" })) {
    Write-Host "  $url"
    # -UseBasicParsing keeps this working on a machine with no IE engine
    # registered, which is most build agents.
    $response = Invoke-WebRequest -Uri $url -UseBasicParsing
    [void]$builder.AppendLine([System.Text.Encoding]::UTF8.GetString($response.Content))
}

$bundle = $builder.ToString()

# The bundle is injected into the template as the body of an inline <script>.
# A literal closing tag anywhere inside would end that script early and dump
# the rest of the file into the page as text.
if ($bundle -match '(?i)</script') {
    throw 'The bundle contains a </script sequence and cannot be inlined.'
}

# No BOM: the file is read back as an embedded resource and concatenated into
# HTML, where a BOM shows up as a stray glyph.
[System.IO.File]::WriteAllText($destination, $bundle, [System.Text.UTF8Encoding]::new($false))

Write-Host ("Wrote {0} ({1:N0} bytes)" -f $destination, (Get-Item $destination).Length)
