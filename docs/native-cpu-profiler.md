# Native CPU Profiler (xctrace / ETW)

<img width="960" height="454" alt="image" src="https://github.com/user-attachments/assets/7e076878-c54e-4772-a79a-b77c36582b6e" />

Records native CPU samples — with Apple's `xctrace` (the command-line side of Instruments' Time Profiler) on macOS, and with ETW kernel sampling through the Windows Performance Recorder (`wpr.exe`) on Windows — and shows them as a mixed native + managed call tree inside the Editor. Unlike Unity's Profiler, it doesn't depend on profiler markers: every sampled stack is shown down to the engine and system functions where the time is actually spent, with the Mono JIT frames of the Editor resolved back to their C# method names.

**Open:** `Window > Analysis > Native CPU Profiler`

### How it works (macOS)

1. **Record** — the tool runs `xctrace record --template 'Time Profiler' --attach <pid>` against the chosen process. The work runs in a detached shell script that leaves marker files in the capture folder, so a recording survives domain reloads (e.g. entering Play Mode while recording).
2. **Export** — once recording stops, `xctrace export` dumps the trace's table of contents and the `time-profile` table to XML.
3. **Parse** — the export is streamed on a background thread into samples (thread, timestamp, weight, backtrace).
4. **Symbolicate** — native frames come already symbolicated by `xctrace`. Frames with no owning binary and no symbol are treated as Mono JIT code and resolved to managed methods:
   - **Capture of this Editor** — addresses are looked up live in the Editor's own Mono runtime (`mono_jit_info_table_find`), giving fully qualified C# method names and their assemblies. The result is saved as `symbols.json` next to the capture, so the capture can be reopened later (even after the domain is gone) with its managed names intact.
   - **Capture of another process** — Mono JIT frames can't be resolved and show up as raw addresses. IL2CPP players are fully symbolicated by `xctrace` itself, since their code is native.

If a domain reload happens mid-capture, JIT code from before the reload has been freed, so those frames are grouped under a single **[JIT code unloaded by domain reload]** node rather than being mis-resolved.

### How it works (Windows)

