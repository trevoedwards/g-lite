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
