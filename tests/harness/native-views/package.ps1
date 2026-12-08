$ErrorActionPreference = 'Stop'
$bench = Join-Path $env:RUNNER_TEMP 'launch-bench'
if (!(Test-Path "$bench/evidence/api-success.json")) { throw 'Missing host launch evidence.' }
$source = (Resolve-Path api-source).Path
& "$source/tools/release-framework-dependent.ps1" -NoRootCopy
$api = Get-ChildItem "$source/artifacts/release" -Recurse -Filter RetroBat.Api.exe | Select-Object -First 1
if (!$api) { throw 'Missing published API.' }

$package = "$bench/package"
$plugin = "$package/plugins/APIExpose"
$es = "$package/emulationstation"
$notices = "$package/notices"
New-Item -ItemType Directory -Force -Path $plugin,$es,"$notices/APIExpose","$notices/EmulationStation" | Out-Null
Copy-Item $api.FullName $plugin
$fixture = "$bench/host/plugins/Bench"
Copy-Item "$source/appsettings.json" $fixture
Push-Location $fixture
try {
    & "$plugin/RetroBat.Api.exe" --self-test
    if ($LASTEXITCODE -ne 0) { throw 'Packaged API self-test failed.' }
} finally { Pop-Location }

Copy-Item "$source/*LICENSE*.md","$source/NOTICE.md" "$notices/APIExpose/"
Get-ChildItem "$bench/frontend-build" -Recurse -File -Filter 'LICENSE*' | Copy-Item -Destination "$notices/EmulationStation/"
foreach ($file in 'emulationstation.exe','emulatorLauncher.exe','EmulatorLauncher.Common.dll','emulatorLauncher.session-v1.sha256') {
    Copy-Item "$bench/host/emulationstation/$file" $es
}
if ((Get-FileHash "$es/emulatorLauncher.exe").Hash -ne (Get-Content "$es/emulatorLauncher.session-v1.sha256" -Raw).Trim()) {
    throw 'Unexpected launcher digest.'
}
$carbon = "$es/.emulationstation/themes/es-theme-carbon"
New-Item -ItemType Directory -Force -Path $carbon | Out-Null
Copy-Item "$source/theme-overlays/es-theme-carbon/nelfeplay" $carbon -Recurse
Copy-Item "$source/docs/carbon-nelfeplay.md" $package
Copy-Item "$source/docs/native-presentation.md","$source/docs/native-multiplayer-launch.md" $package
$files = @(Get-ChildItem $package -File -Recurse | ForEach-Object {
    [ordered]@{ path = [IO.Path]::GetRelativePath($package, $_.FullName); sha256 = (Get-FileHash $_.FullName).Hash.ToLowerInvariant() }
})
[ordered]@{ retrobat = '8.4.1'; apiCommit = $env:GITHUB_SHA; esBuildRun = $env:ES_RUN; launcherBuildRun = $env:LAUNCHER_RUN;
    validationRun = $env:GITHUB_RUN_ID; files = $files } | ConvertTo-Json -Depth 4 | Set-Content -Encoding utf8 "$package/BUILD-INFO.json"
