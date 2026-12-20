# Localization audit for the UWP project. Read-only: prints counts and writes reports to D:\MediaPlayerPlus-uwp\l10n-audit\.
$ErrorActionPreference = 'Stop'
$root = Join-Path $PSScriptRoot '..\MediaPlayerPlus.Uwp'
$out = Join-Path $PSScriptRoot '..\l10n-audit'
New-Item -ItemType Directory -Force $out | Out-Null
$enc = New-Object Text.UTF8Encoding($false)

# ---- resw keys (zh-CN master) ----
$resw = [xml](Get-Content "$root\Strings\zh-CN\Resources.resw" -Raw -Encoding UTF8)
$keys = @{}
foreach ($d in $resw.root.data) { $keys[$d.name] = $d.value }
Write-Output ("resw keys: " + $keys.Count)

# ---- A. XAML: localizable attrs with Chinese that have no x:Uid on the same start tag ----
$attrRx = '(?<attr>Text|Content|Header|OnContent|OffContent|PlaceholderText|ToolTipService\.ToolTip|Description)="(?<val>[^"{}]*[\u4e00-\u9fa5][^"{}]*)"'
$xamlMiss = New-Object System.Collections.Generic.List[string]
$xamlNoKey = New-Object System.Collections.Generic.List[string]
foreach ($f in Get-ChildItem $root -Recurse -Include *.xaml | Where-Object { $_.FullName -notmatch '\\obj\\|\\bin\\' }) {
    $text = Get-Content $f.FullName -Raw -Encoding UTF8
    # split into tags
    foreach ($tm in [regex]::Matches($text, '<(?<tag>[A-Za-z:][\w:\.]*)(?<attrs>[^<>]*?)(?<close>/?)>')) {
        $attrs = $tm.Groups['attrs'].Value
        $m = [regex]::Matches($attrs, $attrRx)
        if ($m.Count -eq 0) { continue }
        $uid = $null
        if ($attrs -match 'x:Uid="(?<u>[^"]+)"') { $uid = $Matches['u'] }
        $lineNo = ($text.Substring(0, $tm.Index) -split "`n").Count
        foreach ($hit in $m) {
            $prop = $hit.Groups['attr'].Value; $val = $hit.Groups['val'].Value
            if ($uid) {
                $resKey = $uid + '.' + $prop
                if (-not $keys.ContainsKey($resKey)) { $xamlNoKey.Add("$($f.Name):$lineNo  $resKey  = $val") }
            } else {
                $xamlMiss.Add("$($f.Name):$lineNo  $prop=`"$val`"")
            }
        }
    }
}
Write-Output ("XAML Chinese attrs without x:Uid: " + $xamlMiss.Count)
Write-Output ("XAML x:Uid props missing in resw: " + $xamlNoKey.Count)
$xamlMiss | Set-Content "$out\xaml-missing.txt" -Encoding UTF8
$xamlNoKey | Set-Content "$out\xaml-nokey.txt" -Encoding UTF8

# ---- B. C#: Chinese string literals not inside Loc.Get / Loc.Format ----
$csMiss = New-Object System.Collections.Generic.List[string]
$csNoKey = New-Object System.Collections.Generic.List[string]
$locKeyRx = 'Loc\.(?:Get|Format)\(\s*"(?<k>[A-Za-z0-9_\.\-]+)"\s*,\s*'
foreach ($f in Get-ChildItem $root -Recurse -Include *.cs | Where-Object { $_.FullName -notmatch '\\obj\\|\\bin\\' -and $_.Name -ne 'Loc.cs' }) {
    $lines = Get-Content $f.FullName -Encoding UTF8
    for ($i = 0; $i -lt $lines.Count; $i++) {
        $l = $lines[$i]
        $t = $l.TrimStart()
        if ($t.StartsWith('//') -or $t.StartsWith('///') -or $t.StartsWith('*')) { continue }
        # drop string contents we already localized: replace "key", "zh..." inside Loc.Get(/Format(
        $stripped = [regex]::Replace($l, 'Loc\.(Get|Format)\(\s*"[A-Za-z0-9_\.\-]+"\s*,\s*"(?:[^"\\]|\\.)*"', 'LOCALIZED')
        # check keys referenced exist
        foreach ($km in [regex]::Matches($l, 'Loc\.(?:Get|Format)\(\s*"(?<k>[A-Za-z0-9_\.\-]+)"')) {
            if (-not $keys.ContainsKey($km.Groups['k'].Value)) { $csNoKey.Add("$($f.Name):$($i+1)  $($km.Groups['k'].Value)") }
        }
        if ($stripped -match 'LOCALIZED') { }
        # find remaining literals with Chinese (lose comments: cut at // not inside quotes -> simple approach: skip if only comment after)
        $lineNoComment = $l
        $cm = [regex]::Match($l, '//')
        if ($cm.Success -and $l.Substring(0,$cm.Index).IndexOf('"') -lt 0) { continue }
        $lits = [regex]::Matches($stripped, '"[^"\r\n]*[\u4e00-\u9fa5][^"\r\n]*"')
        if ($lits.Count -gt 0) {
            foreach ($lit in $lits) { $csMiss.Add("$($f.Name):$($i+1)  $($lit.Value)") }
        }
    }
}
Write-Output ("CS Chinese literals not wrapped in Loc: " + $csMiss.Count)
Write-Output ("CS Loc keys missing in resw: " + $csNoKey.Count)
$csMiss | Set-Content "$out\cs-missing.txt" -Encoding UTF8
$csNoKey | Set-Content "$out\cs-nokey.txt" -Encoding UTF8
"done"