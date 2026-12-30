# Bug Audit Findings (0.1.31-beta, `aefd4ff` / `f5f9c71`)

Read-only audit of all **77 production source files** by three parallel Helium (`Gemini Helium (High)`) subagents, with top High-severity items spot-checked directly in source.

> **Verification scope**: No builds, tests, or edits to `app/` were run on `OBELISK` due to the active build hold. Every bug is classified by confidence: **Confirmed** (exact code trace) or **Plausible** (depends on device/state).

## Summary

| Area | Files Read | High | Medium | Low | Total |
|---|---:|---:|---:|---:|---:|
| Device Protocols & Saving | 28 | 4 | 6 | 4 | 14 |
| UI Device Pages & Async Races | 19 | 3 | 10 | 8 | 21 |
| Core App, Scan, Storage & Window | 30 | 4 | 10 | 9 | 23 |
| **Total** | **77** | **11** | **26** | **21** | **58** |

**Safety checks passed (no violations found):**
- `Report.Reads` and `Report.GetOrSet` (`app/Report.cs:117-122`): all read-only; `GetOrSet` enforces `parameters.Length > 0 && parameters[0] == 0`.
- Factory profiles (`>= 0x0100`), G9x pages 0 to 1 / 17+, G600 `F0`, G300 `F0` to `F2`, A30 `0x0100 fn 4` / `F0` / `F1`, Centurion `0x010A`, direct drive `0xFFFD` / `0x8123` / `F8`, and `RacingGear.FirmwareIds` are never written.
- G29 range is clamped to 40 to 900 degrees in both `WheelSettings` and `WheelProtocol.SetRange`.

---

## High Severity (11)

| ID | Area | Confidence | Location | Trigger & Consequence | Minimal Fix |
|---|---|---|---|---|---|
| B-01 | Protocol | Confirmed | `app/MouseProtocol.cs:584`, `637` | Format 5/6 to 8 mouse saved with `EachLed` (or unsupported cluster effect): `WriteRgbLight` skips writing records, yet `built[LightFlagsAt] = 0` runs unconditionally (and slot 0 to 1 copy is skipped), making the mouse read the wrong slot and potentially go dark. | Return `bool` from `WriteRgbLight`; clear `LightFlagsAt` only when `true`. |
| B-02 | Protocol | Confirmed | `app/Macros.cs:131`, `141` | Corrupted macro with a jump-only cycle (`0x60`): `continue;` skips `steps.Add(step)`, so `while (steps.Count < MaxSteps)` loops forever at 100% CPU on the device queue. | Track visited `(sector, offset)` in a `HashSet<int>` or cap hop count. |
| B-03 | Protocol | Confirmed | `app/A30.cs:294`, `297`, `303` | `A30Protocol.Write` guards `Volume`/`Mode >= 0` but omits `>= 0` on `want.Mix`, `want.Sidetone[m]`, and `want.NoiseGate[m]`. A race passing `-1` casts `(byte)-1 = 0xFF` (255). | Add `>= 0` guards on `Mix`, `Sidetone`, and `NoiseGate`. |
| B-04 | Protocol | Plausible | `app/MouseProtocol.cs:847` | `FreeSectors` parses directory sector `0x0000` without calling `Valid(directory)` (unlike `G9xMacros.FreePages`). A damaged directory can let `WriteMacros` overwrite an active profile sector. | Guard with `if (!Valid(directory)) throw new RefusedException(...)`. |
| B-05 | UI Race | Confirmed | `app/KeyboardPage.cs:892`, `943`, `1019` | `sending = true` is set before `RunOnDevice`; `finally { sending = false; }` is only inside `work`, and `failed` is empty. If opening the connection fails, Screen/live effects permanently stop until restart. | Reset `sending = false` inside the `failed` callback. |
| B-06 | UI Race | Confirmed | `app/KeyboardPage.cs:3122` | Same pattern in `Watch()`: `watching = true` stays stuck forever if connection open fails, permanently disabling idle dimming and re-claiming. | Reset `watching = false` inside the `failed` callback. |
| B-07 | UI Race | Confirmed | `app/OtherDevicePage.cs:892` | `Interlocked.Increment(ref loadsQueued)` before `RunOnDevice`, decrement only inside `work`, no `failed` callback. Connection open failure permanently breaks `Opened()` reloads. | Decrement `loadsQueued` safely across both `work` and `failed` (avoid double decrement). |
| B-08 | Core | Confirmed | `app/Program.cs:1094`, `app/Settings.cs:9`, `20` | `--demo` assigns `Settings.Location = own("settings.txt")`, running `Settings`' static ctor first: `Locate()` -> `Writable()` opens/creates real `settings.txt` next to the exe (or `%LOCALAPPDATA%\GLite`). | Resolve `Settings.Location` lazily or pass path to `Settings.Init(path)`. |
| B-09 | Core | Confirmed | `app/Program.cs:324`, `341`, `355` | `ShowSettings`, `ShowLogs`, and `ShowUpdatePage` hide device pages without calling `((IPage)shown).Hidden()` or clearing `shown = null`. Timers/polling stay active and returning to the same device skips `Shown()`. | Call `ShowPage(null)` at the start of all three methods. |
| B-10 | Core | Confirmed | `app/Program.cs:80`, `1040`, `1053` | `FormClosed` (`WindowsShutDown`) and `Quit()` call `HandBack` -> `HidePanel()` -> unconditional `BeginInvoke(WindowHelpers.Trim)`. Throws if handle is gone or triggers GC/EmptyWorkingSet during shutdown. | Skip `Trim` in `HandBack`; guard `BeginInvoke` on `IsHandleCreated && !IsDisposed`. |
| B-11 | Core | Confirmed | `app/Devices.cs:719-745` | `DeviceWatcher.Listen` pins ThreadPool workers with blocking `stream.Read` (cross-ref `P-02`) and `Dispose()` lacks `CancelIoEx`, leaving reader threads stuck until next report/unplug. | Switch to `ReadAsync` with `CancellationToken` (or `CancelIoEx` on dispose). |

