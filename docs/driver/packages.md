# Packages

A project pulls in library code — minuteOS `core` and any other package — as
**lib roots**: directories with the well-defined package root (`components/`
and `targets/`, plus `package.yaml` — see `../components.md`).

Packages are declared by **name** (versions later); *where* a name comes from
is a separate concern — the `sources:` map. Resolution order: the project
`sources:` map → built-in defaults (`core` → `github:minuteos/core`) → an
implicit `./<name>` directory. A future user-level sources file and a registry
layer between the project map and the built-ins without changing declarations.

**The `core` package is implicit in every project** — no declaration needed;
it is skipped only when the project itself *is* core (its `package.yaml`
claims the name) or when mapped to `none`.

```yaml
packages: [lib-vendor, lib]   # core is implicit

sources:
  # sparse fetch from GitHub: ONLY the package root (components/, targets/,
  # root files) is downloaded - never the rest of the repository
  core: github:minuteos/core@main

  # any git URL, same sparse fetch; @ref is a branch, tag, or commit SHA
  lib-vendor: git:https://git.example.com/x/lib-vendor@v1.2

  # a directory (shared checkout); relative to the project root
  # lib has no entry at all: an unmapped name is the implicit ./lib directory
  # (the submodule convention)
  lib-shared: ../shared/lib-shared

  # opt out of an implicit package / relocate it:
  # core: none                 # a project that truly wants no core
  # core: ../core              # develop against a local checkout
```

## How the builder finds them

`ProjectLayout` uses, as lib roots: every `lib*` directory in the project root
(purely on-disk discovery — used whether or not it is declared), plus the
resolved directory of every declared dependency. The build itself never
fetches anything; if a dependency directory is empty, the build warns and
points at `mn restore`.

## Git dependencies: sparse partial fetch

A git dependency is fetched by **SHA-pinned sparse partial clone** into a
shared content-addressed cache (`$MINUTEOS_CACHE`, default
`~/.cache/minuteos/deps`, under `<name>/<commit>/`):

- `git fetch --depth 1 --filter=blob:none` transfers the commit and trees,
  **no blobs**;
- a cone sparse checkout of the package root (`components/`, `targets/`)
  then downloads only those subtrees' blobs (root-level files ride along —
  that is where a package manifest lives).

So referencing `github:minuteos/core@main` downloads the OS components and
targets but not the transpiler/driver source living beside them in the
monorepo (measured on core: ~35 KiB vs ~500 KiB for a full shallow clone).
On servers without filter support git degrades gracefully to a full depth-1
fetch. Several projects share one cache copy; nothing is ever re-fetched.

### Refs and the lock file

- **commit SHA** (7–40 hex chars) — immutable: it is its own cache key; no
  resolution, ever.
- **branch / tag / absent (HEAD)** — mutable: `restore` resolves it to a
  commit with `git ls-remote` (one cheap request) and records the result in
  **`minuteos.lock`** next to `minuteos.yaml`. Builds read the lock — they are
  offline and deterministic between restores. Re-running `restore`
  re-resolves. Commit the lock file for reproducible team builds.

A project with only commit-pinned (or path) dependencies never produces a
lock file at all.

## Restoring

```bash
mn restore            # resolve + fetch missing dependencies
mn restore --frozen   # CI: mutable refs must already be locked; never re-resolve
```

1. Runs `git submodule update --init --recursive` if the project has a
   `.gitmodules` (covers path dependencies that are submodules).
2. Verifies each **path** dependency exists.
3. For each **git** dependency: resolves a mutable ref (updating
   `minuteos.lock`), then sparse-fetches the commit's package root into the
   cache if not already there. When the network is unavailable, a previously
   locked commit is used (`offline - using locked <sha>`).

## Recommended workflow

- Libraries you also **edit** alongside the project: submodules —
  `git submodule add … lib`, declare `dependencies: [lib]`, done.
- Libraries you only **consume**: `github:`/`git:` sources pinned to a commit
  (fully reproducible with no lock), or on a branch/tag with `minuteos.lock`
  committed.
