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