---

## Medium Severity (26)

### Protocols & Saving (6)
- **B-12 | Confirmed | `app/Centurion.cs:48`**: `ReadFrame` calls `pending.Wait(ms)` and clears `pending = null` after. Unplug throws `AggregateException` instead of `IOException` and leaves `pending` pointing at the faulted task.
- **B-13 | Confirmed | `app/MouseProtocol.cs:1110`**: `FactoryLightOf` reads 16 bytes at `0xEF` (`0xEF..0xFE`), 1 byte past a 254-byte (`0xFE`) format 5 sector. Read from `0xEE` and slice from offset `1`.
- **B-14 | Confirmed | `app/HeadsetProtocol.cs:299`**: `ReadLights` truncates 16-bit effect id to `byte` and calls `MouseProtocol.Decode`, losing Wave (`0x04`) and risking misdecoding unknown `0x01xx` ids.
- **B-15 | Plausible | `app/KeyBindings.cs:292`**: `StoreKeys` allows `keysWere == null` at line 258, but `keys.Concat(keysWere)` throws `ArgumentNullException` when `!stays` (macro file moved).
- **B-16 | Confirmed | `app/DirectDrive.cs:213`**: `DirectDriveProtocol.Read` takes `answer.Take(item.Length)` without verifying `answer.Length >= item.Length`, risking `IndexOutOfRangeException` in `Decode`/`Encode`.
- **B-17 | Confirmed | `app/G9x.cs:518`**: `G9xRegisters.Build` unconditionally rewrites `page[ColorAt]` from live register `0x57`, losing up to 1 per channel from round-trip rounding and potentially overwriting stored color.

