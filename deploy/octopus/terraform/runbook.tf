# ADR-068: the weekly journal compaction of each twin instance, as a runbook of the twin's own project. The runbook,
# its process and its schedules belong to this module; the project and its deployment process stay with cmdemo1-system
# octopus/twin.tf. The step's script is deploy/octopus/runbooks/journal-compaction.sh with the two maintenance scripts
# embedded, so it needs no package. The octopus-config workflow publishes a snapshot after every apply: a schedule runs
# the published snapshot. The "Twin maintenance" workflow stays the manual fallback.

locals {
  journal_compaction_script = replace(
    replace(
      file("${path.module}/../runbooks/journal-compaction.sh"),
      "__JOURNAL_RETENTION_SH__", base64encode(file("${path.module}/../../scripts/journal-retention.sh"))
    ),
    "__RAW_RETENTION_SH__", base64encode(file("${path.module}/../../scripts/raw-retention.sh"))
  )
  # Sunday nights, Central time (Octopus follows daylight saving), in lifecycle order so tdd proves a run before uat,
  # staging and prod; clear of cmdemo1-system's schedules (health report hourly at :36, restore test Sunday 04:36 CT).
  # Only environments the space has get a trigger (local.present_environments).
  journal_compaction_schedule_all = {
    tdd     = "0 45 2 * * Sun"
    uat     = "0 15 3 * * Sun"
    staging = "0 30 3 * * Sun"
    prod    = "0 45 3 * * Sun"
  }
  journal_compaction_schedule = { for name, cron in local.journal_compaction_schedule_all : name => cron if contains(local.present_environments, name) }
}

resource "octopusdeploy_runbook" "journal_compaction" {
  project_id                  = local.project_id
  name                        = "Journal compaction"
  description                 = "Weekly per twin instance (ADR-068): journal retention one day per call until no backlog is left, then reorganize the journal's indexes (ADR-067), then raw intake retention (ADR-065). Every call honors the twin's maintenance lock; any error fails the run. Manual fallback: the Twin maintenance workflow."
  environment_scope           = "Specified"
  environments                = local.environment_ids
  default_guided_failure_mode = "Off"
  force_package_download      = false
}

resource "octopusdeploy_process" "journal_compaction" {
  project_id = local.project_id
  runbook_id = octopusdeploy_runbook.journal_compaction.id
}

resource "octopusdeploy_process_step" "journal_compaction" {
  process_id     = octopusdeploy_process.journal_compaction.id
  name           = "Journal compaction"
  type           = "Octopus.Script"
  worker_pool_id = local.worker_pool_id
  container = local.container_feed == null ? null : {
    feed_id = local.container_feed
    image   = var.worker_container_image
  }

  execution_properties = {
    "Octopus.Action.RunOnServer"         = "true"
    "Octopus.Action.Script.ScriptSource" = "Inline"
    "Octopus.Action.Script.Syntax"       = "Bash"
    "Octopus.Action.Script.ScriptBody"   = local.journal_compaction_script
  }
}

resource "octopusdeploy_process_steps_order" "journal_compaction" {
  process_id = octopusdeploy_process.journal_compaction.id
  steps      = [octopusdeploy_process_step.journal_compaction.id]
}

resource "octopusdeploy_project_scheduled_trigger" "journal_compaction" {
  for_each = local.journal_compaction_schedule

  project_id  = local.project_id
  space_id    = var.space_id
  name        = "Weekly journal compaction (${each.key})"
  description = "Journal compaction in ${each.key}, Sundays (Central time): ${each.value}. ADR-068."
  timezone    = "Central Standard Time"

  cron_expression_schedule {
    cron_expression = each.value
  }

  run_runbook_action {
    runbook_id             = octopusdeploy_runbook.journal_compaction.id
    target_environment_ids = [data.octopusdeploy_environments.stage[each.key].environments[0].id]
  }
}

output "journal_compaction_runbook_id" {
  value = octopusdeploy_runbook.journal_compaction.id
}

output "space_id" {
  value = var.space_id
}
