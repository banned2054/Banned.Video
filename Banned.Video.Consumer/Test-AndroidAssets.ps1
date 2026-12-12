#requires -Version 7.4
param(
    [Parameter(Mandatory)][string] $Apk,
    [Parameter(Mandatory)][string] $NoticeHash,
    [Parameter(Mandatory)][string] $RuntimePackage
)
$ErrorActionPreference = 'Stop'
# ZipFile 按进程工作目录解析相对路径，先按调用方的 PowerShell 位置解析两个输入。
$Apk = (Resolve-Path -LiteralPath $Apk).ProviderPath
$RuntimePackage = (Resolve-Path -LiteralPath $RuntimePackage).ProviderPath

function Get-EntryHash([IO.Compression.ZipArchive] $Archive, [string] $Path) {
    $entry = $Archive.GetEntry($Path)
    if (!$entry.Length) { throw "Missing or empty entry: $Path" }
    $stream = $entry.Open()
    try { (Get-FileHash -Algorithm SHA256 -InputStream $stream).Hash } finally { $stream.Dispose() }
}

# ELF64 little-endian。动态段字符串表使用虚拟地址，按对应 PT_LOAD 映射回文件偏移。
function Read-Arm64Library([IO.Compression.ZipArchiveEntry] $Entry) {
    $stream = $Entry.Open()
    $memory = [IO.MemoryStream]::new()
    try { $stream.CopyTo($memory) } finally { $stream.Dispose() }
    $bytes = $memory.GetBuffer()
    $memory.Dispose()
    if ([BitConverter]::ToUInt32($bytes, 0) -ne 0x464C457F -or $bytes[4] -ne 2 -or
        $bytes[5] -ne 1 -or [BitConverter]::ToUInt16($bytes, 18) -ne 183) {
        throw "Expected ELF64 AArch64: $Entry"
    }
    $table = [BitConverter]::ToUInt64($bytes, 32)
    $stride = [BitConverter]::ToUInt16($bytes, 54)
    $count = [BitConverter]::ToUInt16($bytes, 56)
    $dynamic = $null
    $loads = foreach ($index in 0..($count - 1)) {
        $p = $table + $stride * $index
        $type = [BitConverter]::ToUInt32($bytes, $p)
        $segment = [pscustomobject]@{
            Offset = [BitConverter]::ToUInt64($bytes, $p + 8)
            Address = [BitConverter]::ToUInt64($bytes, $p + 16)
            Size = [BitConverter]::ToUInt64($bytes, $p + 32)
            Align = [BitConverter]::ToUInt64($bytes, $p + 48)
        }
        if ($type -eq 1) { $segment }
        if ($type -eq 2) { $dynamic = $segment }
    }
    if (!$dynamic -or !$loads) { throw "Missing PT_DYNAMIC or PT_LOAD: $Entry" }

    $aligned = $true
    foreach ($load in $loads) {
        if ($load.Align -lt 16384 -or ($load.Offset % 16384) -ne ($load.Address % 16384)) { $aligned = $false }
    }
    $strings = $null
    $stringSize = 0
    $references = for ($offset = $dynamic.Offset; $offset -lt $dynamic.Offset + $dynamic.Size; $offset += 16) {
        $tag = [BitConverter]::ToUInt64($bytes, $offset)
        if ($tag -eq 0) { break }
        $value = [BitConverter]::ToUInt64($bytes, $offset + 8)
        if ($tag -eq 5) { $strings = $value }
        if ($tag -eq 10) { $stringSize = $value }
        if ($tag -eq 1) { $value }
    }

    $map = $loads | Where-Object { $_.Address -le $strings -and $_.Address + $_.Size -gt $strings }
    if (!$map -or !$strings) { throw "Missing DT_STRTAB: $Entry" }
    # 文件探测不加载设备库，单独核对其动态字符串表中的 ABI 和入口标记。
    if ($Entry.Name -ceq 'libavdevice.so') {
        $offset = [int]($map.Offset + ($strings - $map.Address))
        if (!$stringSize -or $offset + $stringSize -gt $Entry.Length) { throw "Invalid DT_STRSZ: $Entry" }
        $names = [Text.Encoding]::ASCII.GetString($bytes, $offset, $stringSize).Split([char]0)
        foreach ($marker in 'LIBAVDEVICE_63', 'avdevice_version', 'avdevice_license', 'avdevice_configuration') {
            if ($names -cnotcontains $marker) { throw "Missing $marker in $Entry" }
        }
    }
    $needed = foreach ($reference in $references) {
        $start = [int]($map.Offset + ($strings - $map.Address) + $reference)
        $end = [Array]::IndexOf($bytes, [byte]0, $start)
        [Text.Encoding]::ASCII.GetString($bytes, $start, ($end - $start))
    }

    [pscustomobject]@{
        Name = $Entry.Name
        Bytes = $Entry.Length
        MinLoadAlignment = ($loads | Measure-Object Align -Minimum).Minimum
        Aligned16K = $aligned
        Needed = @($needed)
    }
}

