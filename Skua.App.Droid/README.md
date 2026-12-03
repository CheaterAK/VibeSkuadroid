# VibeSkua for Android (Skua.App.Droid)

Native, headless Android client: no Flash, no game rendering. Avalonia 12 UI, .NET 10 on Mono. One account, or an
army of several (see Army).

## Projects

| Project | TFM | What |
|---|---|---|
| `Skua.App.Droid.Core` | net10.0 | `IBotEngine` seam, `HeadlessBotEngine` (on Skua.Core.Headless), `EngineHost` (login + remember me, resume after restart, memory watchdog, script queue), ViewModels, settings, credential vault format, script library |
| `Skua.App.Droid.Scripting` | net10.0 | script reference images (`ScriptReferenceSet`, `LazyScriptReferenceProvider`), content-addressed `ScriptAssemblyStore`, `SkuaScriptHostAdapter` (Skua.Core through `HeadlessSkuaSession`), the compiler protocol and worker (`ScriptCompileProtocol`, `ScriptCompileWorker`, `ScriptPrecompiler`) |
| `Skua.App.Droid.Linked` | net10.0 | the desktop's UI-free ViewModels compiled in unchanged (advanced skill items and rules, CoreBots loadout); referenced by `.Core` only, behind an extern alias (see Tools) |
| `Skua.App.Droid.Plugins` | net10.0 | the built-in plugins' game-side halves (Daily Tracker, ButlerV5) and the Control page's, on Skua's `IScriptInterface`; created by the script host adapter |
| `Skua.App.Droid.UI` | net10.0 | Avalonia 12 views (compiled bindings) |
| `Skua.App.Droid` | net10.0-android | Android head: plain launcher and crash screen, the Avalonia activity, foreground `EngineService`, `KeystoreSecretStore`, crash capture, restart, manifest |
| `Skua.App.Droid.Desktop` | net10.0 | desktop preview of the same UI and engine (no password storage) |
| `Skua.App.Droid.CompilerHost` | net10.0 | the script compiler process off Android (`ScriptCompileWorker`, request on stdin, answer on stdout) for the tests and Linux measurements; not in the APK |
| `Skua.App.Droid.Tests` | net10.0 | xunit v3 + Avalonia headless tests |

This folder has its own `Directory.Build.props/targets` and `Directory.Packages.props` (Avalonia 12.1.6); the
repo-root ones (Avalonia 11) do not apply here.

## Build

Toolchain as in `build/android/README.md`, then:

```sh
Skua.App.Droid/build-droid.sh [apk-output-dir]     # Ruffle (game view; built from source if missing), tests, Debug APK, Release APK
dotnet run --project Skua.App.Droid/Skua.App.Droid.Desktop   # desktop preview
```

`-p:DroidEmulatorAbi=true` adds x86_64 (emulators). Release keeps trimming and AOT off on purpose (scripts are
compiled on the device against the full API surface); see the comments in `Skua.App.Droid/Skua.App.Droid.csproj`.
LLVM marshal methods are off too: with them an incremental Release build produced APKs that crashed in
`Application.onCreate` (UnsatisfiedLinkError) before any window. The build fails if a generated Java wrapper
lacks method registration, and `build-droid.sh` always builds the Android head from scratch.

## Signing

Default: the SDK's auto-generated debug key (sideload only).

Local release signing is opt-in and needs no file in the repo: `build-droid.sh` signs the Release APK when
`DROID_KEYSTORE` (path), `DROID_KEY_ALIAS`, `DROID_KEYSTORE_PASSWORD` and `DROID_KEY_PASSWORD` are set (it passes
`-p:DroidKeystore=<path> -p:DroidKeyAlias=<alias>`; the passwords reach MSBuild only through the environment).
Do this only on a machine you trust: the build runs NuGet packages' MSBuild tasks in the same process.

GitHub Actions (`.github/workflows/android-droid.yml`) never gives the build the keystore. The `build` job (every
push and pull request) builds and tests with no secrets and uploads debug-key APKs plus the unsigned Release APK.
A separate `sign` job, only for tags and the default branch and never for pull requests, runs just `zipalign` and
`apksigner` on that unsigned APK and uploads `vibeskua-android-release-signed`. Its secrets live in the GitHub
Environment `release`, which the repository owner sets up once (Settings > Environments):

* required reviewers (a maintainer approves every release signature);
* deployment branches and tags: the default branch and the release tag pattern (e.g. `v*`);
* environment secrets `DROID_KEYSTORE_BASE64` (`base64 -w0 my.keystore`), `DROID_KEY_ALIAS`,
  `DROID_KEYSTORE_PASSWORD`, `DROID_KEY_PASSWORD` (delete any repository secrets with these names).

Without those secrets the sign job only prints a notice. Never commit a keystore.

## Startup

