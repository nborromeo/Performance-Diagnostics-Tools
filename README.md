# Unity Performance Diagnostics Tools

A collection of Unity Editor tools for diagnosing rendering and physics performance. All tools are embedded packages that work in Unity 6000.0 and later.

---

## Runtime Project Auditor (aka Performance Diagnostics)

<img width="1336" height="456" alt="image" src="https://github.com/user-attachments/assets/7a57c3ef-4553-4b46-b09b-163ebb6733d0" />

A unified window that runs multiple diagnostic detectors — Canvas Invalidation and Static Rebuild — simultaneously and collects all findings into a single, sortable list.

**Open:** `Window > Analysis > Performance Diagnostics`

📄 [Full documentation](docs/performance-diagnostics.md)

---

## Shader Variant Analyzer

<img width="1080" height="492" alt="image" src="https://github.com/user-attachments/assets/9a360136-a1af-402e-9fb4-35f1055f8735" />

Analyzes a shader's keyword declarations and the materials in the project that reference it, giving you a clear picture of how many shader variants are being compiled and what is driving that count.

**Open:** `Window > Analysis > Shader Variant Analyzer`

📄 [Full documentation](docs/shader-variant-analyzer.md)

---

## Build Log Analyzer

<img width="1410" height="725" alt="image" src="https://github.com/user-attachments/assets/3b0a3399-f75b-4c0a-b812-226b92014a3f" />

Parses a Unity Editor log file and surfaces timing and diagnostic data across multiple categories in a set of sortable tabs. Also generates a Chrome-compatible trace file for `chrome://tracing` or Perfetto.

**Open:** `Window > Analysis > Build Log Analyzer`

📄 [Full documentation](docs/build-log-analyzer.md)

---

## Import Activity Viewer

<img width="1189" height="330" alt="image" src="https://github.com/user-attachments/assets/dd7ee7d1-ce91-4359-a67d-70da119a84bc" />

A companion to Unity's built-in Import Activity window that groups reimported assets by cascade, so you can see the full chain of dependents each root reimport dragged along.

**Open:** `Window > Analysis > Import Activity Viewer`

📄 [Full documentation](docs/import-activity-viewer.md)

---

## Native CPU Profiler (xctrace / ETW)

<img width="960" height="454" alt="image" src="https://github.com/user-attachments/assets/399d34dd-ea80-4122-9e13-59030ce4aea0" />

Records native CPU samples of the Editor or any other process and shows them as a mixed native + managed call tree, with Mono JIT frames resolved to C# method names from inside the Editor. On macOS it drives Apple's `xctrace` (Instruments' Time Profiler); on Windows it records ETW kernel sampling with `wpr.exe` (one UAC prompt per capture) and symbolicates native frames from PDBs, downloading missing ones from the Unity and Microsoft symbol servers in parallel. Includes a per-frame chart with spike detection (Editor captures, and D3D players on Windows) for selecting one or several frames, a CPU timeline for range selection, top-down / bottom-up views, a managed-only filter, right-click hiding of functions or modules (just the frame, or the frame and its callees) with a togglable hidden list, folded-stack export for flame graphs and an AI-ready Markdown report.

**Open:** `Window > Analysis > Native CPU Profiler`

📄 [Full documentation](docs/native-cpu-profiler.md)

---

## Scene Build Optimizer

<img width="649" height="686" alt="image" src="https://github.com/user-attachments/assets/1dc8a0f1-0cc0-49f2-85b9-be0fc838debe" />

Generates optimized copies of scenes ahead of a build — without touching the authored scenes or assets — via a pluggable, explicitly-ordered set of optimizers. Ships with a Terrain Layer Optimizer that strips unused `TerrainLayer`s (detected with a Burst job over raw alphamap texture memory) and repacks the terrain's alphamaps, and a Terrain Tile Merger that combines NxN grids of adjacent Terrain tiles into fewer, larger ones with no seam in the merged heightmap or splatmap.

**Open:** `Window > Analysis > Scene Build Optimizer`

📄 [Full documentation](docs/scene-build-optimizer.md)

---

## UI Batch Highlighter

<img width="921" height="793" alt="image" src="https://github.com/user-attachments/assets/1111084c-1550-41b6-83d1-bfa48036ef22" />

Visualizes every draw batch produced by a Canvas directly in the Scene and Game views, highlighting the first and last element of each batch so you can quickly identify what is causing batch breaks.

**Open:** `Window > Analysis > UI Batch Highlighter`

📄 [Full documentation](docs/ui-batch-highlighter.md)