### UI Pages & Async Races (10)
- **B-18 | Confirmed | `app/MousePage.cs:1786`**: `StartSpy` sets `spying = true` with no `failed` callback; failure disables button spying permanently for the session.
- **B-19 | Confirmed | `app/MousePage.cs:1323`**: `SwitchProfile` clears `saving`, `lightSet`, `dirty`, and calls `DropPreset()` before `RunOnDevice` succeeds; failed/taken switch wipes unsaved edits.
- **B-20 | Confirmed | `app/MousePage.cs:659`, `675`, `690`, `692`**: `ApplyPreset` dereferences `state.Writable` / `state.Savable` without guarding `state != null` (throws `NullReferenceException` if picked during initial load).
- **B-21 | Confirmed | `app/HeadsetPage.cs:398`**: `ApplyPreset` indexes `state.Zones[zone]` without checking `state != null && state.Zones != null`.
- **B-22 | Confirmed | `app/HeadsetPage.cs:359`**: `Dispose` omits `debounce.Dispose()`, so timer can invoke `Send()` after disposal.
- **B-23 | Confirmed | `app/LightPage.cs:302`, `338`**: `TryEffect` sets `trying = true` with no `failed` callback; `Dispose` does not call `EndTrying()`, leaving software control held on close/quit.
- **B-24 | Confirmed | `app/MousePage.cs:1420`, `2169`**: Worker lambdas in `Send`/`Load` read/write UI fields `state` and `lightSet` concurrently with the UI thread.
- **B-25 | Confirmed | `app/KeyboardPage.cs:2500-2504`**: `SaveProfile` gates `storedKeyActions` on `running == keysSector`, but not `storedMacros` or `TakePlaces` (can overwrite a newly switched M-slot's macro pointers).
- **B-26 | Confirmed | `app/MicPage.cs:215`, `252`, `396`**: Hardware `GainField` event overwrites `settings.Gain` and `gainValue.Text` during slider drag, causing `SendGain` to send the hardware value instead of the dragged value.
- **B-27 | Confirmed | `app/OtherDevicePage.cs:747`, `940`, `950`**: `pageShown` only clears in `Hidden()`, not `OnVisibleChanged`, keeping `BacklightPicture`'s 40 ms timer and `KeyPresses` hook alive while hidden.

### Core App, Storage & Window (10)
- **B-28 | Confirmed | `app/Program.cs:399`, `416`, `469`, `484`, `501`, `506`, `511`, `833`, `923`, `928`, `933`**: Background `Task.Run` / `DeviceWatcher` callbacks call `BeginInvoke` without `IsHandleCreated && !IsDisposed` checks or catching `InvalidOperationException`/`ObjectDisposedException`.
- **B-29 | Confirmed | `app/LiveEffects.cs:494-521`, `619-623`**: `AudioLoopback` ctor never releases `enumerator` or `device` COM RCWs; throwing mid-ctor leaks `client`/`capture` until finalization.
- **B-30 | Confirmed | `app/Program.cs:678-682`**: `MainWindow.RefreshIcons()` replaces `Icon = Logo.MakeIcon(bigPixels)` without calling `DestroyIcon(old.Handle)` or `old.Dispose()`, leaking an `HICON` on every DPI change.
- **B-31 | Confirmed | `app/Controls.cs:785`**: `Dropdown` `menu.Closed` calls `BeginInvoke((Action)menu.Dispose)` without guarding `IsHandleCreated && !IsDisposed`.
- **B-32 | Confirmed | `app/Screen.cs:521-556`**: `ScreenPreview` omits `OnMouseCaptureChanged`, left-button checks in `OnMouseMove`/`OnMouseUp`, and `picture.Width/Height > 0` division guards.
- **B-33 | Confirmed | `app/Controls.cs:1233`, `1298`**: `ScrollPanel` omits `OnMouseCaptureChanged` to call `bar.MouseUp()` and `ThinBar.MouseMove` skips left-button check.
- **B-34 | Confirmed | `app/Devices.cs:816`, `834`**: `ScanProbe.Send` and `Register` match `0x8F` error replies without checking `reply[4] == message[3]` (or `register`), so stale errors can abort the active call.
- **B-35 | Plausible | `app/Services.cs:209`**: When elevated `--services` times out after 90 s, `Change` still disables HKCU startup entries and kills processes while the helper runs.
- **B-36 | Plausible | `app/Services.cs:350`, `412`**: `ServicesBox` checks `IsHandleCreated`/`IsDisposed` on worker thread before `BeginInvoke` (TOCTOU); `reading`/`busy` are non-volatile.
- **B-37 | Plausible | `app/Updater.cs:181-191`**: `Elevated()` writes fixed `%TEMP%\GLite-update.exe`, leaves it on cancel/fail, skips `process == null` check, and doesn't dispose `process`.

---

## Low Severity (21)

### Protocols (4)
- **B-38 | Confirmed | `app/G600.cs:158`, `app/G9x.cs:523`**: No `Bindings.HasLeft` guard at the protocol layer (only `MousePage.cs:655` checks presets).
- **B-39 | Confirmed | `app/A50X.cs:109`**: Root lookup loop catches `NotSupportedException` only, not unexpected `HidppError`.
- **B-40 | Confirmed | `app/Hidpp.cs:160`, `237`, `app/Centurion.cs:48`**: `ReadAsync` byte count (`done.Result`) is discarded, leaving stale trailing bytes on short reads.
- **B-41 | Confirmed | `app/G9x.cs:565`**: `StorePage` rollback rewrites 512 bytes of `0xFF` even when `wasEmpty` is true.

### UI Pages (8)
- **B-42 | Confirmed | `app/KeyboardPage.cs:2913`**: `LoadLive` reads non-volatile `previewSequence` on worker thread and omits `claimed = true` after `ClaimLights`.
- **B-43 | Confirmed | `app/G510Page.cs:381`, `405`**: `Load` writes snapshotted `bank = lit` in `done` unconditionally, reverting M2/M3 clicked during load.
- **B-44 | Confirmed | `app/ZonesPage.cs:1061`**: `wholeAgain` read and cleared inside worker lambda instead of snapshotted on UI thread.
- **B-45 | Confirmed | `app/A30Page.cs:157`, `228`, `304`**: `presetToSend` cleared before write succeeds; `Heard` skips deferring when `!IsHandleCreated`.
- **B-46 | Confirmed | `app/Pages.cs:761`, `808`, `823`, `916`, `1152`, `1236`**: `Briefly` leaks undisposed `Timer`; `Undo` clears `touched` even if `ApplyPreset` threw; `DeleteSet` leaves `touched`; `InfoPage` marks `applied = device` even when `SendMedia` failed.
- **B-47 | Confirmed | `app/MousePage.cs:1803`**: `Dispose` skips `StopSpy()`; `StopSpy()` omits ignoring `failed` callback.
- **B-48 | Plausible | `app/MousePage.cs:1967`, `2032`**: `Followed` ignores `shiftDragged`; `G602Pressed` omits `stage < 0` check.
- **B-49 | Plausible | `app/OtherDevicePage.cs:850-863`**: `sent = want` runs only after `OtherDevice.Apply` completes, dropping partial writes on mid-batch exception.

### Core App (9)
- **B-50 | Confirmed | `app/Screen.cs:414-421`**: `Presence.Watch` stacks duplicate `SessionSwitch` handlers / power notifications on handle recreation.
- **B-51 | Confirmed | `app/Screen.cs:282`**: `ScreenSampler.Capture` swallows `context.Post` failure without clearing `capturing = false`.
- **B-52 | Confirmed | `app/TrayBattery.cs:409`**: `TraySection.Build` disposes old controls without calling `Ui.Forget()`.
- **B-53 | Confirmed | `app/Devices.cs:313`, `app/Backups.cs:118-130`**: `Backups.Move` lacks `from == to` guard, running merge loop on every scan for renamed devices.
- **B-54 | Confirmed | `app/Controls.cs:988`, `1016`**: `Slider.X` divides by `Max` without `Max > 0`; `Next`/`Nearest` index `Stops[0]` without `Stops.Length > 0`.
- **B-55 | Confirmed | `app/LiveEffects.cs:571`, `383-412`**: `AudioLoopback.Bands` divides by `rate` without `rate > 0`; `KeyPresses` has no finalizer fallback.
- **B-56 | Confirmed | `app/Updater.cs:54`, `178`**: Ordinal pre-release compare (`alpha.10` < `alpha.2`); unquoted args in `Restart`.
- **B-57 | Confirmed | `app/Services.cs:384`**: `Process.Start("ms-settings:personalization-lighting")` has no `try/catch`.
- **B-58 | Confirmed | `app/Tray.cs:319`, `app/LogsPage.cs:21`, `app/Controls.cs:849`, `app/Report.cs:355`**: `TrayTip.OnPaint` lacks `NoPrefix`; singleton timers lack `Dispose`; `TextField.Placeholder` stacks `HandleCreated` handlers; `Report.cs:355` PID check is case-sensitive.
