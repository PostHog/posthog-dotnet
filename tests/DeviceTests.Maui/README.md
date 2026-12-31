# PostHog.Maui device tests

The platform code (screen capture, masking, dialogs and popup windows, touch and click hooks) only runs inside a
real app, so it can't be unit tested. This MAUI app runs the `[Fact]` tests in this project one at a time against
its own window, through the same entry points `UsePostHog` hooks, with a fake HTTP handler. It prints
`DEVICE-TESTS: PASS|FAIL <test>` lines and `DONE passed=N failed=M`, and exits with 1 when a test failed.

Windows (needs an interactive desktop, because the tests click with the real mouse):

```powershell
tests/DeviceTests.Maui/run-windows.ps1
```

Android (a device or emulator on `adb`, API 26 or later):

```powershell
tests/DeviceTests.Maui/run-android.ps1
```

The runner (`DeviceRunner.cs`) is deliberately small: tests share one window, so they run sequentially, and the
xunit runners can't load test assemblies packed inside an Android app.
