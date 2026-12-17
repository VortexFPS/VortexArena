# Vortex Arena — planning

**Vortex Arena** is a fork of **Xonotic**, ported from QuakeC-on-DarkPlaces to **C#-on-Godot 4**.

This folder is the **architecture & decision archive** — the durable design context behind the project:
the target architecture, the ADRs, the subsystem specs, postmortems, and parity audits. Start with
[`ARCHITECTURE.md`](ARCHITECTURE.md) for the system overview, or [`../docs/README.md`](../docs/README.md)
for day-to-day player, developer, and server operator guides.

> **Product roadmap vs. internal trackers.** Public release milestones (**Alpha**, **Beta**, **1.0**)
> live in [`../ROADMAP.md`](../ROADMAP.md) (generated from [`../docs/roadmap.yaml`](../docs/roadmap.yaml)).
> Granular internal port tasks remain in [`TODO.md`](TODO.md), [`FIXME.md`](FIXME.md), and
> [`WISHLIST.md`](WISHLIST.md). The rest of this folder is for *why* and *how it's designed*.

## How to navigate

| Doc | Purpose |
|---|---|
| [`ARCHITECTURE.md`](ARCHITECTURE.md) | The target system architecture, solution layout, and how the pieces fit. Read this first. |
| [`GLOSSARY.md`](GLOSSARY.md) | Shared vocabulary (Quake/QuakeC/Darkplaces/Godot terms). Read this second. |
| [`RISK-REGISTER.md`](RISK-REGISTER.md) | Living list of risks, owners, status, and mitigations. |
| [`OPEN-QUESTIONS.md`](OPEN-QUESTIONS.md) | Decisions that still need a human/stakeholder call. |
| [`parity/`](parity/) | **Parity system** — how faithfully the port reproduces a *pinned* Base revision, and where it falls short. |
| [`upstream-watch/`](upstream-watch/) | **Upstream watch** — the weekly routine tracking new original-Xonotic contributions (data + DarkPlaces) *since* the pin and deciding what to port. |
| [`decisions/`](decisions/) | **Architecture Decision Records (ADRs)** — the important, hard-to-reverse decisions, one per file. |
| [`specs/`](specs/) | Deep technical specs for each major subsystem (engine facade, assets, networking, determinism, entity model, modding). |
| [`process/`](process/) | How we work: coding standards for the port, testing strategy, track ownership. |
| [`legacy/`](legacy/) | **Archived docs & superseded trackers** — original phased `todo/`, `REMAINING-WORK.md`, per-wave notes, and completed July 2026 migration guides (`REBRANDING.md`, `BRANCH-MIGRATION.md`). Kept for historical reference. |

## The one-paragraph plan

Two separable axes of work. **Axis A** ports ~207k LOC of QuakeC gameplay to idiomatic C# — large but
low-risk, because the code is already object-oriented, deglobalized, and routes all engine access through a
single thin binding layer. **Axis B** replaces the Darkplaces engine with a Godot/C# runtime: an engine-services
facade, a deterministic 72 Hz simulation core, a custom collision/trace service, a custom authoritative netcode
layer, and an asset pipeline that loads Xonotic's existing Quake-format maps and models. We do an **idiomatic
rewrite with a "fidelity contract"** on the small load-bearing core (movement, collision, tick), and we
**front-load the three concentrated risks** (assets, deterministic sim, netcode) with vertical slices in Phases
0–3 before the large game-logic fan-out in Phases 4–5.

## Status legend (used across TODO + risk docs)

- ☐ not started · ◐ in progress · ☑ done · ⚠ blocked · ⏸ deferred

## Conventions

- ADRs are numbered and immutable once **Accepted**; supersede rather than edit.
- Every spec links back to the relevant ADR(s) and to source files under
  `Base/data/xonotic-data.pk3dir/qcsrc/` (the QuakeC) or `Base/darkplaces/` (the reference engine).