The engine (Skua's DI container and services, folders, Keystore, script references) is composed on a background
thread, never on the main thread: `Application.OnCreate` sets HOME and creates the folders (cheap, and it must happen
before other threads read the environment), starts the composition (`EngineStartup` in
`Skua.App.Droid.Core/Hosting`) and returns. Everything that needs the engine continues when it completes:

* the UI shows a short "Starting the engine..." view, then the main view; if composition failed, the error view
  (the crash screen explains it on the next launch);
* `MainActivity` requests the notification permission, resumes after a restart and binds the service afterwards;
* `EngineService` goes to the foreground at once and queues its commands (resume, stop) until then; without an
  engine it stops;
* the restart receiver only starts the composition and the service.

Concurrent callers share one attempt; a failed attempt is recorded before anyone continues, and the next start
(activity, service, receiver) retries it. The startup marker records the composition separately from the UI steps
(`engine=` line), so a process that dies while composing is recognised and the next start skips composition until
the crash screen was seen.

## If the app crashes

The launcher entry is a plain Android activity (no Avalonia). Crash capture is installed in the Application
constructor; any crash (managed exception, unobserved task exception, uncaught Java throwable) is written to
`files/diagnostics/crash-report.txt` inside the app sandbox, and startup milestones go to logcat (tag `VibeSkua`), to
`files/diagnostics/events.log` and to a step marker. On the next launch, before Avalonia starts, the crash screen
shows the report and the recent events with Share and Copy; Continue clears it and opens the app. A start that
died without any exception (native crash, abort) is reported from the marker ("last reached step N"). Reports are
scrubbed of the password, login tokens and credential-like `key=value` pairs. If even the crash screen never
appears, take a bug report (Developer options > Take bug report) or `adb logcat -s VibeSkua AndroidRuntime DEBUG`.

**Deaths no code of the app sees** (native crash, ANR, killed for memory): on Android 11+ every start of the main
process reads Android's own exit records (`ActivityManager.getHistoricalProcessExitReasons`, `Diagnostics/ExitReasons.cs`)
before any activity decides what to show. Each exit since the last one handled is one line in the events log; an
abnormal one (CRASH, CRASH_NATIVE, ANR, INITIALIZATION_FAILURE, EXCESSIVE_RESOURCE_USAGE, DEPENDENCY_DIED, an exit code;
LOW_MEMORY, SIGNALED, FREEZER only when the app was visible, held its foreground service or ran a script; OTHER/UNKNOWN
only by the app's own record of a running script or visible UI) becomes the crash report: reason, signal or status,
importance and PSS/RSS at death, Android's description, what the app last recorded about itself, the other recent exits,
and the trace Android kept: the ANR trace, or on Android 12+ the native tombstone, decoded from its protobuf form
(signal, abort message, crashing thread's backtrace, other threads, the log tail; `Core/Diagnostics/TraceText.cs`).
If the dying process wrote a report itself, Android's record is appended to it. The restart's own kill is recorded
beforehand and not reported. Classification and formatting are platform neutral and tested (`ExitReasonTests`).

**Heartbeat.** The main process records what it is doing every 30 s and on every lifecycle transition (activity
start/resume/pause/stop/destroy, surface created/changed/destroyed, service start/stop, trimMemory and lowMemory): UI
foreground or background, script state, connection, RSS, and the collector (`Core/Memory/GcTelemetry.cs`): managed
heap, committed, the allocation rate since the previous heartbeat (MB/s: the garbage that drives the collector),
minor/major collections, and the longest stall since the previous heartbeat plus the last stall over 100 ms (with
whether a nursery or major collection ran in it); heartbeats add PSS split into anonymous memory and file pages, and
what is swapped out (`/proc/self/smaps_rollup`), and the phone's heat and battery (`Diagnostics/AndroidThermalSource.cs`:
PowerManager's thermal status, API 29+; thermal headroom forecast 10 s ahead, API 30+, read at most every 10 s;
battery temperature, level and charging from the sticky `ACTION_BATTERY_CHANGED`; e.g. `thermal MODERATE, headroom
0.82, battery 38.5 C 72% charging`, also in the startup marker as `thermal=`). Mono reports no pause times, so a probe thread sleeps
50 ms in a loop and measures its oversleep: a stop-the-world collection stops it too. It goes to the events log, to
the startup marker and (Android 11+) to the process state summary Android returns with that process's exit record (the
GC part only to the log and the marker: the summary is limited to 127 bytes), so the report says what the app was
doing just before it died. Below Android 11 a process that died while a script ran is reported from the marker alone.

**ANR of 2026-11 (S21 Ultra, first script after an update, Load bank pressed with a 3000-item bank).** The trace,
named with the full libmonosgen symbol set: the UI thread and the script thread were parked at a GC safepoint
(`mono_threads_state_poll_with_info` <- `mono_thread_info_wait_for_resume`); the ScriptInterface thread's array
allocation had started a collection (`mono_gc_alloc_vector` <- `sgen_alloc_obj_nolock` <- `sgen_ensure_free_space` <-
`sgen_perform_collection` <- `sgen_stop_world` <- `unified_suspend_stop_world` <- `mono_threads_wait_pending_operations`)
and was still stopping the world, a thread-pool worker waited on a contended monitor. With the serial collector every
major collection walks the whole heap with all threads stopped, and the heap had grown from 530 MB to 1.2 GB in a
minute, Android reporting RUNNING_CRITICAL (pages in zram). What filled it: Roslyn compiling CoreBots and its includes
in the engine process (+260 MB RSS measured on Linux), and every Skua bank read copying, serialising and parsing the
whole bank (27 MB per `Bank.Contains` at 3000 items; CoreBots reads it several times per kill), plus the World and
Control pages copying it every refresh. All three are gone (see Scripts, Compiling and Control page, Bank).

**Lag of 2026-11 (same phone, bank loaded, 0AllDailies running, 725 MB, the whole phone slow).** No ANR any more, but
the process made garbage without pause; measured on Linux with the synthetic bank and a 253-item backpack in the live
item shape (`DailiesPatternTests`, desktop CPU, before -> after):

| | 3000-item bank | 5000-item bank |
|---|---|---|
| idle, logged in, no script (Skua's timer thread) | 100 MB/s -> 0.6 MB/s allocated | (bank size does not matter) |
| simulated daily (CoreBots' CheckInventory every 250 ms, Unbank/ToBank of two items per cycle) | 154 MB/s, GC 32/17/7 per 23 s -> 4.5 MB/s, 2/2/2 (the forced ones) | 164 MB/s -> 5.0 MB/s |
| a running Skua farm script (drop grabber, skills, LagKiller/RestPackets, CheckInventory every 250 ms; `AFarmingScriptOnALargeBank`) | 248 MB/s, 39 nursery + 39 major GCs per 20 s, CPU 355 ms/s -> 3.0 MB/s, no GC, 158 ms/s | |
| CPU of the test process (with the fake server), per second | idle 90 -> 38 ms, daily 328 -> 135 ms | daily 328 -> 148 ms |
| `Bank.Contains` / `TryGetItem` / `GetQuantity` | 400 KB, 0.4-0.6 ms -> 0.1 KB, 1-2 us | 665 KB, 0.8-1.2 ms -> 0.1 KB, 1 us |
| `Inventory.Contains` (253 items) | 2.4 MB, 5-27 ms -> 0.1 KB, 2-3 us | |
| CoreBots `CheckInventory` (TempInv, Inventory, House, Bank) | 2.7-3.1 MB, 4-5 ms -> 0.2-0.4 KB, 4-23 us | 3.0-3.7 MB -> 0.2-0.4 KB |
| `Inventory.UsedSlots`, `HasSpaceFor` (GameClient.Character()) | 1 MB, 1 ms -> 50 KB, 0.3 ms | |
| first bank read after a bank move | 24 MB, 56 ms -> 0.4 MB, 5 ms | 44 MB, 67 ms -> 0.7 MB, 5-20 ms |
| managed heap retained by the bank and the caches | 54 MB -> 41 MB | 93 MB -> 68 MB |

Causes, in order of size: (1) Skua's timer thread (every 20 ms, script or not) checks `isNull("world.myAvatar")`, and the
bridge answered it by copying the whole avatar (backpack, objData, factions; 2 MB with a full backpack): 100 MB/s with
nothing running. (2) Every Skua item lookup parsed the whole list: CoreBots' CheckInventory makes four, its farm loops
call it every 250 ms and Skua's waits poll `Inventory.Contains` every 50 ms; a backpack lookup was 2.4 MB. (3) The first
bank read after each bank move serialised and parsed the whole bank (24 MB at 3000 items), and every daily banks and
unbanks. (4) `Character()` (bag slots, space checks, quest rules) copied the backpack each call. None was the bank alone,
which is why a small bank hid it; the bank made (2) and (3) worse. See Bank (large banks) for what changed. On the phone,
with a serial collector, that garbage meant collections back to back, and the heap's growth (Mono keeps freed memory)
pushed the phone into zram swapping; the Diagnostics page and the heartbeat now show the allocation rate and the swap.

**Memory pressure.** `onTrimMemory` (main and slot processes, `Core/Memory/MemoryPressure.cs`): from RUNNING_LOW the
caches that can be rebuilt (Skua's parsed item lists while no script runs, the bank rows) are dropped; at RUNNING_CRITICAL
and from BACKGROUND one full collection runs on a worker thread, at most once a minute, logged with its time and the
heap before and after, rather than leaving it to the next allocation, perhaps the UI thread's.

**Mono GC crashes (serial major GC).** The APK runs Mono's serial major collector (`AndroidEnableSGenConcurrent=false`,
i.e. `MONO_GC_PARAMS=major=marksweep`). With the default concurrent one, the Java bridge (Tarjan) of .NET 10's Mono
corrupts the managed heap now and then (dotnet/runtime#123537, #123495; fix proposed in #137047, not in .NET 10): on
the S21 Ultra the app died with SIGSEGV about 100 s into a script, in `push_object` <- `processing_stw_step`
(sgen-tarjan-bridge.c) <- `collect_nursery`, the fault address being packet text that happened to sit in the heap.
Native tombstone frames in libmonosgen-2.0.so are named from an embedded table for the shipped runtime build
(`Core/Diagnostics/monosgen-<BuildId>.sym`, `MonoGcDiagnostics`; regenerate with
`build/android/tools/monosgen-symbols.py <runtime pack native dir>` after a runtime update), and a known GC crash gets a
"Diagnosis:" line. The events log and every report header name the GC mode in effect (`runtime:` line).

**GC options.** `-p:DroidMonoGcParams="..."` adds Mono GC options for an experiment (`major=marksweep` is kept,
`marksweep-conc` refused): it becomes `MONO_GC_PARAMS=major=marksweep,...` in the APK's environment. The default adds
none: a sweep with Mono's sgen on Linux (600 MB live heap; the old 27 MB-per-read bank churn and the new one) found no
option that shortens a major pause, which grows with the live heap (200-280 ms there): `nursery-size` 8m/16m/32m only
traded fewer nursery collections for longer ones, `soft-heap-limit=768m` tripled the major collections and the total
pause (0.85 s to 3.5 s), `evacuation-threshold=30` changed nothing. A smaller live heap and less garbage bound the
pauses.

**Socket buffer canaries.** Each game connection reads into its own receive buffer (`Skua.Core.Headless/Net/ReceiveBuffer.cs`),
never pooled, released only after its last read completed (a pending read is ended by closing the socket, never by a
cancellation token). Guard bands, poison in every byte not holding received data, and a quarantine of released buffers
(checked on every new connection, on dispose and at each heartbeat) catch any write outside a read; a violation is
logged at once (`SOCKET BUFFER CANARY:` in logcat and the events log). Always on, also in Release.

## Background and foreground

The engine, its log and the ViewModels live for the whole process; each activity gets a fresh view. While the activity
is stopped (`AppBootstrap.SetUiVisible(false)` from `MainActivity.onStop`), engine snapshots and console lines are not
pushed into the bound properties and lists: snapshots keep only the latest, console lines wait in a bounded queue
(`BoundedFeed`, twice the 600 visible lines). On `onStart` the latest snapshot is applied once and the queue is flushed,
or, if it overflowed during a long run in the background, the console lists are rebuilt once from the engine's buffer.
So a script logging for hours in the background costs no UI work and the return to the foreground at most one rebuild.

**Avalonia workaround (`RenderFence`).** In Avalonia 12.1.x, `surfaceDestroyed` (app going to the background) releases
the window and only asks the compositor to stop at its next commit; a frame already being drawn keeps using the
destroyed surface (AvaloniaUI/Avalonia#22728; fix proposed in PR #22738, not in 12.1.6). A surface callback registered
after Avalonia's (`Diagnostics/SurfaceWatch.cs`) waits, at most 500 ms, for the compositor's render lock (private,
reached by reflection once; without it nothing happens), so no frame is drawing into the window when Android destroys
it. Remove it once the Avalonia version in use has the upstream fix.

## Scripts

Scripts run on unmodified Skua.Core through `Skua.Core.Headless.Host` (`HeadlessSkuaSession`: ScriptManager,
compiler, IScriptInterface on the headless Flash bridge). The bridge between the app and Skua is
`Skua.App.Droid.Scripting/SkuaScriptHostAdapter.cs`, an `ISessionScriptHost`.

**One session.** The adapter creates the one `HeadlessSkuaSession` of the process when the engine starts; its
`HeadlessGame.Session` is the engine's `AqwSession`, so the engine, Skua's services and the Flash bridge always share
one session. Login goes through Skua's own code (the game's login, then `Servers.SetLoginInfo` + `EnsureRelogin`). A
logout keeps the session object and forgets every credential in place: Skua's login info, the game's loginInfo
(username, password, server list) and the session's credentials and token (`HeadlessGame.ForgetLogin`,
`AqwSession.ForgetCredentials`). Without a session host (tests) the engine keeps its old behaviour: a fresh
`AqwSession` per logout.

**Server list.** Skua's relogin reads the server list through `IServerListProvider` (a Skua.Core seam; the desktop
registers none and keeps its own fetch). The headless host's provider reads `api/data/servers` from game.aq.com over
HTTPS with the headers the site requires, and falls back to the list the HTTP login returned. Skua.Core's own fetch
(plain http to content.aq.com, which Android's network security config refuses) is never attempted. Skua.Core's
GitHub client credential is only ever sent to HTTPS GitHub hosts.

**Reconnects: one owner at a time.** While a script compiles, runs or stops, or Skua's relogin is pending or running,
Skua owns reconnecting (its AutoRelogin option); the engine shows "Reconnecting (script relogin)" and its own loop, if
on, only waits. Otherwise the engine's loop reconnects, through Skua's login code. The app's *Auto reconnect* setting
is applied as Skua's AutoRelogin at every script start (the desktop's AutoRelogin box); a script may change it, and
Skua turns it off when the script stops, as on the desktop.

**Assemblies are loaded once per process.** Mono on Android never collects AssemblyLoadContexts, so every reload of
a CoreBots-sized assembly would leak about 10 MB. ScriptManager's `LoadContextFactory` (a Skua.Core seam whose
desktop default is unchanged) hands it a `StoreScriptLoadContext`, which loads every script and include image
through `ScriptAssemblyStore`, keyed by the image's SHA-256 and the identities of the script assemblies it binds to.
An unchanged CoreBots is loaded once; an edited one is loaded once more, next to the old one; re-running a script
loads nothing. The memory line shows the count ("N script asm").

> **Consequence: static state survives between runs.** On the desktop each run gets fresh statics (new load
> context). Here a reused assembly keeps them: a static field set by one run is still set at the next start of any
> script using the same assembly (for example `CoreBots.Instance` and anything CoreBots keeps in statics). Scripts
> that assume fresh statics behave as if started twice in a row without reloading. A restart of the engine (memory
> banner or Dashboard) gives fresh statics.

**Version reported to scripts: 1.8.5.0.** CoreBots' `SkuaVersionCheckerAsync` returns early for "1.8.5.0" (its
VibeSkua marker); for any other version it requires Windows 10 and stops every script. See
`SkuaScriptHostAdapter.ReportedSkuaVersion`.

**Compile-time compatibility rewrites** (`Skua.App.Droid.Scripting/DroidScriptCompat.cs`). Skua.Core has a seam,
`IScriptCompileRewriter`, that `Compiler` applies to each syntax tree before it emits (the desktop registers none and
compiles as before). The app registers `ScriptMemberRedirector` in both of an engine's Skua sessions (the engine's and
its `:compiler` process's): a call of a static member, bound by Roslyn's semantic model (any qualification, an alias,
`using static`), is compiled as a call of the same-named member of a shim in Skua.Core (`Skua.Core.Scripts.Compat`)
when the shim has an overload with exactly the same parameter and return types. Instance calls, method groups, a
script's own type of the same name and overloads without a mirror are left alone; only the callee is replaced, on its
own line, so compile errors keep their line numbers. What is redirected:

