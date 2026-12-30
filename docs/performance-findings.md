# Performance Research Findings (0.1.31-beta, `aefd4ff`)

Static code audit of G-Lite at commit `aefd4ff` (`0.1.31-beta`).

> **Measurement method**: All numbers below are **static / analytical estimates** derived from source code inspection (syscall counts, timer intervals, loop bounds, object allocations, and Windows API behavior). No builds, self-tests, or runtime benchmarks were executed on `OBELISK` because of the active machine build hold. Every candidate should be benchmarked after the hold lifts.

## Summary Schema

Each finding records:

- **ID**: Stable reference (`P-01`, `P-02`, ...)
- **Tier**: `T1` (30x+ gain or eliminates continuous idle/stall cost), `T2` (3x to 30x or major frame/UX gain), `T3` (smaller clean win)
- **Est. Gain**: Analytical range (`min` to `max`) for the affected operation, clearly marked `Static est.`
- **Diff Size**: Approximate lines changed (`LOC`)
- **Risk**: `Low`, `Medium`, or `Hardware check` (requires real-device verification)
- **Location**: Exact `file:line` verified against `aefd4ff`

---

## Tier 1: I/O, Concurrency, and Kernel Handles

### P-01: In-memory cache for `Settings.Get` / `All` / `Keys` / `Set`
- **Tier**: T1 | **Est. Gain**: `5,000x to 20,000x` per call (static est.) | **Diff Size**: ~15 to 20 LOC | **Risk**: Low
- **Location**: `app/Settings.cs:46`, `app/Settings.cs:52`, `app/Settings.cs:142`, `app/Settings.cs:161`
- **Finding**: Every `Settings.Get(key)` acquires `gate`, calls `File.Exists` and `File.ReadAllLines(Location)`, allocates a fresh `Dictionary<string, string>`, runs `Defaults.Concat(lines)`, and parses every line with `Substring`/`Trim`. `Settings.Set` and `Settings.Remove` also re-read and re-parse the whole file from disk before writing. `MacroList.Lines()` (`app/Macros.cs:311`) already caches `macros.txt` in memory for the exact same single-instance app.
- **Scope**: 139 total references (98 outside `SelfTest.cs`, `Traces.cs`, `Fake.cs`). Notable amplifiers:
  - `TraySection.EnableRows()` (`app/TrayBattery.cs:423`) calls `BatteryIcons.On` once per control across the entire Tray section.
  - `Theme.Apply()` (`app/Theme.cs`) reads disk 3 to 4 times; `ShowThemeHint()` reads disk 3 times.
  - `BatteryIcons.Load()` (`app/TrayBattery.cs:99`) reads disk `N + 1` times for `N` icons.
  - `A30.cs:174` calls `Settings.Get` before `Settings.Set` to avoid a write, hitting disk anyway.
- **Fix**: Cache `Dictionary<string, string> cached` alongside `cachedAt = Location` (so `SelfTest`/`Traces` redirecting `Settings.Location` invalidates cleanly), populate once under `gate` in `Read()` (keeping `Recover(Location)` and `loaded` safety guard), return values directly from `cached`. Update `cached` in place only after `WriteLines` succeeds (or keep write-through with rollback on failure).

