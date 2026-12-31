# Builds, installs and runs the device tests on the connected device or emulator (adb on PATH, API 26+).
$project = Join-Path $PSScriptRoot 'DeviceTests.Maui.csproj'
$package = 'com.posthog.maui.devicetests'
# Debug: a Release Android build (trimming, AOT) takes several times longer and tests nothing more here.
dotnet build $project -c Debug -p:DeviceTestsTargetFramework=net10.0-android -p:EmbedAssembliesIntoApk=true -t:Install -nologo -v q
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
adb logcat -c
# Not monkey: it exits without launching on emulators that have no physical system keys.
$activity = (adb shell cmd package resolve-activity --brief -a android.intent.action.MAIN -c android.intent.category.LAUNCHER $package | Select-Object -Last 1).Trim()
adb shell am start -n $activity 2>&1 | Out-Null
$deadline = (Get-Date).AddMinutes(5)
do {
    Start-Sleep -Seconds 3
    $lines = adb logcat -d -s DEVICE-TESTS:I | Select-String 'DEVICE-TESTS'
} until (($lines -match 'DONE') -or (Get-Date) -gt $deadline)
$lines | ForEach-Object { $_.Line -replace '^.*DEVICE-TESTS:\s*', '' }
if (-not ($lines -match 'DONE passed=\d+ failed=0')) { exit 1 }