| Call | On Android |
|---|---|
| `Process.Start` (4 overloads) | a web link (or `explorer <link>`) opens through the app (logged while no browser opener is set); anything else (CoreArmyLite's `Skua.Manager.exe`, `notepad`, `cmd`, `msiexec`) is logged in the script log and skipped, returning null, instead of a `Win32Exception` |
| `Environment.MachineName` | `VS-` + 12 random hex digits, created once in the main process's `files/droid/machine-name.txt` and read by every slot: CoreArmyLite's room number (`getRoomNr`: machine name, user name and the hour) is the same in every slot of one phone and differs between phones (Android answers "localhost" everywhere) |
| `File.WriteAllText/Lines/Bytes(Async)` | under the army sync folders (`options/`, `%AppData%\Skua`): a temporary file next to the target, then a rename (a symlink is written through); elsewhere unchanged |
| `File.AppendAllText/Lines/Bytes(Async)`, `File.AppendText` | the whole content in one write at the end of the file under an fcntl lock (other processes) and a process lock (threads); `AppendText` keeps what is written until the writer is flushed or disposed. Readers take no lock |

Not redirected: `OperatingSystem.IsWindows*` / `RuntimeInformation.IsOSPlatform`, on purpose: the only gate on them in
auqw/Scripts is CoreBots' updater, which on "Windows" would download and start an `.msi` (the reported version skips
it); constructors (`new FileStream(path, FileMode.Append)`, `new StreamWriter(path, true)`). The rewriter's identity
(a hash of the redirect list and every shim member's signature) salts every compiled-script cache key, the script's
and each include's (`ScriptManager.RewriterSalt`): changing the rules recompiles; without a rewriter the keys are the
old ones. `ScriptCompatTests` covers each redirect, what is left alone, line numbers, the mirror signatures, the
cache keys through the compiler process, and six processes appending 2000 lines each (all 12000 intact; with .NET's
own appends 10416 were intact in the same run).

**Unattended dialogs.** Message boxes never wait: yes/no questions get *No*; a choice of several buttons gets the
declining one when offered (Cancel / No / Abort / Close), else None / Skip / OK / Continue, else the first button; a
single button is pressed. Confirmation and input dialogs (the grabber's buy and sell quantities) are declined. Every
question and its answer is logged as a `dialog` warning in the Console. Script option windows are skipped (saved
options are used).

**Options.** *Options* on the Scripts page compiles the selected script (later starts reuse the compile) and edits
the options it declares (Skua's `Options` / `MultiOptions` lists: toggles, numbers, text, enum choices), saved to
`options/<storage>.cfg` where Skua reads them. Transient options are shown read-only (reset every run).
*CoreBots options* edits CoreBots' own settings (`options/CBO_Storage(<user>).txt`: class and gear sets, private
rooms, delays...); the keys are read from the synced Core*.cs sources. Without that file CoreBots uses its defaults.
The same file has proper pages under Settings > Tools > *CoreBots options* (see Tools).

**Status.** The Scripts page and the Dashboard show the running script, its run time and Skua's counters (kills,
deaths, quests, drops, relogins); the script log (`script` lines), Skua's debug output (`skua`, debug level) and
dialogs go to the Console.

**Why it stopped** (`Core/Scheduler/StopTriage.cs`). Every stop or failed start gets a verdict on the script status
(`ScriptStatus.Verdict`): **Script problem** (an exception thrown in the script's code, or the script stopped itself:
CoreBots' own last log line, "Bot stopped due to a crash"), **App problem** (an exception thrown in this app or the
headless client, or in Skua's code running on the headless bridge, with the game calls the bridge could not answer
during the run from the Flash gap log), **Setup** (does not compile, file missing, not logged in or disconnected,
network or server, out of memory, missing items or bank per CoreBots' message, a script refused by the script check),
or nothing wrong (finished, Stop pressed). Where an exception was thrown is decided by the first stack frame that is
not .NET's own: an assembly of a script load context is the script's, `Skua.App.Droid*` and `Skua.Core.Headless*` are
the app's, other `Skua.*` is Skua's (its argument checks count as the script's). The Scripts page shows the sentence
and who to tell, with *Details* (the exception and its stack, the unanswered game calls, the last 15 script, dialog and
warning lines); the Console gets a "Why it stopped:" line, the queue prefixes its entry's error with the blame, and
Diagnostics shows it (Engine section, and a "Last script stop" section in the share bundle).

**Memory watchdog.** Follows the script state: never restarts while a script compiles, runs or stops; compile
samples (Roslyn's transient peak) are neither the start-up baseline nor "over the threshold"; the idle grace starts
when the script ends.

**Compiling (the `:compiler` process).** Roslyn never runs in the engine process. Before every start and every
*Options* read, `SkuaScriptHostAdapter` asks its compiler (`ScriptPrecompiler`) to compile the script and its includes
into the compiled-script cache; Skua's own start then finds every assembly there and only loads it (through
`ScriptAssemblyStore`). The compiler is a bound, non-exported service in its own process (`Compiler/CompilerService.cs`:
`:compiler` for the main engine, `:compiler2`..`6` for army slots), protected by the signature-level `SLOT_IPC`
permission, messages checked for `sendingUid == myUid` both ways. The process takes its engine's HOME from its own
name, so it compiles into that engine's scripts folder and cache with the keys Skua.Core computes (same paths and
modification times; the request names only a script, which must be a `.cs` file inside that folder, and the engine's
reference-set identity, refused if it differs). `ScriptCompileWorker` builds the same Skua session as the engine (the
APK's reference images, the desktop namespaces, version 1.8.5.0, the store load context) and calls Skua.Core's
`ScriptManager.CompileToCache` (Compile without creating the script object). Cache files are emitted to a `.partial`
file and renamed, so a killed compiler never leaves a truncated assembly. One compile at a time across all compiler
processes (a lock file in the main files folder): slots compiling at once wait in turn instead of adding up their
peaks. The engine binds for one request (`BIND_AUTO_CREATE | BIND_IMPORTANT`: the compiler gets the engine's
foreground-service priority), unbinds on the answer, and the process ends itself 2 s after it is unbound and idle.
A compile error comes back as Skua's (`Compile error: ...`). If the compiler dies (Android kills it for memory), fails
or does not answer within 10 minutes, the engine compiles in its own process only when the device keeps 512 MB (or
twice Android's low-memory threshold) free after a compile's 430 MB peak; otherwise the start fails with the reason.
Each compile is logged: who compiled, how many assemblies, the time, the compiler's peak and this process's RSS, heap
and collection counts. Measured on Linux (CoreCLR, CoreBots + CoreFarms, CoreAdvanced, CoreStory, CoreDailies, cold):
in the engine process the compile peaked at 344 MB RSS (+256 MB, 213 MB allocated); through the compiler process the
engine peaked at 112 MB (+23 MB, +0.3 MB heap retained) and the compiler at 322 MB before it exited. A cached start
reads no reference image: they are `LazyScriptReferenceProvider` references read when a compilation binds them and
kept only while one uses them (before: 7.3 MB read and kept for the process; 21 MB retained after a cold compile, now
12 MB if the engine ever compiles itself). The game view and the script queue go through the same start; a start
never waits on the UI thread (the engine's start is asynchronous and the binding callbacks only hand over a Binder).

## Community scripts

*Sync community scripts* downloads github.com/auqw/Scripts (branch Skua) into the script folder, with its folder
structure, so `//cs_include Scripts/...` resolves: the repository's `scripts.json` index (path, size, SHA-256 of every
script), then only new or changed files, six at a time; plus `Skills/AdvancedSkills.json` (reloaded into Skua's skill
sets before the next run), `QuestData.json` (merged, quests seen in game are kept) and `JunkItems.json`.

* Host: `https://raw.githubusercontent.com` only. No GitHub API calls, no token.
* Paths are validated exactly like imports (`ScriptLibrary.ResolveDestination`); download URLs must start with
  `https://raw.githubusercontent.com/auqw/Scripts/` (`ScriptRepositorySync.AllowedDownloadPrefix`), with no dot
  segments, query or credentials. Files the repository does not list (your own scripts) are never touched.
* Every entry must carry a SHA-256 (the real index has one for all); entries without are refused. A download whose
  length or SHA-256 differs from its entry is not written: it counts as failed and is logged.
* An index listing more than 10,000 entries or more than 256 MB in all fails the sync before anything is written.
* A 429 (or 403 with rate limit headers) stops the sync and says when to retry; what was downloaded is kept and the
  next sync continues from there (files whose SHA-256 matches are skipped). Server errors are retried twice.
* It runs as engine background work: the foreground service keeps the process alive while it runs in the
  background, and *Cancel* stops it.

Measured once from Linux: 1953 scripts (13.2 MB) in 28 s.

Reference images scripts compile against are packed as APK assets under `assets/script-refs/` by
`ScriptReferences.targets`; the tests compile real scripts through Skua.Core against exactly that set.

**Whole-repository audit** (`Skua.App.Droid.Tests/ScriptAuditTests.cs`, opt-in): clone auqw/Scripts somewhere
disposable, then

```sh
TMPDIR=/some/tmp SKUA_SCRIPT_AUDIT_REPO=/path/to/Scripts SKUA_SCRIPT_AUDIT_OUT=/path/report.md \
  dotnet test Skua.App.Droid/Skua.App.Droid.Tests --filter "FullyQualifiedName~ScriptAuditTests"
```

It compiles every script of scripts.json through `ScriptCompileWorker` (the `:compiler` process's code: the APK's
reference images, rewrites included; `SKUA_SCRIPT_AUDIT_REWRITE=0` without them), groups the failures by cause, scans
each file with its includes on Roslyn's semantic model for Windows-only APIs (Process, MachineName, OS checks,
registry, WinForms, P/Invoke, Windows paths) and for every Flash call with a constant path or callback, and probes each
one on a logged-in `HeadlessFlashUtil` (fake server), reading the gap log. Counts are per script through its includes.
`SKUA_SCRIPT_AUDIT_BASELINE=<earlier .json>` compares. Measured on the Skua branch of 2026-11-28 (1959 scripts, about
1.5 min on 4 cores): 1946 compile, the same with and without the rewrites; the 13 failures are the scripts' own (6 use
upstream Skua's `Skua.Core.ViewModels`, which this fork does not have, 6 templates and examples with missing includes
or typos, one without a public class). Direct Flash use is 63 distinct paths, nearly all from CoreBots; the two gaps
found (`uoPref.bGuild`, `sFilePath`) are answered now, and the bridge applies the `uopref` packets scripts send to
`uoPref` (CoreBots turns social options off at start and back on at the end by reading them).

## Script check (before a script runs)

Scripts run inside the app's process with everything the app has, saved logins included (see Army: a script in any
slot could read every account's vault entry). So before a script runs, the app checks that it is the community version
it downloaded and verified (`Core/Scripts/Trust/`):

* **What is checked.** The script and every file it compiles from: its `//cs_include` files transitively and its
  `//cs_ref` libraries, resolved by Skua's own `IScriptPathResolver` (every line is scanned, a superset of what Skua
  reads). Each file's SHA-256 is compared with the **official list**: every SHA-256 the repository's `scripts.json`
  listed in a verified sync (`ScriptRepositorySync` records it after the index passed its checks; versions of earlier
  syncs stay known, up to 30,000).
* **Attended start** (Scripts page, Dashboard, Daily Tracker, game view restart, *Options*, which creates the script
  object and so runs its constructor): if a file is not official, a dialog over the whole app lists the files ("differs
  from the community version", "not from the community repository", "compiled library") with **Run once**, **Always
  trust this exact version** and **Cancel**. The wording is neutral: own and edited scripts are normal. The question
  never blocks a thread (the start awaits it; Back cancels).
* **Unattended start** (the queue, Load Script to All and army slots, Skua's relogin restart): never asks. Only
  official versions and versions trusted for good run; anything else is refused with a log line, the queue's error,
  a Notification Center entry and a system notice ("Script not started"). The queue's Start/Continue and the Army page's
  Load Script to All ask beforehand, while someone is there, offering only "Always trust".
* **Every start path.** The app's own start, the options compile, and Skua's own starts: a new Skua.Core seam,
  `ScriptManager.StartGate`, is called at every `StartScript` (relogin restart, `RestartScriptAsync`) right before the
  file is read. "Run once" covers Skua's restart of that run, unless a file changed in between; the next start by hand
  asks again.
* **"Always trust" is keyed by content**: a SHA-256 over the contents of the files that are not official (sorted).
  Any edit to one of them asks again; an update of an official include (CoreBots) does not.
* **Settings > Scripts**: *Check scripts before they run* (on by default), the official list's age, *Forget trusted
  versions*.

**Where the decisions live.** `files/droid/script-official.sealed` (the official list) and `script-trust.sealed` (the
switch and the trusted versions), in the main process's folder (army slots read the same files, never write). Each is
authenticated with HMAC-SHA256 under a 32-byte key that is an entry of the Keystore-protected secret store
(`no_backup/secrets`, entry `script-trust-key`, AES-256-GCM with the non-exportable Keystore key), bound to its
purpose (the two files cannot be swapped). A file that fails the check is ignored as if absent: no official list
(everything asks or is refused), nothing trusted, the check **on**. The switch is deliberately not in `settings.json`,
which any script could rewrite. A Keystore that fails transiently verifies nothing for now and never makes a new key.
Without a secret store (desktop preview) the key lives in memory for the process only.

**Threat model and what is left.**
* It stops unverified code **before it first runs** without the user knowing: an imported or edited script, a
  community file changed on disk, a planted include. It is a tripwire with a clear question, not a sandbox.
* It does not protect against a script **the user allowed**: such a script runs in-process with the app's rights; it
  can read the vault, call the secret store and seal its own trust entries, or patch anything in memory. The seal only
  raises the bar from "write a file" to "write code against this app's internals". Android has no sandbox inside a
  process.
* Trust in the official list is trust in github.com/auqw/Scripts (HTTPS, fixed owner and repository, per-file
  SHA-256); a malicious commit there is official.
* Skua's compiled-script cache (`Scripts/Cached-Scripts`, keyed by a hash of the source) is not covered: code that
  already ran could plant an assembly there under the name of an official script's compile. Only code that ran can do
  that.
* Between the check and Skua reading the file there is a short window (`StartGate` runs right before the read);
  only code already running in the app, or another app process, could swap a file in it.
* Existing installs start with no official list (nothing on disk is trusted from before): until the first sync after
  the update, community scripts ask once by hand and the queue refuses them. A sync also repairs edited community
  files.

## Tools

Advanced Skills and CoreBots options are pages of the Tools hub (Settings > Tools), registered by `SkillToolPages.AddTo`
next to the game and notification pages. System back goes up inside the page first (a question, the rotation editor, a
class), then to the hub, then to the settings.

**Advanced Skills** (desktop: AdvancedSkillsView). Classes and their rotations from `UserAdvancedSkills.json` (what
Skua's `AdvancedSkillContainer` loads and scripts use), searchable; per rotation: edit, delete, back to the community
version; new rotations and modes; reset everything to the community file. The editor has the desktop's options (mode,
use if available / wait for cooldown, timeout, reset on target change, skills 0-5 in order) and per skill its rules
(wait, own HP, MP, a party member's HP above/below in % or points, one aura or several with AND/OR on you or the target,
skip if not available). Files are read and written by `Skills/SkillSetStore.cs` in Skua's JSON; a saved rotation is
built by the desktop's own `SkillItemViewModel.Convert` and Skua's `AdvancedSkillsParser`, other rotations are left as
they are in the file, and Skua's container is reloaded (the next `LoadAdvanced` of a script uses it; a running script
keeps the rotation it already loaded, as on the desktop). Two slips of the desktop parser are corrected on the way in
so that open + save changes nothing (checked over every rotation of the community file): the skip flag after an aura
rule, and "<" multi-aura checks after a ">" one (the desktop editor loses both on save).

*Community updates and edits.* The sync refreshes `AdvancedSkills.json`; before each run (and when the page opens)
`SkillSetStore.UpdateFromCommunity` merges it into the user file against `UserAdvancedSkills.base.json` (the community
file it was last merged with): untouched rotations take the new version, edited ones stay, deleted ones stay deleted,
the user's own stay, new ones are added. The desktop instead only adds classes and modes the user file lacks (so
untouched rotations stop updating and deleted ones come back); before this version the app overwrote the user file.
Skua's container would also download the file from GitHub itself and merge in the background: the host turns that off
(`HeadlessSkuaOptions.ConfigureSettings`), so there is one writer.

**CoreBots options** (desktop: CBOptionsView, CBOClassSelectView, CBOClassEquipmentView, CBOLoadoutView,
CBOOtherOptionsView), for the logged-in account. Classes: solo, farm, dodge and boss class (the character's enhanced
classes and "[Current]") with the rotation mode (modes the class has in Advanced Skills) and gear switching;
Equipment: helm, armor, cape, weapon, pet and ground item per slot from the inventory; Options and Other: the desktop's
lists (private rooms with the desktop's public-room warning, room number, delays, quest limits, stop map, boosters,
nation, PvP, bot creator); plus "More settings CoreBots reads" (keys from the synced Core*.cs no tab writes). Reload
reads the file, Load character re-reads classes and gear keeping the selections. The class and equipment logic is the
desktop's `CBOClassSelectViewModel`, `CBOClassEquipmentViewModel` and `CBOLoadoutViewModel` (compiled in) on Skua's
services of the engine's session (`IBotEngine.SkuaServices`). The file is written in the desktop's order and format;
unlike the desktop, lines no page knows are kept after them unless CoreBots would read a written line for them anyway
(it matches keys by prefix: the old editor's "ActionDelay" is read from "ActionDelayNr"). Names and paths go through
`CoreBotsOptions.FileFor` (account-name characters only, inside the options folder).

**Why `Skua.App.Droid.Linked`.** The desktop ViewModels keep their namespace `Skua.App.Avalonia...`. Visible to the
other projects, that namespace would hide the `Avalonia` namespace from code in `Skua.App.*` namespaces that writes
`Avalonia.Xyz` (several files do). So `.Core` references it with `Aliases="desktop"` and `PrivateAssets="all"`, and the
views bind to `.Core` wrappers (`SkillRow`, `AuraCheckRow`, `CoreBotsSlot`, ...), never to desktop types.

## Control page

There is no game rendering, so the Control tab (bottom bar: Home, Scripts, **Control**, Console, Plugins, Settings)
shows the game schematically and lets you act by hand. It took World's place in the bar: the World lists (inventory,
temp, bank, quests, drops, monsters) open from Control's *Lists* button, and Back returns to Control.

**Bank (large banks).** Accounts with expanded bank space hold more than `iMaxBankSlots` (3000 items measured); the
reply limit is 32 MB (a synthetic 3000-item bank in the live item shape, ~45 fields with long descriptions, is 3.5 MB;
5000 items 5.9 MB) and nothing limits the item count. The world model inserts the reply in one pass keyed by ItemID
and takes the parsed items over without copying (was a search per item under the model's lock: 0.7 s for 3000 items,
4 s for 5000 on a desktop CPU; now 0.11 s and 0.2 s including the fake server's side).

*Skua's item lists* (`HeadlessFlashUtil.ItemLists.cs`). The model keeps a version per list (`WorldModel.BankVersion`,
`InventoryKey`, `TempInventoryVersion`, `HouseInventoryVersion`: any handler touching a list advances it, a read that
cannot change it does not). The bridge parses each list once per version and element type. The bank is parsed per
item: the model never changes a bank item in place (a changed stack is stored as a changed copy, an item moved in from
the backpack is copied; only a `setGameObject` under `world.bankinfo` or a reset advances its generation), so after a
move only the new item is parsed (`WorldModel.ReadBankItems`; 24 MB -> 0.4 MB for 3000 items). The backpack's equipped
class shows the class points as its quantity (they change every kill): only that item is redone. Skua.Core's lookups
(Contains, GetItem, TryGetItem, GetQuantity, IsMaxStack of Bank, Inventory, TempInv, House) read a shared immutable
snapshot with name and ID indexes through an optional `IFlashUtil` capability (`IItemListSnapshots`, `ItemLookup`) and
copy only the item they return; the desktop has no such bridge and runs the interface's own code. Names compare as
before: ignoring case (Skua's assemblies are woven with Caseless), first match in list order (`ItemLookupTests` checks
every lookup against a fresh parse, with duplicate names, case variants, classes, quantity 0 and the class points).

*Text the bridge returns.* What skua.swf returns is AS3's `JSON.stringify` of the game's values, carried by Flash as
XML that the Windows FlashUtil unescapes once: scripts get the stringified text unchanged. The bridge writes the same
text (`JsonUtil.ToJson`): only `"`, `\` and control characters escaped, `& ' < > +` and non-ASCII as they are
(System.Text.Json's default writer escaped them as `&`...), numbers as AS3 Numbers. Strings are neither escaped
nor decoded: names with `&amp;` (which Skua's LoadoutService and some scripts undo with `Replace("&amp;", "&")`) come
that way from the server; the community QuestData.json, dumped through Flash, has both `Crag &amp; Bamboozle` and
`Crag & Bamboozle` for the same item. `FlashTextTests` checks the raw text, the typed reads and the item-list
snapshots with both forms.
`Items` still gives a new list of new items (a script may change it): 0.4 MB for 3000. The bank's JSON text is built
only for a raw `getGameObject` of the path and held weakly. `GameClient.Character()` copies the item lists only when
they changed. The app's bank rows (the same list instance while the bank is unchanged) are built without copying
each item's stored object (`GetBank(raw: false)`: 12 MB -> 1.4 MB per rebuild); a count or one item never copies the
bank (`BankCount`, `FindBankItem`). The World lists are read on a worker thread (throttled like the Control page) and
only shown on the UI thread; the Control page's Bank tab (a plain list in the page's scroll view) shows at most 100
items with a search box. The Junk list sums quantities by lookup instead of scanning the bank per item.

**Reputation** (a tab of the World lists): every faction of Skua's `IScriptFaction.FactionList` (the headless client's
rank math) with name, ID, rank, reputation in the rank, the rank's span, what remains and the total; highest rank
first, searchable by name or ID with the lists' filter, a progress bar to the next rank and MAX at rank 10
(`Core/World/Reputation.cs`). It is read on a worker thread when the world changed, at most every 400 ms (the Control
page's interval), only while the tab is shown and the app is in the foreground.

* **Map**: map and room, server, and the map's cells as tiles in map order: the frame labels of the map file
  (`Skua.Core.Headless/Maps`, downloaded once and cached); when the file cannot be read (LZMA) the cells seen in the
  room data (monsters' and players' cells, Enter). Each tile shows live/total monsters and other players; yours is lit,
  cells with live monsters have an orange edge. Tap a tile to move there (the cell's default pad: Spawn, else Left,
  else its first pad, as skua.swf's jumpCorrectRoom); the pad row moves within your cell.
* **Cell**: your HP and target; monsters (name, level, HP bar, state) with *Attack* (the client's attackMonsterID:
  target plus auto attack); players (level, state, afk) with *Go to*; skill bar slots 1-5 (the client's readiness
  rules: cooldown, global cooldown, mana, target); Cancel target, Rest, Resurrect (when dead); drops with Pick up /
  Reject.
* **Actions**: *Travel* (join a map, with the last 8 joined maps; /goto a player by name; everyone in the room),
  *Shop* (load by ID; each item with price and the client's checks: unmet materials or quest, gold/AC, membership,
  reputation, how many can be bought; Buy), *Quest* (load by ID; requirements, progress, rewards; Accept, Turn in),
  *Bank* (load; bank to backpack and back; Sell from the backpack while a shop is loaded).

How it works: `IControlBackend` (Core) is implemented by `Skua.App.Droid.Plugins/Control/ControlBackend.cs` on the
engine's one Skua session, created next to the plugins (`IPluginBackends.Control`, so the script host adapter is
unchanged). Reads come from the headless world model and client rules (`HeadlessGame`); actions go through Skua's
script API (`Map.Jump`, `Combat.Attack`, `Skills.UseSkill`, `Shops`, `Quests`, `Bank`, `Inventory`, `Drops`,
`Player.Rest/Goto`), the client rules (`GameClient.Resurrect`, `ShowQuests`) and `GameCommands.JoinMapAsync` (for the
server's refusal text). The page never builds a packet; raw packets stay in the Console's packet logger.

Safety: one action at a time; while a script runs, every action first asks "A script is running; do it anyway?";
buying (quantity and price, AC purchases in red), selling, bank moves, quest turn-ins and rejecting a drop ask for
confirmation. Actions wait for the game's own throttles (`world.lock`: shop, buy, sell, quest, rest, map transfer);
moves within the map are spaced 0.5 s and /goto 3 s apart by the page, skills by the client's cooldowns. Names typed
for maps and players are checked (letters, digits, `-`, `_`, spaces for players) before anything is sent. Failures
show on the page and go to the Console (source `control`); nothing there throws into the UI.

Cost: the page reads the game only while it is open and the app is in the foreground, at most every 400 ms (2.5 UI
updates per second), on a worker thread; a list is replaced only when its content changed. In the background it does
nothing; returning reads the latest state once.

## Game view (Dashboard and Control page)

The real game, on demand: Ruffle (the Flash emulator's web build) in a WebView, ported from the spike in
`Skua.Droid.RuffleSpike`. AQW allows one session per account (a second login kicks the first), so the view is a switch,
not a second session: while it is open the bot is logged out.

**The switch** (`Core/GameView/GameViewSwitch.cs`, states Headless, Preparing, Opening, Open, Returning):

* *Open game view* asks first when a script or the queue runs. The queue is stopped keeping its position
  (`ScriptScheduler.SuspendForGameViewAsync`; the interrupted run is not counted). A single script is stopped (not
  paused: a paused script keeps Skua's relogin in charge, which would log back in and kick the view) and offered again
  afterwards ("Start X again?").
* The engine then hands the account over (`IBotEngine.HoldForGameViewAsync`): an intentional logout through Skua
  (`ISessionScriptHost.ReleaseSessionAsync`, relogin option off) that keeps the login in memory, phase `GameView`,
  its reconnect loop cancelled and refused, logins and script starts refused, no automatic memory restart. The
  foreground service stays up (the phase counts as active), so the engine process keeps its priority.
* The view is started with nothing but a random session id. It must connect within 45 s or the switch takes the
  account back.
* When the view closes (X, Back, *Return to headless* in the app, two minutes in the background, the memory guard, a
  renderer crash) it logs out in the game, waits up to 3 s for its game sockets to close, destroys the WebView, clears
  its storage and cookies, tells the engine process and ends its own process. The engine waits 2 s (3 s when the view
  died or did not confirm), logs back in with the kept login (`EndGameViewHoldAsync`: one attempt, then the reconnect
  loop if auto reconnect is on), and the queue continues at its entry.
* If the view's process dies (crash, killed for memory), the engine process sees the binder die and returns to
  headless the same way, with a notice on the card.

**Process model.** `GameViewActivity` runs in its own `:gameview` process (not exported). The WebView's GPU side is
accounted to the hosting process: with the wrong renderer it reached 2.7 GB in 20 s on the measured phone; separately,
that memory and any crash cannot take the engine down, and ending the process gives everything back. The application
class starts nothing there (no engine, Avalonia, startup tracking or exit-reason scan; crash handlers only). The view
binds the non-exported `GameViewLinkService` in the engine process (BIND_AUTO_CREATE | BIND_IMPORTANT), which also
lends the engine process the visible view's priority; the engine process never binds the view, so a view left in the
background can be reclaimed by Android (and is closed by the view itself after two minutes).

**Link** (`GameView/GameViewLink.cs`): a `Messenger` on the non-exported service; every message is checked for this
app's uid, every request names the session id, and the switch ignores anything for another session (a stale view
restored from Recents is rejected and closes).

**Auto-login.** On the game's login screen the view offers *Log in as ACCOUNT* when a password is remembered. The
switch decrypts the Keystore vault in the engine process only for the connected view of the current session (at most 5
times per view) and replies in the Messenger's Bundle; the view registers it with its report's scrubber and hands it to
the page over its private `WebMessagePort`, which calls the game's own `login(user, pass)` once the login screen shows
and drops it. Never in Intent extras, files, logs, the report or WebView storage (tests scan the sources). Otherwise
the user types on the game's screen (do not tick its Save boxes; storage is wiped anyway).

**Page, bridge, allowlists** (as in the spike, `Core/GameView`): the page is answered by the app at
`https://game.aq.com/__vibeskua__/`; `https://game.aq.com/game/...` goes to the network; game sockets go over the
private channel to `ChannelBridge`, which connects only to host:port pairs of the live server list under aq.com/artix.com;
any other WebSocket is refused by the page. One extra request is allowed, the only one the decompiled client makes by
itself outside `/game/`: `GET https://www.aq.com/game/quest.asp?userid=N&qvalue=N` (its funnel tracking), fetched by the
app (https, GET, that exact query shape, no cookies, 64 KB) and answered with CORS headers for `https://game.aq.com`
only. Everything else is blocked and counted in the report.

What `shouldInterceptRequest` never sees is held by the page's Content-Security-Policy, sent with every file the app
serves (`RequestPolicy.ContentSecurityPolicy`): `connect-src` only `https://game.aq.com`, the quest tracking URL and
the bridge URLs (so a real WebSocket, from an about:blank frame or anything else, is refused by the browser),
`worker-src`, `frame-src`, `child-src` and `object-src` `'none'`; scripts only from the page's origin, plus
`'wasm-unsafe-eval'` (compiling Ruffle's WebAssembly). There is **no `'unsafe-eval'`**: `eval`, `new Function` and
string timers are refused. Upstream Ruffle's `ExternalInterface.call(name, ...)` evaluates `name` as JavaScript with
`new Function`; our build (patch 0001, below) calls the page's `ruffleExternalInterfaceCall(name, args)` instead, a
non-writable function that reaches only the page's own skua.swf handlers (`requestLoadGame`, `debug`, `pext`, ...) and
refuses (and reports, `external_call_refused`) every other name, such as `eval`, `alert` or `window.open`, so the SWF
gets `undefined`. The shim's constructor leads nowhere near the browser's WebSocket, and WebRTC (which no CSP directive
covers) is removed from the page. Service workers: their requests get the same rules (`DecideServiceWorker`) and no
network, a service worker script is never loaded, and the page unregisters any it finds. The HTTP cache is cleared with
the storage. In desktop Chromium, Ruffle reaches the login screen and the game's socket opens over the bridge with this
policy; in headless Chromium with this exact policy and our build, a test SWF's ExternalInterface calls work both ways
(SWF to page through the dispatcher, page to SWF callbacks), `eval`/`new Function`/string timers from page scripts
throw `EvalError`, and the SWF's `ExternalInterface.call("eval", ...)` is refused.

**Low-power ticking** (our Ruffle patches 0002 and 0004, set by the page):

* *Frame pacing* (`lowPowerFramePacing`): upstream Ruffle ticks on every display refresh (60-120 times a second, each
  reading the canvas size and polling gamepads) even at 4 fps. Ours sleeps on a timer when the next frame or
  ActionScript timer is more than 30 ms away and wakes 12 ms early for the animation frame it runs in; touch, mouse and
  key input wake it at once, so taps are drawn without waiting for the next frame. The page itself runs no animation
  frame loop any more (it counted frames with one); frames are counted from Ruffle's draw calls.
* *Background* (`backgroundExecutionMode: "throttled"`): while the view is hidden (app switched away, screen off) the
  game keeps its connection (the view owns the session; the bot is logged out): Ruffle ticks once a second from a
  main-thread timer (no worker: the CSP has `worker-src 'none'`), runs the frames that fell due (up to five per tick),
  and draws nothing; the first tick after coming back draws. Upstream's choices were to pause (`"none"`: the game froze
  and its socket data piled up) or to keep ticking and rendering from a worker.
* *Loading frame rate*: the client loads at 24 fps (`setFrameRate`, which our build allows even though the
  `frameRate` option forces the rate) during the first load (until the login screen, at most 60 s), from the game
  server connection until in game, and while a map loads; on the login screen and in game it runs at the configured
  rate (4 fps by default).

**Robustness:** a request under `/game/api/` that has not answered within 30 s is aborted (the login API sometimes never
answers, leaving "Authenticating Account Info..." forever); the view pings the page every 30 s (`vgame.ping()`,
`GameViewLiveness`) and closes back to headless after three unanswered pings in a row (a stuck page or renderer); our
Ruffle's `JSON.stringify` (patch 0003) leaves out an Event's own accessors (skua.swf stringifies each SmartFox
extension event for `pext`, and upstream serialized `target`, the whole SmartFox client, on every packet) and writes
whole numbers without `.0`, as Flash does. The report's frame rate lines add Ruffle's ticks per second, the p95/p99
tick time (tick plus render) and the ticks over 50 ms.

**In game** is what the client sets when it joins a map: `sfc.isConnected`, `world.myAvatar` set and
`world.mapLoadInProgress` false (the spike polled `world.myAvatar.pMC` and never saw it), or the `moveToArea` packet
alone when game objects cannot be read. The page reports the login screen, in game and left game to the card.

**Settings** (*Options* on the card, applied at the next open): renderer webgl, pixel ratio 1, 4 fps (2/4/8), quality
low, hide players and disable FX on, kill lag off, mute on, HUD off, memory limit 1536 MB: the fastest and most stable
combination measured on a Galaxy S21 Ultra (5.2 fps, main thread ~8% busy, PSS ~820 MB; with upstream Ruffle, before
our patches). Renderers offered: webgl, canvas, auto (our build has no wgpu-webgl; a stored wgpu-webgl falls back to
webgl).

**Memory guard** (`GameViewMemoryGuard`): the view samples its PSS every 3 s, warns once at 85% of the limit, and closes
back to headless at the first sample over it or when the renderer dies; if its main thread cannot close within 8 s,
the process tells the engine and ends itself. The HUD (fps, main-thread load, memory) is an optional overlay and the
report (*Report*, shareable) is the spike's.

**Ruffle** is our own build of upstream Ruffle v0.7.1 (MIT OR Apache-2.0, licenses shipped) plus a small patch
series written for this app (`ruffle-patches/`, applied in order with `git apply`; nothing taken from other forks):

| Patch | What |
|---|---|
| 0001 | `ExternalInterface.call` goes to the page's `ruffleExternalInterfaceCall(name, args)` instead of `new Function` (no `'unsafe-eval'` needed; without a dispatcher every call fails) |
| 0002 | `lowPowerFramePacing` (timer sleep between distant frames, input wakes) and `backgroundExecutionMode: "throttled"` (1 tick/s from a main-thread timer while hidden); nothing is rendered, and the canvas is not measured, in background tick mode |
| 0003 | AVM2 `JSON.stringify`: whole numbers without `.0`; an Event's own accessors (`target`, `currentTarget`, `type`, ...) left out |
| 0004 | `setFrameRate(fps)` / `frameRate` on the player API, also when the `frameRate` option forces the rate |

Only the WebAssembly "extensions" module is built (Android WebView supports all of it; upstream also ships a fallback
for old browsers), with the webgl and canvas renderers (no wgpu/WebGPU: the measured worst renderer, now not offered),
so the wasm is 9.2 MB instead of 14.3 MB.

`build-ruffle.sh` builds it: clones Ruffle at the pinned commit (blobless, without the test SWFs), applies the patches,
`cargo build --profile web-wasm-extensions --no-default-features --features canvas,webgl,console_error_panic_hook,lzma`
for wasm32 with Ruffle's own flags, then Ruffle's npm build of `ruffle-core` (wasm-bindgen, wasm-opt) and
`ruffle-selfhosted` (webpack) with a fixed version seal, and copies `ruffle.js`, the core chunk, the wasm and the
licenses to `Skua.App.Droid/GameView/web/ruffle-0.7.1-vs/` (not in git). It pins everything that decides the bytes:
the Ruffle commit, rustc 1.97.0 (installed with rustup if the default differs), wasm-bindgen-cli 0.2.127 (Ruffle's
Cargo.lock), binaryen version_129 (release tarball SHA-256), the npm packages (`npm ci` on Ruffle's lock file), no build
date, and `--remap-path-prefix` for absolute paths, so the output is checked against `ruffle-build.sha256`. It needs
git, curl, rustup, Node.js >= 22.18 and about 2.5 GB in its work directory (`RUFFLE_WORK`, default
`~/.cache/vibeskua-ruffle`, kept for incremental rebuilds; delete it to free the space); a first build takes about 5
minutes on 4 cores, a rebuild after a patch change about 2.

`fetch-ruffle.sh` (build-droid.sh and CI run it) does nothing when the pinned files are present and match; otherwise it
downloads `RUFFLE_ARTIFACT_URL` (a .tar.gz of the build folder, e.g. from a CI job) if set, or runs `build-ruffle.sh`,
and verifies every file against the pins either way. CI caches the built folder by the hash of the pins, the patches
and the build script. The APK build fails with a message if the folder is missing.

To change a patch: in the Ruffle checkout `$RUFFLE_WORK/ruffle`, `git reset --hard 89a7049` and
`git am <repo>/Skua.App.Droid/ruffle-patches/*.patch`, make and commit (or `--amend`/`rebase`) the change, delete the
old patch files and regenerate them with
`git format-patch --zero-commit --no-signature --no-numbered -o <repo>/Skua.App.Droid/ruffle-patches 89a7049`, then run `build-ruffle.sh --update-pins` and commit the patches together with the new
`ruffle-build.sha256`. Upgrading Ruffle: change the tag and commit in `build-ruffle.sh` (and the wasm-bindgen version
to the one in its Cargo.lock), rebase the patches, `--update-pins`.

## Fast Travel, Loader and Grabber (Settings > Tools)

Ports of the desktop's Fast Travel, Loader and Grabber windows, as pages of the Tools hub (`ToolsViewModel`, a list of
`ToolEntry(Title, Description, Open)`, opened from the top of Settings; the notification pages below share it). They
are added by `GameToolPages.AddTo` (as `NotificationTools.AddTo` adds the notification pages); Back closes an open
question, then the page, then the hub. Their game side is `IGameTools` (Core), implemented in `Skua.App.Droid.Plugins/Tools` on the engine's Skua
session and exposed as `IPluginBackends.GameTools` (like the Control page's backend).

* **Fast Travel**: the desktop's list itself (Skua's `FastTravels` setting, same file and `name,map,cell,pad` lines,
  `Skua.Core.Models.FastTravelEntry`); search by name, map or cell; one tap travels through Skua's `IMapService.Travel`
  (private room toggle and number, default on / 111111 like the desktop, saved in `files/droid/tools.json`; the
  tercessuinotlim detour through m22); add (with *Current*: the map, cell and pad you are in), edit, delete, clear,
  and add Skua's presets (`DefaultFastTravels`).
* **Loader**: load a shop (one ID; the Control page's `LoadShop`, which checks it arrived) or quests (`1,2 3`; Skua's
  `Quests.Load`, then waits for them) by ID, then *View in Grabber*; Skua's quest list (`QuestData.json`, kept current
  by the community script sync) with the desktop's search, select, copy names / IDs / `// name | id` lines, load, and
  *Fake* (Skua's client-only `UpdateQuest`); Skua's updater for new IDs or a range, with progress and Cancel. The input
  rules and copy formats are the desktop's (`Skua.Core.Models.Quests.LoaderText`). At most 200 rows show; search narrows.
* **Grabber**: the desktop's ten tabs (Skua's `GrabberService.Grab`), search in the desktop's summary lines
  (`Skua.Core.Services.GrabberText`), select, copy IDs / names / the desktop's Copy text, a per-row ID copy, the
  desktop's Export text to the share sheet, and the desktop's buttons per tab: Buy; Load Shop; Open, Accept, Register,
  Fake Complete, Unregister All; Get Map Item; Equip, Sell, Sell All, To Bank; To Inventory; Kill, Teleport To.
  Buying, selling, loading a shop, accepting and the bank moves call the Control page's backend (same checks and
  verification); the rest calls Skua's `GrabberService` tasks that ask nothing. The desktop's refusals apply (AC items
  that cost AC, not enough gold, one sale at a time, equipped items). *GetMap Item IDs* lists only map items the
  desktop saved before: Skua finds them by decompiling the map file with FFDec, Windows only.

Safety: the pages never use Skua's dialog service (it declines every unattended confirmation here); they ask with
their own confirmation card (`ConfirmHost`). Buy, Sell, Sell All, Get Map Item (with the desktop's quantity
questions), the bank moves, Equip and Register ask first; deleting, clearing and adding presets in Fast Travel ask;
the quest list update asks. While a script runs every action first asks "A script is running; do it anyway?". One
action at a time per page; long Grabber tasks (Kill) and the quest update can be cancelled. Actions go through Skua's
API and the client's own throttles (`world.lock`).
## Packet Spammer (Settings > Tools)

Port of the desktop's Packet Spammer (`PacketToolPages`, `PacketSpammerViewModel`, `Core/Packets/PacketSpammer.cs`):
a list of game packets sent in turn, one every interval, Start/Stop, add, remove, clear, send once; the list and its
options are kept in `files/droid/tools.json`. The desktop's "send to client" is left out (no client to show them).

Limits, because spamming is what gets accounts flagged (the page says so, and every Start asks with that warning):

* only one-line client game packets (`%xt%zm%command%room%...`, at most 2000 characters); SmartFox system messages,
  JSON and `login`/`firstJoin` are refused; at most 50 packets in the list;
* the interval is at least 1 s, and never below twice the send pacer's "slow down" gap or four times its normal gap
  (`SpammerLimits.MinimumFor`, from `IBotEngine.GetConnectionDetails`); a shorter one is raised and the question says so;
* a run sends at most 500 packets (the page's "at most" can only lower it);
* packets go through the engine's paced send queue like any other (no "Raw packet sent" line each; the run is logged
  once at its start and end, source `spammer`);
* a run stops by itself before the next packet when the account is not online, when the connection changed or dropped
  during the run (even if the engine already reconnected), when a packet was not sent, or when the server sent a
  "slow down" warning (the connection's counter of them went up).

## Packet Interceptor (Settings > Tools)

Port of the desktop's Packet Interceptor (`PacketInterceptorViewModel`, `Core/Packets/PacketInterception.cs`). The
desktop redirects the Flash socket through Skua's localhost `CaptureProxy` and runs `IInterceptor`s on each message;
headless there is no separate client, so the interceptor chain sits in `AqwConnection` itself
(`AqwConnectionOptions.Interceptor`, `Skua.Core.Headless/Net/PacketInterception.cs`): outbound game packets are offered
in the writer just before they are written, inbound messages in the reader after framing and decompression and before
the world model applies them. The engine sets its one `PacketInterception` on its session's connection options, so
every connection (reconnects included) uses it.

* **Rules** (at most 30, applied in order, kept in `tools.json`): direction (out, in, both), an optional command
  (matched against every command the message carries, the desktop's `PacketCommands.Parse`, compiled in through
  `Skua.App.Droid.Linked`), an optional text to find (case-sensitive), and either *replace* (every occurrence) or
  *block* (drop). A block rule needs a command or a text; each rule has its own switch; Up reorders.
* **Master switch**: off by default and at every start of the app (never saved); turning it on asks with the warning;
  the Console logs on/off (source `interceptor`). While off, or on without an enabled rule, each message costs one check.
* **Log**: every message a rule changed or dropped (time, direction OUT / IN / BLOCK as on the desktop, the rules,
  the desktop's categories, before and after, scrubbed with the engine's secret scrubber), newest first, at most 300,
  searchable, cleared, shared as the desktop's export lines (`[OUT] packet`). It refreshes every 0.5 s only while
  the page is shown. Diagnostics shows the switch and counters; the connection counts changed and dropped messages.

Safety limits, enforced by the connection, not by the rules:

* nothing is offered before the connection's character has loaded (after the first `moveToArea`, the character data
  and the inventory): the SmartFox handshake, the login with its token, the login response and the character load
  are never seen, changed or dropped; every reconnect starts over;
* SmartFox system (XML) messages are never offered, only `%xt%` and JSON game messages;
* a message that contains a redacted secret (the login token) is passed on untouched and not offered;
* the messages the connection's own safety depends on are never offered: outbound `login`, `firstJoin`,
  `retrieveUserData` (the liveness probe); inbound `loginResponse`, `warning` and `server` (the "slow down" warnings
  the send pacer reacts to), `multiLoginWarning`, `logoutWarning`, `logout`;
* a changed outbound message must still be one `%xt%` packet without NUL whose command is not protected, a changed
  inbound one must still parse as a game message; otherwise the original is used (logged). An interceptor that throws
  is logged and the original is used. A dropped outbound packet completes as "not sent" and does not move the pacer.

## Calendar (Settings > Tools)

Port of the desktop's Calendar window (`CalendarToolPages`, `CalendarViewModel`): server time (US Eastern), the daily
reset (server midnight) and weekly reset (Thursday to Friday) countdowns with their progress, and the AQW boosts of
artix.com's calendar, running now (time left, progress) and coming (at most 14). The rules and the fetch moved from
the desktop ViewModel into Skua.Core (`Skua.Core/Services/AqwCalendar.cs`), which the desktop window now calls with
its signatures unchanged.

* Source: `https://www.artix.com/calendar/` (the script array of the page), then, for boosts that began in the last ten
  days or begin today, their event pages' meta description (how long they run, whether they are another Artix game's).
  Hosts: `www.artix.com` (and `artix.com` for event pages). The app reads event pages only over https:// on those two
  hosts (`AqwCalendar.IsArtixHttps`); others keep the default length (Double ALL 72 h, other Double boosts 48 h, else
  one day). Android's network security policy refuses plain http anyway.
* Time is the phone's clock corrected by the `Date` header of the calendar's answer, as on the desktop.
* The countdowns tick every second only while the page is open and the app is in the foreground; the calendar is
  read when the page opens and the last read is 30 minutes old, or with Refresh; a failed read keeps the last list.
* Not verified against the live page: artix.com is not reachable from the container this was built in (the network
  proxy refuses the host). The tests use a synthetic sample in the shape the desktop's parser reads
  (`Skua.App.Droid.Tests/Fixtures/artix-calendar.sample.html`), not a recording.

## Diagnostics (Settings > Tools)

Port of the desktop's Diagnostics, Runtime helpers and log windows (`DiagnosticsToolPages`, `DiagnosticsViewModel`,
`Core/Diagnostics/DiagnosticsReport.cs`). Read on a worker thread once a second, only while the page is open, the
Settings tab shows the hub and the app is in the foreground.

