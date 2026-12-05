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

**Not yet wired.** This slice declares and validates the config only. Loading it at startup and the reconciler that applies a
merged change without a redeploy are later #77 slices; until then the running twin reads `Twin:Platform` and
`Twin:Connectors:Instances` as before.
