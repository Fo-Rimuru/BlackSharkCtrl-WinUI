# 构建 BlackSharkCtrl 一键安装包（WPF 自绘安装器 + 嵌入主程序 payload）
# 用法：pwsh -File build-installer.ps1 [-Version 1.0.0] [-SkipSign]
param(
    [string]$Configuration = 'Release',
    [string]$Version = '1.0.0',
    [string]$OutputDir = '',
    [switch]$SkipSign
)

$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..')
$appProj = Join-Path $root 'BlackSharkCtrl-WinUI\BlackSharkCtrl.WinUI.csproj'
$setupProj = Join-Path $PSScriptRoot 'Installer.csproj'
$payloadDir = Join-Path $root '_payload\app'
$payloadZip = Join-Path $PSScriptRoot 'payload.zip'
if (-not $OutputDir) { $OutputDir = Join-Path $root '_dist' }

Write-Host '==> 1/4 发布主程序（self-contained + Windows App SDK self-contained）' -ForegroundColor Cyan
if (Test-Path (Join-Path $root '_payload')) { Remove-Item (Join-Path $root '_payload') -Recurse -Force }
dotnet publish $appProj -c $Configuration -r win-x64 --self-contained true `
    -p:WindowsAppSDKSelfContained=true -p:DebugType=none -p:DebugSymbols=false `
    -o $payloadDir
if ($LASTEXITCODE -ne 0) { throw '主程序发布失败' }

Write-Host '==> 2/4 打包 payload.zip' -ForegroundColor Cyan
# 图标必须进 payload：publish 对 Content 的复制行为不稳定，脚本层面兜底
$assetsSrc = Join-Path $root 'BlackSharkCtrl-WinUI\Assets'
$assetsDst = Join-Path $payloadDir 'Assets'
New-Item -ItemType Directory -Force -Path $assetsDst | Out-Null
if (Test-Path (Join-Path $assetsSrc 'app.ico')) { Copy-Item (Join-Path $assetsSrc 'app.ico') $assetsDst -Force }
if (Test-Path $payloadZip) { Remove-Item $payloadZip -Force }
# Compress-Archive 在本机偶发 0xC0000409 崩溃，改用 ZipFile
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($payloadDir, $payloadZip,
    [System.IO.Compression.CompressionLevel]::Optimal, $false)

Write-Host '==> 3/4 发布安装器（单文件 self-contained）' -ForegroundColor Cyan
if (Test-Path $OutputDir) { Remove-Item $OutputDir -Recurse -Force }
dotnet publish $setupProj -c $Configuration -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true -p:DebugType=none -p:DebugSymbols=false `
    -o $OutputDir
if ($LASTEXITCODE -ne 0) { throw '安装器发布失败' }

$src = Join-Path $OutputDir 'BlackSharkCtrl.Setup.exe'
$dst = Join-Path $OutputDir "BlackSharkCtrl-Setup-$Version.exe"
if (Test-Path $src) { Move-Item $src $dst -Force }

Write-Host '==> 4/4 签名' -ForegroundColor Cyan
if ($SkipSign -or -not $env:BSX_SIGN_CERT) {
    Write-Host '（跳过签名：未提供证书。可通过环境变量 BSX_SIGN_CERT（PFX 路径）/BSX_SIGN_PASS 提供证书）' -ForegroundColor Yellow
} else {
    $st = Get-Command signtool.exe -ErrorAction SilentlyContinue
    if ($st) {
        & signtool sign /fd sha256 /tr http://timestamp.digicert.com /td sha256 /f $env:BSX_SIGN_CERT /p $env:BSX_SIGN_PASS $dst
        if ($LASTEXITCODE -ne 0) { throw '签名失败' }
    } else {
        # 没装 Windows SDK（无 signtool）时用 PowerShell 内建的 Authenticode 签名
        $sp = ConvertTo-SecureString -String $env:BSX_SIGN_PASS -AsPlainText -Force
        $cert = Import-PfxCertificate -FilePath $env:BSX_SIGN_CERT -CertStoreLocation Cert:\CurrentUser\My -Password $sp
        if ($cert -is [array]) { $cert = $cert[0] }
        $r = Set-AuthenticodeSignature -FilePath $dst -Certificate $cert -TimestampServer 'http://timestamp.digicert.com'
        # UnknownError = 证书链未受信任（自签名证书在未信任机器上的正常现象），只要签名写入了就算成功
        if ($r.Status -notin @('Valid', 'UnknownError')) { throw ('签名失败: ' + $r.Status + ' ' + $r.StatusMessage) }
        Write-Host ('signed: ' + $r.SignerCertificate.Subject + ' (' + $r.Status + ')') -ForegroundColor Green
    }
}

Get-Item $dst | Select-Object Name, @{ n = 'SizeMB'; e = { [math]::Round($_.Length / 1MB, 1) } } | Format-Table -AutoSize
