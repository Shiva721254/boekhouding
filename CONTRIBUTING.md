# Contributing: branching and release workflow

This repository uses a simplified **Git Flow**.

| Branch | Purpose | Who writes to it |
|---|---|---|
| `main` | Released, production-ready code. Every commit on `main` is a version you could deploy. | Merges from `develop` (a release) or `hotfix/*` only |
| `develop` | Integration branch for the next release. It must always build and pass CI. | Merges from `feature/*` through a pull request |
| `feature/<short-name>` | One feature or change, for example `feature/supplier-payments` | The developer, branched from `develop` |
| `hotfix/<short-name>` | An urgent fix for something already on `main` | Branched from `main`, merged into **both** `main` and `develop` |

## Day-to-day flow

```bash
git switch develop && git pull
git switch -c feature/supplier-payments        # 1. branch from develop
# ... work in small commits ...
git push -u origin feature/supplier-payments   # 2. push
# 3. open a pull request: feature/supplier-payments -> develop
# 4. CI must be green, and the PR is reviewed, then merged with "Create a merge commit"
```

**Release:** open a pull request `develop -> main` named `Release vX.Y.Z`. Merge a release with **Create a merge commit** too: after a squash, git no longer sees that `main` came from `develop` and the next release reports conflicts. After merging, tag `main` with `git tag vX.Y.Z && git push --tags`.

## One merge per functionality

Every small functionality gets its own branch and its own pull request, merged with **Create a merge commit** (owner decision, 27 December 2026). Do not use "Squash and merge" or "Rebase and merge". Then the history shows what was added when, and one functionality can be taken back without touching the others:

```bash
git log --first-parent --merges --date=short --format="%h %ad %s | %b" develop   # one line per functionality
git revert -m 1 <merge commit>                                                   # take one back, on a new branch
```

Example: a creditors report and a delete button for drafts are two pull requests, not one. Tests, fixtures and documentation belong to the pull request of their functionality.

## Rules for every pull request

1. **Fixture first for anything financial.** Derive the expected journal lines and balances *by hand* in `tests/fixtures/*.expected.json` before you write the code. Never regenerate a fixture from the code's own output.
2. **Migrations only move forward.** Add a new `NNN_name.sql`. Never edit a migration that is already on `develop`.
   Migrations run as the app's login, which has no `BYPASSRLS`. A data change (`update`, `insert ... select`, `delete`) on a table with row-level security therefore sees **no rows** and silently does nothing. Do such a change before the table gets row-level security, or inside the same migration around it: `alter table t no force row level security; update t ...; alter table t force row level security;` (one transaction, so the table is never left open).
3. Every financial command takes an `Idempotency-Key`. Writes to the ledger go only through `Ledger.Post`.
4. UI text is in Dutch. Code, commits and documentation are in English.
5. CI (`dotnet test`, the UI typecheck and the Playwright e2e tests) must pass before a merge.

## Commit messages

Use the imperative mood, a short subject line (max ~72 characters), and a body that explains *why*. For example: `Add supplier payment allocation`.

## Recommended GitHub settings (owner)

Settings → Branches → add protection rules for `main` and `develop`:
- require a pull request before merging;
- require the status check `verify` (the CI job) to pass;
- do not allow force pushes.