* **Engine**: connection phase and status, script and its state, run time, Skua's counters, background work, whether
  packet capture and the packet interceptor are on.
* **Connection** (`IBotEngine.GetConnectionDetails`): server and host:port, state, client version, latency (the time
  from writing a request the server always answers, such as character data, quests, a shop or the bank, to reading
  its answer, measured in `AqwConnection`; last and moving average), packets per minute in and out over the last
  minute (from the connection's counters), totals, the send queue and drops, the pacer's gaps, slow-down warnings,
  liveness probes, time since the server last sent anything.
* **Memory**: RSS and peak, PSS (`/proc/self/smaps_rollup`, read on demand) split into the app's own memory and code
  and mapped files, what is swapped out (zram; above 64 MB the phone is short of memory), managed heap in use and held
  by the collector, what lies outside the managed heap (RSS minus the collector's: the runtime, native libraries,
  code), the allocation rate since the last heartbeat, total allocated, GC collections, GC pauses (the stall probe's
  longest stall since the last heartbeat and the last one over 0.1 s, with the collection that ran in it), loaded
  script assemblies, thread pool, the watchdog's threshold, mode and current verdict. The memory line on the Dashboard
  shows the managed heap next to the RSS ("725 MB (heap 150)").
* **Device**: thermal status (SEVERE and above: Android throttles the CPU), thermal headroom, battery temperature,
  level and charging, and whether the cool-down holds the queue.
* **Flash gaps**: `HeadlessFlashUtil`'s gap log (Missing / Impossible / Approximated, name and argument shape, count,
  what was answered instead), most frequent first.
