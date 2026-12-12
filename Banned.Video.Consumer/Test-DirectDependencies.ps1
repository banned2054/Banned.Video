#requires -Version 7.4
# 从实际还原清单提取依赖，在独立目录构造第二个框架，不改动原始构建证据。
param([Parameter(Mandatory)][string] $Directory)
$ErrorActionPreference = 'Stop'
$assets = Get-Content "$Directory/app/obj/project.assets.json" -Raw | ConvertFrom-Json -AsHashtable
$entry = 'Banned.Video.Avalonia'
$version = @($assets.libraries.Keys | Where-Object { $_ -like "$entry/*" })[0].Substring($entry.Length + 1)
$root = Join-Path (Split-Path $PSScriptRoot) "artifacts/m7-direct-dependencies/$([Guid]::NewGuid())"
$obj = New-Item -ItemType Directory -Path "$root/app/obj"
$assets.packageFolders = @{ (Join-Path $root packages) = @{} }
$dependencies = @($assets.project.frameworks.Values)[0].dependencies
$assets.project.frameworks['second'] = @{ dependencies = $dependencies.Clone() }
$direct = $assets.project.frameworks['second'].dependencies

function Test-DependencyRejection([string] $Expected) {
    $assets | ConvertTo-Json -Depth 100 | Set-Content "$obj/project.assets.json"
    try {
        & "$PSScriptRoot/Test-Assets.ps1" -Directory $root -Version $version
    } catch {
        if ($_.Exception.Message -cne $Expected) { throw }
        "PASS $Expected"
        return
    }
    throw "Accepted malformed dependency graph in $obj"
}

foreach ($id in 'Banned.Video.Vulkan', 'Banned.Video.FFmpeg', 'Banned.Video.Core', 'Vortice.Vulkan',
                'FFmpeg.AutoGen.Bindings.DynamicallyLinked', 'FFmpeg.AutoGen.Abstractions',
                'DevEnvy.FFmpeg.Binaries', 'DevEnvy.FFmpeg.Binaries.LGPLv3.Runtime.android-arm64') {
    $library = @($assets.libraries.Keys | Where-Object { $_ -like "$id/*" })[0]
    $direct[$id] = @{ target = 'Package'; version = "[$($library.Substring($id.Length + 1))]" }
    Test-DependencyRejection "Unexpected direct dependency $id in second."
    $direct.Remove($id)
}
$direct.Remove($entry)
Test-DependencyRejection "Expected one direct Banned.Video.Avalonia package in second."
$assets.project.frameworks.Remove('second')

# 保留 libraries 中的包及版本，只破坏最后一个目标的传递依赖。
$graph = @($assets.targets.Keys)[-1]
$backend = $assets.targets[$graph]["Banned.Video.Vulkan/$version"].dependencies
$backend.Remove('Vortice.Vulkan')
Test-DependencyRejection "Invalid Vortice.Vulkan dependency in $graph."
$backend['Vortice.Vulkan'] = '3.4.0'
$entryDependencies = $assets.targets[$graph]["$entry/$version"].dependencies
$entryDependencies.Remove('Banned.Video.Vulkan')
Test-DependencyRejection "Missing Vulkan backend dependency in $graph."
$entryDependencies['Banned.Video.Vulkan'] = $version
$entryDependencies.Avalonia = '12.2.1'
Test-DependencyRejection "Invalid Avalonia version range in $graph."
