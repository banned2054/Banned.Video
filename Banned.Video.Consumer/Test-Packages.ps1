#requires -Version 7.4
# 从仓库根运行。各次调用以同一预览版本使用同一批包。
# $version = "0.1.0-m7.$([DateTime]::UtcNow.ToString('yyyyMMddHHmmssfff'))"
# 'Pack','Portable','Windows','NativeAOT' | ForEach-Object { ./Banned.Video.Consumer/Test-Packages.ps1 $_ $version }
# 在当前进程配置 Android workload、ANDROID_HOME、JAVA_HOME 后再运行
# ./Banned.Video.Consumer/Test-Packages.ps1 Android $version
# 发布目录中的 Banned.Video.Consumer.exe --probe <报告路径> 只探测首帧。
# 指定副屏的自检参数为 --selftest <报告路径> <宽>x<高>@<缩放>,<左>,<上>。
[CmdletBinding()]
param(
    [ValidateSet('Pack', 'Portable', 'Windows', 'NativeAOT', 'Android')]
    [string] $Target = 'Pack',
    [string] $PreviewVersion = "0.1.0-m7.$([DateTime]::UtcNow.ToString('yyyyMMddHHmmssfff'))",
    [string] $ThirdPartySource = 'https://api.nuget.org/v3/index.json'
)

$ErrorActionPreference = 'Stop'
if ($PreviewVersion -notmatch '^\d+\.\d+\.\d+-[a-zA-Z0-9.-]+$') { throw 'Expected a prerelease version.' }
$root = Split-Path $PSScriptRoot
$run = Join-Path $root "artifacts/m7/$PreviewVersion"
$feed = Join-Path $run feed
$dir = Join-Path $run $Target
$packages = Join-Path $dir packages
$output = Join-Path $dir output
$source = Join-Path $dir app
$project = Join-Path $source Banned.Video.Consumer.csproj
$log = Join-Path $dir build.log

function Invoke-DotNetBuild {
    "dotnet $args" | Tee-Object -FilePath $log -Append
    & dotnet @args 2>&1 | Tee-Object -FilePath $log -Append
    if ($LASTEXITCODE -ne 0) { throw "dotnet failed ($LASTEXITCODE). See $log" }
}

function Assert-RestoreIsolation([string] $AssetsPath, [string[]] $Sources) {
    $assets = Get-Content -LiteralPath $AssetsPath -Raw | ConvertFrom-Json -AsHashtable
    $folders = @($assets.packageFolders.Keys)
    if ($folders.Count -ne 1 -or [IO.Path]::TrimEndingDirectorySeparator($folders[0]) -ne $packages) {
        throw "Unexpected package folder in $AssetsPath."
    }
    $actual = @($assets.project.restore.sources.Keys)
    if ($actual.Count -ne $Sources.Count -or ($Sources | Where-Object { $_ -notin $actual })) {
        throw "Unexpected restore sources in $AssetsPath. Found $($actual -join ', ')."
    }
}

Write-Host "PreviewVersion=$PreviewVersion Target=$Target"
if (Test-Path -LiteralPath $dir) { throw "Keep previous evidence intact. Choose a new preview version. $dir" }
$null = New-Item -ItemType Directory -Path $dir
# Pack 只还原第三方包。独立消费者额外使用本次生成的预览包源。
if ($ThirdPartySource -notmatch '^https?://') {
    $ThirdPartySource = (Resolve-Path -LiteralPath $ThirdPartySource).ProviderPath
}
$previewSource = $previewMapping = ''
if ($Target -ne 'Pack') {
    $previewSource = '<add key="preview" value="../feed" />'
    $previewMapping = '<packageSource key="preview"><package pattern="Banned.Video.*" /></packageSource>'
}
$config = Join-Path $dir NuGet.Config
@"
<configuration>
  <packageSources>
    <clear />
    $previewSource
    <add key="dependencies" value="$([Security.SecurityElement]::Escape($ThirdPartySource))" />
  </packageSources>
  <fallbackPackageFolders><clear /></fallbackPackageFolders>
  <packageSourceMapping>
    $previewMapping
    <packageSource key="dependencies"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
