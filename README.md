# PolytoriaHannabon

Modified Polytoria engine source used by the Hannabon integration. This repository discloses the reviewed Polytoria-covered files and their modifications. It is a source snapshot, and does not contain a complete standalone application.

## What changed

The full native integration adds Roblox world conversion and API compatibility, a Zoetrope browser authority protocol, streaming and replication lifecycle handling, physics ownership, native Luau execution changes and durable game persistence. Some of those implementations are separately written components outside this public disclosure.

Read [the fork map](docs/FORK.md) for the distinction between changes present here and external implementations. Read [build inputs](docs/BUILD-INPUTS.md) before attempting a build. Referencing an external component does not mean its source is included or licensed here.

## Source identity

The common upstream ancestor is `f2e991e936a265d1ba3cfd1c815d6a6a96a3b392` in [Polytoria/polytoria-game](https://github.com/Polytoria/polytoria-game). The earlier description saying this hash was simply "through 2.0.25" was imprecise, the ancestor is newer than that tag.

The original `v0.0.4` tag identifies the reviewed disclosure published on 2026-12-06. Later commits on `main` document the fork and update covered source. They do not rewrite that tag or establish correspondence with a deployed executable.

## Licensing and scope

Polytoria-covered files and modifications to them retain MPL 2.0. See [LICENSE](LICENSE) and [NOTICE.md](NOTICE.md). Existing third-party notices retain their own terms.

The root license does not assign MPL to separate shared components, Zoetrope, MoonFlat, Casserole, Castella, imported content or artwork. No license grant is inferred from a dependency reference, class name, file location or an automatically inserted header. The shared-dependency inventory contains paths and hashes, not permission to redistribute their implementations.

Polytoria names, logos and trademarks are not licensed for reuse. This independent fork is not affiliated with or endorsed by Polytoria.
