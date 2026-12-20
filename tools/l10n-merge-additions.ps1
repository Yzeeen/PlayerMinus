# Merge l10n-additions.json into all 5 Resources.resw files (idempotent: existing keys are left untouched).
$ErrorActionPreference = 'Stop'
$dir = Join-Path $PSScriptRoot '..\MediaPlayerPlus.Uwp\Strings'
$add = Get-Content (Join-Path $PSScriptRoot '..\l10n-additions.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$langs = @{ 'zh-CN' = 'zh'; 'en-US' = 'en'; 'fr-FR' = 'fr'; 'de-DE' = 'de'; 'ja-JP' = 'ja' }
$enc = New-Object Text.UTF8Encoding($false)
$added = 0
foreach ($lang in $langs.Keys) {
    $path = Join-Path (Join-Path $dir $lang) 'Resources.resw'
    $text = [IO.File]::ReadAllText($path, $enc)
    $k = $langs[$lang]
    $sb = New-Object System.Text.StringBuilder
    foreach ($p in $add.PSObject.Properties) {
        if ($text.Contains('<data name="' + $p.Name + '"')) { continue }
        $val = $p.Value.$k
        if ($null -eq $val) { throw "missing $k for $($p.Name)" }
        [void]$sb.AppendLine('  <data name="' + $p.Name + '" xml:space="preserve">')
        [void]$sb.AppendLine('    <value>' + [System.Security.SecurityElement]::Escape($val) + '</value>')
        [void]$sb.AppendLine('  </data>')
    }
    if ($sb.Length -gt 0) {
        $idx = $text.LastIndexOf('</root>')
        $text = $text.Substring(0, $idx) + $sb.ToString() + $text.Substring($idx)
        [IO.File]::WriteAllText($path, $text, $enc)
        $added++
    }
    Write-Output "$lang ok"
}
Write-Output "files updated: $added"