1. **Record** — the tool writes a minimal WPR profile (kernel `SampledProfile` with stack walks, image-load and thread events, plus `Microsoft-Windows-DXGI` Present events for frame boundaries) and a PowerShell script into the capture folder, then launches the script **elevated**: ETW kernel sampling needs administrator rights, so expect one UAC prompt per capture (none if the Editor already runs as administrator). The script runs `wpr -start … -instancename NativeProfiler`, waits for the duration / **Stop** / the target exiting, then `wpr -stop capture.etl`. Like on macOS it talks to the Editor through marker files, so it survives domain reloads.
2. **Parse** — the `.etl` is read in-process with the ETW consumer API (`OpenTrace` / `ProcessTrace`), keeping only the target process' samples. Kernel-mode and (deferred) user-mode stack parts are stitched together, and addresses are mapped to the images loaded in the process.
3. **Symbolicate native frames** — with a private copy of `dbghelp.dll` (so it never races the Editor's own use of it) and PDBs found next to the binaries (Unity Editor installs ship theirs), at the path recorded by the linker, or downloaded from symbol servers (Unity's and Microsoft's by default). Modules without a PDB fall back to their export table (names marked `[export]`) or `module+0xoffset`. Results are cached as `native-symbols.tsv` next to the capture, so reopening a capture doesn't touch PDBs again.

#### PDB downloads

Only modules that actually appear in the sampled stacks are looked up. Missing PDBs are all fetched up front, before any symbols are loaded:

- **16 downloads at a time.** Most of the cost is per-request latency at the symbol servers (lookups, redirects, "not found" answers), not bandwidth, so concurrency is what makes the difference.
- **Large files (> 16 MB) are split into 8 parallel byte ranges.** Microsoft's server redirects to blob storage that throttles each connection, so a single 80 MB PDB like `combase.pdb` would otherwise be downloaded alone for 15+ seconds.
- **Windows and kernel binaries ask Microsoft's server first**, so they don't wait on a "not found" from Unity's server.
- PDBs are cached per user under `%LOCALAPPDATA%\NativeProfiler\Symbols` (symbol-store layout), shared by every project. A PDB that no server has is remembered for 24 hours instead of being asked for again on every capture.

The status bar shows overall progress while this runs (e.g. `Downloading PDBs: 41/64 done, 16 in flight, 80 MB (…)`). As a reference, an Editor capture needing 64 PDBs (186 MB) took ~200 s when downloaded one by one, and ~33 s with this approach; once cached, symbolication takes a few seconds. The first capture after a Windows or GPU driver update has to fetch the new PDBs again.
4. **Symbolicate managed frames** — addresses outside any image are Mono JIT code, resolved exactly like on macOS (`mono_jit_info_table_find`, found with `GetProcAddress` on the Editor's `mono-2.0-bdwgc.dll`).

The **Symbols** toolbar menu toggles symbol server downloads, re-symbolicates the current capture (e.g. after dropping PDBs next to a player build) and reveals the symbol cache. **Import .etl…** loads any trace with sampled stacks (e.g. one from WPR's built-in CPU profile); the busiest process becomes the target.

Captures are stored under `Library/NativeProfiler/<timestamp>/` in the project.

### Workflow

1. Open the tool window.
2. Choose the target in the toolbar:
   - **This Editor** — profiles the running Editor (including Play Mode).
   - **Other Process** — type a pid or process name, or use **Pick** to choose from running apps (e.g. a standalone player build).
3. Set **Duration** in seconds, or `0` to record until **Stop** is pressed.
4. Click **● Record**. On Windows, approve the **Windows PowerShell** UAC prompt (the status bar says it's waiting for it). The status bar then shows elapsed time, then the export and parsing phases (including PDB downloads on Windows).
5. Once loaded, the call tree opens on the main thread with the heaviest path expanded.

Previous captures can be reopened from the **Captures** dropdown. Existing traces can be loaded with **Import .trace…** on macOS (made with `xctrace` or Instruments) or **Import .etl…** on Windows (any trace with sampled stacks); managed frames are only resolvable if a `symbols.json` cache sits next to them.

> **Tip:** keep the Game view focused / Play Mode running while recording — an unfocused Editor throttles its update loop, and the capture won't reflect normal frame cost.

### Reading the results

<!-- TODO: screenshot -->

**Frame chart** — when the capture has frame boundaries, a Unity-Profiler-like chart sits above the tree: one bar per frame, its height the frame's duration, with the sampled CPU time of the shown thread (the main thread when *All threads* is selected) filled in brighter. Spikes — frames longer than 2× the median and at least 5 ms over it — are drawn in orange; frames taller than the chart's scale are clipped with a red mark. Guides mark 16.7 ms and 33.3 ms. Hovering a bar shows its duration and CPU time.

- **Click** a frame to select it, **drag** or **shift-click** to select a range of frames; the call tree is restricted to their time span. **Double-click** clears the selection.
- **◀ Spike / Spike ▶** (view toolbar) jump the selection to the previous / next spike.
- With many frames the chart scrolls (scrollbar or mouse wheel); dragging past an edge scrolls too.
- **Frames / CPU** (view toolbar) switches back to the CPU timeline below.

Frame boundaries come from:

- **Capturing this Editor** — the tool logs a timestamp at every Editor tick (`EditorApplication.update`, which also drives Play Mode frames) into `frames.txt` in the capture folder. On Windows the timestamps are `QueryPerformanceCounter` values, the same clock ETW stacks carry, so they line up exactly with the samples. On macOS they're aligned with a **sync pulse**: right after sampling starts (and after each domain reload) the main thread spins ~30 ms inside `FrameMarkerRecorder.SyncPulse`, and the samples that land in that method give the clock offset (accurate to about one sample interval: on a Windows capture, pulse-aligned frames landed within 0.7 ms of the exact QPC-aligned ones). The pulse shows up as a ~30 ms frame at the start of the capture.
- **Capturing another process on Windows** — `Microsoft-Windows-DXGI` Present events (the source PresentMon uses), so D3D11 / D3D12 players get one frame per Present.
- Otherwise (e.g. Vulkan / OpenGL players, other processes on macOS) there are no frames and the CPU timeline is shown.

**CPU timeline** — a bar strip showing CPU time over the capture for the selected thread(s), shown when there are no frames or when **CPU** is selected. Drag across it to restrict the call tree to that time range (e.g. a single spike); double-click to clear the selection.

**View toolbar:**

| Control | Meaning |
|--------|---------|
| **Top-Down / Bottom-Up** | Top-down starts from the thread entry point down to the leaves. Bottom-up inverts the tree so the roots are the functions where time is actually spent, with their callers underneath |
| **Thread** | Show a single thread, or **All threads** (one root per thread). Threads are listed by total sampled time |
| **Managed only** | Hides native frames, keeping only managed frames plus the first native function called from managed code (usually the engine binding / icall where the time goes). Stacks with no managed frames are grouped under **[native only — no managed frames]** |
| **Expand Heaviest** | Expands the path down the heaviest children while they still account for a large share of their parent's time |
| **Collapse** | Collapses the whole tree |
| **Hidden (N)** | Opens the list of hidden call stack entries (see below). N is how many are enabled |
| **Search** | Flat list of every node whose function name matches, sorted by total time. Clearing the search reveals the selected node in the tree |

**Hiding call stack entries** — right-click a row in the call tree to hide it:

| Menu item | Effect |
|--------|---------|
| **Hide "function"** | Removes the function from every stack; its time is charged to its caller. Useful for wrappers, trampolines, `mono_runtime_invoke` and the like |
| **Hide "function" and Everything It Calls** | Drops every sample whose stack goes through the function, so it and its whole subtree disappear and the totals shrink accordingly |
| **Hide All Frames of Module "X"** | Same as the first item for every function of a binary or assembly (e.g. `ntoskrnl.exe` to fold kernel frames into the calling user code) |
| **Hide Module "X" and Everything It Calls** | Drops every sample going through the module |

The **Hidden** toolbar button lists the entries: the checkbox enables / disables each one, the dropdown switches it between *Frame* and *Subtree*, and **✕** removes it from the list (plus **Enable All / Disable All / Clear**). The list is saved per user and applies to every capture; rules that match nothing in the current capture are ignored. Hidden entries also apply to **Search**, **Export Folded…** and **Export for AI…**. When samples are dropped, the footer shows how much time is hidden. Toggling an entry keeps the tree's expanded rows and selection.

Hiding is cheap: rules are compiled into one lookup per function, and the tree is built per distinct call chain rather than per sample (bottom-up views of a 20k-sample capture rebuild in ~0.3 s, top-down in well under 0.1 s).

**Call tree columns:**

| Column | Meaning |
|--------|---------|
| **Total (ms)** | Time spent in the function and everything it called, along this path |
| **%** | Total time as a percentage of the current view (thread + time range) |
| **Self (ms)** | Time spent in the function itself, excluding its callees |
| **Function** | Function name. Managed methods are shown in blue, synthetic nodes (thread roots, grouping buckets) in orange, unresolved addresses in grey |
| **Module** | Binary or assembly that owns the function |

Double-click a managed function to open its script at the method in your code editor. **Copy Stack** in the footer copies the full call stack of the selected row to the clipboard.

The footer also shows the target process, sample count and total time of the current view, how many managed frames were resolved, and a note explaining how (or why not) managed frames were symbolicated.

### Exporting

- **Open in Instruments / WPA** — opens the raw `.trace` in Instruments (macOS) or the `.etl` in Windows Performance Analyzer (if installed) for anything the tool doesn't cover.
- **Export Folded…** — writes the current view (thread + time range, top-down) as Brendan Gregg's folded-stack format, with managed names included. Load it in [speedscope](https://www.speedscope.app) or `flamegraph.pl` to get a flame graph.
- **Export for AI…** — writes the current view (thread + time range + *Managed only*) as a self-describing Markdown report meant to be pasted into or attached to an LLM (Claude, ChatGPT, etc.) for analysis. It's pre-aggregated and pruned so it fits in a model's context window, and contains:
  - capture metadata, the active filters and a legend explaining every column;
  - CPU time per thread;
  - CPU over time in 50 buckets, with spikes (mean + 2σ) flagged;
  - when the capture has frames: frame count, median / p95 / max frame time, spike count and the 15 longest frames in the range;
  - top 50 functions by self time and top 30 managed methods by inclusive time;
  - the top-down call tree (branches under 1% pruned, pass-through chains collapsed with ` > `);
  - the caller paths (bottom-up) of the 15 heaviest hotspots.

### Requirements

- Unity 6000.2 or later
- **macOS** — relies on `xctrace`, which ships with Xcode (or the Xcode Command Line Tools)
- **Windows 10 / 11 (x64)** — relies on `wpr.exe`, which ships with Windows, and administrator rights (UAC) for each recording. Internet access to the symbol servers is needed for Windows / driver PDBs the first time they're seen (~190 MB for a typical Editor capture); downloads can be turned off in the **Symbols** menu
- Linux isn't supported: the window shows an informational message instead
- Managed frame resolution for Mono only works for captures of the Editor itself, while the capturing session's scripting domain is still alive (or from the `symbols.json` cache it writes)