### P-02: Replace blocking `stream.Read` in `DeviceWatcher` with `ReadAsync`
- **Tier**: T1 | **Est. Gain**: `50x to 1,000x` background dispatch latency under multi-receiver load (static est.) | **Diff Size**: ~12 LOC | **Risk**: Low
- **Location**: `app/Devices.cs:720`, `app/Devices.cs:732`
- **Finding**: `DeviceWatcher.Listen` runs a blocking `stream.Read(buffer, 0, size)` loop inside `Task.Run(...)`. Every watched HID endpoint (long + short per receiver, plus A50 X/A30) permanently pins a CLR ThreadPool worker thread. With 3 to 4 receivers (6 to 8 pinned threads) on a 4 to 8 core machine (CLR default `minThreads = ProcessorCount`), the pool starts starved. Subsequent `Task.Run` work (`Devices.Scan`, `ReadBatteries`, `ScreenCapture.Shoot`, `CheckUpdates`) triggers CLR's 500 ms to 1,000 ms per-thread hill-climbing injection stall.
- **Fix**: The handle is already opened with `FILE_FLAG_OVERLAPPED` (`new FileStream(handle, FileAccess.ReadWrite, 1, true)`). Use an `async` loop with `await stream.ReadAsync(buffer, 0, size)` (or dedicated `Thread` with `IsBackground = true` if avoiding async state machine in C# 5). Result: zero pinned ThreadPool workers.

### P-03: Cache `OutputLength` in `Hidpp.WriteOutput`
- **Tier**: T1 | **Est. Gain**: `30x to 100x` per length lookup (static est.) | **Diff Size**: ~5 LOC | **Risk**: Low
- **Location**: `app/Hidpp.cs:367`, `app/Hidpp.cs:369`, `app/Hidpp.cs:377`
- **Finding**: Every `SetOutput` call invokes `ReportLength(longStream.SafeFileHandle, HidCaps.OutputLength)`, which calls `HidD_GetPreparsedData`, allocates `new short[32]`, calls `HidP_GetCaps`, and calls `HidD_FreePreparsedData`. `FeatureLength` (`app/Hidpp.cs:387`) already caches its result.
- **Fix**: Cache `int outputLength` on `Hidpp` the exact same way `featureLength` is cached.

### P-04: Cache non-overlapped handle in `Hidpp.ReadFeature` / `WriteFeature` / `ReadInput`
- **Tier**: T1 | **Est. Gain**: `10x to 40x` lower syscall overhead per call (static est.) | **Diff Size**: ~15 to 20 LOC | **Risk**: Medium (test on G510/G600/G300)
- **Location**: `app/Hidpp.cs:310`, `app/Hidpp.cs:323`
- **Finding**: Every `GetFeature`, `SetFeature`, `SetFeatureUnlogged` (animation frames), and `GetInput` calls `CreateFile` + HID ioctl + `CloseHandle`. That triggers a full kernel device open, PnP/security check, and close on every single report.
- **Fix**: Lazily cache a single non-overlapped `SafeFileHandle` (`syncHandle`), clear and dispose it on `IOException` so replugs recover, and dispose it in `Hidpp.Dispose()`.

### P-05: Buffer `Log.Write` instead of `FileInfo` + `AppendAllText` per message
- **Tier**: T1 | **Est. Gain**: `10x to 50x` lower logging latency (static est.) | **Diff Size**: ~15 to 20 LOC | **Risk**: Low
- **Location**: `app/Log.cs:69`, `app/Log.cs:77`, `app/Log.cs:83`
- **Finding**: Every logged HID++ write constructs `new FileInfo(File)`, checks `file.Exists` and `file.Length`, and calls `File.AppendAllText` (open, write, close on NTFS with antivirus hooks) synchronously on the device queue thread.
- **Fix**: Track `long currentLength` in memory and keep a persistent `StreamWriter` (auto-flush off during bursts, flushed on error/dispose/idle timer, rotated when `currentLength > Max`).

### P-06: Avoid reading and hex-decoding all backups twice in `Backups.Save`
- **Tier**: T2 | **Est. Gain**: `10x to 20x` faster backup save (static est.) | **Diff Size**: ~15 to 20 LOC | **Risk**: Low
- **Location**: `app/Backups.cs:37`, `app/Backups.cs:39`, `app/Backups.cs:64`, `app/Backups.cs:68`, `app/Backups.cs:79`
- **Finding**: `Backups.Save` calls `List(device)` twice. Each call reads every backup file (up to 10+) from disk and hex-decodes every byte using `Enumerable.Range().Select(i => Convert.ToByte(hex.Substring(i * 2, 2), 16))` (allocating a 2-char string per byte). `Hex()` similarly allocates a 2-char string per byte.
- **Fix**: List and parse timestamps from filenames only; decode only the newest file for deduplication; prune oldest files without decoding their contents. Replace LINQ `Hex`/`Bytes` with direct char/nibble loops.

---

## Tier 1 & Tier 2: Rendering, Timers, Capture, and Live Effects

### P-07: Replace `Bitmap.GetPixel` / `SetPixel` in `Logo.Draw`
- **Tier**: T1 | **Est. Gain**: `100x to 400x` icon generation (static est.) | **Diff Size**: ~15 to 20 LOC | **Risk**: Low
- **Location**: `app/Logo.cs:12`, `app/Logo.cs:35`
- **Finding**: Nested `y`/`x` loop calls `disc.GetPixel(x, y)`, `letters.GetPixel(x, y)`, and `bitmap.SetPixel(x, y, ...)`: `3 * size^2` GDI+ lock/unlock calls (`196,608` calls at `256x256`, `12,288` at `64x64`, `3,072` at `32x32`). Called across all 8 sizes in `WriteIco` and on DPI changes via `MainWindow.RefreshIcons()`.
- **Fix**: Single `LockBits` + `Marshal.Copy` pass over the three 32bpp ARGB buffers using integer math, then `UnlockBits`.

### P-08: Stop `MovingPicture` 30 FPS timer for Static, Off, and Live previews
- **Tier**: T1 | **Est. Gain**: `>1,000x` (100% idle repaint eliminated; static est.) | **Diff Size**: ~6 to 10 LOC | **Risk**: Low
- **Location**: `app/Controls.cs:177`, `app/Controls.cs:184`, `app/Controls.cs:189`, `app/KeyPicture.cs:56`, `app/MousePage.cs:62`
- **Finding**: `MovingPicture.Moves` returns `true` whenever `!Picking`. Even when a keyboard or mouse is set to `Static` (`0x01`), `Off` (`0x00`), or `live` (where `ShowLive` already calls `Invalidate()`), the 33 ms timer fires 30 times/sec and repaints every key (~104 to 115 keys) or the full mouse silhouette + radial glow. At ~345 GDI+ object allocations per `KeyPicture` frame, that is ~10,350 GDI+ object allocations/sec while showing a completely static image.
- **Fix**: Override `Moves` in `KeyPicture` (`!Picking && !live && id != 0x00 && id != 0x01`) and `MousePicture` (false when lighting is Static/Off), and update `timer.Enabled` whenever the effect or `live` changes.

### P-09: Stop `KeyboardView` always-on 30 FPS timer when hidden
- **Tier**: T1 | **Est. Gain**: `>1,000x` (100% CPU eliminated while hidden; static est.) | **Diff Size**: ~4 LOC | **Risk**: Low
- **Location**: `app/KeyboardView.cs:77`, `app/KeyboardView.cs:79`, `app/KeyboardView.cs:218`
- **Finding**: `KeyboardView` starts its 33 ms timer unconditionally in the constructor and never stops it when `Hide()` is called. When visible, `OnPaint` allocates 3 `Font`s, ~104 `GraphicsPath`s, ~312 `SolidBrush`es, ~104 `Pen`s, ~104 `StringFormat`s, and ~104 `double[3]` arrays inside `Hsv()` per frame (~30,000+ allocs/sec at 30 FPS).
- **Fix**: Bind `timer.Enabled = Visible` in `VisibleChanged` (and reuse fonts/pens/brushes/StringFormat inside `OnPaint`).

### P-10: Capture Screen Effect bounding box once per frame instead of N x `StretchBlt`
- **Tier**: T2 (T1 stretch with DXGI) | **Est. Gain**: `4x to 5x` (bounding-box `StretchBlt`, ~25 LOC) or `10x to 30x+` (DXGI Desktop Duplication, ~120+ LOC) | **Diff Size**: ~25 LOC (GDI) / ~120+ LOC (DXGI) | **Risk**: Low (GDI) / Medium (DXGI, multi-GPU & HDR)
- **Location**: `app/Screen.cs:173`, `app/Screen.cs:195`, `app/Screen.cs:227`
- **Finding**: `ScreenCapture.Sample` calls `Shrink` once per zone (default 4, max 5). Each call does `GetDC(0)`, `new Bitmap(8, 8)`, `Graphics.FromImage`, `GetHdc`, `SetStretchBltMode`, `SetBrushOrgEx`, a DWM-synchronized GPU-to-CPU `StretchBlt`, `ReleaseDC`, `LockBits`, `new byte[stride]`, and 8 row-by-row `Marshal.Copy` calls.
- **Fix (small)**: Compute the union rectangle of all zones, run one `StretchBlt` into a reusable bitmap, copy once via `LockBits` + single `Marshal.Copy`, and average each zone's sub-rectangle from memory.
- **Stretch (larger)**: Replace GDI `StretchBlt` with `IDXGIOutputDuplication` for hardware GPU downscale/readback without full DWM stall.

### P-11: Skip `new Pen` when `edge == fill` in `Ui.Fill` and cache keycap `GraphicsPath[]` in `KeyPicture`
- **Tier**: T2 | **Est. Gain**: `5x to 15x` faster `KeyPicture.OnPaint`, ~0 steady-state GDI+ allocs/frame (static est.) | **Diff Size**: ~25 to 35 LOC | **Risk**: Low
- **Location**: `app/Ui.cs:261`, `app/Ui.cs:267`, `app/KeyPicture.cs:198`, `app/KeyPicture.cs:572`
- **Finding**: `Ui.Fill` allocates `new GraphicsPath()`, `new SolidBrush(fill)`, and `new Pen(edge)` even when `edge == fill` (the case for every keycap in `KeyPicture`, `ThinBar`, `Wheel`, and `Logo` background). For 115 keys at 30 FPS: ~10,350 GDI+ object allocs/sec and ~13,800 `AddArc` calls/sec. `PaintLive` also allocates `new HashSet<int>()` every frame even when `!dragging`.
- **Fix**: Guard `new Pen(edge)` inside `if (edge != fill)`, reuse `[ThreadStatic]` `SolidBrush`/`Pen`, and cache rounded keycap `GraphicsPath[]` in `KeyPicture` invalidated only on resize/DPI/model change.

### P-12: Precompute FFT/Hann tables and cache `KeyField.Along`/`Lanes` in `LiveEffects.cs`
- **Tier**: T2 | **Est. Gain**: `3x to 10x` faster DSP/frame math, ~95%+ fewer GC allocs/sec (static est.) | **Diff Size**: ~35 LOC | **Risk**: Low
- **Location**: `app/LiveEffects.cs:206`, `app/LiveEffects.cs:251`, `app/LiveEffects.cs:287`, `app/LiveEffects.cs:290`, `app/LiveEffects.cs:557`, `app/LiveEffects.cs:565`
- **Finding**: At 25 FPS wired:
  - `AudioLoopback.Bands` allocates `real[1024]`, `imaginary[1024]`, `bands[count]`, and recomputes 1,024 `Math.Cos` Hann weights, 40 `Math.Pow`, and FFT twiddle `Cos`/`Sin` every frame.
  - `Audio.Frame`, `Rain.Frame`, and `Fire.Frame` call `field.Lanes()` and `field.Along()` (LINQ `.Select().ToArray()`) every frame.
  - `Echo.Frame` calls `pressedAt.Where(...).Select(...).ToList()` and `presses.Take()` (`.ToList()` even when empty), plus `Math.Sqrt` inside nested `O(keys * activePresses)`.
  - `Rain.Frame` allocates `new double[3]` per spawned drop.
- **Fix**: Precompute Hann window, twiddle tables, and band bin bounds; reuse `real`/`imaginary`/`bands` buffers; cache `Along`/`Lanes` per direction on `KeyField`; skip `ToList()` when empty; compare squared distance in `Echo.Frame`.

### P-13: Remove per-frame LINQ churn in `KeyLights.SendColors` and test `PostUnlogged` hypothesis
- **Tier**: T2 (T1 hypothesis) | **Est. Gain**: Low-GC allocation win (safe); `5x to 15x` wireless FPS/latency *only if hardware accepts pipelining* | **Diff Size**: ~25 LOC | **Risk**: Low (alloc cleanup) / Hardware check (`PostUnlogged`)
- **Location**: `app/Screen.cs:368`
- **Finding**: `SendColors` runs `GroupBy`, `ToList`, `Skip().Take().ToList()`, and `SelectMany(new[] { ... }).ToArray()` every frame. For full-color animations, it sends up to ~25 synchronous `CallUnlogged` (`fn 1`) round-trips per frame (code comment on `ShowFrame` notes 30 to 39 ms per full frame over LIGHTSPEED).
- **Fix (safe)**: Reuse `Dictionary<int, List<int>>` and fixed `byte[16]` parameter arrays.
- **Hypothesis (do not enable without real-device test)**: Test whether `0x8081` `fn 1`/`fn 6` allow `Hidpp.PostUnlogged` (already used for `0x8080`) followed by one synchronous `ShowFrame` (`fn 7`), watching for error `08` busy or dropped packets.

---

## Tier 1, Tier 2 & Tier 3: Self-Test, Lifecycle, Algorithms, and Smaller Wins

### P-14: Replace `Thread.Sleep(5)` + 30 ms silence loop and parallelize `Traces.cs` self-test
- **Tier**: T1 | **Est. Gain**: `15x to 45x` faster self-test (90 s to ~2 to 6 s; static est., note `audit-2026-12-23.md` already measured ~30 s with 6 parallel processes) | **Diff Size**: ~20 to 35 LOC | **Risk**: Low
- **Location**: `app/Traces.cs:342`, `app/Traces.cs:4134`
- **Finding**: 88 traces run sequentially in one process (`~1,000` steps, 90 s total per `audit-2026-12-23.md`). Each step runs `Application.DoEvents(); Thread.Sleep(5);` waiting for 30 ms of silence; without `timeBeginPeriod(1)`, Windows' default 15.6 ms timer tick stretches each `Sleep(5)` to ~15.6 ms (~47 to 62 ms/step = ~47 to 62 s of pure sleep), plus 120 ms page debounce timers.
- **Fix**: (1) Wait on an event/completion flag instead of polling `Sleep(5)` for 30 ms of silence (keeping an optional short soak check); (2) shrink debounce timers under test mode; (3) run traces in parallel `--shard` worker processes with isolated temp paths (all 88 traces already use per-run temp dirs).

### P-15: CRC32 and CRC16 lookup tables
- **Tier**: T1 (per-op ratio; low total wall-clock share) | **Est. Gain**: `15x to 35x` per byte (static est.) | **Diff Size**: ~15 LOC each | **Risk**: Low
- **Location**: `app/KeyboardLighting.cs:333`, `app/MouseProtocol.cs:362`
- **Finding**: Both `G515Profile.Crc32` (`0xEDB88320`) and `MouseProtocol.Crc` (`0x1021`) run bit-by-bit loops (8 iterations per byte).
- **Fix**: Precompute one 256-entry `uint[]` (1 KB) and one 256-entry `ushort[]` (512 B) lookup table. Note: onboard files are small (16 to 255 bytes), so HID I/O dominates wall-clock save time; still a clean tiny optimization.

### P-16: Defer layout/rescale of hidden pages on `WM_DPICHANGED`
- **Tier**: T2 | **Est. Gain**: `5x to 15x` faster DPI changes with many devices (30 devices: 800 ms measured in `docs/code-map.md` to ~50 to 100 ms est.) | **Diff Size**: ~20 to 30 LOC | **Risk**: Medium (verify WinForms `Scale` behavior across 100%/150%/200%)
- **Location**: `app/Program.cs:651`
- **Finding**: `MainWindow.Rescale` calls `Scale()` and `PerformLayout()` eagerly on every page in `pages.Values`, including 29 hidden pages when 30 devices are present.
- **Fix**: Mark hidden pages with a `needsLayout` flag and call `PerformLayout()` lazily on `VisibleChanged` (keeping the visible page immediate).

### P-17: Skip redundant `Rescan()` on every `ShowPanel()`
- **Tier**: T2 | **Est. Gain**: `100%` of redundant opens eliminated (saves hundreds of ms to seconds when wireless devices sleep; static est.) | **Diff Size**: ~5 LOC | **Risk**: Low
- **Location**: `app/Program.cs:1015`
- **Finding**: `ShowPanel()` triggers a full `Rescan()` every time the user opens the window from the tray, even though `WM_DEVICECHANGE` (`0x0219`) and receiver `0x41` notices already trigger `RescanSoon()`, and `ReadBatteries()` is already throttled to 5 s.
- **Fix**: Skip `Rescan()` in `ShowPanel()` if a scan finished within the last 15 to 30 s and `watch != null && !watch.Ended`.

### P-18: Smaller clean wins (Tier 3)
| ID | Finding | Location | Est. Gain | Diff | Fix |
|---|---|---|---|---|---|
| P-18a | Reverse feature lookup via LINQ `Where().Select().FirstOrDefault()` on every HID++ call | `app/Hidpp.cs:55`, `app/Hidpp.cs:191`, `app/Hidpp.cs:227` | `5x to 20x` per lookup | ~4 LOC | Keep `int[] featureIds = new int[256]` alongside `features` dict |
| P-18b | `new Task[] { pending }` alloc + `Skip(4).ToArray()` in `Hidpp` & `ScanProbe` | `app/Hidpp.cs:256`, `app/Hidpp.cs:273`, `app/Devices.cs:774` | `2x to 5x` less GC per call | ~6 LOC | Use `pending.Wait(ms)` (already used in `Centurion.cs:51`) and `Buffer.BlockCopy` |
| P-18c | String-concat + float boxing key in `Ui.Get` (`points + "\|" + face + "\|" + DpiScale`); old DPI fonts never evicted | `app/Ui.cs:59` | `5x to 15x` per font lookup | ~10 LOC | Use value-type `struct FontKey : IEquatable<FontKey>` and prune old DPI fonts on rescale |
| P-18d | Uncompiled `Regex.IsMatch` on every HID path in the OS inside `Devices.Ids`/`Ports` and duplicate `HidIds()` in `UnreachableRacingGear` | `app/Devices.cs:94`, `app/Devices.cs:190`, `app/Devices.cs:245` | `3x to 10x` scan string filtering | ~8 LOC | Use `IndexOf(..., OrdinalIgnoreCase)` / `RegexOptions.Compiled` and reuse `ids` |
| P-18e | Double `TextRenderer.MeasureText` inside `RowTitle.OnPaint` and `O(rows * controls)` in `Rows.FitTitle` | `app/Rows.cs:67`, `app/Rows.cs:239` | `2x to 5x` per row paint/layout | ~10 LOC | Cache `cut`/tooltip state on `TextChanged`/`Resize` |
| P-18f | `list.IndexOf(device)` inside loop in `MainWindow.Apply` and `Ui.Forget()` inside `Remove` loop | `app/Program.cs:594`, `app/Program.cs:642` | `O(N^2)` to `O(N)` | ~6 LOC | Track loop index; call `Ui.Forget()` once after removing stale pages |
| P-18g | `BatteryIcons.Save` calls `Settings.Set` twice per icon (compounds with P-01) | `app/TrayBattery.cs:111` | `N x` fewer writes | ~6 LOC | Add batch `Settings.SetMany` / write once at end of save |
| P-18h | `KeyLayout.Parse` nested backtracking Regex on embedded JSON | `app/KeyLayout.cs:124` | `3x to 10x` layout parse | ~20 LOC | Replace with simple string/index JSON reader |
| P-18i | `G515Profile.Preview` allocates 4 arrays/iterators via `.Concat().Concat().ToArray()` | `app/KeyboardLighting.cs:465` | Low GC per preview | ~4 LOC | Copy directly into `byte[13]` |

### P-19: Tradeoff note: `WindowHelpers.Trim()` (`EmptyWorkingSet`)
- **Location**: `app/WindowHelpers.cs:46`, `app/WindowHelpers.cs:50`, `app/Program.cs:1053`
- **Note**: `HidePanel()` calls `GC.Collect(); GC.WaitForPendingFinalizers(); EmptyWorkingSet(GetCurrentProcess());`. That drops Task Manager RAM while minimized to tray, at the cost of paging out the entire working set and causing page-fault latency spikes on the next `ShowPanel()`. Worth benchmarking after the OBELISK hold lifts before deciding whether to keep `GC.Collect` only or skip `EmptyWorkingSet`.

## Recommended Implementation Order (Highest ROI per Line)

1. **P-01** (`Settings.cs` cache, ~18 LOC, `5,000x to 20,000x` per call)
2. **P-03** (`Hidpp.cs` `outputLength` cache, ~5 LOC, `30x to 100x` per lookup)
3. **P-08 + P-09** (Stop idle 30 FPS timers on Static/Off/Live/hidden, ~12 LOC, `100%` idle CPU removed)
4. **P-02** (`DeviceWatcher` `ReadAsync`, ~12 LOC, eliminates ThreadPool starvation stalls)
5. **P-07** (`Logo.Draw` `LockBits`, ~18 LOC, `100x to 400x` faster icon generation)
6. **P-14** (`Traces.cs` settle event + parallel shards, ~30 LOC, `15x to 45x` faster self-test)
7. **P-11** (`Ui.Fill` skip `new Pen` when `edge == fill` + `KeyPicture` path cache, ~30 LOC, `5x to 15x` paint)
8. **P-10** (`ScreenCapture` union bounding box, ~25 LOC, `4x to 5x` capture; DXGI later for `10x to 30x+`)
9. **P-04 + P-05 + P-06** (`Hidpp` handle cache, `Log` buffering, `Backups.Save` single scan)
10. **P-12 + P-13 + P-15 + P-16 + P-17 + P-18**

---

## Round 2: Continuous Polling, Frame Allocations, and Per-Op vs End-to-End Calibration

### Calibration correction for P-01 (`Settings.cs` cache)
Earlier text noted `Settings.Get` was not on a timer. That was **incorrect**: `MousePage.Watch()` (`app/MousePage.cs:406`, `app/MousePage.cs:1919`) runs every **5 seconds indefinitely** (even while minimized to tray) and calls `Settings.Get(InvertKey)` on every tick for every connected mouse (720 full disk reads/hour per mouse).

Separating **isolated per-op speedup** from **end-to-end app wall-clock impact**:
- **P-01 (`Settings.Get` cache)**: `5,000x to 20,000x` isolated per-call; **small end-to-end** (`~5 to 25 ms` on Settings/theme open with 5 battery icons, `~20 to 100 ms` avoided only when AV/sync locks trigger `Retry` sleeps, `~1.05x to 1.5x` on `Settings.Set` because fsync still dominates writes, and eliminates 720 disk reads/hour per mouse from `MousePage.Watch`).
- **P-15 (CRC32/16 tables)**: `15x to 35x` per byte; **negligible end-to-end** (onboard files are 16 to 255 bytes; HID I/O dominates saves).

### P-20: Stop `MousePage.Watch()` 5 s disk and wireless `0x2121 fn 1` polling
- **Tier**: T1 (battery + continuous wake elimination) | **Est. Gain**: `100%` of 720 disk reads/hr and 720 HID reads/hr per inverted mouse eliminated | **End-to-End**: Real battery & wake-avoidance win on wireless mice | **Diff Size**: ~6 to 10 LOC | **Risk**: Low (confirm replug/Options+ reset triggers `Opened`/`SoftwareStopped`)
- **Location**: `app/MousePage.cs:406`, `app/MousePage.cs:408`, `app/MousePage.cs:1919`, `app/MouseProtocol.cs:1397`
- **Finding**: `MousePage` starts `watch` (`Interval = 5000`) unconditionally and never stops it when hidden/in tray. Every 5 seconds per mouse it calls `Settings.Get(InvertKey)`; when inverted, it sends `mouse.SetInvert(hidpp, true)` (`0x2121 fn 1` read) every 5 seconds forever, even when nothing reconnected or reset the mouse.
- **Fix**: Cache `invertWanted` in a field updated by `SetInvert` (eliminates the disk read immediately), and trigger `SetInvert(true)` on `Opened`, `Reconnected`, and `LogitechSoftware.Stopped` (or poll only when `Visible` / much less frequently) instead of every 5 seconds forever in the tray.

### P-21: Stop `ZonesPage.frameTimer` (20 FPS) on Static and Off effects
- **Tier**: T1 (idle CPU cut) | **Est. Gain**: `>1,000x` (`100%` idle repaint eliminated while Static/Off) | **End-to-End**: Removes continuous 20 FPS GDI+ `PathGradientBrush` churn on G560 screen | **Diff Size**: ~6 LOC | **Risk**: Low
- **Location**: `app/ZonesPage.cs:115`, `app/ZonesPage.cs:402`, `app/ZonesPage.cs:56`
- **Finding**: `frameTimer` (`50 ms`, 20 FPS) runs continuously while `ZonesPage` is visible, even when the lighting is `Static` or `Off`. `SpeakerPicture.OnPaint` allocates 2 `GraphicsPath`s, 2 `PathGradientBrush`es, 4 `Ui.Fill`s, and 2 `Pen`s on every frame.
- **Fix**: Enable `frameTimer` only when an effect animates (breathe, cycle, wave, live, or screen), and call `ShowFrame()` once on setting changes for Static/Off.

### P-22: Reuse per-frame arrays and dictionaries in `KeyboardPage.Animate` / `ShowAnimation`
- **Tier**: T2 | **Est. Gain**: `~7+ allocs/frame -> 0` steady-state GC churn at 25 FPS (static est.) | **End-to-End**: Smoother live effects / fewer Gen0 pauses during gaming | **Diff Size**: ~20 to 25 LOC | **Risk**: Low
- **Location**: `app/KeyboardPage.cs:968`, `app/KeyboardPage.cs:977`, `app/KeyboardPage.cs:988`, `app/KeyboardPage.cs:1012`, `app/KeyboardPage.cs:1023`
- **Finding**: Every frame allocates `new int[keyField.Count]`, `new Dictionary<int, int>()` (`changes`), `new Dictionary<int, int>()` (`byId`), `new Color[picture.Count]`, and an unused `new bool[picture.Count]`. Wireless throttling also runs `changes.OrderByDescending(...).Skip(40).Select(...).ToList()`, and the worker lambda runs `changes.Where(...).ToDictionary(...)`.
- **Fix**: Reuse `frameColors`, `changes`, `byId`, `keyColors`, and a single `emptyOutline` array; pass a snapshot copy only when handing off to the worker queue (or swap double-buffered dicts).

### P-23: Confirmed clean / already-guarded paths (no action needed)
- `ServicesBox` (`app/Services.cs:316`): stops its 3 s `Process.GetProcesses()` timer when hidden and skips when minimized.
- `BacklightPicture` (`app/OtherDevicePage.cs:942`): stops its 40 ms timer when `!moving` and disposes `KeyPresses` hook when minimized.
- `DirectDrivePage.liveTimer` / `WheelPage.liveTimer`: stop when hidden (`app/WheelPage.cs:324`, `330`).
- `Report.cs`: `ReadSector` and `File` are one-shot user-triggered reads (not hot paths).
