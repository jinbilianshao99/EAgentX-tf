[CmdletBinding()]
param(
    [string]$CxxCompiler,
    [switch]$Clean
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$tfRoot = Join-Path $root 'vendor\tf'
$asset = Join-Path $root 'assets\tf.exe'
$version = '1.5.1'

function Step([string]$Message) { Write-Host ('=> ' + $Message) -ForegroundColor Cyan }
function Fail([string]$Message) { throw ('tf build: ' + $Message) }

if (-not (Test-Path (Join-Path $tfRoot 'CMakeLists.txt'))) { Fail '缺少 vendor\tf 源码。' }
$cmake = Get-Command cmake -ErrorAction SilentlyContinue
$ninja = Get-Command ninja -ErrorAction SilentlyContinue
if (-not $cmake) { Fail '需要 CMake >= 3.21；请安装 CMake 并加入 PATH。' }
if (-not $ninja) { Fail '需要 Ninja；请安装 Ninja 并加入 PATH。' }
$cmakeVersionLine = (& $cmake.Source --version 2>&1 | Select-Object -First 1)
if ($cmakeVersionLine -notmatch 'cmake version ([0-9]+\.[0-9]+(?:\.[0-9]+)?)') { Fail ('无法解析 CMake 版本：' + $cmakeVersionLine) }
if ([version]$Matches[1] -lt [version]'3.21.0') { Fail ('CMake 版本过低，需要 3.21+，当前为 ' + $Matches[1]) }

function Get-TfSourceFingerprint {
    $excluded = @('\.git\', '\out\', '\build\', '\bin\', '\obj\')
    $files = Get-ChildItem -LiteralPath $tfRoot -Recurse -File | Where-Object {
        $relative = $_.FullName.Substring($tfRoot.Length).TrimStart('\').Replace('/', '\')
        $isBuildInput = ($relative -ieq 'CMakeLists.txt') -or ($relative -match '^(src|cmake)\\')
        $skip = $false
        foreach ($part in $excluded) { if (('\' + $relative) -like ('*' + $part + '*')) { $skip = $true; break } }
        $isBuildInput -and -not $skip -and $_.Extension -notin @('.exe', '.obj', '.pdb', '.dll', '.lib', '.a')
    } | Sort-Object { $_.FullName.Substring($tfRoot.Length).ToLowerInvariant() }
    $manifest = New-Object System.Collections.Generic.List[string]
    foreach ($file in $files) {
        $relative = $file.FullName.Substring($tfRoot.Length).Replace('\', '/')
        $fileHash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        $manifest.Add($relative + ' ' + $fileHash)
    }
    $bytes = [Text.Encoding]::UTF8.GetBytes(($manifest -join "`n"))
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return ([BitConverter]::ToString($sha.ComputeHash($bytes))).Replace('-', '').ToLowerInvariant() }
    finally { $sha.Dispose() }
}

$sourceFingerprint = Get-TfSourceFingerprint
$versionFile = Join-Path $root 'assets\tf.version'
$existingVersion = ''
$existingBinaryHash = ''
$manifestBinaryHash = ''
$existingSourceFingerprint = ''
if (Test-Path $asset) {
    try {
        $versionOutput = (& $asset --version 2>&1 | Out-String).Trim()
        if ($LASTEXITCODE -eq 0) { $existingVersion = $versionOutput }
        $existingBinaryHash = (Get-FileHash -LiteralPath $asset -Algorithm SHA256).Hash.ToLowerInvariant()
        if (Test-Path $versionFile) {
            foreach ($line in Get-Content -LiteralPath $versionFile) {
                if ($line -match '^binary_sha256=(?<value>[0-9a-fA-F]{64})$') { $manifestBinaryHash = $Matches.value.ToLowerInvariant() }
                if ($line -match '^source_sha256=(?<value>[0-9a-fA-F]{64})$') { $existingSourceFingerprint = $Matches.value.ToLowerInvariant() }
            }
        }
    } catch { $existingVersion = '' }
}
if ($existingVersion -eq ('tf ' + $version) -and $manifestBinaryHash -eq $existingBinaryHash -and $existingSourceFingerprint -eq $sourceFingerprint -and -not $Clean) {
    $manifestText = "version=$version`r`nbinary_sha256=$existingBinaryHash`r`nsource_sha256=$sourceFingerprint`r`n"
    [IO.File]::WriteAllText($versionFile, $manifestText, [Text.Encoding]::ASCII)
    Write-Host ('tf.exe 已是 ' + $existingVersion + ' 且源码指纹一致；跳过 C++ 构建。') -ForegroundColor Green
    return
}

$compiler = $CxxCompiler
if ([string]::IsNullOrWhiteSpace($compiler)) {
    if (Get-Command cl.exe -ErrorAction SilentlyContinue) { $compiler = 'cl' }
    elseif (Get-Command g++.exe -ErrorAction SilentlyContinue) { $compiler = 'g++' }
    else { Fail '未找到 C++17 编译器。请使用 VS Developer PowerShell（cl.exe）或安装 MinGW-w64（g++.exe）。' }
}

$compilerName = [IO.Path]::GetFileName($compiler).ToLowerInvariant()
$kind = if ($compilerName -match '^cl(\.exe)?$') { 'msvc' } elseif ($compilerName -match '^(g\+\+|g\+\+\.exe)$') { 'mingw' } else { 'custom' }
$buildDir = Join-Path $root ('out\tf-' + $kind + '-release')
if ($Clean -and (Test-Path $buildDir)) { Remove-Item $buildDir -Recurse -Force }

Step ('编译 tf ' + $version + '（' + $kind + ' / Ninja）')
$configArgs = @('-S', $tfRoot, '-B', $buildDir, '-G', 'Ninja', '-DCMAKE_BUILD_TYPE=Release', '-DBUILD_TESTING=OFF', '-DTF_ENABLE_TESTING=OFF')
if ($kind -ne 'msvc' -or $compiler -ne 'cl') {
    $configArgs += ('-DCMAKE_CXX_COMPILER=' + $compiler)
}
& $cmake.Source @configArgs
if ($LASTEXITCODE -ne 0) { Fail ('CMake 配置失败，退出码 ' + $LASTEXITCODE) }
& $cmake.Source --build $buildDir --parallel
if ($LASTEXITCODE -ne 0) { Fail ('tf 编译失败，退出码 ' + $LASTEXITCODE) }

$builtExe = Join-Path $buildDir 'tf.exe'
if (-not (Test-Path $builtExe)) { Fail ('构建成功但未找到产物：' + $builtExe) }
$builtVersion = (& $builtExe --version 2>&1 | Out-String).Trim()
if ($LASTEXITCODE -ne 0 -or $builtVersion -ne ('tf ' + $version)) {
    Fail ('新产物版本校验失败，期望 tf ' + $version + '，实际：' + $builtVersion)
}

$assetDir = Split-Path -Parent $asset
if (-not (Test-Path $assetDir)) { New-Item -ItemType Directory -Path $assetDir -Force | Out-Null }
$temp = $asset + '.' + [Guid]::NewGuid().ToString('N') + '.new'
try {
    Copy-Item $builtExe $temp
    $tempVersion = (& $temp --version 2>&1 | Out-String).Trim()
    if ($LASTEXITCODE -ne 0 -or $tempVersion -ne ('tf ' + $version)) { Fail '待安装的 tf.exe 版本复验失败。' }
    if (Test-Path $asset) { [IO.File]::Replace($temp, $asset, $null) }
    else { [IO.File]::Move($temp, $asset) }
    $hash = (Get-FileHash $asset -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText($versionFile, ("version=$version`r`nbinary_sha256=$hash`r`nsource_sha256=$sourceFingerprint`r`n"), [Text.Encoding]::ASCII)
    Write-Host ('已更新 assets\tf.exe：' + $builtVersion + ' / SHA256 ' + $hash) -ForegroundColor Green
}
finally {
    if (Test-Path $temp) { Remove-Item $temp -Force -ErrorAction SilentlyContinue }
}
