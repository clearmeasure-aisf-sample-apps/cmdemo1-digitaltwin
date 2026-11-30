# #74 plan: the twin's resources move to `rg-cmdemo1-twin`

Status: **IaC ready, not executed.** Nothing has been created or moved. Every step below that touches Azure, Octopus or a
repository variable waits for Jeffrey's go-ahead.

## What lives in `rg-cmdemo1-nonprod` today (read 2026-11-29)

| Resource | Type | Region | SKU | Notes |
|---|---|---|---|---|
| `cae-cmdemo1-twin` | Container Apps environment | southcentralus | Consumption | hosts the three apps below |
| `ca-cmdemo1-twin`, `ca-cmdemo1-twin-tdd`, `ca-cmdemo1-twin-uat` | Container Apps | southcentralus | Consumption | FQDNs come from the environment's domain (`livelyhill-fa5709f5`) |
| `sql-cmdemo1-twin-ykxnp` | SQL server | centralus | n/a | |
| `sqldb-cmdemo1-twin`, `-tdd`, `-uat` | SQL databases | centralus | Basic (2 GB) | prod is at its quota (2046.5/2048 MB) |
| `kvcmdemo1twinykxnp` | Key Vault (access policies) | southcentralus | standard | per-environment secrets |
| `stcmdemo1twinykxnp` | Storage | southcentralus | Standard_LRS | raw-intake archive **and** the Octopus Terraform state (`tfstate`) |
| `sb-cmdemo1-twin` | Service Bus | southcentralus | Standard | `twin-intake`, `-tdd`, `-uat` queues |
| `log-cmdemo1-twin` | Log Analytics | southcentralus | PerGB2018 | |
| `eg-twin-rg-cmdemo1-nonprod` | Event Grid system topic | global | n/a | **stays**: it watches `rg-cmdemo1-nonprod` (prod has its own) |

## Recommended: move the resources in place with Azure Resource Manager

Azure supports moving every resource type above between resource groups in the same subscription. In ARM's move-support
table, `managedEnvironments` moves together with its container apps, and SQL servers move with their databases. An
in-place move keeps:

- every name, FQDN, connection string and Key Vault URI;
- every database row, blob, queue message and Log Analytics record, with nothing copied;
- the Terraform state, which stays in the same storage account.

**Cost: none.** No duplicate resources exist at any point. (The issue's original rebuild-and-copy plan would run a
second Basic database, Service Bus namespace and storage account during the soak, about USD 20 a month, and copying the
full prod database is risky while it sits at quota.)

What changes is each resource's ARM id. Two references need repair after the move, and the runbook covers both:

- **Container app to environment:** each app's `environmentId` holds the environment's full ARM id. Move the environment and its three apps **in one request**, then redeploy `main.bicep` into the new group right away (step 6), which rewrites `environmentId`. If step 2's validation rejects moving the apps, use the fallback for the compute only: a new environment in the new group means new FQDNs, so the hooks must be re-registered.
- **Event Grid on the twin's own group:** `eg-twin-rg-cmdemo1-nonprod` watches only `rg-cmdemo1-nonprod`. The CI release gate "Verify a real Azure change flows through Event Grid" tags the twin's own `log-<slug>-twin` in `TWIN_RESOURCE_GROUP`. After the move, that workspace is outside every watched group, so the gate would fail. Step 6 therefore deploys `infra/eventgrid.bicep` into `rg-cmdemo1-twin` as well, pointing at the twin's webhook. The twin then also sees changes in its own group. Step 7 points the `cae-cmdemo1-twin` hosting boundary at the new group, so those changes count as the twin's own.

The IaC in this pull request makes the twin's pipeline follow the move through variables alone. In the Octopus path, `deploy-twin.sh` finds the registry in `rg-<slug>-nonprod` unless `ACR_RESOURCE_GROUP` is set, which is right for cmdemo1. A platform whose registry lives elsewhere sets it. The IaC in this pull request makes the twin's pipeline follow the move through
variables alone:

| Piece | Today | After the move |
|---|---|---|
| `infra/twin-rg.bicep` (new) | not applied | creates `rg-cmdemo1-twin` (tags `purpose=digital-twin`). Optionally grants the deploy identity Contributor on it and the runtime identity Reader on the observed groups. Needs an Owner or User Access Administrator to apply |
| `infra/main.bicep` `nameSuffix` (new) | empty: derived from the group (`ykxnp`) | `deploy-twin.sh` passes the existing vault's suffix, so the first deploy into the new group keeps `kv…ykxnp`, `sql-…-ykxnp` and `st…ykxnp` instead of creating new ones |
| `deploy-twin.sh` ACR group | `ACR_RESOURCE_GROUP`, or the twin's group | `ACR_RESOURCE_GROUP`, or `rg-<slug>-nonprod`: the registry is cmdemo1's and doesn't move |
| `ci-deploy.yml` | ACR looked up in `TWIN_RESOURCE_GROUP` | `ACR_RESOURCE_GROUP` (`vars.TWIN_ACR_RESOURCE_GROUP`, default `rg-cmdemo1-nonprod`) |
| `octopus-config.yml` | `Twin.ResourceGroup` from the Terraform default; state in `TWIN_RESOURCE_GROUP` | `TF_VAR_resource_group` follows `vars.TWIN_RESOURCE_GROUP`, and the state group follows `vars.TWIN_STATE_RESOURCE_GROUP`, falling back to `vars.TWIN_RESOURCE_GROUP` |
| `diagnose-twin.yml` | hard-coded group and URL | `vars.TWIN_RESOURCE_GROUP`, and the URL read from the app |

