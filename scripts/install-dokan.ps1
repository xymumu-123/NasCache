# 安装 Dokan 驱动（挂载 NasCache 虚拟盘的前置条件，需要管理员权限）
# 用法：在资源管理器中右键 -> 使用 PowerShell 运行；或在管理员 PowerShell 中执行本脚本

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$installer = Join-Path $root '.tools\driver\DokanSetup-2.3.1.1000.exe'
$downloadUrl = 'https://github.com/dokan-dev/dokany/releases/download/v2.3.1.1000/DokanSetup.exe'

if (-not (Test-Path $installer)) {
    Write-Host "未找到本地安装包，正在从 GitHub 下载：$downloadUrl"
    New-Item -ItemType Directory -Force -Path (Split-Path $installer) | Out-Null
    Invoke-WebRequest -Uri $downloadUrl -OutFile $installer -UseBasicParsing
}

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Start-Process -FilePath $installer -Verb RunAs
    Write-Host '已请求管理员权限，请在 UAC 提示和安装向导中确认。'
    return
}

Start-Process -FilePath $installer -Wait
Write-Host 'Dokan 安装完成。现在可以运行 nascache.exe mount 挂载虚拟盘。'