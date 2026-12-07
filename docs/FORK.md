# Native fork map

This map describes the larger native integration and identifies its boundaries. Feature presence in source is not proof of complete Roblox compatibility or successful end-to-end gameplay.

## Engine changes

| Area | Changes and source entry points | Public disclosure boundary |
| --- | --- | --- |
| World conversion | Roblox DOM compilation, asset importing, class/property mapping and compatibility identities. Native entry points include `RobloxPolyCompiler`, `RobloxAssetImporter` and `RobloxRuntimeCompatibility`. | Separately added implementations are outside this reviewed file set. Covered datamodel modifications remain included. |
| Object and service behavior | Roblox-facing service resolution, `IsA`, constructors, interaction methods and additional compatibility classes. | Existing covered files include modifications, additional classes are not automatically part of the disclosure. |
| Browser transport | Bounded snapshots, baseline progress, presentation readiness and catch-up fences for browser peers selected through the trusted room sidecar. | Existing `NetworkService.cs` changes are included. Separate browser bridge and baseline implementations remain external. Native clients retain MemoryPack. |
| Physics and movement | Transform authority, session-bound ownership generations, stale-grant rejection, character behavior, mass and collisions. | Covered `Physical.cs`, `NPC.cs` and related native changes are included. Separate ownership and mover implementations remain external. |
| Streaming | Request/integrity paths, deferred references, pending updates and bounded deletion records. | Covered integration changes are included. Separate streaming implementations remain external. |
| Scripting | Changes to Luau bindings, metatables, task results, actor messaging, module scheduling and protected calls. | Covered Luau provider and binding files are included. Separate Castella and scheduler implementations require their own provenance and license decisions. |
| Persistence | Roblox/native datastore identities, budgets, ordered operations and durable configuration requirements. | Added provider and external persistence infrastructure are outside this disclosure. |
| Hosting | Sidecar-selected browser transport, startup mode, asset-loading and shared source links. | Covered startup and project changes are included. Cloudflare platform and room-sidecar source are separate. |

Upstream already uses Luau. Hannabon modifies its execution integration. Browser Zoetrope uses MoonSharp/MoonFlat, which is a separate execution environment.

## Repository boundaries

PolytoriaHannabon is the native authority fork. Zoetrope is the browser runtime. Cloudflare supplies admission, routing and room hosting. The 29-file Zoetrope consolidation belongs to the browser runtime, it does not make those files part of the native MPL disclosure.

The native project still links a retained shared runtime when available. Do not silently replace it with a newer browser runtime because the names match. Compiler versions, protocol ABI and matching interpreter assembly must agree with the selected source snapshot.

## Source reconciliation, 2026-12-07

The 2026-12-06 public snapshot contains 612 reviewed files. Comparing its manifest with the current native checkout found two substantive C# changes after normalizing CRLF/LF differences. Those updates are included on main.

* `Polytoria/scripts/datamodel/Instance.cs` applies text and scrolling constructor defaults to the matching Roblox controls while retaining native defaults for other controls.
* `Polytoria/scripts/datamodel/NPC.cs` prevents a second jump request from reusing cached floor contact before movement updates it.

Other byte differences in reviewed C# files were line endings. The public ignore rules continue excluding assets, binaries and runtime backups. Private native working-tree changes and untracked additions have not been declared public merely because they exist.

The local fork has substantial committed and uncommitted divergence from its upstream ancestor. Ordinary Git diffs omit untracked additions, while comparing against a newer upstream tip mixes fork work with unmerged upstream changes. Use an exact source manifest and recorded common ancestor for a reproducible comparison.