Today every default resolves to `rg-cmdemo1-nonprod`, so this pull request changes no deploy, plan or name. The CI
release proves it: the Bicep what-if and the Terraform plan show no changes.

### Runbook (each step after "approve" needs the go-ahead)

0. **Preconditions:** the prod database is out of its quota state (Jeffrey's S0 decision); no cmdemo1 release is mid-flight; Jeffrey picks a window.
1. **Approve and grant** (an Owner, once): `az deployment sub create -l southcentralus -f infra/twin-rg.bicep -p deployerPrincipalId=<deploy SP object id>`. The deploy identity today is Contributor on `rg-cmdemo1-nonprod` and `rg-cmdemo1-prod` only, so it can't create a group or assign roles itself.
2. **Validate, with no change:** `az resource invoke-action --action validateMoveResources --ids /subscriptions/<sub>/resourceGroups/rg-cmdemo1-nonprod --request-body '{"resources":[<ids>],"targetResourceGroup":"/subscriptions/<sub>/resourceGroups/rg-cmdemo1-twin"}'`. This proves no deployment-stack deny assignment or lock blocks the move.
3. **Hold:** put a `Hold` label on cmdemo1 promotions for the window. ARM locks writes on **both** groups while the move runs. The lock usually lasts minutes but can last **up to four hours**, so a cmdemo1 nonprod deploy in that window would fail. Twin intake needs no pause: a resource move changes metadata only, and the apps, database, queues and storage keep serving. Hold twin releases too (no merge to `main` in the window), because a twin deploy is a write.
4. **Snapshot for verification:** for each twin, record `/api/storage`, `/api/intake/status`, `/api/dora`, the `/api/events` and `/api/domain-events` counts, and `/api/state-at` for one instant before the move and one inside an archived day.
5. **Move (one request):** `az resource move --destination-group rg-cmdemo1-twin --ids <cae> <3 apps> <sql server> <kv> <storage> <service bus> <log analytics>`. The Event Grid system topic stays.
6. **Repair and point the pipeline (right after the move):**
   - Redeploy `main.bicep` into `rg-cmdemo1-twin` for prod, tdd and uat (`deploy-twin.sh` with `TWIN_RESOURCE_GROUP=rg-cmdemo1-twin`; it keeps the `ykxnp` names). This rewrites each app's `environmentId`. Check that each app serves `/_build` again.
   - Deploy `infra/eventgrid.bicep` into `rg-cmdemo1-twin` with the twin's webhook URL.
   - Set repository variables `TWIN_RESOURCE_GROUP=rg-cmdemo1-twin` and `TWIN_STATE_RESOURCE_GROUP=rg-cmdemo1-twin`, then run `octopus-config.yml`. The plan changes only `Twin.ResourceGroup`. The backend stays in the same storage account; CI initializes fresh each run, so nothing needs migrating.
7. **Update the twin's own map:** `docs/platforms/cmdemo1.platform.json` hosting boundary `cae-cmdemo1-twin`, whose `resourceGroup` becomes `rg-cmdemo1-twin`. The move's own Activity Log events in `rg-cmdemo1-nonprod` are the twin's resources, so they stay classified as platform-own.
8. **Verify** (acceptance criteria): release one twin build through tdd → uat → prod and check that the what-if shows no new resources. Compare the step 4 snapshot, check that webhooks arrive (the URLs didn't change, so nothing needs re-registering), and confirm `az resource list -g rg-cmdemo1-nonprod` shows no twin resource except the Event Grid topic.
9. **Unhold:** remove the `Hold` label.

**Rollback:** the same `az resource move` back to `rg-cmdemo1-nonprod`, then redeploy `main.bicep` there to rewrite `environmentId` again, and restore the two repository variables. Nothing was copied, so there is nothing to reconcile.

## Fallback: rebuild and copy (the issue's original plan)

Use this only if step 2 refuses the move, for example because a stack deny assignment covers a twin resource. Deploy
`main.bicep` into the new group. With no vault there yet and `TWIN_NAME_SUFFIX` unset, Bicep derives new global names. Then copy the database
(`az sql db copy`, which keeps Basic), the archive and state blobs (`azcopy`), and the vault secrets (names only in logs).
Re-register hooks to the new FQDN, soak, and delete the old resources with sign-off. This costs about USD 20 a month during
the soak and needs the prod database below its quota first.

## Decisions for Jeffrey

1. Approve the in-place move and a window (step 0). It costs nothing extra.
2. Who applies `twin-rg.bicep`: it needs an Owner or User Access Administrator.
3. **Read-only runtime identity.** The twin's `Twin__Azure` client is the same service principal as the deploy identity, and it is Contributor on both observed groups. The acceptance criterion "the twin can only read cmdemo1's groups" needs a separate runtime principal with Reader (`runtimePrincipalId` in `twin-rg.bicep`). That is a new credential, so it needs Jeffrey's explicit approval.
4. Optional (scope item 7): rename the twin's Octopus environments. Not part of this plan: the twin now promotes on `cmdemo1-lifecycle`'s tdd → uat → prod, filtered out of cmdemo1's metrics by pipeline.