$tools = Get-ChildItem "$env:ANDROID_HOME/build-tools" -Directory | Where-Object Name -Match '^\d+\.\d+\.\d+$' |
    Sort-Object { [Version]$_.Name } -Descending | Select-Object -First 1
$zip = [IO.Compression.ZipFile]::OpenRead($Apk)
try {
    $files = $zip.Entries | Where-Object FullName -Like 'lib/*/*.so'
    if (!$files -or ($files | Where-Object FullName -CNotLike 'lib/arm64-v8a/*')) { throw 'APK must contain only arm64-v8a libraries.' }
    $duplicate = $files | Group-Object Name | Where-Object Count -GT 1
    if ($duplicate) { throw "Duplicate libraries: $($duplicate.Name)" }
    $report = Join-Path (Split-Path (Split-Path $Apk)) 'apk'
    # 直接核对锁定的 nupkg 原始条目，同架构、同依赖的库也不能互换。
    $runtime = [IO.Compression.ZipFile]::OpenRead($RuntimePackage)
    try {
        $hashes = foreach ($name in 'avcodec', 'avformat', 'avutil', 'avdevice', 'avfilter', 'swresample', 'swscale', 'c++_shared') {
            $file = "lib$name.so"
            [pscustomobject]@{
                Library = $file
                PackageSHA256 = Get-EntryHash $runtime "runtimes/android-arm64/native/$file"
                ApkSHA256 = Get-EntryHash $zip "lib/arm64-v8a/$file"
            }
        }
    } finally { $runtime.Dispose() }
    $hashes | ConvertTo-Json | Set-Content "$report.ffmpeg.json"
    $mismatch = $hashes | Where-Object { $_.PackageSHA256 -cne $_.ApkSHA256 }
    if ($mismatch) { throw "FFmpeg SHA-256 mismatch: $($mismatch.Library -join ', ')" }
    $libraries = foreach ($entry in $files) { Read-Arm64Library $entry }
    $libraries | ConvertTo-Json -Depth 4 | Set-Content "$report.elf.json"
    $zip.Entries | Select-Object FullName, Length, CompressedLength | Export-Csv "$report.entries.csv"
    if ($libraries.Name -cnotcontains 'libc++_shared.so') { throw 'Missing libc++_shared.so' }
    # 即使托管端没有显式加载设备库，其他库的 DT_NEEDED 也可能在启动时引入相机栈。
    foreach ($library in $libraries) {
        if ($library.Name -ceq 'libavdevice.so') { continue }
        if ($library.Needed -ccontains 'libavdevice.so' -or $library.Needed -ccontains 'libcamera2ndk.so') {
            throw "Unexpected device dependency in $($library.Name): $($library.Needed)"
        }
    }
    foreach ($assembly in 'Banned.Video.Consumer', 'Banned.Video.Avalonia', 'Banned.Video.Vulkan', 'Banned.Video.Core',
                          'Banned.Video.FFmpeg', 'FFmpeg.AutoGen.Abstractions', 'FFmpeg.AutoGen.Bindings.DynamicallyLinked') {
        if ($libraries.Name -cnotcontains "libaot-$assembly.dll.so") { throw "Missing Mono AOT image for $assembly" }
    }
    foreach ($notice in 'FFmpeg.txt', 'FFmpeg-THIRD-PARTY-NOTICES.txt') {
        if (!$zip.GetEntry("assets/Notices/$notice").Length) { throw "Missing $notice" }
    }
    if ((Get-EntryHash $zip 'assets/Notices/FFmpeg-THIRD-PARTY-NOTICES.txt') -ne $NoticeHash) { throw 'Incorrect Android notice' }
    $system = 'libandroid.so', 'libc.so', 'libcamera2ndk.so', 'libdl.so', 'libEGL.so', 'libGLESv2.so', 'libGLESv3.so', 'libjnigraphics.so',
              'liblog.so', 'libm.so', 'libmediandk.so', 'libOpenSLES.so', 'libvulkan.so', 'libz.so'
    $missing = $libraries.Needed | Sort-Object -Unique | Where-Object { $_ -and $_ -cnotin $libraries.Name -and $_ -cnotin $system }
    $bad = $libraries | Where-Object { !$_.Aligned16K }
    & "$tools/zipalign.exe" -c -P 16 4 $Apk
    if ($LASTEXITCODE -ne 0) { throw "ZIP alignment failed: $Apk" }
    & "$tools/aapt2.exe" dump badging $Apk | Set-Content "$report.manifest.txt"
    if ($LASTEXITCODE -ne 0) { throw "Cannot inspect APK manifest: $Apk" }
    & "$env:JAVA_HOME/bin/java.exe" -jar "$tools/lib/apksigner.jar" verify --verbose $Apk | Set-Content "$report.signature.txt"
    if ($LASTEXITCODE -ne 0) { throw "APK signature check failed: $Apk" }
    if ($missing) { throw "Unresolved DT_NEEDED: $missing" }
    if ($bad) { throw "Unaligned PT_LOAD: $($bad.Name)" }
    "APK=$Apk ELF=$($libraries.Count) ABI=arm64-v8a Align16K=PASS RuntimeSHA256=$($hashes.Count)/8"
} finally { $zip.Dispose() }