* **Process exits**: the exits Android reported (the `previous exit (...)` lines the crash reporting writes to the
  events log), newest first, and whether a crash report waits.
* **Runtime helpers** (desktop Runtime window, read only): Skua's registered quests, the drop grabber's list, the
  boosts chosen; an opt-in switch for Skua's own event recorder (`IDiagnosticsService`: script starts and stops,
  waits, relogins) whose events are listed.
* **Share / Copy**: one text bundle of every section, the gap log, the exits, the last 150 events log lines and the last
  150 engine log lines, scrubbed: the engine's registered secrets (password, login tokens, webhook URL), the
  scrubber's credential-like key/value patterns, Discord webhook URLs, e-mail addresses, and the account and
  character names (replaced by `<account>`).

## Pause and resume

*Pause* (Scripts page, Dashboard, notification action) uses Skua's own pause unchanged
(`ScriptManager.SetPausedAsync`, the desktop's Pause button and hotkey): the skill timer pauses and the script
thread blocks on `ScriptPauseEvent` at its next `Bot.Sleep` / `Bot.Wait` call (every wait loop of Skua and CoreBots
goes through them); *Resume* stops Skua's auto attack and releases the thread. Nothing in it needs Flash or a window,
so it works headless as is. The adapter mirrors `ScriptPaused` into `ScriptStatus.Paused`; everything that shows the
script state shows "Paused" (Scripts page, Dashboard, notification, heartbeat). A paused script is still busy: the
memory watchdog does not restart, the wake lock stays, and the session keeps its keepalive and AFK clearing (they
live in the connection, not in the script). A script that never calls Sleep or Wait does not stop until it does.
Stop works while paused (Skua cancels the wait). If the connection drops while paused, Skua's relogin restarts the
script unpaused, as on the desktop. The notification's Pause/Resume action is an explicit, immutable PendingIntent
to the engine service, which is not exported.

## Cool-down (Settings > Background)

Optional, **off by default** (`Core/Diagnostics/Thermal.cs`, `ThermalGuard`, read every 20 s): *Hold the script queue
when the phone gets hot* at a chosen Android thermal status (MODERATE, **SEVERE** by default, CRITICAL, EMERGENCY).
At that level the queue waits before its next run (`ScriptScheduler.SetHold`: "Holding before X: the phone is hot
(...)"); a run in progress goes on, nothing is stopped. With *Also pause the running script* the running script is
paused with Skua's pause as well. When the phone cools to MODERATE (or one level below the chosen one, if that is
lower) the queue continues and a script the cool-down paused resumes. Each change is logged and shown in the
Notification Center and as a system notice ("Cooling down" / "Cooled down"). The status needs Android 10+; on older
phones only the battery is shown and the cool-down never triggers.

## Script queue

The desktop's Script Scheduler, on the Scripts page (*Queue* tab; *Add to queue* in the Library tab). The queue
(`Skua.App.Droid.Core/Scheduler/ScriptScheduler.cs`) lives with the engine in `EngineHost` for the whole process, not
in a ViewModel: it keeps running in the background (the foreground service and its wake lock stay up while it runs,
also between runs), and a recreated activity shows the same state. The notification shows the current entry
("Queue 2/5: Gold farm (run 1/3)"); its Stop stops the queue's script and with it the queue.

**Per entry**: display name (desktop default: the file name, "Name (2).cs" for a second copy), runs (or repeat until
stopped), stop after N minutes (the entry's total run time, paused time excluded), wait before the next run, on
error: skip / stop the queue / retry N times, and two profiles:

* *Script options*: the entry's own Skua option storage `Queue_<script>_<id>` (the desktop's scheme), edited in the
  usual options editor and saved by Skua as `options/<storage>.cfg`. The run starts with Skua's `OverrideStorage` set
  to it and `SilentConfig` on; both stay set until the next start, so Skua's relogin restart of the script reads the
  same profile (the desktop clears it when the script stops, so its relogin restart falls back to the script's own
  options).
* *CoreBots profile*: CoreBots' settings (edited over the account's current CBO file) stored with the entry and
  written to `options/CBO_Storage(<account>).txt` right before each run of the entry. The file then keeps the last
  applied profile. Without a profile the file is left as it is.

