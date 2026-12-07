# Build inputs and external dependencies

This is a source disclosure, not a standalone buildable distribution. No complete build or gameplay verification is claimed for this repository.

## Direct inputs

The native project currently targets .NET 10 and Godot.NET SDK 4.7.2. It references the Polytoria source generator and NuGet packages declared in `Polytoria/Polytoria.csproj`. Those dependencies retain their own licenses and notices.

The Linux Cloudflare server path disables NativeAOT because of a recorded first-C#-type-load crash. The server configuration also needs `PT_DOCKER=TRUE`. Browser compiler pins are a separate concern. Release builds run in Cloudflare Containers, local Docker is not part of this workflow.

## Shared source links

[shared-dependencies.json](shared-dependencies.json) enumerates actual files resolved from the project's external shared-source Compile items, including wildcard expansion and exclusions. Each entry records its source path, size and SHA-256. The inventory is a snapshot, not a license grant or a promise that the file is public.

The links include protocol/state codecs, terrain support, materialization helpers, timing/input helpers, task scheduling helpers, rendering helpers and retained Zoetrope VM sources. The project conditionally uses canonical shared files when present. A standalone source tree would need the exact selected copies and adjusted paths, with duplicate compilation prevented.

These files were captured separately for private review with their existing headers unchanged. They are not inserted into this public repository or relabeled MPL. The shared mover solver, Zoetrope, Casserole and Castella were explicitly excluded from the earlier publication. Publication of an independently authored component requires a decision about that exact component and its applicable terms.

## Other required inputs

* The referenced MoonSharp interpreter assembly and its matching source/version, with its existing license. A DLL alone does not document the fork source or build provenance.
* Native Luau libraries for the selected target, and their corresponding source/toolchain provenance.
* Godot scenes, resource metadata and other project resources. Godot `.uid` and `.import` files can be important resource identity/import inputs, they are not all disposable cache.
* Assets and any required third-party notices, reviewed separately from code. Upstream trademarks and imported game content are not granted by the root license.
* Runtime configuration, sidecar/protocol versions and external persistence services for a hosted room. Publishing secrets or operational credentials is not required.

## Sorting local material

Actual source, tests and build definitions are retained for provenance review. Exact shared consumer copies are mapped to canonical owners. Backups and editor/build caches are excluded from export, not deleted from the protected checkout. Assets, binaries and resource metadata are separate categories rather than being called source or junk indiscriminately.

A complete release needs an inclusion manifest, a license/provenance decision for every added component, pinned external dependencies and build receipts. The 0.0.4 tag does not claim those requirements have been fulfilled.
