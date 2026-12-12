#requires -Version 7.4
# 传入 Test-Packages.ps1 生成的 Android 目录。只修改隔离副本，要求在验签之前准确指出每个错库。
param([Parameter(Mandatory)][string] $Directory)
$ErrorActionPreference = 'Stop'
$Directory = (Resolve-Path -LiteralPath $Directory).ProviderPath
$runtime = 'devenvy.ffmpeg.binaries.lgplv3.runtime.android-arm64'
$package = "$Directory/packages/$runtime/9.0.2.1800"
$checks = @{
    RuntimePackage = "$package/$runtime.9.0.2.1800.nupkg"
    NoticeHash = (Get-FileHash -LiteralPath "$package/THIRD-PARTY-NOTICES.txt").Hash
}
$apks = @(Get-ChildItem -LiteralPath "$Directory/output" -Filter '*-Signed.apk' -File)
if ($apks.Count -ne 1) { throw 'Expected one signed APK.' }
$original = $apks[0].FullName
$root = Join-Path (Split-Path $PSScriptRoot) "artifacts/m7-library-swap/$([Guid]::NewGuid())"
$validator = "$PSScriptRoot/Test-AndroidAssets.ps1"

function Test-LibraryPermutation([string] $Case, [string[]] $Names) {
    $output = New-Item -ItemType Directory -Path "$root/$Case/output"
    $copy = (Copy-Item -LiteralPath $original -Destination $output.FullName -PassThru).FullName
    if (!$Names) {
        # 在副本目录用相对路径跑正常对照，覆盖 PowerShell 位置与进程工作目录不同的情况。
        Push-Location -LiteralPath $output.FullName
        try {
            $relativePackage = Resolve-Path -LiteralPath $checks.RuntimePackage -Relative
            & $validator -Apk "./$($apks[0].Name)" -RuntimePackage $relativePackage -NoticeHash $checks.NoticeHash
        } finally { Pop-Location }
        return
    }

    $source = [IO.Compression.ZipFile]::OpenRead($original)
    try {
        $target = [IO.Compression.ZipFile]::Open($copy, [IO.Compression.ZipArchiveMode]::Update)
        try {
            for ($i = 0; $i -lt $Names.Count; $i++) {
                $from = $Names[($i + 1) % $Names.Count]
                $to = $Names[$i]
                $inputStream = $source.GetEntry("lib/arm64-v8a/lib$from.so").Open()
                try {
                    $outputStream = $target.GetEntry("lib/arm64-v8a/lib$to.so").Open()
                    try {
                        $outputStream.SetLength(0)
                        $inputStream.CopyTo($outputStream)
                    } finally { $outputStream.Dispose() }
                } finally { $inputStream.Dispose() }
            }
        } finally { $target.Dispose() }
    } finally { $source.Dispose() }

    $expected = $Names | ForEach-Object { "lib$_.so" }
    try {
        & $validator -Apk $copy @checks
    } catch {
        if ($_.Exception.Message -cne "FFmpeg SHA-256 mismatch: $($expected -join ', ')") { throw }
        "$Case PASS $($_.Exception.Message)"
        return
    }
    throw "Accepted incorrect libraries in $copy"
}

Test-LibraryPermutation 'Control' @()
Test-LibraryPermutation 'Swap' @('swresample', 'swscale')
Test-LibraryPermutation 'Rotate' @('avcodec', 'avformat', 'avutil', 'avdevice', 'avfilter', 'swresample', 'swscale')
Test-LibraryPermutation 'CppSwap' @('swscale', 'c++_shared')