Dialogs are answered by the headless policy (see *Unattended dialogs*). Errors are shown as one plain-English
sentence ("The script does not compile: ...", "The script crashed: it used something that was not there
(NullReferenceException: ...)"). Playlists (queue plus settings) are saved by name in `files/droid/playlists/`; a
loaded playlist leaves out entries whose script is gone. *Continue* runs from the entry the queue stopped at.

**Relogin.** Ported from the desktop: a run that ends while the account is disconnected (the engine was not online
during or right after it) is not counted ("Disconnected"); the queue waits for the connection. If Skua's relogin
restarts the same script (it does after a drop while a script runs, when AutoRelogin is on), the queue adopts that
run: no second start, nothing skipped. If the account is back and the script was not restarted within 8 s, the
queue starts the same entry again. Before every run the queue waits until the account is online (the desktop's
"Scheduler Paused"). The script's Stop (any page, the notification) and logging out stop the queue.

**Memory and restarts.** Script assemblies are never unloaded (Mono), and the app reuses identical ones through
`ScriptAssemblyStore`, so re-running a script costs nothing but a long queue of different scripts grows memory. The
watchdog only restarts when no script runs and the engine was idle for 30 s, which a queue rarely is. So between two
runs (never during one, never before the first run after a start) the queue asks `EngineHost`: if memory is over the
threshold and an automatic restart is allowed now (auto restart on, threshold not too low, 3 min uptime, 15 min since
the last automatic restart) and the session can be restored (a remembered password), the engine restarts. Before
every restart (this one, the watchdog's, the restart button) the queue saves its position with "resume after the
restart"; after the restart's login (or, if the login could not be resumed, once the user logs in) it continues at
that run: the entry that ran is not repeated and the next one is not skipped. A restart while the queue waited for a
reconnect mid-entry runs that entry again. The desktop has no equivalent (its queue is in memory only). If the
process dies without a planned restart (crash, killed), the queue is not resumed by itself: it shows "Interrupted"
and *Continue* resumes there. The state (`files/droid/queue.json`) is written at every step; it holds no secrets.

## Plugins

The desktop app's three plugins are built in (Plugins tab): each has an on/off switch and, where it can run, a page.
Their state and options live in `files/droid/plugins.json` (app-private, no secrets). The desktop plugins themselves
cannot be loaded: their windows are Avalonia 11 and this app is Avalonia 12, so their UI-free logic is reused instead.

| Plugin | Here | How |
|---|---|---|
| Daily & Weekly Tracker | everything: daily/weekly quests, ultra boss lockouts, refresh, batch loading, refresh after a turn-in, after a script stops and every 5 minutes while open, Start for the matching community script | the quest table and the status checks are in `Skua.Plugins.Shared` (UI-free); the desktop plugin compiles the same files in |
| ButlerV5 | one account: follow any player by name, go to / jump to a player, follow options, recent targets, players in the room, the log | `PlayerFollower` (the desktop follower's in-room logic; it finds the player through the game instead of the master's sync file); `AccountConfig.cs` compiled in unchanged |
| Cosmetics | listed, cannot be switched on | every action only changes what the local game view draws (equipment slots and art, colours, pet, fake `genderSwap` packets to the client); it sends nothing to the server, and saved outfits are catalog art, not owned items |

**ButlerV5, army work.** The roster (master, followers), summon all, release and quest sync are on the Army page (see
Army), mediated by the coordinator instead of the desktop's sync files; the order/decline handshake is not ported. Not ported because they cannot matter
headless: quest bypasses, quest cloning, unlock-all and the level fake (client-side gates; the headless client has
none), AntiLag and the butler display options (nothing is drawn).

**Third-party plugin DLLs are not loaded.** The desktop loads any DLL from its plugins folder with `Assembly.LoadFrom`
and runs it with full trust. On Android that would need: a file picker or download into app-private storage (Android
forbids executing code from shared storage), `AssemblyLoadContext.LoadFromStream` (no file paths in the APK sandbox),
plugins built against Avalonia 12 or against a UI-free plugin contract the app renders itself (every existing plugin
opens Avalonia 11 windows), and Mono never unloading them. The security cost is the real obstacle: a loaded plugin runs
inside the app's process with everything the app has, the Keystore-decrypted password while logging in, the session
token, the account's characters, network access and the foreground service, and Android has no sandbox inside a
process. It would need at least an explicit warning, a hash or signature allowlist, and the same review as a script,
which already runs with these rights (scripts are source compiled on the device; a DLL is opaque).


## Army (several accounts)

The Army page (top bar: **Army**, next to the connection pill; the six bottom entries stay as they are, since a
seventh would make every label unreadable at phone width, and Back from Army returns Home) runs several AQW accounts
at once. With no army account the app is exactly the single-account app: slot 1 is the engine every other page uses.

**Hybrid: light and full accounts.** A full engine (Skua.Core, Roslyn, a real CoreBots script) costs 300-450 MB of
RSS at rest and ~430 MB more while CoreBots compiles (measured on the S21 Ultra), so most army members are light:

| | Light (default) | Full |
|---|---|---|
| Where | the main process, any number (memory policy) | slot 1 = the main process's engine; slots 2..6 = processes `:acct2`..`:acct6` |
| What runs | `Skua.Core.Headless` only: one `AqwSession` (socket, world model) + the game's client rules (`GameClient`), on a `HeadlessBotEngine` without a script host | the same engine as single-account mode (Skua.Core host, scripts, queue, plugins) |
| Does | follow a master (local account or a player by name), fight with a rotation, rest and resurrect, pick up drops (whitelist, junk, reject others), accept and turn in a quest up to a limit, Jump All, Jump All to Player | everything a script can do, Load Script to All, Jump All, Jump All to Player |
| Memory | 0.25 MB managed heap per online session measured in the tests (small fake world); admitted at 8 MB | 450 MB at rest + 430 MB compile peak admitted |

An account switches between light and full in the account editor: it is logged out where it ran (light session
disposed, or slot process ended) and logged in again in its new place by the next Log in / Start All. Load Script to
All only targets full members; light ones are skipped with a message (give them Fight or Quest instead). The game view
(Ruffle, another worktree) is not offered for light accounts: a light account has no Skua engine to hand over; promote
it to a full slot first.

Light accounts use Skua's own rotation strings (Advanced Skills, `1 H>70% | 2 | 3S | 4WW500`) through Skua's static
parser (`AdvancedSkillsParser`; no Skua.Core service is created): HP/MP rules, the skip flag and the wait rule are
judged; aura and party rules count as met (logged once). Each light member fights with its class's "Base" rotation
when Advanced Skills has one. Skua.Core.Headless keeps no per-process state besides the socket buffer canaries'
locked diagnostics, so many sessions coexist (`ArmyLightTests` runs four against four fake servers at once).

**Processes and IPC.** Slots 2..6 are declared statically in `AndroidManifest.xml` (`SlotService2`..`6`, one class per
process, since a component runs in the one process the manifest names). Each is a foreground service (specialUse) in
its own process, so Skua.Core's process-wide state (Ioc.Default, messengers, `IScriptInterface.Instance`) never mixes.
The coordinator (the main process) starts them with explicit intents that carry an action only, binds them and talks
to them with `Messenger`s: each message's Bundle carries one UTF-8 JSON `SlotMessage` (`Core/Army/SlotProtocol.cs`,
versioned, 256 KB limit, ops hello/snapshot/log/servers/login/logout/joinMap/gotoPlayer/loadScript/startScript/
stopScript/pause/resume/worldLists/acceptQuests/autoReconnect/restart; events snapshot and log, coalesced every
500 ms). `RemoteBotEngine` is the UI's `IBotEngine` for a slot; `SlotEndpoint` serves it in the slot. Security: the
services are not exported, require the signature-level permission `${applicationId}.permission.SLOT_IPC` (declared by
the app; Debug and Release get different names), and both sides drop any message whose `sendingUid` is not the app's
own. No credential crosses: the coordinator names the account id, and the slot decrypts that account's password from
the Keystore vault itself. Each slot decrypts only its own entry by behaviour; this is not a security boundary: every
process of the app is the same Linux user with the same Keystore, so a script in any slot could read every account's
entry (and bind the main process's services). Names (maps, cells, pads, players, option profiles, script paths) are checked on the slot
side before anything is sent.

**Compiling in the army.** Each full slot compiles through its own compiler process (`:compiler2`..`6`, the slot's HOME and
cache; see Scripts, Compiling), never in the slot process; one compile at a time across the app (the main engine's and
every slot's), so a Start All of CoreBots scripts costs one compiler peak at a time. The memory policy still admits a
full slot with its compile peak (the compiler process is what holds it now).

**One notification.** Android lets each process's foreground service post its own notification; all slot services
use the main service's notification id, and Android keeps a shared id while any foreground service of the app still
uses it, so the user sees one persistent notification. The coordinator writes the army line into it ("Army: 3/4
online · 1 script(s) · 1.3 GB"). While light sessions are online the main service stays up even when slot 1 is offline.

**Data per slot** (`Core/Army/SlotLayout.cs`): slot N's process pins HOME to `files/slots/acctN`, so its Skua dir
(settings, quest data, skill files, compiled scripts) and the app's own files (`droid/`: settings, resume, queue,
`slot.json`) and its `diagnostics/` are its own; TMPDIR is `app_slotcache/acctN`. Its `Scripts/` folder links every
entry of the shared script folder (symlinks) except the per-slot `Cached-Scripts/` and `LoadoutEnhancerTemp.cs`, so a
community sync by the main app is seen by every slot at its next start; slots never sync or import. Skill files and
`QuestData.json` are copied in at slot start (Skua rewrites them: no shared writers). Skua's `options/` folder and
`%AppData%\Skua` are shared with the main process (army sync folders, below). One Keystore store for all:
`aqw-account` (single mode, unchanged) and `aqw-acct-<id>` per army account. `SlotLayout.Collisions` checks that no
two slots share a writable folder (the army sync folders are shared on purpose: links into the main Skua dir).

**Army sync folders** (`Core/Army/ArmySyncFolders.cs`). Community army scripts coordinate their clients through files,
which on the desktop every client of the PC sees, since they all run as one Windows user with one `%AppData%` (the
Manager starts each client with only `-u/-p/-s`): the whole `%AppData%\VibeSkua\options` folder is common to all
clients there. What auqw/Scripts uses:

| File | Who | Written / read |
|---|---|---|
| `options/<name>.log` | CoreArmyLite `ArmyLogging` (`setLogName`, `sendDone`, `isDone`, `waitForSignal`, `StartFarm*`) | `File.AppendText` + `WriteLine("<player>:done:<msg>")`; polled with `File.OpenText`/`ReadLine` (`StartFarm*` about once a second; `waitForSignal` up to 10 tries 700 ms apart (`Core.Sleep`), then 500 ms); `FileMode.Create` to clear. No script calls `setLogName` today, so these calls are only live in private scripts. |
| `options/Butler/<player>.txt` | CoreBots (`Join` on a locked map while `ButlerOnMe()`), CoreArmyLite `Butler()` | `File.WriteAllText(map)`; read with `File.ReadLines().FirstOrDefault()`; deleted at CoreBots start |
| `options/Butler/<follower>~!<master>.txt` | CoreArmyLite `Butler()` (marker), CoreBots `ButlerOnMe()` | `File.Create`; listed with `Directory.GetFiles` on each join; deleted at stop |
| `options/PvPArmy-<p1>-<p2>.sync` | Prototypes/DoomArenaPVP | `File.WriteAllText(state)`, polled with `File.ReadAllText` (retry on exceptions) |
| `%AppData%\Skua\<x>.sync` | CoreUltra / Ultrasv3 `WaitForArmy` (Army/Farm, ArmySpiritOrbs, ultras), `fbs_mute.sync` | read-modify-write with `File.WriteAllLines` (not atomic), polled every 500 ms, entries `<user>\|<class>:<0/1>:<unix time>`, stale after 10 min, self-healing (each member re-writes its line every tick) |
| `%AppData%\Skua\Options\<x>.sync` | CoreUltra / Ultrasv3 `ResolveSyncPath` (`CheckArmyProgress`, `EquipClassSync`, `UltraItemCheck`, `ArmyBool`, ...) | `UpdateEntry`: a `Global\SkuaSync_<md5>` named mutex, then temp file + `File.Replace` (atomic); read with `FileShare.ReadWrite` and 50 ms retries |

The army log and the PvP file are named at run time directly in the options folder, so sharing named sub-folders
cannot make them visible: every full slot's `options` is a **symbolic link to the main process's options folder**, and
its `.config/Skua` a link to the main process's `files/.config/Skua` (on Android nothing else of the app lives there).
Per-account files in the shared options folder stay separate by name, as on the desktop: `CBO_Storage(<account>).txt`,
the Army page's per-account profiles `Army_<script>_<account id>.cfg`, the queue's `Queue_<script>_<guid>.cfg`.
A script's default option profile `<storage>.cfg` is now one file for all members, as on the desktop (a CoreArmyLite
roster `player1..N` set on the Scripts page reaches every slot); turn on per-account profiles for different options
per member. A slot from before this layout is merged at its next start (newer copy of each file wins, temp-and-rename)
and its old folder kept as `options.before-sharing`; Skua's migration marker is written so Skua never copies
`%AppData%\Skua` (sync files) into a Skua dir. If a link cannot be made the slot runs on its own folder (logged) and
option profiles are copied in as before. Directory symlinks in app-private storage are the mechanism the shared script
folder already uses on the phone.

*Atomicity.* Our writers into the shared folder replace whole files (temporary name unique per process, then rename):
CoreBots settings (`CoreBotsOptions`), merged files, and Skua's option profiles (`OptionContainer.Save`, Skua.Core:
temp-and-rename, falling back to the previous in-place write where the rename is refused, so the desktop behaves as
before when another client holds the file). `ArmySyncTests` reads both from a third slot while two writers replace
them: never a half file (with the in-place write the reader sees empty profiles). Scripts' own writes are the
scripts': `File.WriteAllText` truncates then writes, so a poller can read an empty file (every reader above treats it
as "not yet" and polls again); CoreUltra's `UpdateEntry` is atomic. **Appends are not safe across processes on .NET
for Unix**: `FileMode.Append` seeks to the end at open and writes at that offset (no `O_APPEND`, and `FileShare.Read`
locks nothing between writers), so two clients appending at the same moment can overwrite each other's line. Measured
on Linux (CoreCLR, same CoreLib as Android): 6 processes x 2000 `File.AppendText` lines gave 8687 lines, 7681 intact,
of 12000. On Windows the second appender gets a sharing violation and CoreArmyLite retries. This only concerns
`ArmyLogging` (`sendDone` writes once, so a lost line leaves the party waiting); no current community script enables
it. Scripts' `File.Append*` / `File.AppendText` and whole-file writes into these folders are now redirected at compile
time to locked appends and temp-and-rename writes (Scripts, *Compile-time compatibility rewrites*). The
named mutex is not relied on (Mono's named mutexes may be per process); CoreUltra's temp-and-replace keeps its files
whole either way.

**Light accounts** take no part: they run `Skua.Core.Headless` sessions without a script host, so no CoreBots or army
script runs for them and they never write these files. An army script waits for every name in its roster: list only
full members (slot 1 = the main engine, slots 2..6) in `player1..N`, or the script waits for a light member forever.

**Accounts** (`files/droid/accounts.json`, no secrets): id, account name, display name, server, tags, light/full and
full slot, plus the Butler roster and recent jumps. Each account's password is saved with it in its own vault entry,
bound to the account name. One account per full slot; full slots allowed: 2 by default, up to 6.

**Logins are staggered** (`LoginStagger`): one login at a time across the army (Start All, a card's Log in, the light
sessions' relogins), each start at least 2 s plus 400-1000 ms of jitter after the previous one (the desktop's Login
All spacing and Skua's relogin jitter), 3 attempts with 800 ms x attempt + jitter between them, no retry for refused
credentials, a missing password or "logged in elsewhere".

**Memory policy** (`MemoryAdmission`): before a light or full member starts, `ActivityManager.MemoryInfo.availMem`
minus what was started in the last 20 s must still leave max(512 MB, 2 x Android's low-memory threshold) after the
member's estimate (full: 450 + 430 MB; light: 8 MB); full members are also limited to the configured number of full
slots. The page shows slot 1 + light memory, each slot process's RSS, the total, free memory and how many more of each
kind fit. Each slot process has its own memory watchdog, and a restart restarts only that process (alarm to its own
service, then it logs its account back in from the vault). The main process's watchdog does not restart while light
sessions are online in it (a manual restart still can; Start All brings the light accounts back). After a restart
of the main process the coordinator re-binds slot processes that kept running.

**ButlerV5 army parts**, coordinator-mediated (no sync files): Master and Follower on each card; Summon all (light
followers keep following the local master: /goto, then its cell and pad, join its map when /goto keeps failing; full
followers /goto it once), Release, Sync quests (followers accept what the master has accepted; optional every 5 s).

**AQW rules.** The decompiled client has no per-device or per-IP rule. What it does: `multiLoginWarning` (one session
per account: logging the same account in twice kicks the first, so one account is never in two slots),
`logoutWarning` (a kick with a duration, capped at 60 s, during which the client hides the login button), per-client
action cooldowns (`World.coolDown`, "Action taken too quickly") and the server's "slow down" warnings (each
connection's send pacer). Login throttling is server side and unpublished; the desktop spaces its logins (Login All 2
s, account manager 1 s, army queue 3 s, relogin 800 ms + 400-1000 ms jitter) and so does the army.

## Notifications, junk and Discord (Settings > Tools)

`NotificationHub` (`Skua.App.Droid.Core/Notifications`) is created with the engine and runs without any UI. Skua's game
and script messages reach it through `IGameEvents` (`Skua.App.Droid.Scripting/SkuaGameEvents.cs`); the message handlers
only queue, one background worker does the rest, so the Flash bridge and the script thread never wait.

* **Notification Center**: the desktop's entries and filters, newest first, at most 500, kept in
  `files/droid/notification-history.json` (scrubbed like crash reports).
* **Notify Drop**: a watch list (`|`-separated input, whole name, case-insensitive) in `files/droid/notify.json`. A watched
  item dropped or obtained posts a notification on its own channel "Watched drops" (`DropNotifications.cs`, default
  importance; `EngineService` is untouched); tapping opens the app; one notification per item, alerting once while shown;
  a secure lock screen shows only "A watched item dropped" unless item names are allowed there.
* **Current drops**: the World page's Drops tab picks up, rejects, picks up all, and adds a drop to the watch or junk list.
* **Junk Items**: Skua's `IJunkService` and its `JunkItems.json` in the script folder (the desktop's file and format; the
  community sync replaces it like the desktop's auto-update does). Sell all junk (equipped items kept). Android adds
  *reject junk drops automatically*: Skua's `RejectExcept` for the junk drop, unless the running script asked for it or it
  is watched. The headless bridge's `rejectExcept` closes the rejected drops in the world model, as the game client does.
* **Discord webhook**: the URL must be `https://` on discord.com, discordapp.com or their canary./ptb. subdomains,
  `/api[/vN]/webhooks/<id>/<token>`, optionally `?thread_id=`; it is a credential, so it is encrypted in the Keystore
  secret store (`no_backup/secrets`, entry `discord-webhook`), registered with the diagnostics scrubber, never logged or
  shown again. Cards (`WebhookPayloads`): Script Started, Farming Session Concluded, Script Error (script name only),
  Kicked/Disconnected & Relogging, Scheduler Paused (`NotificationHub.NotifySchedulerPaused`), Rare Drop! for watched items
  (30 s per item). They carry script, item and map names, counts and durations; the character name only when allowed
  (else "VibeSkua Bot"); `allowed_mentions` is empty. One queue (`DiscordWebhookSender`): 429 waits for `retry_after` /
  `Retry-After` (at most 60 s, 5 attempts), an empty bucket delays the next message, 2 messages per second at most, the
  oldest message is dropped when 50 wait.
