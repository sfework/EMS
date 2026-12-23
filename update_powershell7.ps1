# 安装 PowerShell 7.7+ 后运行本脚本，把 OpenSSH 默认 Shell 指向 pwsh（需管理员权限，幂等）
# 探测顺序：PATH 中的 pwsh -> 常见安装目录（winget/MSI、Devolutions）
$shell = (Get-Command pwsh -ErrorAction SilentlyContinue).Source
if (-not $shell) {
    $candidates = @(
        "$env:ProgramFiles\PowerShell\7\pwsh.exe",
        "${env:ProgramFiles(x86)}\PowerShell\7\pwsh.exe",
        "$env:ProgramFiles\Devolutions\PowerShell\7\pwsh.exe"
    )
    $shell = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
}

if (-not $shell) {
    Write-Error 'PowerShell 7 not found. Install it first: winget install --id Microsoft.PowerShell'
    exit 1
}

New-ItemProperty -Path 'HKLM:\SOFTWARE\OpenSSH' -Name DefaultShell -Value $shell -PropertyType String -Force | Out-Null
Write-Output "DefaultShell -> $shell"