# Builds and runs the device tests in a real WinUI 3 window. Needs an interactive desktop: the tests move the mouse.
$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'DeviceTests.Maui.csproj'
dotnet build $project -c Release -nologo -v q
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$exe = Get-ChildItem (Join-Path $PSScriptRoot '..\..\build\bin\DeviceTests.Maui\Release') -Recurse -Filter DeviceTests.Maui.exe | Select-Object -First 1
$env:DEVICE_TESTS_RESULTS = Join-Path ([IO.Path]::GetTempPath()) 'posthog-maui-device-tests.txt'
Remove-Item $env:DEVICE_TESTS_RESULTS -ErrorAction SilentlyContinue
$app = Start-Process $exe.FullName -PassThru
if (-not $app.WaitForExit(300000)) { Stop-Process -Id $app.Id; throw 'device tests timed out' }
Get-Content $env:DEVICE_TESTS_RESULTS
exit $app.ExitCode
