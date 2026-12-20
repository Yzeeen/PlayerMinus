# 由侧载包转成 MS Store 身份包（改 Identity / PublisherDisplayName → 瘦身 → 重签名 → 打 bundle）
# 用法: powershell -File build-store.ps1 -Version 0.0.6.0 -SrcVersion 0.1.130.0 -PfxPath <你的商店签名证书.pfx> -PfxPassword <密码>
# 注意：签名证书与密码不要提交进仓库，可用参数或环境变量 PLAYERMINUS_PFX / PLAYERMINUS_PFX_PWD 传入。
param(
    [Parameter(Mandatory = $true)][string]$Version,
    # 侧载包版本号
    [Parameter(Mandatory = $true)][string]$SrcVersion,
    [string]$SrcRoot = '',
    # 商店签名证书路径与密码（不提供默认值；也可设环境变量 PLAYERMINUS_PFX / PLAYERMINUS_PFX_PWD）
    [string]$PfxPath = $env:PLAYERMINUS_PFX,
    [string]$PfxPassword = $env:PLAYERMINUS_PFX_PWD
)

if ($Version -notmatch '^\d+\.\d+\.\d+\.0$') {
    throw "商店包版本号第四段（修订号）必须为 0（Partner Center 拒绝非零修订号，如 0.0.5.1）；请改用如 0.0.6.0"
}
if ([string]::IsNullOrWhiteSpace($PfxPath)) { throw '缺少商店签名证书：请传 -PfxPath 或设置环境变量 PLAYERMINUS_PFX' }
if ([string]::IsNullOrWhiteSpace($PfxPassword)) { throw '缺少证书密码：请传 -PfxPassword 或设置环境变量 PLAYERMINUS_PFX_PWD' }

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem

$root   = $PSScriptRoot
$stage  = Join-Path $root 'pkg_store\store_out'
$sdkBin = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin\10.0.26100.0\x64'
$makeappx = Join-Path $sdkBin 'makeappx.exe'
$signtool = Join-Path $sdkBin 'signtool.exe'
$pfx      = $PfxPath
$pfxPwd   = $PfxPassword

if (-not (Test-Path $pfx)) { throw "找不到签名证书: $pfx" }

# Store 身份（Partner Center 分配的保留名称 + 证书 Subject，必须逐字一致）
$storeName = 'Yzeeen.PlayerMinus'
$storePub  = 'CN=C2B57FD8-B1D8-4C63-BD2F-600C30CAA0DD'
$pubDisplayName = 'Yzeeen'

# 只服务调试/转储，运行期不会被加载（注意 ARM64 的 DiaSymReader 名字不同，用通配）
$dropNames = @('mscordbi.dll', 'mscordaccore.dll', 'createdump.exe')
$dropPattern = '^(mscordaccore_.*\.dll|Microsoft\.DiaSymReader\.Native\..*\.dll)$'

if ([string]::IsNullOrWhiteSpace($SrcRoot)) { $SrcRoot = Join-Path $root 'pkg_store' }

$inputs = @(
    @{ Arch = 'x64';   Src = Join-Path $SrcRoot ("MediaPlayerPlus.Uwp_{0}_x64_Test\MediaPlayerPlus.Uwp_{0}_x64.msix" -f $SrcVersion) },
    @{ Arch = 'arm64'; Src = Join-Path $SrcRoot ("MediaPlayerPlus.Uwp_{0}_arm64_Test\MediaPlayerPlus.Uwp_{0}_arm64.msix" -f $SrcVersion) }
)

Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory $stage -Force | Out-Null

foreach ($item in $inputs) {
    $arch = $item.Arch
    if (-not (Test-Path $item.Src)) { throw "缺少输入包: $($item.Src)" }

    $work = Join-Path $env:TEMP ("storepack-" + $arch + '-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory $work -Force | Out-Null
    try {
        [IO.Compression.ZipFile]::ExtractToDirectory($item.Src, $work)

        # 1) 换 Store 身份
        $mf = Join-Path $work 'AppxManifest.xml'
        $xml = Get-Content $mf -Raw -Encoding UTF8
        $identity = '<Identity Name="' + $storeName + '" Publisher="' + $storePub + '" Version="' + $Version + '" ProcessorArchitecture="' + $arch + '" />'
        $xml = [regex]::Replace($xml, '<Identity[^>]*/>', $identity)
        $xml = [regex]::Replace($xml, '<PublisherDisplayName>[^<]*</PublisherDisplayName>', '<PublisherDisplayName>' + $pubDisplayName + '</PublisherDisplayName>')
        [IO.File]::WriteAllText($mf, $xml, (New-Object Text.UTF8Encoding($false)))

        # 2) 瘦身
        $removed = 0
        Get-ChildItem $work -File | Where-Object {
            $dropNames -contains $_.Name -or $_.Name -match $dropPattern
        } | ForEach-Object { Remove-Item $_.FullName -Force; $removed++ }

        # 3) 块映射/内容类型由 makeappx 重新生成
        Remove-Item (Join-Path $work 'AppxBlockMap.xml') -Force -ErrorAction SilentlyContinue
        Remove-Item (Join-Path $work '[Content_Types].xml') -Force -ErrorAction SilentlyContinue

        $out = Join-Path $stage ("PlayerMinus_{0}_{1}.msix" -f $Version, $arch)
        & $makeappx pack /d $work /p $out /o | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "makeappx pack 失败 ($arch)" }

        & $signtool sign /fd SHA256 /f $pfx /p $pfxPwd /a $out | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "signtool sign 失败 ($arch)" }

        "  {0}: {1} MB (slim removed={2})" -f $arch, [math]::Round((Get-Item $out).Length / 1MB, 2), $removed
    }
    finally {
        Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
    }
}

# 4) 打 bundle（Store 只接受一个 bundle 或一组单包，bundle 更好管）
$bundleDir = Join-Path $stage 'bundle_src'
New-Item -ItemType Directory $bundleDir -Force | Out-Null
Get-ChildItem $stage -Filter 'PlayerMinus_*.msix' | Copy-Item -Destination $bundleDir -Force

$bundle = Join-Path $stage ("PlayerMinus_{0}_x64_arm64.msixbundle" -f $Version)
& $makeappx bundle /d $bundleDir /p $bundle /o | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'makeappx bundle 失败' }

& $signtool sign /fd SHA256 /f $pfx /p $pfxPwd /a $bundle | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'bundle 签名失败' }

Remove-Item $bundleDir -Recurse -Force

"bundle: {0} MB" -f [math]::Round((Get-Item $bundle).Length / 1MB, 2)
Get-ChildItem $stage -File | Select-Object Name, @{n = 'MB'; e = { [math]::Round($_.Length / 1MB, 2) } } | Format-Table -AutoSize
