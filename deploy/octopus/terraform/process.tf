# Pipeline standard step 10 (Nov 29 2026): the process, its steps and their order belong to cmdemo1-system
# octopus/twin.tf (imported there; the step scripts moved to its octopus/twin/). Forgotten here, never deleted.
removed {
  from = octopusdeploy_process.twin
  lifecycle {
    destroy = false
  }
}

removed {
  from = octopusdeploy_process_step.twin
  lifecycle {
    destroy = false
  }
}

removed {
  from = octopusdeploy_process_steps_order.twin
  lifecycle {
    destroy = false
  }
}
