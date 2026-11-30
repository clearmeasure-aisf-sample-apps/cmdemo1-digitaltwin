resource "octopusdeploy_process" "twin" {
  project_id = octopusdeploy_project.twin.id
}

locals {
  steps = {
    preflight = {
      name         = "Preflight release candidate"
      notes        = "Gate: the image is in the registry and a Bicep what-if of this release for this environment's twin deletes nothing."
      body         = file("${path.module}/steps/preflight.sh")
      environments = local.environment_ids
    }
    deploy = {
      name         = "Deploy twin"
      notes        = "Deploys this environment's twin (tdd: ca-cmdemo1-twin-tdd, uat: ca-cmdemo1-twin-uat, prod: ca-cmdemo1-twin): waits out a running rebuild, deploys infra/main.json (compiled Bicep) with this release's image, waits for the revision to serve the release number."
      body         = file("${path.module}/steps/deploy.sh")
      environments = local.environment_ids
    }
    hooks = {
      name         = "Register hooks and subscriptions"
      notes        = "Idempotent: GitHub repository webhooks (quota-guarded), the Octopus subscription and Azure Event Grid."
      body         = file("${path.module}/steps/register-hooks.sh")
      environments = [local.rollout_id]
    }
    verify = {
      name         = "Verify twin"
      notes        = "Health gate: serving the release, no dead letters, database under budget, MCP answering. tdd and uat also run the replay checks (signed webhook through intake, rebuild twice with identical read models)."
      body         = file("${path.module}/steps/verify.sh")
      environments = local.environment_ids
    }
  }
}

resource "octopusdeploy_process_step" "twin" {
  for_each       = local.steps
  process_id     = octopusdeploy_process.twin.id
  name           = each.value.name
  notes          = each.value.notes
  type           = "Octopus.Script"
  environments   = each.value.environments
  condition      = "Success"
  start_trigger  = "StartAfterPrevious"
  worker_pool_id = local.worker_pool_id

  container = local.container_feed == null ? null : {
    feed_id = local.container_feed
    image   = var.worker_container_image
  }

  packages = {
    twin = {
      package_id           = var.package_id
      feed_id              = local.built_in_feed_id
      acquisition_location = "ExecutionTarget"
      properties = {
        Extract       = "True"
        Purpose       = ""
        SelectionMode = "immediate"
      }
    }
  }

  execution_properties = {
    "Octopus.Action.RunOnServer"         = "true"
    "Octopus.Action.Script.ScriptSource" = "Inline"
    "Octopus.Action.Script.Syntax"       = "Bash"
    "Octopus.Action.Script.ScriptBody"   = each.value.body
  }
}

resource "octopusdeploy_process_steps_order" "twin" {
  process_id = octopusdeploy_process.twin.id
  steps = [
    octopusdeploy_process_step.twin["preflight"].id,
    octopusdeploy_process_step.twin["deploy"].id,
    octopusdeploy_process_step.twin["hooks"].id,
    octopusdeploy_process_step.twin["verify"].id,
  ]
}
