# Twin config as code (#77)

The systems the twin mirrors, declared in git. One file per system: `systems/{slug}.system.json`.

| Field | Meaning |
|---|---|
| `system` | The system slug; must match the file name and the platform file's `systemSlug`. |
| `platform` | Repo-relative path to the system's platform definition (`docs/platforms/*.platform.json`). |
| `connectors` | Extra connector instances (#78): `id` (`{kind}:{system}`), `kind` (`GitHub`, `Octopus` or `Azure`), `credentialSecret`, and `webhookSecret` (GitHub and Octopus). The primary system's four default connectors are implied. |
| `overrides` | Optional: `healthWindowMinutes`, `integrationBuild`, `correlationWindowMinutes`. |

**Secrets are never values.** `credentialSecret` and `webhookSecret` must be Key Vault secret references
(`https://{vault}.vault.azure.net/secrets/{name}`). A literal, or anything that looks like a token or key anywhere in a file,
fails validation and names the file and connector.

**Validation.** `TwinConfigValidator` (Core) checks every file on each PR through `TwinConfigTests`, which run in CI's test job.
Unknown fields, unknown connector types, mismatched platforms and duplicate systems also fail.

**Window overrides** (`healthWindowMinutes`, `correlationWindowMinutes`) are whole minutes from 1 to 1440.

## How the running twin follows this folder (ADR-059)

The twin's config reconciler reads the latest commit to `twin-config/` on the default branch every ten minutes. It validates that commit the same way CI does. A valid commit becomes the twin's last good config. An invalid commit is rejected, and the twin keeps the last good config. `GET /api/config` (behind the twin key) shows the revision, which commit added each system, and the add and retire plan against the running twin.

A system file can set `"active": false` to keep a system in the config without starting it (ADR-061). When a merged commit adds an active system, the twin restarts once to start it. When a merged commit removes a system or makes it inactive, the twin retires it: its connectors stop, and its history stays readable (ADR-060). The primary system cannot be removed or made inactive.

`healthWindowMinutes` applies as soon as the reconciler accepts the commit, with no restart (ADR-062). It is how long the twin waits for healthy probes after a deployment before it reports the rollout. Systems without it use 15 minutes. For each revision, `GET /api/config` also shows the pull request that brought it in and who merged it. A commit pushed directly shows its author only.
