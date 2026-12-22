# ADR-0021 — Browser client for Vortex Arena and stock Xonotic servers

**Status:** Proposed (2026-11-19, Phase 0)

**Scope of supersession:** When accepted, this supersedes the web deferral in [ADR-0012](ADR-0012-platform-scope.md). ADR-0012 continues to define desktop, dedicated server and mobile scope.

## Context

Vortex Arena needs a playable C# browser client for both its own dedicated servers and stock Xonotic servers. Godot 4.7.2 still lacks an official C# web exporter. The draft LibGodot stack adds a static engine library that a normal .NET browser publish can link. The browser target lacks raw UDP, uses WebGL 2 Compatibility, and needs bounded work and allocations on its main thread. Native clients and the dedicated server have existing behavior and release gates to preserve. [Godot's tracking issue](https://github.com/godotengine/godot/issues/70796) · [LibGodot draft](https://github.com/godotengine/godot/pull/123930)

## Decision

1. Add a single-threaded `browser-wasm` target using static LibGodot, WebGL 2 Compatibility and managed AOT. Target .NET 10 LTS and qualify the exact workload and engine stack together. Prefer a vetted stable Godot base with pinned backports. The project owner approves the base and any unreleased pin. Follow [ADR-0017](ADR-0017-engine-patches.md) for source pins, pre-export validation and content checks on the published binaries.
2. Carry the authoritative Vortex protocol over WebRTC data channels for web and ENet for desktop. One server hosts clients on both transports. Snapshots use unreliable, unordered delivery and events use a reliable channel. Use HTTP for browser discovery and signaling. The prediction and wire semantics in [ADR-0005](ADR-0005-custom-netcode.md) and [ADR-0010](ADR-0010-determinism-and-numerics.md) remain in force. Add a bit-identical test of the browser and desktop prediction step on a common fixture.
3. Include stock legacy multiplayer in browser v1. Preserve the separate DarkPlaces client and its QuakeC interpreter in the browser, following [ADR-0019](ADR-0019-legacy-compatibility-mode.md). Add a WebRTC-to-UDP relay, master directory and session-authorized package fetch path as described in the [gateway design](../specs/legacy-web-gateway.md).
4. Use conditional browser paths for networking, renderer, IO, native dependencies and per-frame work. Retain the desktop configuration, ReadyToRun where supported, and the ppc64le exception. A browser release must pass the [phase tracker](../web-port-2026-11-19.md) gates, including local end-to-end play, a stock server map download, real-data CI and comparable native release performance.

## Consequences

- The project owns the LibGodot backport until it can qualify upstream support. Exact revisions, ABI and build flags belong in the engine lock and reproducible build instructions.
- Legacy play needs a gateway with tightly restricted egress. Stock Xonotic sees the shared gateway IP. Placement and operation are owner decisions. A deploy requires explicit approval.
- Keep legacy local hosting through in-process loopback and qualify a browser mod host that meets [ADR-0020](ADR-0020-wasm-sandbox-csharp-guests.md). Stream cleared Xonotic base packs from the project content origin. These paths are in addition to the required stock legacy multiplayer path.

## Alternatives considered

- Official C# web export would reduce engine maintenance and is currently unavailable. Deferral would miss the requested browser scope.
- The older Mono-embedding proposal is excluded by the workstream. LibGodot uses the .NET browser publishing path and static linkage.
- A WebSocket gameplay path would impose TCP head-of-line blocking during packet loss. Keep HTTP on the control and asset paths.
