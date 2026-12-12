#requires -Version 7.4
param([Parameter(Mandatory)][string] $Directory, [Parameter(Mandatory)][string] $Version)
$ErrorActionPreference = 'Stop'
$Directory = [IO.Path]::TrimEndingDirectorySeparator((Resolve-Path -LiteralPath $Directory).ProviderPath)
$target = Split-Path $Directory -Leaf
$output = Join-Path $Directory output
$assets = Get-Content "$Directory/app/obj/project.assets.json" -Raw | ConvertFrom-Json -AsHashtable
if ($assets.packageFolders.Count -ne 1 -or
    [IO.Path]::TrimEndingDirectorySeparator([string]@($assets.packageFolders.Keys)[0]) -ne (Join-Path $Directory packages)) {
    throw 'Restore used a non-isolated package folder.'
}
foreach ($library in $assets.libraries.Values) {
    if ($library.type -eq 'project') { throw "Project dependency $($library.path)" }
}
if (!$assets.project.frameworks.Count) { throw 'No target frameworks in project.assets.json.' }
foreach ($framework in $assets.project.frameworks.GetEnumerator()) {
    $direct = $framework.Value.dependencies
    $entry = @($direct.Keys | Where-Object { $_ -eq 'Banned.Video.Avalonia' })
    if ($entry.Count -ne 1 -or $direct[$entry[0]].target -ne 'Package') {
        throw "Expected one direct Banned.Video.Avalonia package in $($framework.Key)."
    }
    foreach ($id in $direct.Keys) {
        if ($id -ne 'Banned.Video.Avalonia' -and
            $id -match '^(Banned\.Video\.|Vortice\.Vulkan$|FFmpeg\.AutoGen(?:\.|$)|DevEnvy\.FFmpeg(?:\.|$))') {
            throw "Unexpected direct dependency $id in $($framework.Key)."
        }
    }
}
foreach ($name in 'Core', 'Avalonia', 'Vulkan', 'FFmpeg') {
    if (!$assets.libraries["Banned.Video.$name/$Version"]) { throw "Missing $name $Version" }
}
if (!$assets.targets.Count) { throw 'No restore targets in project.assets.json.' }
foreach ($graph in $assets.targets.GetEnumerator()) {
    $entryDependencies = $graph.Value["Banned.Video.Avalonia/$Version"].dependencies
    if ($entryDependencies.'Banned.Video.Vulkan' -ne $Version) { throw "Missing Vulkan backend dependency in $($graph.Key)." }
    if ($graph.Value["Banned.Video.Vulkan/$Version"].dependencies.'Vortice.Vulkan' -ne '3.4.0') {
        throw "Invalid Vortice.Vulkan dependency in $($graph.Key)."
    }
    if ($entryDependencies.Avalonia -ne '[12.2.1, 13.0.0)') { throw "Invalid Avalonia version range in $($graph.Key)." }
}
$expected = 'Avalonia/12.2.1', 'Vortice.Vulkan/3.4.0',
            'FFmpeg.AutoGen.Bindings.DynamicallyLinked/9.0.1.1', 'FFmpeg.AutoGen.Abstractions/9.0.1.1',
            'DevEnvy.FFmpeg.Binaries/9.0.2.1800', 'DevEnvy.FFmpeg.Binaries.LGPLv3.Runtime.win-x64/9.0.2.1800',
            'DevEnvy.FFmpeg.Binaries.LGPLv3.Runtime.android-arm64/9.0.2.1800'
foreach ($name in $expected) {
    if (!$assets.libraries[$name]) { throw "Missing $name" }
}
$assets.libraries.Keys | Sort-Object | Set-Content "$Directory/packages.txt"
# 先检查原生包自身的声明，再逐份核对实际交付的文件，避免两个 RID 混用。
$noticeHashes = @{}
foreach ($rid in 'win-x64', 'android-arm64') {
    $runtime = "devenvy.ffmpeg.binaries.lgplv3.runtime.$rid"
    $noticePath = "$Directory/packages/$runtime/9.0.2.1800/THIRD-PARTY-NOTICES.txt"
    $notice = Get-Content $noticePath -Raw
    foreach ($marker in "$rid-lgplv3", '--- COPYING.LGPLv3 ---', '--- COPYING.GPLv3 ---',
                        'ffmpeg-9.0.2-sources.tar.gz', '--enable-shared', '--disable-gpl', '--disable-nonfree') {
        if (!$notice.Contains($marker)) { throw "Missing $marker in $noticePath" }
    }
    $noticeHashes[$rid] = (Get-FileHash $noticePath).Hash
}
$packages = Get-ChildItem "$Directory/packages" -Recurse -Filter *.nupkg
$files = Get-ChildItem $output -Recurse -File
$files | Select-Object FullName, Length | Export-Csv "$Directory/output.csv"
$summary = [ordered]@{
    Target = $target
    Version = $Version
    Packages = $packages.Count
    RestoredNupkgBytes = ($packages | Measure-Object Length -Sum).Sum
    PublishedBytes = ($files | Measure-Object Length -Sum).Sum
    SymbolsBytes = ($files | Where-Object Extension -EQ '.pdb' | Measure-Object Length -Sum).Sum
}
if ($target -eq 'Android') {
    $apk = @($files | Where-Object Name -Like '*-Signed.apk')
    if ($apk.Count -ne 1) { throw 'Expected one signed APK.' }
    $summary.ApkBytes = $apk[0].Length
    $runtime = 'devenvy.ffmpeg.binaries.lgplv3.runtime.android-arm64'
    $package = "$Directory/packages/$runtime/9.0.2.1800/$runtime.9.0.2.1800.nupkg"
    & "$PSScriptRoot/Test-AndroidAssets.ps1" -Apk $apk[0].FullName -NoticeHash $noticeHashes['android-arm64'] -RuntimePackage $package
} else {
    $dlls = 'avcodec-63', 'avdevice-63', 'avfilter-12', 'avformat-63', 'avutil-61', 'swresample-7', 'swscale-10'
    foreach ($name in $dlls) {
        $copies = @($files | Where-Object Name -EQ "$name.dll")
        if ($copies.Count -ne 1) { throw "Missing or duplicate $name.dll" }
    }
    if (!(Get-Item "$output/Notices/FFmpeg.txt").Length) { throw 'Missing FFmpeg.txt' }
    foreach ($rid in $noticeHashes.Keys) {
        if ($target -ne 'Portable' -and $rid -ne 'win-x64') { continue }
        $native = if ($target -eq 'Portable') { "$output/runtimes/$rid/native" } else { $output }
        $hash = (Get-FileHash -LiteralPath "$native/FFmpeg-THIRD-PARTY-NOTICES.txt").Hash
        if ($hash -ne $noticeHashes[$rid]) { throw "Incorrect notice for $rid" }
    }
    if ($files | Where-Object Name -Match 'shaderc|glslc') { throw 'Unexpected shader toolchain dependency.' }
    if ($target -ne 'Portable' -and ($files | Where-Object Extension -In '.so', '.dylib')) {
        throw 'Unexpected non-Windows assets in the RID-specific output.'
    }
}
$summary | ConvertTo-Json | Tee-Object -FilePath "$Directory/summary.json"