"@ | Set-Content -LiteralPath $config
$options = @("-p:RestorePackagesPath=$packages", "-p:RestoreConfigFile=$config", '-p:RestoreNoHttpCache=true')
if ($Target -eq 'Pack') {
    foreach ($name in 'Core', 'Vulkan', 'FFmpeg', 'Avalonia') {
        $library = Join-Path $root "Banned.Video.$name/Banned.Video.$name.csproj"
        Invoke-DotNetBuild pack $library -c Release "-p:Version=$PreviewVersion" --artifacts-path $dir -o $feed @options
        Assert-RestoreIsolation "$dir/obj/Banned.Video.$name/project.assets.json" @($ThirdPartySource)
    }

    $vulkan = [IO.Compression.ZipFile]::OpenRead("$feed/Banned.Video.Vulkan.$PreviewVersion.nupkg")
    try {
        $stream = $vulkan.GetEntry('lib/net10.0/Banned.Video.Vulkan.dll').Open()
        $buffer = [IO.MemoryStream]::new()
        try {
            $stream.CopyTo($buffer)
            $buffer.Position = 0
            $pe = [Reflection.PortableExecutable.PEReader]::new($buffer)
            $metadata = [Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
            $data = $pe.GetSectionData($pe.PEHeaders.CorHeader.ResourcesDirectory.RelativeVirtualAddress)
            $resources = @{}
            foreach ($handle in $metadata.ManifestResources) {
                $resource = $metadata.GetManifestResource($handle)
                $resources[$metadata.GetString($resource.Name)] = $resource.Offset
            }
            foreach ($shader in Get-ChildItem "$root/Banned.Video.Vulkan/Shaders/*" -Include *.frag,*.vert) {
                $name = "Banned.Video.Vulkan.Shaders.$($shader.Name).spv"
                if (!$resources.ContainsKey($name)) { throw "Missing $name" }
                $header = [byte[]]$data.GetContent($resources[$name], 8)
                if ([BitConverter]::ToUInt32($header, 4) -ne 0x07230203) { throw "Invalid SPIR-V $name" }
                "$name $([BitConverter]::ToUInt32($header, 0))" | Tee-Object -FilePath $log -Append
            }
        } finally { ${pe}?.Dispose(); $stream.Dispose(); $buffer.Dispose() }
    } finally { $vulkan.Dispose() }
    return
}

if (!(Test-Path "$feed/Banned.Video.Avalonia.$PreviewVersion.nupkg")) { throw "Pack version $PreviewVersion first." }
$null = New-Item -ItemType Directory -Path $source
Copy-Item -Path "$PSScriptRoot/*.cs", "$PSScriptRoot/*.csproj", "$PSScriptRoot/app.manifest",
                "$PSScriptRoot/Utils", "$PSScriptRoot/Presentation" -Destination $source -Recurse
Copy-Item -LiteralPath "$root/Banned.Video.Sandbox/Presentation/Controls/CompositionScene.cs" -Destination "$source/Presentation/Controls"
# 阻断仓库的项目设置，消费者只依赖 NuGet。
'<Project />' | Set-Content "$source/Directory.Build.props"
'<Project />' | Set-Content "$source/Directory.Build.targets"
$options += @("-p:PreviewVersion=$PreviewVersion", "-p:Configuration=Release")
if ($Target -eq 'Android') {
    if (!$env:ANDROID_HOME -or !$env:JAVA_HOME) { throw 'Set ANDROID_HOME and JAVA_HOME.' }
    $options += @('-p:ConsumerPlatform=Android', '-r', 'android-arm64',
                  "-p:AndroidSdkDirectory=$env:ANDROID_HOME", "-p:JavaSdkDirectory=$env:JAVA_HOME")
} elseif ($Target -ne 'Portable') {
    $options += @('-r', 'win-x64')
    if ($Target -eq 'NativeAOT') { $options += '-p:PublishAot=true' }
}

Invoke-DotNetBuild restore $project @options
Assert-RestoreIsolation "$source/obj/project.assets.json" @($ThirdPartySource, $feed)
Invoke-DotNetBuild publish $project @options --no-restore -o $output
& "$PSScriptRoot/Test-Assets.ps1" -Directory $dir -Version $PreviewVersion
